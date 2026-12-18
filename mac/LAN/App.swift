import AppKit
import LocalAuthentication
import Security
import ServiceManagement

struct CoreCommand: Encodable {
    var op: String
    var password: String? = nil
    var generation: Int? = nil
    var kind: String? = nil
    var paths: [String]? = nil
}

struct CoreEvent: Decodable {
    let event: String
    let state: String?
    let peers: Int
    let generation: Int
    let message: String?
    let kind: String?
    let paths: [String]?
}

private final class CoreLines: @unchecked Sendable {
    private var buffer = Data()
    private let lock = NSLock()

    func decode(_ data: Data) -> [CoreEvent] {
        lock.withLock {
            buffer.append(data)
            var events: [CoreEvent] = []
            while let newline = buffer.firstIndex(of: 10) {
                let line = Data(buffer[..<newline])
                buffer.removeSubrange(...newline)
                if let event = try? JSONDecoder().decode(CoreEvent.self, from: line) { events.append(event) }
            }
            if buffer.count > 24 * 1024 * 1024 { buffer.removeAll() }
            return events
        }
    }
}

private final class CoreBridge {
    private var process: Process?
    private var input: FileHandle?
    private var output: FileHandle?
    private let writer = DispatchQueue(label: "lightclip.core.input")
    var receive: (CoreEvent) -> Void = { _ in }
    var exit: () -> Void = {}

    func start() throws {
        guard let executable = Bundle.main.url(forAuxiliaryExecutable: "LightClipCore") else { throw CocoaError(.fileNoSuchFile) }
        let process = Process()
        process.executableURL = executable
        let inputPipe = Pipe()
        let outputPipe = Pipe()
        process.standardInput = inputPipe
        process.standardOutput = outputPipe
        process.standardError = FileHandle.nullDevice
        let read = outputPipe.fileHandleForReading
        let lines = CoreLines()
        read.readabilityHandler = { [weak self, weak process] file in
            let data = file.availableData
            if data.isEmpty {
                file.readabilityHandler = nil
                return
            }
            for event in lines.decode(data) {
                DispatchQueue.main.async { [weak self, weak process] in
                    guard let self, let process, self.process === process else { return }
                    self.receive(event)
                }
            }
        }
        process.terminationHandler = { [weak self] ended in
            DispatchQueue.main.async { [weak self] in
                guard let self, self.process === ended else { return }
                self.stop()
                self.exit()
            }
        }
        do { try process.run() }
        catch {
            read.readabilityHandler = nil
            throw error
        }
        self.process = process
        self.input = inputPipe.fileHandleForWriting
        self.output = read
    }

    func send(_ command: CoreCommand) {
        guard let input else { return }
        writer.async {
            if var encoded = try? JSONEncoder().encode(command) {
                encoded.append(10)
                try? input.write(contentsOf: encoded)
            }
        }
    }

    func stop() {
        output?.readabilityHandler = nil
        output = nil
        if let input {
            writer.async { try? input.close() }
        }
        input = nil
        let previous = process
        process = nil
        if previous?.isRunning == true { previous?.terminate() }
    }
}

private enum PasswordStore {
    enum Result {
        case saved(String)
        case missing
        case unavailable(OSStatus)
    }

    private static let key: [String: Any] = [
        kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: (Bundle.main.bundleIdentifier ?? "app.lightclip.lan") + ".group",
        kSecAttrAccount as String: NSUserName(),
    ]

    static func load(interactive: Bool) -> Result {
        var query = key
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        let context = LAContext()
        context.interactionNotAllowed = !interactive
        query[kSecUseAuthenticationContext as String] = context
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return .missing }
        guard status == errSecSuccess else { return .unavailable(status) }
        guard let bytes = result as? Data, (1...128).contains(bytes.count),
              let password = String(data: bytes, encoding: .utf8) else { return .unavailable(errSecDecode) }
        return .saved(password)
    }

    static func save(_ password: String) -> Bool {
        let changes: [String: Any] = [kSecValueData as String: Data(password.utf8)]
        let update = SecItemUpdate(key as CFDictionary, changes as CFDictionary)
        if update == errSecSuccess { return true }
        if update != errSecItemNotFound { return false }
        var attributes = key.merging(changes, uniquingKeysWith: { _, new in new })
        attributes[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        return SecItemAdd(attributes as CFDictionary, nil) == errSecSuccess
    }

    static func delete() -> Bool {
        let status = SecItemDelete(key as CFDictionary)
        return status == errSecSuccess || status == errSecItemNotFound
    }
}

private enum LoginItem {
    private static let preference = "launchAtLogin"
    static var requested: Bool {
        UserDefaults.standard.object(forKey: preference) as? Bool ?? true
    }

    static func setEnabled(_ enabled: Bool) {
        UserDefaults.standard.set(enabled, forKey: preference)
    }

    static func reconcile(interactive: Bool) -> String {
        let service = SMAppService.mainApp
        do {
            if requested {
                // A previous uninstalled copy or an interrupted registration can
                // leave a saved group without an actual login item.
                if service.status == .notRegistered || service.status == .notFound {
                    try service.register()
                }
            } else if service.status == .enabled || service.status == .requiresApproval {
                try service.unregister()
            }
        } catch {
            // The system can update the status while registration is in progress.
            // Re-read it below so an already-registered item is still a success.
        }
        if requested && service.status == .requiresApproval {
            if interactive { SMAppService.openSystemSettingsLoginItems() }
            return "请在系统设置的「登录项与扩展」中允许轻剪"
        }
        if requested && service.status != .enabled {
            return "自启登记失败，请将轻剪放入「应用程序」后重试"
        }
        return !requested && service.status == .enabled ? "系统登录项未能关闭" : ""
    }
}

final class LightClipApp: NSObject, NSApplicationDelegate, NSWindowDelegate {
    private let bridge = CoreBridge()
    private let clipboard = ClipboardLAN()
    private let statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
    private let summary = NSMenuItem(title: "未加入群组", action: nil, keyEquivalent: "")
    private let status = NSTextField(wrappingLabelWithString: "未加入群组")
    private let connection = NSTextField(labelWithString: "离线")
    private let passwordField = NSSecureTextField()
    private let joinButton = NSButton(title: "加入群组", target: nil, action: nil)
    private let login = NSButton(checkboxWithTitle: "登录 Mac 时自动启动", target: nil, action: nil)
    private var loginMessage = ""
    private var networkMessage = "未加入群组"
    private var window: NSWindow?
    private var savedPassword: String?
    private var configured: Bool { savedPassword != nil }
    private var checkingPassword = false
    private var needsKeychainAccess = false
    private var keychainRetries = 0
    private var launchingCore = false
    private var nextRetryDelay = 2
    private var retry: DispatchWorkItem?
    private var startupTimeout: DispatchWorkItem?
    private var terminating = false

    func applicationDidFinishLaunching(_ notification: Notification) {
        signal(SIGPIPE, SIG_IGN)
        buildMenu()
        bridge.receive = { [weak self] event in self?.receive(event) }
        bridge.exit = { [weak self] in self?.recoverCore("同步核心已退出") }
        clipboard.send = { [weak self] command in self?.bridge.send(command) }
        clipboard.report = { [weak self] message in self?.showStatus(message) }
        restoreGroup()
    }

    private func restoreGroup(interactive: Bool = false) {
        guard !checkingPassword, !configured, !terminating else { return }
        retry?.cancel()
        checkingPassword = true
        showStatus("正在读取已保存的群组…")
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            let result = PasswordStore.load(interactive: interactive)
            DispatchQueue.main.async { [weak self] in
                guard let self, !self.terminating else { return }
                self.checkingPassword = false
                self.finishRestore(result, interactive: interactive)
            }
        }
    }

    private func finishRestore(_ result: PasswordStore.Result, interactive: Bool) {
        let previousGroup = UserDefaults.standard.bool(forKey: "hasSavedGroup")
        switch result {
        case .saved(let value):
            configure(value)
        case .missing where !previousGroup || keychainRetries >= 3:
            needsKeychainAccess = false
            showStatus("请输入群组密码")
            showWindow()
        case .missing, .unavailable:
            // Never discard a saved group because the login keychain is still locked.
            needsKeychainAccess = true
            keychainRetries += 1
            if previousGroup { loginMessage = LoginItem.reconcile(interactive: false) }
            if case .unavailable(let status) = result,
               status == errSecAuthFailed || status == errSecUserCanceled || status == errSecInteractionNotAllowed {
                if interactive {
                    showStatus("钥匙串访问未获允许，可点击「重新读取」")
                    showWindow()
                    return
                }
                if keychainRetries == 2 {
                    restoreGroup(interactive: true)
                    return
                }
            }
            showStatus("钥匙串暂不可用，稍后自动重试")
            scheduleRetry { $0.restoreGroup() }
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showWindow()
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        terminating = true
        retry?.cancel()
        startupTimeout?.cancel()
        bridge.stop()
        clipboard.close()
    }

    private func buildMenu() {
        statusItem.button?.image = NSImage(systemSymbolName: "clipboard", accessibilityDescription: "轻剪 LAN")
        statusItem.button?.toolTip = "轻剪 LAN"
        let menu = NSMenu()
        menu.addItem(summary)
        menu.addItem(.separator())
        menu.addItem(withTitle: "群组设置…", action: #selector(showWindow), keyEquivalent: "")
        menu.addItem(.separator())
        menu.addItem(withTitle: "退出轻剪", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        menu.items[2].target = self
        statusItem.menu = menu
    }

    @objc private func showWindow() {
        if window == nil { createWindow() }
        refresh()
        NSApp.activate(ignoringOtherApps: true)
        window?.makeKeyAndOrderFront(nil)
        if passwordField.isEnabled { window?.makeFirstResponder(passwordField) }
    }

    private func createWindow() {
        let panel = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 396, height: 250),
                             styleMask: [.titled, .closable], backing: .buffered, defer: false)
        panel.title = "轻剪 LAN"
        panel.isReleasedWhenClosed = false
        panel.delegate = self
        panel.center()
        let root = NSView(frame: panel.contentLayoutRect)
        panel.contentView = root

        let title = NSTextField(labelWithString: "局域网剪贴板")
        title.font = .systemFont(ofSize: 24, weight: .semibold)
        title.frame = NSRect(x: 24, y: 194, width: 235, height: 32)
        root.addSubview(title)
        connection.alignment = .right
        connection.font = .monospacedDigitSystemFont(ofSize: 12, weight: .medium)
        connection.frame = NSRect(x: 270, y: 201, width: 102, height: 18)
        root.addSubview(connection)

        let note = NSTextField(labelWithString: "同一局域网内，输入相同密码即可加入同一组。")
        note.textColor = .secondaryLabelColor
        note.frame = NSRect(x: 24, y: 162, width: 352, height: 19)
        root.addSubview(note)

        passwordField.placeholderString = "群组密码"
        passwordField.frame = NSRect(x: 24, y: 110, width: 236, height: 28)
        root.addSubview(passwordField)
        joinButton.bezelStyle = .rounded
        joinButton.target = self
        joinButton.action = #selector(changeGroup)
        joinButton.keyEquivalent = "\r"
        joinButton.frame = NSRect(x: 266, y: 106, width: 107, height: 32)
        root.addSubview(joinButton)

        login.target = self
        login.action = #selector(changeLoginItem)
        login.frame = NSRect(x: 24, y: 70, width: 346, height: 23)
        root.addSubview(login)
        status.font = .systemFont(ofSize: 12)
        status.textColor = .secondaryLabelColor
        status.maximumNumberOfLines = 2
        status.frame = NSRect(x: 24, y: 18, width: 348, height: 36)
        root.addSubview(status)
        window = panel
    }

    @objc private func changeGroup() {
        guard !checkingPassword else { return }
        if needsKeychainAccess {
            restoreGroup(interactive: true)
            return
        }
        if configured {
            guard PasswordStore.delete() else { showStatus("无法移除钥匙串里的群组密码"); return }
            savedPassword = nil
            UserDefaults.standard.removeObject(forKey: "hasSavedGroup")
            launchingCore = false
            retry?.cancel()
            startupTimeout?.cancel()
            bridge.stop()
            clipboard.stop()
            LoginItem.setEnabled(false)
            loginMessage = LoginItem.reconcile(interactive: false)
            connection.stringValue = "离线"
            showStatus("未加入群组")
            window?.makeFirstResponder(passwordField)
            return
        }
        let value = passwordField.stringValue
        guard (1...128).contains(value.utf8.count) else { showStatus("请输入群组密码，最多 128 字节"); return }
        guard PasswordStore.save(value) else { showStatus("无法保存到钥匙串，请允许轻剪访问钥匙串"); return }
        passwordField.stringValue = ""
        LoginItem.setEnabled(true)
        configure(value)
    }

    private func configure(_ password: String) {
        retry?.cancel()
        UserDefaults.standard.set(true, forKey: "hasSavedGroup")
        needsKeychainAccess = false
        keychainRetries = 0
        nextRetryDelay = 2
        savedPassword = password
        loginMessage = LoginItem.reconcile(interactive: false)
        begin()
    }

    private func begin() {
        guard let savedPassword, !terminating else { return }
        retry?.cancel()
        launchingCore = true
        do {
            try bridge.start()
            bridge.send(.init(op: "join", password: savedPassword))
            connection.stringValue = "正在发现"
            showStatus("正在加入局域网群组")
            let timeout = DispatchWorkItem { [weak self] in
                if self?.launchingCore == true { self?.recoverCore("同步核心启动超时") }
            }
            startupTimeout = timeout
            DispatchQueue.main.asyncAfter(deadline: .now() + 15, execute: timeout)
        } catch {
            recoverCore("无法启动同步核心")
        }
    }

    private func scheduleRetry(_ action: @escaping (LightClipApp) -> Void) {
        retry?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self, !self.terminating else { return }
            action(self)
        }
        retry = work
        DispatchQueue.main.asyncAfter(deadline: .now() + .seconds(nextRetryDelay), execute: work)
        nextRetryDelay = min(60, nextRetryDelay * 2)
    }

    private func recoverCore(_ message: String) {
        guard configured, !terminating else { return }
        launchingCore = false
        startupTimeout?.cancel()
        bridge.stop()
        clipboard.stop()
        connection.stringValue = "重连中"
        showStatus("\(message)，\(nextRetryDelay) 秒后重试")
        scheduleRetry { $0.begin() }
    }

    private func receive(_ event: CoreEvent) {
        switch event.event {
        case "status":
            if event.state == "joined" && launchingCore {
                launchingCore = false
                startupTimeout?.cancel()
                nextRetryDelay = 2
                clipboard.start()
            }
            if event.state == "retry" {
                recoverCore(event.message ?? "同步暂不可用")
                return
            }
            connection.stringValue = event.peers == 0 ? "等待设备" : "\(event.peers) 台已连接"
            if let message = event.message { showStatus(message) }
        case "apply":
            clipboard.apply(event)
        case "captured":
            clipboard.cleanup(event.generation)
        default:
            break
        }
    }

    private func showStatus(_ text: String) {
        networkMessage = text
        summary.title = text
        refresh()
    }

    private func refresh() {
        passwordField.isEnabled = !configured && !checkingPassword && !needsKeychainAccess
        passwordField.placeholderString = configured ? "群组密码已保存" : "群组密码"
        joinButton.isEnabled = !checkingPassword
        joinButton.title = configured ? "退出群组" : (needsKeychainAccess ? "重新读取" : "加入群组")
        joinButton.keyEquivalent = configured ? "" : "\r"
        login.isEnabled = configured
        let state = SMAppService.mainApp.status
        login.state = state == .enabled ? .on : .off
        login.title = state == .requiresApproval ? "登录 Mac 时自动启动（需系统允许）" : "登录 Mac 时自动启动"
        status.stringValue = loginMessage.isEmpty ? networkMessage : "\(networkMessage)\n\(loginMessage)"
        statusItem.button?.image = NSImage(systemSymbolName: configured ? "clipboard.fill" : "clipboard", accessibilityDescription: "轻剪 LAN")
    }

    @objc private func changeLoginItem() {
        LoginItem.setEnabled(login.state == .on)
        loginMessage = LoginItem.reconcile(interactive: true)
        refresh()
    }
}
