import AppKit
import ApplicationServices
import SwiftUI

/// A small card under the window a step is done in: what to do there, and what to drag in. It follows that window, and
/// goes by itself once the step is done or the window is closed.
@MainActor
final class GuideCard {
    private unowned let model: AppModel
    private var panel: NSPanel?
    private var following: Task<Void, Never>?

    init(model: AppModel) { self.model = model }

    /// From 27.3 on the list takes nothing dragged onto it and has a button to add to it instead. Asking with the
    /// prompt shows no question there, it only puts the app among those to pick from.
    nonisolated static func picks(_ system: OperatingSystemVersion) -> Bool { (system.majorVersion, system.minorVersion) >= (27, 3) }

    func show(_ step: Guide.Step) {
        close()
        let face: CardFace, target: String
        switch step {
        case .start: return
        case .access:
            let name = DevBadge.isDevBuild ? "Orisumi Dev" : "Orisumi", picks = Self.picks(ProcessInfo.processInfo.operatingSystemVersion)
            if picks { _ = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue(): true] as CFDictionary) }
            NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_Accessibility")!)
            face = CardFace(file: Bundle.main.bundleURL, title: Shell.say(picks ? "card_picker" : "card_switch", name), note: Shell.say(picks ? "card_picker_note" : "card_switch_note"), spare: true)
            target = "com.apple.systempreferences"
        case .browser:
            guard let directory = model.today?.extension?.directory, let chrome = model.permissions.chrome() else { return }
            // Chrome takes its own pages from another program only this way.
            NSWorkspace.shared.open([URL(string: "chrome://extensions/")!], withApplicationAt: chrome, configuration: NSWorkspace.OpenConfiguration())
            face = CardFace(file: URL(fileURLWithPath: directory, isDirectory: true), title: Shell.say("card_folder"),
                            note: Shell.say(model.guide?.elsewhere == true ? "card_remove_note" : "card_folder_note"))
            target = Permissions.chromeID
        }
        let panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: 520, height: 104), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        self.panel = panel
        panel.isReleasedWhenClosed = false
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.contentView = CardHost(rootView: CardView(face: face, dragging: { [weak panel] in panel?.ignoresMouseEvents = $0 }, close: { [weak self] in self?.close() }))
        following = Task { [weak self] in await self?.follow(target, step) }
    }

    func close() {
        following?.cancel()
        panel?.close()
        (following, panel) = (nil, nil)
    }

    private func follow(_ target: String, _ step: Guide.Step) async {
        let clock = ContinuousClock(), began = clock.now
        var seen = false, asked = began
        while !Task.isCancelled {
            if let frame = Self.window(of: target) {
                seen = true
                place(under: frame)
            } else if seen { return close() }
            // The app may be slow to open, or show no window of its own.
            else if clock.now - began > .seconds(5) { place(under: nil) }
            if clock.now - asked > .seconds(step == .access ? 1 : 2) {
                asked = clock.now
                if step == .access ? model.permissions.trusted() == true : await connected() { return await finish() }
            }
            try? await clock.sleep(for: .milliseconds(33))
        }
    }

    private func connected() async -> Bool {
        await model.refresh()
        return model.today?.collectors.contains { $0.name == "browser" && $0.sinceUtcMs != nil } == true
    }

    private func finish() async {
        await model.refresh()
        let over = model.guided || model.guide?.step == nil
        panel?.contentView = CardHost(rootView: CardView(face: CardFace(file: nil, title: Shell.say("card_done"), note: Shell.say(over ? "card_done_note" : "card_next_note")), dragging: { _ in }, close: { [weak self] in self?.close() }))
        try? await Task.sleep(for: .seconds(2))
        guard !Task.isCancelled else { return }
        close()
        // What comes next is in the window.
        if model.windowOpen, let window = NSApp.windows.first(where: { $0.isVisible && $0.styleMask.contains(.titled) }) {
            NSApp.activate()
            window.orderFrontRegardless()
        }
    }

    /// Its front window. Where windows are needs no permission to know.
    private static func window(of bundle: String) -> NSRect? {
        guard let pid = NSRunningApplication.runningApplications(withBundleIdentifier: bundle).first?.processIdentifier,
              let all = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return nil }
        let frame = all.lazy.filter { $0[kCGWindowOwnerPID as String] as? pid_t == pid && $0[kCGWindowLayer as String] as? Int == 0 }
            .compactMap { ($0[kCGWindowBounds as String] as? NSDictionary).flatMap { CGRect(dictionaryRepresentation: $0) } }
            .first { $0.width > 300 && $0.height > 200 }
        return frame.map { NSRect(x: $0.minX, y: NSScreen.screens[0].frame.maxY - $0.maxY, width: $0.width, height: $0.height) }
    }

    private func place(under frame: NSRect?) {
        guard let panel, let screen = (NSScreen.screens.first { screen in frame.map { screen.frame.contains(NSPoint(x: $0.midX, y: $0.midY)) } ?? true } ?? NSScreen.main)?.visibleFrame else { return }
        panel.setFrameOrigin(Self.origin(of: panel.frame.size, under: frame, on: screen))
        if !panel.isVisible { panel.orderFrontRegardless() }
    }

    /// Under the window, or on its lower edge where the screen ends there.
    nonisolated static func origin(of size: NSSize, under frame: NSRect?, on screen: NSRect) -> NSPoint {
        let frame = frame ?? NSRect(x: screen.midX, y: screen.midY, width: 0, height: 0), below = frame.minY - size.height - 10
        return NSPoint(x: min(max(frame.midX - size.width / 2, screen.minX + 8), screen.maxX - size.width - 8),
                       y: below > screen.minY ? below : max(frame.minY + 14, screen.minY + 8))
    }
}

/// The card is never the key window, so its first click has to count.
private final class CardHost: NSHostingView<CardView> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

struct CardFace {
    /// What can be dragged from the card.
    let file: URL?
    let title, note: String
    /// Dragging is only for when the step can't be done without it.
    var spare = false
}

struct CardView: View {
    let face: CardFace
    let dragging: (Bool) -> Void
    let close: () -> Void
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        let side = Shell.look.side(scheme)
        HStack(spacing: 16) {
            if let file = face.file { DragTile(file: file, paint: face.spare ? side.muted : Shell.look.now, dragging: dragging).frame(width: 72, height: 72) }
            VStack(alignment: .leading, spacing: 6) {
                Text(face.title).font(Shell.plain(15, 700)).lineLimit(1).minimumScaleFactor(0.75)
                if !face.note.isEmpty { Text(face.note).font(Shell.plain(12)).foregroundStyle(side.muted.color).lineSpacing(2).lineLimit(3).minimumScaleFactor(0.85) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            Button(action: close) { Image(systemName: "xmark").font(.system(size: 11, weight: .bold)).frame(width: 24, height: 24).contentShape(Rectangle()) }
                .buttonStyle(.plain).foregroundStyle(side.muted.color).accessibilityLabel(Shell.say("card_close"))
                .frame(maxHeight: .infinity, alignment: .top)
        }
        .padding(16)
        .frame(width: 520, height: 104)
        .foregroundStyle(side.ink.color)
        .background(side.far.color)
        .border(side.edge.color)
    }
}

/// The file itself, to be dragged from here as if from the Finder.
private struct DragTile: NSViewRepresentable {
    let file: URL
    let paint: Paint
    let dragging: (Bool) -> Void

    func makeNSView(context: Context) -> Tile { Tile(file, paint, dragging) }
    func updateNSView(_ view: Tile, context: Context) {}

    final class Tile: NSView, NSDraggingSource {
        private let file: URL, paint: Paint, icon: NSImage, dragging: (Bool) -> Void
        private var away = false { didSet { needsDisplay = true; dragging(away) } }

        init(_ file: URL, _ paint: Paint, _ dragging: @escaping (Bool) -> Void) {
            (self.file, self.paint, self.dragging) = (file, paint, dragging)
            icon = NSWorkspace.shared.icon(forFile: file.path)
            super.init(frame: .zero)
            setAccessibilityElement(true)
            setAccessibilityRole(.image)
            setAccessibilityLabel(file.lastPathComponent)
        }

        required init?(coder: NSCoder) { nil }

        override func draw(_ dirty: NSRect) {
            NSColor(paint.color).setStroke()
            let edge = NSBezierPath(rect: bounds.insetBy(dx: 1, dy: 1))
            edge.lineWidth = 2
            edge.setLineDash([6, 4], count: 2, phase: 0)
            edge.stroke()
            if !away { icon.draw(in: bounds.insetBy(dx: 10, dy: 10)) }
        }

        override func resetCursorRects() { addCursorRect(bounds, cursor: .openHand) }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        override func mouseDown(with event: NSEvent) {}

        override func mouseDragged(with event: NSEvent) {
            guard !away else { return }
            let item = NSDraggingItem(pasteboardWriter: file as NSURL)
            item.setDraggingFrame(bounds.insetBy(dx: 10, dy: 10), contents: icon)
            // What is under the card can be where it has to go.
            away = true
            beginDraggingSession(with: [item], event: event, source: self)
        }

        func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation { [.copy, .link, .generic] }
        func draggingSession(_ session: NSDraggingSession, endedAt point: NSPoint, operation: NSDragOperation) { away = false }
    }
}
