import AppKit
import SwiftUI

struct AppWindow: View {
    /// Rows the user opened or closed. The others are open while their source needs attention; a source that starts
    /// needing attention drops its choice and opens.
    @State private var overrides: [String: Bool]
    /// The sources that needed attention at the last reading with coverage; without coverage a channel's state is
    /// unknown, not fine, so a failed reading doesn't count as a recovery.
    @State private var attended: Set<String> = []
    @State private var confirmingStop = false
    @State private var window = WindowIdentity()
    @Bindable var model: AppModel
    let startsInMenuBar: Bool

    init(model: AppModel, startsInMenuBar: Bool, initialSelection source: String? = nil) {
        self.model = model
        self.startsInMenuBar = startsInMenuBar
        _overrides = State(initialValue: source.map { [$0: true] } ?? [:])
    }

    var body: some View {
        Group {
            // Without the status there is nothing to show; without coverage only the lanes are missing.
            if let error = model.statusError {
                ContentUnavailableView {
                    Label {
                        Text("Can't Read Orisumi's Status")
                    } icon: {
                        AppIconView(size: 72).grayscale(1).opacity(0.6)
                    }
                } description: {
                    VStack(spacing: 6) {
                        Text(error)
                        if let path = model.cliPath {
                            Text(path).font(.caption.monospaced()).foregroundStyle(.secondary)
                        }
                    }
                    .textSelection(.enabled)
                } actions: {
                    Button("Try Again") { Task { await model.refresh() } }
                        .disabled(model.busy)
                }
            } else if let status = model.status {
                if status.collectors.isEmpty {
                    ContentUnavailableView {
                        Label { Text("No Sources Installed") } icon: { AppIconView(size: 72) }
                    } description: {
                        Text("Deploy Orisumi with `orisumi-dev deploy`, then start capture.")
                    }
                } else {
                    Overview(status: status, coverage: model.coverage, coverageError: model.coverageError, now: model.timelineNow, expanded: Binding(
                        get: { Set(status.collectors.filter { overrides[$0.id] ?? attention.contains($0.id) }.map(\.id)) },
                        set: { open in
                            for collector in status.collectors
                            where open.contains(collector.id) != (overrides[collector.id] ?? attention.contains(collector.id)) {
                                overrides[collector.id] = open.contains(collector.id)
                            }
                        }
                    ), busy: model.busy, retryCoverage: { Task { await model.refresh() } }) {
                        Task { await model.perform(.start) }
                    }
                }
            } else {
                ProgressView("Reading capture status…")
            }
        }
        .onChange(of: attention) { _, new in
            guard model.coverage != nil else { return }
            for id in new.subtracting(attended) { overrides[id] = nil }
            attended = new
        }
        .frame(minWidth: 680, minHeight: 440)
        .toolbar { toolbar }
        .background(WindowReference { attached in
            guard window.value !== attached else { return }
            window.value = attached
            if startsInMenuBar && !model.windowRequested { attached.close() }
            else {
                windowOpened(attached)
                NSApp.activate()
            }
        })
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
        .confirmationDialog("Stop capture?", isPresented: $confirmingStop, titleVisibility: .visible) {
            Button("Stop Capture", role: .destructive) { Task { await model.perform(.stop) } }
        } message: {
            Text(stopExplanation)
        }
        .alert("Capture command failed", isPresented: Binding(
            get: { model.actionError != nil },
            set: { if !$0 { model.actionError = nil } }
        ), presenting: model.actionError) { _ in
            Button("OK", role: .cancel) {}
        } message: { message in
            Text(message)
        }
    }

    /// Sources that need a look, counting a channel that is down while its source runs.
    private var attention: Set<String> {
        guard let status = model.status else { return [] }
        let day = Calendar.current.dateInterval(of: .day, for: model.timelineNow)!
        return Set(status.collectors.filter { collector in
            collector.severity(lanes: model.coverage?.channelLanes(for: collector.name, day: day, now: model.timelineNow, collector: collector) ?? []) > .stopped
        }.map(\.id))
    }

    private func windowOpened(_ window: NSWindow) {
        if NSApp.activationPolicy() != .regular { NSApp.setActivationPolicy(.regular) }
        model.windowChanged(open: true, visible: !window.isMiniaturized)
    }

    @ToolbarContentBuilder
    private var toolbar: some ToolbarContent {
        ToolbarItemGroup {
            if model.busy {
                ProgressView().controlSize(.small)
                    .help("Running capture command")
                    .accessibilityLabel("Running capture command")
            }
            Menu {
                Button(model.startTitle) { Task { await model.perform(.start) } }
                    .disabled(!model.mayStart)
                Button("Stop Capture…") { confirmingStop = true }
                    .disabled(!model.mayStop)
            } label: {
                Label("Capture", systemImage: "ellipsis.circle")
            }
            .help("Start, restart or stop every collector")
        }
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
