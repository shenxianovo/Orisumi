import SwiftUI
import XCTest
@testable import OrisumiApp

final class AppTests: XCTestCase {
    func testGracefulStopCanTakeLongerThanStatusPoll() async throws {
        let script = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try "#!/bin/sh\nexec /bin/sleep 16\n".write(to: script, atomically: true, encoding: .utf8)
        defer { try? FileManager.default.removeItem(at: script) }
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: script.path)
        let configuration = try CLIConfiguration(arguments: ["--cli", script.path], bundle: script)
        try await CLI(configuration: configuration).capture(.stop)
    }

    func testTimeoutStopsDescendantWhenGroupLeaderExitsOnTerm() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: directory) }
        let pidFile = directory.appendingPathComponent("pid")
        let script = #"""
        trap 'exit 0' TERM
        (trap '' TERM; exec /bin/sleep 60) &
        echo $! > "$1"
        wait
        """#
        XCTAssertThrowsError(try CLI.call(URL(fileURLWithPath: "/bin/sh"),
            arguments: ["-c", script, "fixture", pidFile.path], timeout: 1))
        let pid = try XCTUnwrap(Int32(try String(contentsOf: pidFile, encoding: .utf8)
            .trimmingCharacters(in: .whitespacesAndNewlines)))
        defer { if kill(pid, 0) == 0 { kill(pid, SIGKILL) } }
        let deadline = ProcessInfo.processInfo.systemUptime + 1
        while kill(pid, 0) == 0 && ProcessInfo.processInfo.systemUptime < deadline {
            Thread.sleep(forTimeInterval: 0.01)
        }
        XCTAssertEqual(kill(pid, 0), -1, "the descendant survived the CLI timeout")
    }

    func testOutputReadPreservesInheritedWriterOffset() throws {
        let file = try XCTUnwrap(tmpfile())
        defer { fclose(file) }
        let handle = FileHandle(fileDescriptor: fileno(file), closeOnDealloc: false)
        let data = Data(repeating: 65, count: 100_000)
        try handle.write(contentsOf: data)
        try handle.seek(toOffset: 3)
        XCTAssertEqual(try CLI.readOutput(handle), data)
        XCTAssertEqual(try handle.offset(), 3)
    }

    func testTodayContract() throws {
        let today = try fixture()
        XCTAssertEqual(today.health, .ok)
        XCTAssertTrue(today.loaded)
        XCTAssertEqual(today.buildIdentity, "fixture")
        XCTAssertEqual(today.version, "8.0.0")
        XCTAssertEqual(today.day.hours.count, 9)
        XCTAssertEqual(today.sources.map(\.name), ["macos", "browser", "claude", "codex", "antigravity", "xiaomi", "sync"], "the computer first")
        XCTAssertEqual(today.issues.first?.source, "macos")
        XCTAssertNil(today.sources[0].stoppedUtcMs)
    }

    func testLanguageFollowsThePerson() {
        let all = ["zh", "ja", "en"]
        XCTAssertEqual(Shell.pick(["zh-Hans-JP", "en-US"], from: all), 0)
        XCTAssertEqual(Shell.pick(["fr-FR", "ja-JP", "en"], from: all), 1)
        XCTAssertEqual(Shell.pick(["ko-KR"], from: all), 2)
        XCTAssertEqual(Shell.pick([], from: all), 2)
    }

    func testWords() throws {
        defer { Shell.language = 2 }
        Shell.language = 2
        XCTAssertEqual(Shell.count("wrong", 1), "1 needs attention")
        XCTAssertEqual(Shell.count("wrong", 2), "2 need attention")
        XCTAssertEqual(Shell.code("some_new_code"), "Some new code")
        XCTAssertEqual(Shell.detail("permission_denied"), "No access")
        XCTAssertNil(Shell.detail("小米云请求失败：TaskCanceledException"), "a collector's own Chinese stays out of other languages")
        XCTAssertNil(Shell.detail("read_failed ax=-25204 pid=1"))
        XCTAssertEqual(Shell.spanText(45_000), "45 s")
        XCTAssertEqual(Shell.spanText(349_565), "6 min")
        XCTAssertEqual(Shell.spanText(82_655_650), "23.0 h")
        Shell.language = 0
        XCTAssertEqual(Shell.detail("小米云请求失败：TaskCanceledException"), "小米云请求失败")
        XCTAssertEqual(Shell.count("wrong", 1), "1 个来源有问题")
        let down = try changed { source in
            guard source["name"] as? String == "macos" else { return }
            source["state"] = "channel_down"; source["channel"] = "input"; source["health"] = "attention"
            source["channels"] = (source["channels"] as! [[String: Any]]).map { channel in
                channel["scope"] as? String == "input" ? channel.merging(["down": "permission_denied"]) { $1 } : channel
            }
        }
        XCTAssertEqual(down.sources[0].words, "键盘和鼠标 · 没有权限")
    }

    func testLayout() throws {
        let today = try fixture()
        for size in [CGSize(width: 636, height: 528), CGSize(width: 476, height: 488), CGSize(width: 1500, height: 900)] {
            for open in [nil] + today.collectors.map(\.name) {
                let layout = DayLayout(today, size: size, open: open)
                XCTAssertEqual(layout.rows.count, today.collectors.count)
                XCTAssertEqual(layout.rows.first?.opened, open != nil)
                XCTAssertTrue(layout.rows.allSatisfy { $0.tall >= 8 }, "\(open ?? "all") at \(size): \(layout.rows.map(\.tall))")
                XCTAssertLessThanOrEqual(layout.rows.last!.top + layout.rows.last!.box, size.height - DayLayout.foot + 0.5)
                for (above, below) in zip(layout.rows, layout.rows.dropFirst()) { XCTAssertLessThan(above.track + above.tall, below.track - 4) }
            }
        }
    }

    func testPointing() throws {
        Shell.language = 2
        let today = try fixture()
        let layout = DayLayout(today, size: CGSize(width: 636, height: 528), open: nil), row = layout.rows[0]
        let tip = try XCTUnwrap(layout.tip(at: CGPoint(x: 100, y: row.track + 10)))
        XCTAssertEqual(tip.title, "\(Shell.clock(row.source.runs[0][0])) – \(Shell.clock(row.source.runs[0][1]))")
        XCTAssertEqual(tip.area.height, row.tall)
        XCTAssertNil(layout.tip(at: CGPoint(x: 630, y: row.track + 10)), "the future says nothing")
        XCTAssertNil(layout.tip(at: CGPoint(x: 100, y: row.track - 12)))
        let last = try XCTUnwrap(layout.tip(at: CGPoint(x: layout.x(layout.now) - 3, y: row.track + 10)))
        XCTAssertTrue(last.title.hasSuffix("now"))

        let late = try changed { source in source["runs"] = [[today.day.start + 3_600_000 * 23, today.day.start + 3_600_000 * 23 + 60_000]] }
        XCTAssertEqual(layout.name(late.collectors[0], wide: 100, all: 100).x, 13, "a source that only just started has its name on the open belt before it")

        let opened = DayLayout(today, size: CGSize(width: 636, height: 528), open: "macos")
        let windows = try XCTUnwrap(opened.lanes.first { $0.channel.scope == "windows" }), gap = try XCTUnwrap(windows.channel.off.first)
        XCTAssertEqual(opened.tip(at: CGPoint(x: opened.x(gap.start), y: windows.top + 4))?.more, "Read failed")

        let stopped = try changed { source in
            source["stopped_utc_ms"] = today.day.start + 3_600_000 * 20; source["runs"] = [[today.day.start, today.day.start + 3_600_000 * 20]]
            source["health"] = "stopped"; source["state"] = "not_loaded"
        }
        let after = DayLayout(stopped, size: CGSize(width: 636, height: 528), open: nil)
        XCTAssertEqual(after.tip(at: CGPoint(x: after.x(after.now) - 6, y: after.rows[1].track + 5))?.more, "Stopped")
    }

    func testGuideGoesByTheState() throws {
        let day = try fixture()
        let new = try changed(loaded: false) { $0["seen"] = false }
        let begun = try changed { if $0["name"] as? String == "browser" { $0["seen"] = false } }
        XCTAssertEqual(Guide(new, trusted: false, chrome: true).steps, [.start, .access, .browser])
        XCTAssertEqual(Guide(new, trusted: false, chrome: true).step, .start)
        let stopped = Guide(try changed(loaded: false) { _ in }, trusted: false, chrome: true)
        XCTAssertEqual([stopped.step, .start], [.start, stopped.steps.first], "nothing can be connected while capture is stopped")
        XCTAssertEqual([Guide(new, trusted: false, chrome: true).fresh, stopped.fresh], [true, false], "only a computer without records opens the window")
        let access = Guide(begun, trusted: false, chrome: true), browser = Guide(begun, trusted: true, chrome: true)
        XCTAssertEqual([access.step, browser.step], [.access, .browser])
        XCTAssertEqual([access.number, browser.number], [2, 3])
        XCTAssertNil(Guide(begun, trusted: true, chrome: false).step, "without Chrome there is nothing to connect")
        XCTAssertNil(Guide(day, trusted: nil, chrome: true).step)

        let board = { (guide: Guide, today: Today, name: String) in guide.board(today).collectors.first { $0.name == name }! }
        let later = Guide(begun, trusted: false, chrome: true, later: true)
        XCTAssertEqual([later.step, .browser], [.browser, later.steps.last], "a permission put off is passed over")
        XCTAssertEqual(later.number, 3)
        XCTAssertNotNil(board(later, begun, "macos").downSince, "but still shown as missing")
        XCTAssertFalse(access.board(begun).collectors.contains { $0.name == "sync" })
        XCTAssertTrue(Guide(new, trusted: false, chrome: true).board(new).collectors.allSatisfy { $0.runs.isEmpty && $0.health == .stopped })
        XCTAssertNotNil(board(access, begun, "macos").downSince)
        XCTAssertFalse(board(access, begun, "macos").runs.isEmpty)
        XCTAssertEqual(board(browser, begun, "macos").health, .ok)
        XCTAssertEqual(board(browser, begun, "browser").state, "unconnected")
        XCTAssertTrue(board(browser, begun, "browser").runs.isEmpty)
    }

    func testCardKeepsToTheScreen() {
        let size = NSSize(width: 520, height: 104), screen = NSRect(x: 0, y: 60, width: 1440, height: 800)
        XCTAssertEqual(GuideCard.origin(of: size, under: NSRect(x: 400, y: 300, width: 700, height: 500), on: screen), NSPoint(x: 490, y: 186))
        XCTAssertEqual(GuideCard.origin(of: size, under: NSRect(x: 0, y: 60, width: 1440, height: 800), on: screen).y, 74, "a window down to the edge has the card on it")
        XCTAssertEqual(GuideCard.origin(of: size, under: NSRect(x: 1300, y: 300, width: 400, height: 300), on: screen).x, 912)
        let version = { OperatingSystemVersion(majorVersion: $0, minorVersion: $1, patchVersion: 0) }
        XCTAssertEqual([version(26, 4), version(27, 2), version(27, 3), version(28, 0)].map(GuideCard.picks), [false, false, true, true])
    }

    func testInstalledDiscoveryResolvesApplicationSymlinkAndHonorsOverrides() throws {
        let temp = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let store = temp.appendingPathComponent("Instance Store")
        let bundle = store.appendingPathComponent("app/host/Orisumi.app")
        try FileManager.default.createDirectory(at: bundle, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: temp) }
        let link = temp.appendingPathComponent("Orisumi.app")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: bundle)

        let cli = try CLIConfiguration(arguments: [], bundle: link)
        XCTAssertEqual(cli.store?.path, store.resolvingSymlinksInPath().path)
        XCTAssertEqual(cli.executable.path, cli.store!.appendingPathComponent("app/host/Orisumi.app/Contents/MacOS/orisumi").path)
        let override = try CLIConfiguration(arguments: ["--cli", "/tmp/custom host", "--store", "/tmp/custom store"], bundle: bundle)
        XCTAssertEqual(override.executable.path, "/tmp/custom host")
        XCTAssertEqual(override.store?.path, "/tmp/custom store")
        XCTAssertNil(try CLIConfiguration(arguments: ["--cli", "/tmp/orisumi-dev"], bundle: temp).store)
        XCTAssertThrowsError(try CLIConfiguration(arguments: [], bundle: temp))
    }

    private func fixture() throws -> Today { try changed { _ in } }

    /// The fixture, a real day, with its sources changed.
    private func changed(loaded: Bool = true, _ change: (inout [String: Any]) -> Void) throws -> Today {
        let url = try XCTUnwrap(Bundle.module.url(forResource: "today", withExtension: "json", subdirectory: "Fixtures"))
        var json = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any])
        json["loaded"] = loaded
        json["collectors"] = try XCTUnwrap(json["collectors"] as? [[String: Any]]).map { source in
            var source = source
            change(&source)
            return source
        }
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        return try decoder.decode(Today.self, from: JSONSerialization.data(withJSONObject: json))
    }
}
