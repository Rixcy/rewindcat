import AppKit
import Carbon.HIToolbox
import ServiceManagement
import UniformTypeIdentifiers
import WebKit

public typealias Event = @convention(c) (UnsafePointer<CChar>, UnsafePointer<CChar>) -> Int32

@_cdecl("rb_post")
public func post(_ invoke: @escaping @convention(c) (Int) -> Void, _ context: Int) {
    DispatchQueue.main.async { invoke(context) }
}

@MainActor private let desktop = Desktop()

@MainActor @_cdecl("rb_run")
public func run(_ emit: @escaping Event) {
    let app = NSApplication.shared
    desktop.emit = emit
    app.delegate = desktop
    app.run()
}

@MainActor @_cdecl("rb_call")
public func call(_ type: UnsafePointer<CChar>, _ value: UnsafePointer<CChar>) -> UnsafeMutablePointer<CChar>? {
    strdup(desktop.call(String(cString: type), String(cString: value)))
}

@MainActor @_cdecl("rb_start")
public func start(_ id: Int32, _ kind: Int32, _ pid: Int32, _ window: Int64,
                  _ output: @escaping @convention(c) (Int32, Int32, UnsafeRawPointer, Int32) -> Void) {
    let capture = Capture(sink: Sink(id: id, write: output))
    desktop.captures[id] = capture
    Task { await capture.start(kind: kind, pid: pid, window: CGWindowID(window)) }
}

private let keyCodes: [String: Int] = [
    "A": kVK_ANSI_A, "B": kVK_ANSI_B, "C": kVK_ANSI_C, "D": kVK_ANSI_D, "E": kVK_ANSI_E,
    "F": kVK_ANSI_F, "G": kVK_ANSI_G, "H": kVK_ANSI_H, "I": kVK_ANSI_I, "J": kVK_ANSI_J,
    "K": kVK_ANSI_K, "L": kVK_ANSI_L, "M": kVK_ANSI_M, "N": kVK_ANSI_N, "O": kVK_ANSI_O,
    "P": kVK_ANSI_P, "Q": kVK_ANSI_Q, "R": kVK_ANSI_R, "S": kVK_ANSI_S, "T": kVK_ANSI_T,
    "U": kVK_ANSI_U, "V": kVK_ANSI_V, "W": kVK_ANSI_W, "X": kVK_ANSI_X, "Y": kVK_ANSI_Y, "Z": kVK_ANSI_Z,
    "0": kVK_ANSI_0, "1": kVK_ANSI_1, "2": kVK_ANSI_2, "3": kVK_ANSI_3, "4": kVK_ANSI_4,
    "5": kVK_ANSI_5, "6": kVK_ANSI_6, "7": kVK_ANSI_7, "8": kVK_ANSI_8, "9": kVK_ANSI_9,
    "F1": kVK_F1, "F2": kVK_F2, "F3": kVK_F3, "F4": kVK_F4, "F5": kVK_F5, "F6": kVK_F6,
    "F7": kVK_F7, "F8": kVK_F8, "F9": kVK_F9, "F10": kVK_F10, "F11": kVK_F11, "F12": kVK_F12,
]

private func filePaths(_ board: NSPasteboard) -> [String] {
    let urls = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL]
    return urls?.map(\.path) ?? []
}

@MainActor private final class LibraryWindow: NSWindow {
    override func miniaturize(_ sender: Any?) {
        orderOut(sender)
    }
}

@MainActor private final class ClipButton: NSButton {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

@MainActor private final class LibraryView: WKWebView {
    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation {
        sender.draggingPasteboard.types?.contains(.fileURL) == true ? .copy : []
    }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation { draggingEntered(sender) }
    override func prepareForDragOperation(_ sender: NSDraggingInfo) -> Bool { true }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        let point = convert(sender.draggingLocation, from: nil)
        let files = filePaths(sender.draggingPasteboard)
        let message: [String: Any] = ["x": point.x, "y": isFlipped ? point.y : bounds.height - point.y, "paths": files]
        guard !files.isEmpty, let data = try? JSONSerialization.data(withJSONObject: message) else { return false }
        _ = desktop.emit("drop", String(decoding: data, as: UTF8.self))
        return true
    }
}

@MainActor private final class Desktop: NSObject, NSApplicationDelegate, NSWindowDelegate, WKScriptMessageHandler, WKNavigationDelegate {
    var emit: Event!
    var captures: [Int32: Capture] = [:]
    private let status = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
    private let label = NSMenuItem(), save = NSMenuItem(), toggle = NSMenuItem()
    private let pause = NSMenuItem(title: "Pause all capture", action: nil, keyEquivalent: "")
    private var shortcut = "", trayState = ""
    private var hotkey: EventHotKeyRef?
    private var openKey: EventHotKeyRef?
    private var saveShortcut = ""
    private var openHint = ""
    private var banner: NSPanel?
    private var handler: EventHandlerRef?
    private var window: NSWindow?
    private var web: WKWebView?
    private let media = LocalMovie()
    private var locked = false, asleep = false
    private let index = Bundle.main.resourceURL!.appendingPathComponent("Web/index.html")

    func applicationDidFinishLaunching(_ notification: Notification) {
        let menu = NSMenu()
        menu.autoenablesItems = false
        label.isEnabled = false
        menu.addItem(label)
        menu.addItem(.separator())
        menu.addItem(withTitle: "Open Rewind Cat", action: #selector(show), keyEquivalent: "").target = self
        save.target = self
        save.action = #selector(saveReplay)
        toggle.target = self
        toggle.action = #selector(toggleReplay)
        let durations = NSMenu()
        for (title, minutes) in [("For 15 minutes", 15), ("For 1 hour", 60), ("Until I resume", 0)] {
            let item = durations.addItem(withTitle: title, action: #selector(pauseCapture(_:)), keyEquivalent: "")
            item.target = self
            item.tag = minutes
        }
        pause.submenu = durations
        menu.addItem(save)
        menu.addItem(pause)
        menu.addItem(toggle)
        menu.addItem(.separator())
        menu.addItem(withTitle: "Quit Rewind Cat", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        status.menu = menu

        let main = NSMenu()
        let app = NSMenu()
        app.addItem(withTitle: "Minimize", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        app.addItem(withTitle: "Close window", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        app.addItem(withTitle: "Quit Rewind Cat", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        main.addItem(withTitle: "Rewind Cat", action: nil, keyEquivalent: "").submenu = app
        let edit = NSMenu(title: "Edit")
        for (title, key) in [("Cut", "x"), ("Copy", "c"), ("Paste", "v"), ("Select All", "a")] {
            let selector = title == "Select All" ? "selectAll:" : title.lowercased() + ":"
            edit.addItem(withTitle: title, action: Selector(selector), keyEquivalent: key)
        }
        main.addItem(withTitle: "Edit", action: nil, keyEquivalent: "").submenu = edit
        NSApp.mainMenu = main

        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, event, _ in
            var key = EventHotKeyID()
            guard GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                nil, MemoryLayout<EventHotKeyID>.size, nil, &key) == noErr,
                key.signature == 0x524C424B else { return OSStatus(eventNotHandledErr) }
            let id = key.id
            DispatchQueue.main.async {
                if id == 2 { desktop.openLastClip() }
                else if id == 1 { _ = desktop.emit("command", #"{"type":"save-shortcut"}"#) }
            }
            return noErr
        }, 1, &spec, nil, &handler)
        let power = NSWorkspace.shared.notificationCenter
        power.addObserver(self, selector: #selector(powerChanged), name: NSWorkspace.willSleepNotification, object: nil)
        power.addObserver(self, selector: #selector(powerChanged), name: NSWorkspace.didWakeNotification, object: nil)
        for suffix in ["Locked", "Unlocked"] {
            DistributedNotificationCenter.default().addObserver(self, selector: #selector(powerChanged),
                name: Notification.Name("com.apple.screenIs" + suffix), object: nil)
        }
        let event = NSAppleEventManager.shared().currentAppleEvent
        let login = event?.paramDescriptor(forKeyword: keyAEPropData)?.enumCodeValue == keyAELaunchedAsLogInItem
        _ = emit("launch", login ? "login" : "")
    }

    @objc private func powerChanged(_ event: Notification) {
        switch event.name {
        case NSWorkspace.willSleepNotification: asleep = true
        case NSWorkspace.didWakeNotification: asleep = false
        default: locked = event.name.rawValue.hasSuffix("Locked")
        }
        _ = emit("sleep", asleep || locked ? "1" : "0")
    }

    @objc func saveReplay() { _ = emit("command", #"{"type":"save"}"#) }
    @objc private func toggleReplay() { _ = emit("command", #"{"type":"toggle"}"#) }
    @objc private func pauseCapture(_ item: NSMenuItem) {
        _ = emit("command", #"{"type":"pause","minutes":\#(item.tag)}"#)
    }

    @objc private func openLastClip() {
        banner?.orderOut(nil)
        _ = emit("open-last", "")
    }

    private func clipSaved(_ count: String) {
        if openKey == nil {
            let id = EventHotKeyID(signature: 0x524C424B, id: 2)
            for digit in ["8", "7"] where saveShortcut != "Cmd+Shift+" + digit {
                if RegisterEventHotKey(UInt32(keyCodes[digit]!), UInt32(cmdKey | shiftKey), id,
                                       GetApplicationEventTarget(), 0, &openKey) == noErr {
                    openHint = "   ⌘⇧" + digit
                    break
                }
            }
        }
        guard let screen = NSScreen.screens.first(where: { $0.frame.contains(NSEvent.mouseLocation) }) ?? NSScreen.main else { return }
        let area = screen.visibleFrame
        let rect = NSRect(x: area.maxX - 260, y: area.maxY - 86, width: 242, height: 68)
        let panel = NSPanel(contentRect: rect, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.level = .statusBar
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        let button = ClipButton(title: "", target: self, action: #selector(openLastClip))
        button.isBordered = false
        button.wantsLayer = true
        button.layer?.cornerRadius = 12
        button.layer?.backgroundColor = NSColor(srgbRed: 0.10, green: 0.10, blue: 0.16, alpha: 1).cgColor
        let title = count == "1" ? "Clip saved" : "\(count) clips saved"
        let label = NSMutableAttributedString(string: title, attributes: [.font: NSFont.boldSystemFont(ofSize: 16), .foregroundColor: NSColor.white])
        let action = count == "1" ? "View clip" : "View first clip"
        label.append(NSAttributedString(string: "\n▶  " + action + openHint, attributes: [.font: NSFont.systemFont(ofSize: 13, weight: .medium),
            .foregroundColor: NSColor(srgbRed: 1, green: 0.53, blue: 0.63, alpha: 1)]))
        button.attributedTitle = label
        panel.contentView = button
        banner?.orderOut(nil)
        banner = panel
        panel.orderFrontRegardless()
        DispatchQueue.main.asyncAfter(deadline: .now() + 4) { [weak panel] in panel?.orderOut(nil) }
    }

    private func register(_ value: String) -> Bool {
        guard value != shortcut else { return true }
        var replacement: EventHotKeyRef?
        if !value.isEmpty {
            let parts = value.split(separator: "+").map(String.init)
            guard let key = keyCodes[parts.last ?? ""] else { return false }
            let masks = ["Ctrl": controlKey, "Cmd": cmdKey, "Alt": optionKey, "Shift": shiftKey]
            let modifiers = parts.dropLast().reduce(0) { $0 | (masks[$1] ?? 0) }
            let id = EventHotKeyID(signature: 0x524C424B, id: 1)
            guard RegisterEventHotKey(UInt32(key), UInt32(modifiers), id, GetApplicationEventTarget(), 0, &replacement) == noErr else { return false }
            // A save can finish after pause unregisters the save key. Leave it free for resume.
            saveShortcut = value
        }
        if let hotkey { UnregisterEventHotKey(hotkey) }
        hotkey = replacement
        shortcut = value
        let marks = ["Ctrl": "⌃", "Cmd": "⌘", "Alt": "⌥", "Shift": "⇧"]
        let keys = value.split(separator: "+").map { marks[String($0)] ?? String($0) }.joined()
        save.title = "Save replay" + (keys.isEmpty ? "" : "   " + keys)
        return true
    }

    @objc func show() {
        if window == nil {
            let config = WKWebViewConfiguration()
            config.websiteDataStore = .nonPersistent()
            config.userContentController.add(self, name: "reelback")
            config.setURLSchemeHandler(media, forURLScheme: "reelback")
            config.preferences.isElementFullscreenEnabled = true
            config.mediaTypesRequiringUserActionForPlayback = []
            let view = LibraryView(frame: .zero, configuration: config)
            view.registerForDraggedTypes([.fileURL])
            view.navigationDelegate = self
            let window = LibraryWindow(contentRect: NSRect(x: 0, y: 0, width: 1100, height: 760),
                styleMask: [.titled, .closable, .resizable, .miniaturizable], backing: .buffered, defer: false)
            window.title = "Rewind Cat"
            window.contentMinSize = NSSize(width: 780, height: 560)
            window.isReleasedWhenClosed = false
            window.contentView = view
            window.delegate = self
            window.center()
            window.setFrameAutosaveName("Library")
            self.web = view
            self.window = window
            view.loadFileURL(index, allowingReadAccessTo: index.deletingLastPathComponent())
        }
        NSApp.activate(ignoringOtherApps: true)
        window?.makeKeyAndOrderFront(nil)
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool { show(); return true }

    func windowWillClose(_ notification: Notification) {
        _ = emit("hidden", "")
        web?.configuration.userContentController.removeScriptMessageHandler(forName: "reelback")
        web?.stopLoading()
        window?.contentView = nil
        window = nil
        web = nil
        media.clear()
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        if emit("busy", "") == 0 { return .terminateNow }
        let alert = NSAlert()
        alert.messageText = "Rewind Cat is still saving or converting a clip."
        alert.informativeText = "Quitting now will interrupt the job."
        alert.addButton(withTitle: "Keep working")
        alert.addButton(withTitle: "Quit anyway")
        return alert.runModal() == .alertFirstButtonReturn ? .terminateCancel : .terminateNow
    }

    func applicationWillTerminate(_ notification: Notification) {
        if let openKey { UnregisterEventHotKey(openKey) }
        _ = emit("quit", "")
    }

    // WebKit rebuilds file URLs and drops the bundle URL's base, so URL
    // equality can reject the bundled index even with an identical path.
    private func appPage(_ url: URL?) -> Bool {
        guard let url, url.isFileURL, (url.host ?? "").isEmpty else { return false }
        return url.path == index.path
    }

    func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
        guard message.frameInfo.isMainFrame, message.webView === web, appPage(web?.url),
              let body = message.body as? [String: Any], let data = try? JSONSerialization.data(withJSONObject: body),
              let json = String(data: data, encoding: .utf8) else { return }
        _ = emit("command", json)
    }

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        decisionHandler(appPage(action.request.url) ? .allow : .cancel)
    }

    func call(_ type: String, _ value: String) -> String {
        switch type {
        case "show": show()
        case "send": web?.evaluateJavaScript("window.receive(\(value))")
        case "downloads": return FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask)[0].path
        case "login":
            let service = SMAppService.mainApp
            if value.isEmpty { return service.status == .enabled ? "1" : "0" }
            do {
                if value == "1" { try service.register() } else { try service.unregister() }
                if service.status == .requiresApproval { return "Approve Rewind Cat in System Settings → General → Login Items." }
            } catch { return error.localizedDescription }
        case "applications": return Capture.applications()
        case "current": return Capture.applications(current: value)
        case "saved": clipSaved(value)
        case "play": return NSWorkspace.shared.open(URL(fileURLWithPath: value)) ? "1" : "0"
        case "install":
            var image = URL(fileURLWithPath: value)
            var properties = URLResourceValues()
            properties.quarantineProperties = [kLSQuarantineTypeKey as String: kLSQuarantineTypeWebDownload]
            do { try image.setResourceValues(properties) } catch { return "0" }
            guard NSWorkspace.shared.open(image) else { return "0" }
            DispatchQueue.main.async { NSApp.terminate(nil) }
            return "1"
        case "stop": if let id = Int32(value) { captures.removeValue(forKey: id)?.stop() }
        case "shortcut": return register(value) ? "1" : "0"
        case "tray":
            guard trayState != value else { break }
            trayState = value
            let live = value.first == "1"
            save.isEnabled = value.dropFirst().first == "1"
            let applications = value.dropFirst(2).first == "1"
            label.title = String(value.dropFirst(3))
            save.title = save.title.isEmpty ? "Save replay" : save.title
            pause.isHidden = !applications || !live
            toggle.isHidden = !pause.isHidden
            toggle.title = applications ? "Resume capture" : live ? "Pause and clear replay" : "Start replay"
            let icon = live ? "gobackward" : "pause.circle"
            status.button?.image = NSImage(systemSymbolName: icon, accessibilityDescription: "Rewind Cat, " + label.title)
            status.button?.toolTip = "Rewind Cat · " + label.title
        case "choose":
            let dialog = NSOpenPanel()
            dialog.canChooseDirectories = true
            dialog.canChooseFiles = false
            dialog.canCreateDirectories = true
            dialog.prompt = "Choose folder"
            dialog.directoryURL = URL(fileURLWithPath: value)
            if dialog.runModal() == .OK { return dialog.url?.path ?? "" }
        case "import", "paste":
            let paths: [String]
            if type == "paste" { paths = filePaths(.general) }
            else {
                let dialog = NSOpenPanel()
                dialog.allowsMultipleSelection = true
                dialog.prompt = "Import"
                dialog.allowedContentTypes = [.movie, .audio] + ["mkv", "webm", "wmv", "flv", "ts", "mts", "m2ts", "ogg", "opus", "wma"]
                    .compactMap { UTType(filenameExtension: $0) }
                paths = dialog.runModal() == .OK ? dialog.urls.map(\.path) : []
            }
            guard let data = try? JSONEncoder().encode(paths) else { return "[]" }
            return String(decoding: data, as: UTF8.self)
        case "reveal":
            let url = URL(fileURLWithPath: value)
            if url.hasDirectoryPath { NSWorkspace.shared.open(url) }
            else { NSWorkspace.shared.activateFileViewerSelecting([url]) }
        case "copy-file", "copy-text":
            let board = NSPasteboard.general
            board.clearContents()
            if type == "copy-file" { board.writeObjects([NSURL(fileURLWithPath: value)]) }
            else { board.setString(value, forType: .string) }
        case "video": return media.open(URL(fileURLWithPath: value)).absoluteString
        case "clear": media.clear()
        default: break
        }
        return ""
    }
}
