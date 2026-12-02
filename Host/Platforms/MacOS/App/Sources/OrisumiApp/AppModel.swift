import Foundation
import Observation

@MainActor
@Observable
final class AppModel {
    private let cli: CLI?
    let cliPath: String?
    private(set) var status: CaptureStatus?
    private(set) var coverage: Coverage?
    private(set) var coverageDay: Date?
    var timelineNow: Date { max(status?.generatedAt ?? .distantPast, coverageDay ?? .distantPast) }

    private(set) var windowOpen = false
    private(set) var busy = false
    private(set) var statusError: String?
    private(set) var coverageError: String?
    var actionError: String?
    var windowRequested = false

    @ObservationIgnored private var windowVisible = false
    @ObservationIgnored private var statusTimer: Task<Void, Never>?
    @ObservationIgnored private var coverageTimer: Task<Void, Never>?
    @ObservationIgnored private var statusCall: Task<Void, Never>?
    @ObservationIgnored private var coverageCall: Task<Void, Never>?

    init(arguments: [String], bundle: URL) {
        do {
            let configuration = try CLIConfiguration(arguments: arguments, bundle: bundle)
            cli = CLI(configuration: configuration)
            cliPath = configuration.executable.path
        } catch {
            cli = nil
            cliPath = nil
            statusError = error.localizedDescription
        }
    }

    /// A model with fixed data, for SwiftUI previews and snapshot tests.
    static func preview(status: CaptureStatus?, coverage: Coverage?, error: String? = nil) -> AppModel {
        // Without a CLI the model never polls, so the fixed data stays.
        let model = AppModel(arguments: ["--preview"], bundle: URL(fileURLWithPath: "/"))
        model.status = status
        model.coverage = coverage
        model.statusError = error
        return model
    }

    var health: Health { status?.health ?? .unavailable }
    var hasLoadedCollectors: Bool { status?.anyLoaded == true }
    var startTitle: String { hasLoadedCollectors ? "Restart Capture" : "Start Capture" }
    var mayStart: Bool { status?.collectors.isEmpty == false && !busy }
    var mayStop: Bool { hasLoadedCollectors && !busy }

    func startPolling() {
        guard cli != nil else { return }
        statusTimer?.cancel()
        statusTimer = Task { [weak self, windowVisible] in
            let clock = ContinuousClock()
            let interval: Duration = windowVisible ? .seconds(5) : .seconds(30)
            while !Task.isCancelled {
                let next = clock.now + interval
                if let self, !self.busy { await self.refreshStatus() }
                try? await clock.sleep(until: next)
            }
        }
        coverageTimer?.cancel()
        if windowVisible {
            coverageTimer = Task { [weak self] in
                let clock = ContinuousClock()
                while !Task.isCancelled {
                    let now = Date.now
                    let next = clock.now + .seconds(TimelineClock.nextCoverage(after: now).timeIntervalSince(now))
                    if let self, !self.busy || self.coverageDay != Calendar.current.startOfDay(for: now) {
                        Task { await self.refreshCoverage() }
                    }
                    try? await clock.sleep(until: next)
                }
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
        async let status: Void = refreshStatus()
        async let coverage: Void = refreshCoverage()
        _ = await (status, coverage)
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
        await statusCall?.value
        await coverageCall?.value
        await refresh()
    }

    private func refreshStatus() async {
        guard let cli else { return }
        if let statusCall { return await statusCall.value }
        let call = Task {
            defer { statusCall = nil }
            do {
                status = try await cli.status()
                statusError = nil
            } catch {
                status = nil
                statusError = error.localizedDescription
            }
        }
        statusCall = call
        await call.value
    }

    private func refreshCoverage() async {
        guard let cli else { return }
        let now = Date.now
        let day = Calendar.current.startOfDay(for: now)
        if coverageDay != day {
            coverageDay = day
            coverage = nil
            coverageError = nil
        } else if let coverageCall { return await coverageCall.value }
        let call = Task {
            defer { if coverageDay == day { coverageCall = nil } }
            do {
                // The CLI requires a nonempty range even on the first millisecond of the day.
                let result = try await cli.coverage(from: day, to: max(now, day.addingTimeInterval(0.001)))
                guard coverageDay == day else { return }
                coverage = result
                coverageError = nil
            } catch {
                guard coverageDay == day else { return }
                coverage = nil
                coverageError = error.localizedDescription
            }
        }
        coverageCall = call
        await call.value
    }
}
