import AppKit

if CommandLine.arguments.contains("--clipboard-self-test") {
    do {
        try ClipboardLAN.selfTest()
        print("isolated Mac clipboard passed")
        exit(0)
    } catch {
        fputs("isolated Mac clipboard failed: \(error)\n", stderr)
        exit(1)
    }
}
let app = NSApplication.shared
let delegate = LightClipApp()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
