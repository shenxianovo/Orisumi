import AppKit
import ApplicationServices

/// What a new installation still needs, in the order the window asks for it. It goes by the state alone, so a step that
/// was done in some other way is passed over. Guide.cs is the same for Windows.
struct Guide: Equatable {
    enum Step { case start, access, browser }

    let steps: [Step]
    /// The first one that isn't done.
    let step: Step?
    /// Chrome has the extension, but from another directory.
    let elsewhere: Bool
    /// Nothing was ever recorded on this computer.
    let fresh: Bool
    private let lacksAccess: Bool

    /// `trusted` is nil where the system has no such permission to give, `chrome` whether it is installed, `later` that
    /// the permission was put off.
    init(_ today: Today, trusted: Bool?, chrome: Bool, later: Bool = false) {
        let browser = today.collectors.first { $0.name == "browser" }
        var all: [(Step, done: Bool)] = [(.start, today.loaded)]
        if let trusted { all.append((.access, trusted || later)) }
        if let browser, today.extension != nil, chrome { all.append((.browser, browser.seen)) }
        steps = all.map(\.0)
        step = all.first { !$0.done }?.0
        lacksAccess = trusted == false
        elsewhere = today.extension?.refused == true
        fresh = !today.loaded && !today.collectors.contains { $0.name == "macos" && $0.seen }
    }

    var number: Int { step.flatMap(steps.firstIndex).map { $0 + 1 } ?? steps.count }

    /// The sources as what is connected and what isn't: a whole box, a hatched one, or a dashed one before the start.
    /// There is no day to show yet. Sync records nothing of its own and is off until it is set up.
    func board(_ today: Today) -> Today {
        let now: Int64 = 1000
        return today.with(day: Day(start: 0, end: now, hours: []), now: now, collectors: today.collectors.filter { $0.name != "sync" }.map { source in
            let down = Channel(scope: "input", profile: nil, on: [], off: [.init(start: 0, end: now, reason: "permission_denied")], reads: [], readCount: 0, down: "permission_denied")
            func row(_ health: Health, _ state: String, on: Bool, channel: Channel? = nil) -> Source {
                Source(name: source.name, health: health, state: state, seen: source.seen, channel: channel?.scope, sinceUtcMs: on ? 0 : nil, stoppedUtcMs: on ? nil : 0,
                       runs: on ? [[0, now]] : [], channels: channel.map { [$0] } ?? [], issues: [])
            }
            if step == .start { return row(.stopped, "not_loaded", on: false) }
            if source.name == "macos", lacksAccess { return row(.attention, "channel_down", on: true, channel: down) }
            if source.name == "browser", !source.seen { return row(.attention, "unconnected", on: false) }
            // Started, but without anything to record from yet, such as a program that isn't installed.
            if !source.seen && source.health == .ok { return row(.stopped, source.state, on: false) }
            return source.health == .attention ? row(.attention, source.state, on: false) : row(.ok, source.state, on: true)
        })
    }

    /// The row the step is about.
    var source: String? { switch step { case .access: "macos"; case .browser: "browser"; default: nil } }
}

/// What the guide asks the system. Fixed in previews.
struct Permissions {
    var trusted: () -> Bool?
    var chrome: () -> URL?

    /// Asking also puts the app on the system's list, so the person only has to turn the switch on. A program outside
    /// the app would ask for another one's permission.
    static let system = Permissions(
        trusted: { Bundle.main.bundleURL.pathExtension == "app" ? AXIsProcessTrusted() : nil },
        chrome: { NSWorkspace.shared.urlForApplication(withBundleIdentifier: chromeID) })

    static let chromeID = "com.google.Chrome"
}
