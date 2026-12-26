import XCTest
@testable import OrisumiApp

final class TimelineTests: XCTestCase {
    private let day = DateInterval(start: date(milliseconds: 0), duration: 86400)
    private let now = date(milliseconds: 1000000)

    private func row(_ scope: String, _ kind: String, _ start: Int64, _ end: Int64? = nil,
                     confirmed: Int64? = nil, mode: String = "snapshot") -> Evidence {
        Evidence(scope: scope, mode: mode, startedAtUtcMs: start, stoppedAtUtcMs: end, evidence: kind, detail: nil,
                 runId: 1, confirmedUntilUtcMs: confirmed, profileId: nil, browser: nil)
    }

    private func run(_ source: String, _ kind: String, _ start: Int64, _ end: Int64? = nil,
                     confirmed: Int64? = nil) -> Evidence {
        row(source, kind, start, end, confirmed: confirmed, mode: "run")
    }

    private func source(_ rows: [Evidence], database: String = "a", name: String = "browser") -> SourceEvidence {
        SourceEvidence(source: name, database: database, thisHost: true, evidence: rows)
    }

    private func lanes(_ sources: [SourceEvidence], name: String = "browser") -> [Lane] {
        Coverage(sources: sources).channelLanes(for: name, day: day, now: now)
    }

    func testSameMillisecondDisconnect() throws {
        let running = run("macos", "unconfirmed", 1, confirmed: 999999)
        let available = row("input", "available", 20, 20)
        let down = row("input", "unavailable", 20)
        for rows in [[running, available, down], [running, down, available]] {
            XCTAssertNotNil(try XCTUnwrap(lanes([source(rows, name: "macos")], name: "macos").first).currentProblem)
        }
    }

    func testOpenTimeoutFollowedByClosedEvent() throws {
        let rows = [run("browser", "unconfirmed", 1, confirmed: 999999),
                    row("tabs", "snapshot_timeout", 20), row("tabs", "delivery_rejected", 30, 30)]
        XCTAssertNotNil(try XCTUnwrap(lanes([source(rows)]).first).currentProblem)
    }

    func testKilledBeforeFirstConfirmation() throws {
        let coverage = Coverage(sources: [source([run("browser", "unconfirmed", 1)])])
        XCTAssertTrue(coverage.lane(for: "browser", day: day, now: now).isEmpty)

        func collector(_ state: String, database: String, problems: [String] = []) -> Collector {
            let run = Run(database: database, runId: 1, startedAtUtcMs: 1, confirmedUntilUtcMs: nil,
                          stoppedAtUtcMs: nil, stopReason: nil, error: nil)
            return Collector(name: "browser", health: .ok, problems: problems,
                             agent: Agent(state: state, pid: nil, lastExitCode: nil), run: run,
                             recentRuns: [run], recentReadFailures: [])
        }
        let live = coverage.lane(for: "browser", day: day, now: now, collector: collector("running", database: "a"))
        XCTAssertEqual(try XCTUnwrap(live.first).end, now)
        for inactive in [collector("waiting", database: "a"), collector("running", database: "b"),
                         collector("running", database: "a", problems: ["restarting"])] {
            XCTAssertTrue(coverage.lane(for: "browser", day: day, now: now, collector: inactive).isEmpty)
        }
    }

    func testRunEndBelongsToDatabase() throws {
        let a = source([run("browser", "unconfirmed", 1, confirmed: 500),
                        row("tabs", "snapshot_timeout", 20)])
        let b = source([run("browser", "completed", 1, 800)], database: "b")
        XCTAssertEqual(try XCTUnwrap(lanes([a, b]).first?.marks.first).end, date(milliseconds: 500))
    }

    func testCalendarDayAndTicks() throws {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = try XCTUnwrap(TimeZone(identifier: "America/New_York"))
        for (iso, hours, untilSix) in [("2026-03-08T12:00:00Z", 23, 5), ("2026-11-01T12:00:00Z", 25, 7)] {
            let instant = try Date(iso, strategy: .iso8601)
            let day = try XCTUnwrap(calendar.dateInterval(of: .day, for: instant))
            XCTAssertEqual(day.duration, Double(hours * 3600))
            for hour in [6, 12, 18] {
                XCTAssertEqual(calendar.component(.hour, from: TimelineClock.tick(hour, in: day, calendar: calendar)), hour)
                XCTAssertEqual(TimelineClock.fraction(hour, in: day, calendar: calendar),
                               Double(untilSix + hour - 6) / Double(hours), accuracy: 0.000001)
            }
        }
    }

    func testRepeatedMidnight() throws {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = try XCTUnwrap(TimeZone(identifier: "America/Havana"))
        let first = try Date("2020-11-01T04:00:00Z", strategy: .iso8601)
        let day = try XCTUnwrap(calendar.dateInterval(of: .day, for: first.addingTimeInterval(1800)))
        XCTAssertEqual(day.start, first)
        XCTAssertEqual(day.duration, 25 * 3600)
        XCTAssertEqual(TimelineClock.tick(0, in: day, calendar: calendar), first)
    }

    func testCoveragePollAtMidnight() throws {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = try XCTUnwrap(TimeZone(identifier: "America/New_York"))
        let midnight = try Date("2026-03-09T04:00:00Z", strategy: .iso8601)
        XCTAssertEqual(TimelineClock.nextCoverage(after: midnight.addingTimeInterval(-0.25), calendar: calendar), midnight)
        XCTAssertEqual(TimelineClock.nextCoverage(after: midnight, calendar: calendar), midnight.addingTimeInterval(60))
    }
}
