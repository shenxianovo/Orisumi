import Foundation
import Observation

@MainActor
@Observable
final class AppModel {
    private let cli: CLI?
    let cliPath: String?
    private(set) var today: Today?
    private(set) var guide: Guide?
    /// Once everything was set up or put off, the window shows the day, whatever goes missing later.
    private(set) var guided = false
    private var accessLater = false
    var permissions = Permissions.system

    private(set) var windowOpen = false
    private(set) var busy = false
    private(set) var error: String?
    var actionError: String?
    var windowRequested = false

    @ObservationIgnored private lazy var card = GuideCard(model: self)
    @ObservationIgnored private var windowVisible = false
    @ObservationIgnored private var timer: Task<Void, Never>?
    @ObservationIgnored private var call: Task<Void, Never>?

    init(arguments: [String], bundle: URL) {
        do {
            let configuration = try CLIConfiguration(arguments: arguments, bundle: bundle)
            cli = CLI(configuration: configuration)
            cliPath = configuration.executable.path
        } catch {
            cli = nil
            cliPath = nil
            self.error = error.localizedDescription
        }
    }

    /// A model with fixed data, for SwiftUI previews and snapshot tests.
    static func preview(_ today: Today?, error: String? = nil, guided: Bool = true, trusted: Bool = true) -> AppModel {
        // Without a CLI the model never polls, so the fixed data stays.
        let model = AppModel(arguments: ["--preview"], bundle: URL(fileURLWithPath: "/"))
        model.windowOpen = true
        model.permissions = Permissions(trusted: { trusted }, chrome: { URL(fileURLWithPath: "/") })
        model.guided = guided
        if let today { model.show(today) }
        model.error = error
        return model
    }

    var health: Health { today?.health ?? .unavailable }
    var startTitle: String { Shell.say(today?.loaded == true ? "restart" : "start") }
    var mayStart: Bool { today?.collectors.isEmpty == false && !busy }
    var mayStop: Bool { today?.loaded == true && !busy }

    func startPolling() {
        guard cli != nil else { return }
        timer?.cancel()
        timer = Task { [weak self, windowVisible] in
            let clock = ContinuousClock()
            let interval: Duration = .seconds(windowVisible ? 10 : 30)
            while !Task.isCancelled {
                let next = clock.now + interval
                if let self, !self.busy { await self.refresh() }
                try? await clock.sleep(until: next)
            }
        }
    }

    func windowChanged(open: Bool, visible: Bool) {
        windowOpen = open
        guard windowVisible != visible else { return }
        windowVisible = visible
        startPolling()
    }

    func refresh() async {
        guard let cli else { return }
        if let call { return await call.value }
        let call = Task {
            defer { self.call = nil }
            do {
                show(try await cli.today())
                error = nil
            } catch {
                today = nil
                self.error = error.localizedDescription
            }
        }
        self.call = call
        await call.value
    }

    private func show(_ today: Today) {
        self.today = today
        let guide = Guide(today, trusted: permissions.trusted(), chrome: permissions.chrome() != nil, later: accessLater && !guided)
        if self.guide != guide { self.guide = guide }
        guard cli != nil else { return }
        if !guided { guided = FileManager.default.fileExists(atPath: mark(today)) }
        if guide.step == nil && !guided { finishGuide() }
    }

    private func mark(_ today: Today) -> String { today.store + "/state/guide.done" }

    /// The step is left for later: its card goes too. What was put off shows as missing in the day.
    func putOff() {
        card.close()
        guard guide?.step == .access, let today else { return finishGuide() }
        accessLater = true
        show(today)
    }

    private func finishGuide() {
        guided = true
        if accessLater, let today { show(today) }
        if let today, cli != nil { FileManager.default.createFile(atPath: mark(today), contents: nil) }
    }

    /// The app opens its window by itself then, also when it was started into the menu bar.
    var isNew: Bool { !guided && guide?.fresh == true }
    /// The system keeps part of the keyboard, mouse and window titles back.
    var lacksAccess: Bool { guide?.step == .access }

    var mayInstall: Bool { guide?.steps.contains(.browser) == true }

    /// Opens what the step is done in, with a card beside it that says how.
    func help(with step: Guide.Step) { card.show(step) }

    func perform(_ action: CaptureAction) async {
        guard let cli, action == .start ? mayStart : mayStop else { return }
        busy = true
        actionError = nil
        defer { busy = false }
        do {
            try await cli.capture(action)
        } catch {
            actionError = error.localizedDescription
        }
        // A query already in flight could have read the state before the action.
        await call?.value
        await refresh()
    }
}
