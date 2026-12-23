// The launch window of the macOS port and the app's main executable: play with or without mods, only while Steam is
// running. The chosen button replaces this process with the game, so its environment, bundle and PID carry over.
import AppKit

let steamBundleID = "com.valvesoftware.steam"
let steamAppID = "1621690"
let gameName = "Core Keeper"  // the game's executable, next to this one in Contents/MacOS

final class Launcher: NSObject, NSApplicationDelegate {
    // Arguments received (from Steam's launch options or `open --args`) go on to the game.
    private let gameArgs = Array(CommandLine.arguments.dropFirst())
    private var safeModeRequested: Bool { gameArgs.contains("-safemode") }

    private var window: NSWindow!
    private var status: NSTextField!
    private var openSteamButton: NSButton!
    private var moddedButton: NSButton!
    private var vanillaButton: NSButton!
    private var failure: String?

    private var steamRunning: Bool {
        !NSRunningApplication.runningApplications(withBundleIdentifier: steamBundleID).isEmpty
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        buildMenu()
        buildWindow()
        refresh()
        let timer = Timer(timeInterval: 1, repeats: true) { [weak self] _ in self?.refresh() }
        RunLoop.main.add(timer, forMode: .common)
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }

    private func buildMenu() {
        let menu = NSMenu()
        let item = NSMenuItem()
        menu.addItem(item)
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "Quit \(gameName)", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let escape = appMenu.addItem(withTitle: "Close", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "\u{1b}")
        escape.keyEquivalentModifierMask = []
        item.submenu = appMenu
        NSApp.mainMenu = menu
    }

    private func buildWindow() {
        let width: CGFloat = 280

        let icon = NSImageView(image: NSApp.applicationIconImage)
        icon.imageScaling = .scaleProportionallyUpOrDown
        icon.widthAnchor.constraint(equalToConstant: 96).isActive = true
        icon.heightAnchor.constraint(equalToConstant: 96).isActive = true

        let title = NSTextField(labelWithString: gameName)
        title.font = .boldSystemFont(ofSize: 22)

        status = NSTextField(labelWithString: "")
        status.alignment = .center
        status.lineBreakMode = .byWordWrapping
        status.maximumNumberOfLines = 0
        status.preferredMaxLayoutWidth = width

        openSteamButton = button("Open Steam", #selector(openSteam))
        moddedButton = button("Play with mods", #selector(playModded))
        vanillaButton = button("Play without mods", #selector(playVanilla))

        let caption = NSTextField(wrappingLabelWithString: "Characters or worlds that use mod items may lose them without mods.")
        caption.font = .systemFont(ofSize: NSFont.smallSystemFontSize)
        caption.textColor = .secondaryLabelColor
        caption.alignment = .center
        caption.preferredMaxLayoutWidth = width

        let stack = NSStackView(views: [icon, title, status, openSteamButton, moddedButton, vanillaButton, caption])
        stack.orientation = .vertical
        stack.alignment = .centerX
        stack.spacing = 10
        stack.setCustomSpacing(18, after: title)
        stack.edgeInsets = NSEdgeInsets(top: 24, left: 40, bottom: 24, right: 40)
        for view in [status, moddedButton, vanillaButton, caption] as [NSView] {
            view.widthAnchor.constraint(equalToConstant: width).isActive = true
        }

        window = NSWindow(contentRect: .zero, styleMask: [.titled, .closable, .miniaturizable], backing: .buffered, defer: false)
        window.title = gameName
        window.isRestorable = false
        window.contentView = stack
        window.setContentSize(stack.fittingSize)
        window.center()
    }

    private func button(_ title: String, _ action: Selector) -> NSButton {
        let button = NSButton(title: title, target: self, action: action)
        button.controlSize = .large
        return button
    }

    private func refresh() {
        let running = steamRunning
        status.stringValue = failure ?? (running ? "Steam is running" : "Steam is not running. Start it to play.")
        status.textColor = failure == nil && running ? .secondaryLabelColor : .systemRed
        openSteamButton.isHidden = running
        moddedButton.isEnabled = running && !safeModeRequested
        vanillaButton.isEnabled = running

        // Return presses the first button that can be used.
        let preferred: NSButton = !running ? openSteamButton : safeModeRequested ? vanillaButton : moddedButton
        for button in [openSteamButton!, moddedButton!, vanillaButton!] {
            button.keyEquivalent = button === preferred ? "\r" : ""
        }

        if let content = window.contentView, content.fittingSize != content.frame.size {
            window.setContentSize(content.fittingSize)
        }
    }

    @objc private func openSteam() {
        guard let steam = NSWorkspace.shared.urlForApplication(withBundleIdentifier: steamBundleID) else {
            failure = "Steam is not installed."
            refresh()
            return
        }
        NSWorkspace.shared.openApplication(at: steam, configuration: NSWorkspace.OpenConfiguration())
    }

    @objc private func playModded() { play(gameArgs) }

    @objc private func playVanilla() { play(safeModeRequested ? gameArgs : gameArgs + ["-safemode"]) }

    private func play(_ arguments: [String]) {
        guard steamRunning else {  // it may have quit since the last check
            refresh()
            return
        }
        let game = Bundle.main.bundleURL.appendingPathComponent("Contents/MacOS/\(gameName)").path
        setenv("SteamAppId", steamAppID, 0)
        setenv("SteamGameId", steamAppID, 0)
        let argv: [UnsafeMutablePointer<CChar>?] = ([game] + arguments).map { strdup($0) } + [nil]
        window.orderOut(nil)
        execv(game, argv)
        // Only reached when the game could not be started.
        failure = "Could not start the game: \(String(cString: strerror(errno)))"
        argv.forEach { free($0) }
        refresh()
        window.makeKeyAndOrderFront(nil)
    }
}

let app = NSApplication.shared
let launcher = Launcher()
app.delegate = launcher
app.setActivationPolicy(.regular)
app.run()
