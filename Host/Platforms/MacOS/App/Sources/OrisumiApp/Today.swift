import Foundation

/// What `orisumi capture today` reports. Every rule about breaks, gaps and problems is in the CLI; codes get their
/// words here. Times are UTC milliseconds, spans are [start, end].
struct Today: Decodable, Equatable {
    let store: String
    let buildIdentity: String
    let displayVersion: String
    let generatedAtUtcMs: Int64
    let health: Health
    let headline: String
    let headlineCount: Int
    /// Whether capture is set up to run, so it can be stopped.
    let loaded: Bool
    let day: Day
    let recordedMs: Int64
    let breaks: Int
    let brokenMs: Int64
    let readFailures: Int
    let issues: [Issue]
    let collectors: [Source]
    let `extension`: Extension?

    func with(day: Day, now: Int64, collectors: [Source]) -> Today {
        Today(store: store, buildIdentity: buildIdentity, displayVersion: displayVersion, generatedAtUtcMs: now, health: health, headline: headline,
              headlineCount: headlineCount, loaded: loaded, day: day, recordedMs: recordedMs, breaks: breaks, brokenMs: brokenMs,
              readFailures: readFailures, issues: issues, collectors: collectors, extension: `extension`)
    }

    var sentence: String { Shell.count(headline, headlineCount) }
    var sources: [Source] { collectors.sorted { Shell.look.order($0.name) < Shell.look.order($1.name) } }
    /// The version alone: where a local build came from is in `capture status`.
    var version: String { displayVersion.components(separatedBy: " (")[0] }
}

enum Health: String, Decodable {
    case ok, attention, stopped, unavailable

    /// The menu bar's symbol when the app runs without its icon.
    var symbol: String {
        switch self {
        case .ok: "record.circle"
        case .attention: "exclamationmark.circle"
        case .stopped: "pause.circle"
        case .unavailable: "questionmark.circle"
        }
    }
}

/// Where Chrome has to load the extension from, and whether one loaded from elsewhere is trying to connect.
struct Extension: Decodable, Equatable {
    let directory: String
    let refused: Bool
}

struct Day: Decodable, Equatable {
    let start, end: Int64
    /// Midnight, every third hour and the next midnight; not evenly spaced when the clock changes.
    let hours: [Int64]
}

struct Source: Decodable, Equatable, Identifiable {
    let name: String
    let health: Health
    let state: String
    /// Whether it has ever run on this computer.
    let seen: Bool
    /// The channel that is down, when that is the problem.
    let channel: String?
    let sinceUtcMs: Int64?
    let stoppedUtcMs: Int64?
    let runs: [[Int64]]
    let channels: [Channel]
    let issues: [Issue]

    var id: String { name }
    var title: String { Shell.source(name) }

    private var down: Channel? { channel.flatMap { scope in channels.first { $0.scope == scope && $0.down != nil } } }

    /// Since when its channel is down, while the source itself runs.
    var downSince: Int64? { down?.off.last?.start }

    /// What it is doing, in a few words.
    var words: String {
        guard let channel, let down else { return Shell.code(state) }
        return "\(Shell.channel(channel)) · \(Shell.detail(down.down) ?? Shell.code("unavailable"))"
    }
}

struct Channel: Decodable, Equatable {
    struct Gap: Decodable, Equatable { let start, end: Int64; let reason: String }

    let scope: String
    /// Set when the source read more than one browser profile.
    let profile: String?
    let on: [[Int64]]
    let off: [Gap]
    let reads: [Int64]
    let readCount: Int
    let down: String?

    var title: String { [Shell.channel(scope), profile].compactMap { $0 }.joined(separator: " · ") }
}

struct Issue: Decodable, Equatable {
    let atUtcMs: Int64
    let source: String?
    let scope: String?
    let code: String
    let detail: String?
    let count: Int
}
