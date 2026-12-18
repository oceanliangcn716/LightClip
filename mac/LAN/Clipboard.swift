import AppKit
import ImageIO
import UniformTypeIdentifiers

private let origin = NSPasteboard.PasteboardType((Bundle.main.bundleIdentifier ?? "app.lightclip.lan") + ".origin")
private let imageTypes: [NSPasteboard.PasteboardType] = [.png, .tiff,
    .init(UTType.jpeg.identifier), .init(UTType.heic.identifier), .init(UTType.gif.identifier)]
private let maxText = 64 * 1024 * 1024
private let maxImage = 256 * 1024 * 1024
private let maxImages = 32
private let maxImageBatch = 512 * 1024 * 1024
private let maxPixels = 64_000_000

enum ClipboardFailure: LocalizedError {
    case text, images, files, inaccessible
    var errorDescription: String? {
        switch self {
        case .text: "文字超过 64 MiB，或目标无法读取文字"
        case .images: "图片超过大小或张数上限，或图片格式无法读取"
        case .files: "无法读取已复制的文件"
        case .inaccessible: "无法访问剪贴板或临时文件"
        }
    }
}

private func imageSource(_ data: Data) -> CGImageSource? {
    CGImageSourceCreateWithData(data as CFData, [kCGImageSourceShouldCache: false] as CFDictionary)
}

private func imageSource(_ url: URL) -> CGImageSource? {
    CGImageSourceCreateWithURL(url as CFURL, [kCGImageSourceShouldCache: false] as CFDictionary)
}

private func imageSizeOK(_ source: CGImageSource) -> Bool {
    guard let info = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
          let width = info[kCGImagePropertyPixelWidth] as? Int,
          let height = info[kCGImagePropertyPixelHeight] as? Int, width > 0, height > 0 else { return false }
    return height <= maxPixels / width
}

private func writeImage(_ source: CGImageSource, _ url: URL, _ type: UTType) -> Bool {
    guard imageSizeOK(source),
          let image = CGImageSourceCreateImageAtIndex(source, 0, [kCGImageSourceShouldCache: false] as CFDictionary),
          let dest = CGImageDestinationCreateWithURL(url as CFURL, type.identifier as CFString, 1, nil) else { return false }
    CGImageDestinationAddImage(dest, image, CGImageSourceCopyPropertiesAtIndex(source, 0, nil))
    return CGImageDestinationFinalize(dest)
}

private final class ImageProvider: NSObject, NSPasteboardItemDataProvider {
    let url: URL
    let isPNG: Bool
    init(url: URL, isPNG: Bool) {
        self.url = url
        self.isPNG = isPNG
    }

    func pasteboard(_ pasteboard: NSPasteboard?, item: NSPasteboardItem, provideDataForType type: NSPasteboard.PasteboardType) {
        autoreleasepool {
            if type == .png && isPNG {
                if let data = try? Data(contentsOf: url, options: .mappedIfSafe) { item.setData(data, forType: type) }
                return
            }
            guard let source = imageSource(url), imageSizeOK(source),
                  let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { return }
            let data = NSMutableData()
            let format = type == .png ? UTType.png : UTType.tiff
            guard let dest = CGImageDestinationCreateWithData(data, format.identifier as CFString, 1, nil) else { return }
            CGImageDestinationAddImage(dest, image, nil)
            if CGImageDestinationFinalize(dest) { item.setData(data as Data, forType: type) }
        }
    }
}

private enum LocalCopy {
    case files([URL])
    case text(String)
    case images([Data])
}

private enum PreparedCopy {
    case text(String)
    case images([URL])
    case files([URL])
}

private final class CaptureFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var cancelled = false
    private var content: LocalCopy?

    init(_ content: LocalCopy) { self.content = content }

    func cancel() {
        lock.withLock {
            cancelled = true
            content = nil
        }
    }

    func take() -> LocalCopy? {
        lock.withLock {
            defer { content = nil }
            return content
        }
    }

    var isCancelled: Bool { lock.withLock { cancelled } }
}

final class ClipboardLAN {
    private let board: NSPasteboard
    private let worker = DispatchQueue(label: "lightclip.clipboard", qos: .userInitiated)
    private let support = FileManager.default.temporaryDirectory.appendingPathComponent("lightclip-\(UUID().uuidString)", isDirectory: true)
    private var scratch: [Int: URL] = [:]
    private var timer: Timer?
    private var last = 0
    private var generation = 0
    private var applyTicket = 0
    private var active = false
    private var pendingCapture: CaptureFlag?

    var send: (CoreCommand) -> Void = { _ in }
    var report: (String) -> Void = { _ in }

    init(_ board: NSPasteboard = .general) { self.board = board }

    func start() {
        stop()
        last = board.changeCount
        generation = 0
        active = true
        let timer = Timer(timeInterval: 0.40, repeats: true) { [weak self] _ in self?.poll() }
        timer.tolerance = 0.12
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    func stop() {
        timer?.invalidate()
        timer = nil
        active = false
        applyTicket += 1
        cancelCapture()
        for directory in scratch.values { try? FileManager.default.removeItem(at: directory) }
        scratch.removeAll()
    }

    func close() {
        stop()
        try? FileManager.default.removeItem(at: support)
    }

    private func cancelCapture() {
        pendingCapture?.cancel()
        pendingCapture = nil
    }

    func cleanup(_ generation: Int) {
        if let directory = scratch.removeValue(forKey: generation) {
            try? FileManager.default.removeItem(at: directory)
        }
    }

    private func poll() {
        autoreleasepool {
            let version = board.changeCount
            guard active, version != last else { return }
            last = version
            if board.types?.contains(origin) == true { return }
            cancelCapture()
            generation += 1
            let change = generation
            send(.init(op: "invalidate", generation: change))
            do {
                guard let content = try capture(), board.changeCount == version else { return }
                enqueue(content, change: change, version: version)
            } catch {
                report(error.localizedDescription)
            }
        }
    }

    private func capture() throws -> LocalCopy? {
        let types = board.types ?? []
        let excluded = ["concealedtype", "transienttype", "autogeneratedtype",
                        "password", "1password", "keepass", "bitwarden", "lastpass", "pasteboardignore"]
        guard !types.contains(where: { type in excluded.contains { type.rawValue.lowercased().contains($0) } }) else { return nil }
        if types.contains(.fileURL) {
            guard let urls = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL],
                  !urls.isEmpty, urls.count <= 50_000, urls.allSatisfy({ $0.isFileURL }) else { throw ClipboardFailure.files }
            return .files(urls)
        }
        var images: [Data] = []
        var bytes = 0
        for item in board.pasteboardItems ?? [] {
            guard let type = imageTypes.first(where: item.types.contains), let data = item.data(forType: type) else { continue }
            guard data.count <= maxImage, images.count < maxImages, bytes + data.count <= maxImageBatch else {
                throw ClipboardFailure.images
            }
            images.append(data)
            bytes += data.count
        }
        if !images.isEmpty { return .images(images) }
        guard let text = board.string(forType: .string) else { return nil }
        guard text.utf8.count <= maxText else { throw ClipboardFailure.text }
        return .text(text)
    }

    private func enqueue(_ content: LocalCopy, change: Int, version: Int) {
        if case .files(let paths) = content {
            send(.init(op: "publish", generation: change, kind: "files", paths: paths.map(\.path)))
            return
        }
        let directory = support.appendingPathComponent(UUID().uuidString, isDirectory: true)
        let epoch = applyTicket
        let flag = CaptureFlag(content)
        pendingCapture = flag
        worker.async { [weak self] in
            guard let content = flag.take() else { return }
            do {
                try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
                let staged = try Self.stage(content, at: directory, cancelled: { flag.isCancelled })
                DispatchQueue.main.async { [weak self] in
                    guard let self, self.active, self.generation == change, self.last == version,
                          self.board.changeCount == version, self.applyTicket == epoch, !flag.isCancelled else {
                        try? FileManager.default.removeItem(at: directory)
                        return
                    }
                    self.pendingCapture = nil
                    self.scratch[change] = directory
                    self.send(.init(op: "publish", generation: change, kind: staged.0, paths: staged.1))
                }
            } catch {
                try? FileManager.default.removeItem(at: directory)
                if !flag.isCancelled {
                    DispatchQueue.main.async { [weak self] in
                        if self?.generation == change && self?.applyTicket == epoch {
                            self?.report(error.localizedDescription)
                        }
                    }
                }
            }
        }
    }

    private static func stage(_ content: LocalCopy, at directory: URL, cancelled: () -> Bool) throws -> (String, [String]) {
        switch content {
        case .files:
            throw ClipboardFailure.files
        case .text(let string):
            let target = directory.appendingPathComponent("text.txt")
            try string.write(to: target, atomically: false, encoding: .utf8)
            return ("text", [target.path])
        case .images(let images):
            var total = 0
            var paths: [String] = []
            for (i, data) in images.enumerated() {
                guard !cancelled() else { throw ClipboardFailure.inaccessible }
                let target = directory.appendingPathComponent("image-\(i).png")
                let size: Int = try autoreleasepool {
                    guard let source = imageSource(data), imageSizeOK(source) else { throw ClipboardFailure.images }
                    if CGImageSourceGetType(source) as String? == UTType.png.identifier {
                        try data.write(to: target)
                        return data.count
                    }
                    guard writeImage(source, target, .png) else { throw ClipboardFailure.images }
                    return try target.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? Int.max
                }
                guard size <= maxImage, size <= maxImageBatch - total else { throw ClipboardFailure.images }
                total += size
                paths.append(target.path)
            }
            return ("images", paths)
        }
    }

    func apply(_ event: CoreEvent) {
        poll()
        guard active, let paths = event.paths, let kind = event.kind,
              event.generation == generation else { return }
        applyTicket += 1
        cancelCapture()
        let ticket = applyTicket
        let expected = last
        worker.async { [weak self] in
            let prepared = Result { try Self.prepare(kind: kind, paths: paths) }
            DispatchQueue.main.async { [weak self] in
                guard let self, self.active, self.applyTicket == ticket, self.last == expected,
                      self.board.changeCount == expected, event.generation == self.generation else { return }
                do { try self.commit(prepared.get(), expected: expected) }
                catch { self.report(error.localizedDescription) }
            }
        }
    }

    private static func prepare(kind: String, paths: [String]) throws -> PreparedCopy {
        let urls = paths.map { URL(fileURLWithPath: $0) }
        switch kind {
        case "text":
            guard urls.count == 1, let url = urls.first, let size = try url.resourceValues(forKeys: [.fileSizeKey]).fileSize,
                  size <= maxText, let string = String(data: try Data(contentsOf: url, options: .mappedIfSafe), encoding: .utf8)
            else { throw ClipboardFailure.text }
            return .text(string)
        case "images":
            guard (1...maxImages).contains(urls.count), urls.allSatisfy({ url in
                guard let source = imageSource(url) else { return false }
                return CGImageSourceGetType(source) as String? == UTType.png.identifier && imageSizeOK(source)
            }) else { throw ClipboardFailure.images }
            return .images(urls)
        case "files":
            guard !urls.isEmpty, urls.allSatisfy({ FileManager.default.fileExists(atPath: $0.path) }) else { throw ClipboardFailure.files }
            return .files(urls)
        default:
            throw ClipboardFailure.inaccessible
        }
    }

    private func commit(_ prepared: PreparedCopy, expected: Int) throws {
        let items: [NSPasteboardItem]
        switch prepared {
        case .text(let text):
            let item = NSPasteboardItem()
            guard item.setString(text, forType: .string) else { throw ClipboardFailure.text }
            items = [item]
        case .images(let urls):
            items = urls.map { url in
                let item = NSPasteboardItem()
                item.setDataProvider(ImageProvider(url: url, isPNG: true), forTypes: [.png, .tiff])
                return item
            }
        case .files(let urls):
            items = urls.map { url in
                let item = NSPasteboardItem()
                item.setString(url.absoluteString, forType: .fileURL)
                if urls.count == 1, ["png", "jpg", "jpeg", "heic", "tif", "tiff", "gif"].contains(url.pathExtension.lowercased()) {
                    item.setDataProvider(ImageProvider(url: url, isPNG: url.pathExtension.lowercased() == "png"), forTypes: [.png, .tiff])
                }
                return item
            }
        }
        guard board.changeCount == expected else { return }
        items.first?.setString("1", forType: origin)
        board.clearContents()
        guard board.writeObjects(items) else { throw ClipboardFailure.inaccessible }
        last = board.changeCount
    }

    static func selfTest() throws {
        let board = NSPasteboard.withUniqueName()
        defer { board.releaseGlobally() }
        let clip = ClipboardLAN(board)
        let expected = "轻剪 👋\n第二行"
        try clip.commit(.text(expected), expected: board.changeCount)
        guard board.string(forType: .string) == expected, board.types?.contains(origin) == true else {
            throw ClipboardFailure.text
        }
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: directory) }
        let one = directory.appendingPathComponent("照片 📁", isDirectory: true)
        let two = directory.appendingPathComponent("中文.txt")
        try FileManager.default.createDirectory(at: one, withIntermediateDirectories: false)
        try expected.write(to: two, atomically: true, encoding: .utf8)
        try clip.commit(.files([one, two]), expected: board.changeCount)
        let read = board.readObjects(forClasses: [NSURL.self]) as? [URL]
        guard read?.map(\.path) == [one, two].map(\.path) else { throw ClipboardFailure.files }
        let png = Data(base64Encoded: "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jWZkAAAAASUVORK5CYII=")!
        let three = directory.appendingPathComponent("截图一.png")
        let four = directory.appendingPathComponent("截图二.png")
        try png.write(to: three)
        try png.write(to: four)
        let prepared = try prepare(kind: "images", paths: [three.path, four.path])
        try clip.commit(prepared, expected: board.changeCount)
        let pictures = board.pasteboardItems ?? []
        guard pictures.count == 2, pictures.allSatisfy({ $0.data(forType: .png) == png }) else { throw ClipboardFailure.images }
    }
}
