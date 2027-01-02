import AppKit
import SwiftUI
import XCTest
@testable import OrisumiApp

/// Renders the real window and menu bar icon to PNGs for visual review.
/// Runs only with `ORISUMI_SNAPSHOTS=<directory> swift test --filter SnapshotTests`.
@MainActor
final class SnapshotTests: XCTestCase {
    private var directory: URL!
    private var waiting: [(NSWindow, String)] = []

    override func setUpWithError() throws {
        guard let path = ProcessInfo.processInfo.environment["ORISUMI_SNAPSHOTS"] else {
            throw XCTSkip("Set ORISUMI_SNAPSHOTS to a directory to render snapshots.")
        }
        directory = URL(fileURLWithPath: path, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        NSApplication.shared.applicationIconImage = NSImage(contentsOf: packageRoot.appendingPathComponent("Icon/AppIcon.png"))
    }

    func testWindow() throws {
        for language in Shell.words.languages.indices {
            Shell.language = language
            let name = Shell.words.languages[language]
            let fine = try example { _, _ in }, wrong = try example(headline: ("attention", "wrong", 2), Self.wrong)
            render(window(fine), name: "\(name)-all", appearances: language == 0 ? [.aqua, .darkAqua] : [.darkAqua])
            render(window(wrong), name: "\(name)-wrong", appearances: language == 0 ? [.aqua, .darkAqua] : [.darkAqua])
            render(window(wrong, open: "macos"), name: "\(name)-macos", appearances: [.darkAqua])
            try capture()
        }
        Shell.language = 0
        let off = try example(headline: ("stopped", "all_off", 7), loaded: false) { source, now in
            Self.stop(&source, at: now - 130 * 60_000); source["health"] = "stopped"; source["state"] = "not_loaded"
        }
        render(window(off), name: "off", appearances: [.darkAqua])
        let fine = try example { _, _ in }
        for source in ["browser", "codex", "xiaomi"] { render(window(fine, open: source), name: "open-\(source)", appearances: [source == "browser" ? .aqua : .darkAqua]) }
        render(window(fine), name: "small", size: NSSize(width: 780, height: 600), appearances: [.darkAqua])
        render(window(try example(Self.wrong), open: "macos"), name: "small-macos", size: NSSize(width: 780, height: 600), appearances: [.darkAqua])
        render(window(fine), name: "large", size: NSSize(width: 1600, height: 1000), appearances: [.darkAqua])
        render(AppWindow(model: .preview(nil, error: "无法读取采集状态：store.sqlite 被占用"), startsInMenuBar: false), name: "error", appearances: [.aqua])
        try capture()
    }

    /// The window of a new installation at each step, and the cards.
    func testGuide() throws {
        let fresh = try example(headline: ("stopped", "all_off", 7), loaded: false) { source, _ in source["seen"] = false; source["runs"] = [[Int64]]() }
        let begun = try example { source, _ in if source["name"] as? String == "browser" { source["seen"] = false } }
        for language in Shell.words.languages.indices {
            Shell.language = language
            let name = Shell.words.languages[language], looks: [NSAppearance.Name] = language == 0 ? [.aqua, .darkAqua] : [.darkAqua]
            func view(_ today: Today, trusted: Bool) -> AppWindow { AppWindow(model: .preview(today, guided: false, trusted: trusted), startsInMenuBar: false) }
            render(view(fresh, trusted: false), name: "\(name)-guide1", appearances: looks)
            render(view(begun, trusted: false), name: "\(name)-guide2", appearances: looks)
            render(view(begun, trusted: true), name: "\(name)-guide3", size: NSSize(width: 780, height: 600), appearances: looks)
            for (key, file) in [("card_switch", "/Applications/Safari.app"), ("card_picker", "/Applications/Safari.app"), ("card_folder", "/Library"), ("card_done", nil), ("card_next", nil)] {
                let title = Shell.say(key == "card_next" ? "card_done" : key, "Orisumi"), note = Shell.say("\(key)_note")
                render(CardView(face: CardFace(file: file.map { URL(fileURLWithPath: $0) }, title: title, note: note, spare: key == "card_switch" || key == "card_picker"), dragging: { _ in }, close: {}),
                       name: "\(name)-\(key)", size: NSSize(width: 520, height: 136), appearances: looks)
            }
            try capture()
        }
    }

    /// Renders `today.json` saved from a real store (`orisumi capture today`), when ORISUMI_SNAPSHOT_DATA names its directory.
    func testRealData() throws {
        guard let path = ProcessInfo.processInfo.environment["ORISUMI_SNAPSHOT_DATA"] else {
            throw XCTSkip("Set ORISUMI_SNAPSHOT_DATA to a directory with today.json.")
        }
        Shell.language = 0
        let today = try decode(Data(contentsOf: URL(fileURLWithPath: path, isDirectory: true).appendingPathComponent("today.json")))
        render(window(today), name: "real-all")
        for source in today.collectors { render(window(today, open: source.name), name: "real-\(source.name)", appearances: [.darkAqua]) }
        try capture()
    }

    private func window(_ today: Today, open: String? = nil) -> AppWindow { AppWindow(model: .preview(today), startsInMenuBar: false, open: open) }

    private static func stop(_ source: inout [String: Any], at time: Int64) {
        source["stopped_utc_ms"] = time; source["since_utc_ms"] = NSNull()
        source["runs"] = (source["runs"] as! [[Int64]]).filter { $0[0] < time }.map { [$0[0], min($0[1], time)] }
    }

    /// The browser stopped answering two hours ago and the keyboard's permission is gone.
    private static func wrong(_ source: inout [String: Any], _ now: Int64) {
        if source["name"] as? String == "browser" {
            stop(&source, at: now - 128 * 60_000); source["health"] = "attention"; source["state"] = "not_running"
        } else if source["name"] as? String == "macos" {
            source["health"] = "attention"; source["state"] = "channel_down"; source["channel"] = "input"
            source["channels"] = (source["channels"] as! [[String: Any]]).map { channel in
                guard channel["scope"] as? String == "input" else { return channel }
                return channel.merging(["down": "permission_denied", "on": Array((channel["on"] as! [[Int64]]).dropLast()),
                                        "off": [["start": (channel["on"] as! [[Int64]]).last![0], "end": now, "reason": "permission_denied"]]]) { $1 }
            }
        }
    }

    func testMenuBarIcon() throws {
        let icon = try XCTUnwrap(NSImage(contentsOf: packageRoot.appendingPathComponent("Icon/AppIcon.png")))
        for appearance in [NSAppearance.Name.aqua, .darkAqua] {
            let images = [false, true].flatMap { dev in
                [Health.ok, .attention, .stopped].map { MenuBarIcon.render(icon, health: $0, dev: dev) }
            }
            let strip = NSImage(size: NSSize(width: 64 * images.count + 8, height: 30), flipped: false) { bounds in
                (appearance == .aqua ? NSColor(white: 0.93, alpha: 1) : NSColor(white: 0.16, alpha: 1)).setFill()
                bounds.fill()
                for (index, image) in images.enumerated() {
                    image.draw(in: NSRect(x: 8 + CGFloat(index) * 64, y: 6, width: image.size.width, height: 18))
                }
                return true
            }
            try write(strip, scale: 4, name: "menubar-\(appearance == .aqua ? "light" : "dark")")
        }
    }

    func testDevIcon() throws {
        let icon = try XCTUnwrap(NSImage(contentsOf: packageRoot.appendingPathComponent("Icon/AppIcon.png")))
        let png = try XCTUnwrap(DevBadge.icon(from: icon, pixels: 1024).representation(using: .png, properties: [:]))
        try png.write(to: directory.appendingPathComponent("dev-icon.png"))
    }

    // MARK: - Helpers

    private var packageRoot: URL {
        URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
    }

    /// The fixture, a real day, changed into another state.
    private func example(headline: (health: String, code: String, count: Int) = ("ok", "all_on", 7), loaded: Bool = true,
                         _ change: (inout [String: Any], Int64) -> Void) throws -> Today {
        let url = try XCTUnwrap(Bundle.module.url(forResource: "today", withExtension: "json", subdirectory: "Fixtures"))
        var json = try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as! [String: Any]
        let now = (json["generated_at_utc_ms"] as! NSNumber).int64Value
        (json["health"], json["headline"], json["headline_count"], json["loaded"]) = (headline.health, headline.code, headline.count, loaded)
        json["collectors"] = (json["collectors"] as! [[String: Any]]).map { source in var source = source; change(&source, now); return source }
        if !loaded {
            json["breaks"] = (json["breaks"] as! Int) + 1
            (json["broken_ms"], json["recorded_ms"]) = ((json["broken_ms"] as! Int) + 130 * 60_000, (json["recorded_ms"] as! Int) - 130 * 60_000)
        }
        return try decode(JSONSerialization.data(withJSONObject: json))
    }

    private func decode(_ data: Data) throws -> Today {
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        return try decoder.decode(Today.self, from: data)
    }

    /// Opens a window; `capture` takes them all once they have settled. Words are looked up while drawing, so a
    /// language is captured before the next is set.
    private func render<V: View>(_ view: V, name: String, size: NSSize = NSSize(width: 940, height: 640),
                                 appearances: [NSAppearance.Name] = [.aqua, .darkAqua]) {
        for appearance in appearances {
            let window = NSWindow(contentRect: NSRect(origin: .zero, size: size),
                                  styleMask: [.titled, .closable, .resizable, .fullSizeContentView],
                                  backing: .buffered, defer: false)
            window.isReleasedWhenClosed = false
            window.appearance = NSAppearance(named: appearance)
            window.titlebarAppearsTransparent = true
            window.titleVisibility = .hidden
            window.contentView = NSHostingView(rootView: view)
            window.setFrame(NSRect(origin: .zero, size: size), display: true)
            window.orderFrontRegardless()
            waiting.append((window, "\(name)-\(appearance == .aqua ? "light" : "dark").png"))
        }
    }

    private func capture() throws {
        for _ in 0..<50 { RunLoop.main.run(until: .now.addingTimeInterval(0.05)) }
        for (window, file) in waiting {
            let image = try XCTUnwrap(windowImage(window))
            let data = try XCTUnwrap(NSBitmapImageRep(cgImage: image).representation(using: .png, properties: [:]))
            try data.write(to: directory.appendingPathComponent(file))
            window.close()
        }
        waiting = []
    }

    /// A process may read its own windows without Screen Recording permission. The function is
    /// obsoleted in the macOS 15 SDK but still exported, so it is looked up at run time.
    private func windowImage(_ window: NSWindow) -> CGImage? {
        typealias Create = @convention(c) (CGRect, UInt32, UInt32, UInt32) -> Unmanaged<CGImage>?
        guard let symbol = dlsym(UnsafeMutableRawPointer(bitPattern: -2), "CGWindowListCreateImage") else { return nil }
        let create = unsafeBitCast(symbol, to: Create.self)
        let options = CGWindowImageOption([.boundsIgnoreFraming, .bestResolution])
        return create(.null, CGWindowListOption.optionIncludingWindow.rawValue, UInt32(window.windowNumber),
                      options.rawValue)?.takeRetainedValue()
    }

    private func write(_ image: NSImage, scale: CGFloat, name: String) throws {
        let size = NSSize(width: image.size.width * scale, height: image.size.height * scale)
        let bitmap = try XCTUnwrap(NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(size.width), pixelsHigh: Int(size.height),
                                                    bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                                    colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0))
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
        NSGraphicsContext.current?.imageInterpolation = .none
        image.draw(in: NSRect(origin: .zero, size: size))
        NSGraphicsContext.restoreGraphicsState()
        try XCTUnwrap(bitmap.representation(using: .png, properties: [:]))
            .write(to: directory.appendingPathComponent("\(name).png"))
    }
}
