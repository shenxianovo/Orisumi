import AppKit
import SwiftUI

@main
struct OrisumiApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    private var model: AppModel { delegate.model }

    var body: some Scene {
        Window(DevBadge.isDevBuild ? "Orisumi Dev" : "Orisumi", id: "main") {
            AppWindow(model: model, startsInMenuBar: delegate.startsInMenuBar)
        }
        .windowStyle(.hiddenTitleBar)
        .defaultSize(width: 940, height: 640)
        .windowResizability(.contentMinSize)
        .commands {
            CommandGroup(after: .newItem) {
                Button(Shell.say("refresh")) { Task { await model.refresh() } }
                    .keyboardShortcut("r")
                    .disabled(model.busy)
            }
        }

        MenuBarExtra {
            AppMenu(model: model)
        } label: {
            Group {
                if let icon = MenuBarIcon.image(for: model.health) {
                    Image(nsImage: icon)
                } else {
                    Image(systemName: model.health.symbol).renderingMode(.template)
                }
            }
            .accessibilityLabel(Text(model.today?.sentence ?? Shell.say(model.error == nil ? "reading" : "unreadable")))
        }
        .menuBarExtraStyle(.menu)
    }
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    let startsInMenuBar: Bool
    let model: AppModel

    override init() {
        var arguments = Array(CommandLine.arguments.dropFirst())
        if arguments.count == 3, arguments[0] == "--badge-icon" {
            exit(DevBadge.writeIcon(from: arguments[1], to: arguments[2]))
        }
        startsInMenuBar = arguments.first == "--menu-bar"
        if startsInMenuBar { arguments.removeFirst() }
        model = AppModel(arguments: arguments, bundle: Bundle.main.bundleURL)
        super.init()
    }

    func applicationWillFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        model.startPolling()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }
}

private struct AppMenu: View {
    @Environment(\.openWindow) private var openWindow
    let model: AppModel

    var body: some View {
        Text(model.today?.sentence ?? Shell.say(model.error == nil ? "reading" : "unreadable"))
        if let today = model.today {
            ForEach(today.sources) { source in Text("\(source.title) — \(source.words)") }
        }
        Divider()
        Button(Shell.say("open")) {
            model.windowRequested = true
            NSApp.setActivationPolicy(.regular)
            openWindow(id: "main")
            NSApp.activate()
        }
        .keyboardShortcut("o")
        Button(model.startTitle) { perform(.start) }
            .disabled(!model.mayStart)
        Button(Shell.say("stop")) {
            NSApp.activate()
            let alert = NSAlert()
            alert.messageText = Shell.say("stop_title")
            alert.informativeText = Shell.say("stop_note")
            alert.addButton(withTitle: Shell.say("cancel"))
            alert.addButton(withTitle: Shell.say("stop")).hasDestructiveAction = true
            if alert.runModal() == .alertSecondButtonReturn { perform(.stop) }
        }
        .disabled(!model.mayStop)
        Divider()
        Button(Shell.say("quit")) { NSApp.terminate(nil) }
            .keyboardShortcut("q")
            .help(Shell.say("quit_note"))
    }

    private func perform(_ action: CaptureAction) {
        Task {
            await model.perform(action)
            if !model.windowOpen, let message = model.actionError {
                NSApp.activate()
                let alert = NSAlert()
                alert.messageText = Shell.say("failed")
                alert.informativeText = message
                alert.alertStyle = .warning
                alert.runModal()
                model.actionError = nil
            }
        }
    }
}
