import AppKit
import SwiftUI

struct AppWindow: View {
    /// The source whose channels are shown.
    @State private var open: String?
    @State private var confirmingStop = false
    @State private var window = WindowIdentity()
    @Bindable var model: AppModel
    let startsInMenuBar: Bool

    init(model: AppModel, startsInMenuBar: Bool, open: String? = nil) {
        self.model = model
        self.startsInMenuBar = startsInMenuBar
        _open = State(initialValue: open)
    }

    var body: some View {
        Group {
            if !model.windowOpen {
                // The window outlives being closed; what it drew shouldn't, as it is closed most of the time.
                Color.clear
            } else if let error = model.error {
                Message(title: Shell.say("unreadable"), lines: [error, model.cliPath].compactMap { $0 }) {
                    Task { await model.refresh() }
                }
            } else if let today = model.today {
                if today.collectors.isEmpty { Message(title: today.sentence, lines: []) }
                else {
                    DayView(today: today, guide: model.guided ? nil : model.guide, lacksAccess: model.lacksAccess, mayInstall: model.mayInstall, open: $open, busy: model.busy) {
                        Task { await model.perform(.start) }
                    } stop: { confirmingStop = true } help: { model.help(with: $0) } later: { model.putOff() }
                }
            } else {
                Message(title: Shell.say("reading"), lines: [])
            }
        }
        // The first paint reaches under the title bar, where only the window's three buttons are.
        .ignoresSafeArea()
        .frame(minWidth: 780, minHeight: 600)
        .background(WindowReference { attached in
            guard window.value !== attached else { return }
            window.value = attached
            if startsInMenuBar && !model.windowRequested { attached.close() }
            else {
                windowOpened(attached)
                NSApp.activate()
            }
        })
        .onChange(of: model.isNew) { _, new in
            guard new, !model.windowOpen, let attached = window.value else { return }
            model.windowRequested = true
            windowOpened(attached)
            attached.makeKeyAndOrderFront(nil)
            NSApp.activate()
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didBecomeKeyNotification)) { notification in
            guard let attached = window.value, notification.object as? NSWindow === attached else { return }
            if !startsInMenuBar || model.windowRequested { windowOpened(attached) }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.willCloseNotification)) { notification in
            guard let window = window.value, notification.object as? NSWindow === window else { return }
            model.windowChanged(open: false, visible: false)
            NSApp.setActivationPolicy(.accessory)
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didMiniaturizeNotification)) { notification in
            guard let window = window.value, notification.object as? NSWindow === window else { return }
            model.windowChanged(open: true, visible: false)
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didDeminiaturizeNotification)) { notification in
            guard let window = window.value, notification.object as? NSWindow === window else { return }
            model.windowChanged(open: true, visible: true)
        }
        .confirmationDialog(Shell.say("stop_title"), isPresented: $confirmingStop, titleVisibility: .visible) {
            Button(Shell.say("stop"), role: .destructive) { Task { await model.perform(.stop) } }
            Button(Shell.say("cancel"), role: .cancel) {}
        } message: {
            Text(Shell.say("stop_note"))
        }
        .alert(Shell.say("failed"), isPresented: Binding(
            get: { model.actionError != nil },
            set: { if !$0 { model.actionError = nil } }
        ), presenting: model.actionError) { _ in
            Button(Shell.say("ok"), role: .cancel) {}
        } message: { message in
            Text(message)
        }
    }

    private func windowOpened(_ window: NSWindow) {
        if NSApp.activationPolicy() != .regular { NSApp.setActivationPolicy(.regular) }
        model.windowChanged(open: true, visible: !window.isMiniaturized)
    }
}

/// A window with nothing to draw says why.
private struct Message: View {
    let title: String
    let lines: [String]
    var retry: (() -> Void)?
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        let side = Shell.look.side(scheme)
        ZStack(alignment: .topLeading) {
            Floor(side: side)
            VStack(alignment: .leading, spacing: 14) {
                Text(title).font(Shell.wide(26))
                ForEach(lines, id: \.self) { Text($0).foregroundStyle(side.muted.color).textSelection(.enabled) }
                if let retry { Button(Shell.say("retry"), action: retry).buttonStyle(PlateStyle(side: side, first: true)) }
            }
            .frame(maxWidth: 560, alignment: .leading)
            .padding(.leading, 32).padding(.top, 60)
        }
        .font(Shell.plain(13))
        .foregroundStyle(side.ink.color)
    }
}

private final class WindowIdentity {
    weak var value: NSWindow?
}

private struct WindowReference: NSViewRepresentable {
    let attached: (NSWindow) -> Void

    func makeNSView(context: Context) -> ReferenceView { ReferenceView(attached) }
    func updateNSView(_ nsView: ReferenceView, context: Context) {}

    final class ReferenceView: NSView {
        private let attached: (NSWindow) -> Void

        init(_ attached: @escaping (NSWindow) -> Void) {
            self.attached = attached
            super.init(frame: .zero)
        }

        required init?(coder: NSCoder) { nil }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            DispatchQueue.main.async { [weak self] in
                if let self, let window = self.window { self.attached(window) }
            }
        }
    }
}
