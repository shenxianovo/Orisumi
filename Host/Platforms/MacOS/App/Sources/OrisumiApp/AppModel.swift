import Foundation
import Observation

@MainActor
@Observable
final class AppModel {
    private let cli: CLI?
    let cliPath: String?
    private(set) var today: Today?

    private(set) var windowOpen = false
    private(set) var busy = false
    private(set) var error: String?
    var actionError: String?
    var windowRequested = false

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
    static func preview(_ today: Today?, error: String? = nil) -> AppModel {
        // Without a CLI the model never polls, so the fixed data stays.
        let model = AppModel(arguments: ["--preview"], bundle: URL(fileURLWithPath: "/"))
        model.windowOpen = true
        model.today = today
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
                today = try await cli.today()
                error = nil
            } catch {
                today = nil
                self.error = error.localizedDescription
            }
        }
        self.call = call
        await call.value
    }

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
