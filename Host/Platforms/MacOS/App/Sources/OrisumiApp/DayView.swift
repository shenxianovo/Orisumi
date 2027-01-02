import AppKit
import SwiftUI

/// The whole window: on the left what is going on and what to do about it, on the right the day so far as boxes on a
/// floor, one row per source. A row opens into its channels. While something is left to set up, the left side asks for it
/// and the floor shows what is connected.
struct DayView: View {
    let today: Today
    let guide: Guide?
    let lacksAccess: Bool
    let mayInstall: Bool
    @Binding var open: String?
    let busy: Bool
    let start: () -> Void
    let stop: () -> Void
    let help: (Guide.Step) -> Void
    let later: () -> Void

    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var still
    @State private var tip: DayLayout.Tip?
    @State private var over: String?
    /// How far the day has run in since the window opened.
    @State private var shown: CGFloat = 0

    private static let yard = EdgeInsets(top: 86, leading: 274, bottom: 26, trailing: 30)
    private static let left: CGFloat = 206
    private static let move = Animation.timingCurve(0.2, 0.7, 0.1, 1, duration: 0.34)

    private var side: Look.Side { Shell.look.side(scheme) }
    private var picked: Source? { today.collectors.first { $0.name == open } }

    var body: some View {
        GeometryReader { window in
            let size = CGSize(width: window.size.width - Self.yard.leading - Self.yard.trailing, height: window.size.height - Self.yard.top - Self.yard.bottom)
            let layout = DayLayout(guide?.board(today) ?? today, size: size, open: guide == nil ? open : nil)
            ZStack(alignment: .topLeading) {
                Floor(side: side)
                Group {
                    if let guide { setUp(guide) } else if let picked { detail(picked, layout) } else { overview }
                }
                .transition(still ? .identity : .asymmetric(insertion: .offset(x: -20).combined(with: .opacity), removal: .identity))
                footer.frame(width: Self.left, alignment: .leading).frame(maxHeight: .infinity, alignment: .bottom)
                    .padding(.leading, 32).padding(.bottom, 26)
                rows(layout).frame(width: size.width, height: size.height, alignment: .topLeading)
                    .offset(x: Self.yard.leading, y: Self.yard.top)
                // A canvas this size costs 10 MB, so it is there only while something is pointed at.
                if let tip { TipView(tip: tip, origin: CGPoint(x: Self.yard.leading, y: Self.yard.top), side: side) }
            }
        }
        .font(Shell.plain(13))
        .foregroundStyle(side.ink.color)
        .background {
            // The window has no other default for Escape.
            Button("") { pick(nil) }.keyboardShortcut(.cancelAction).disabled(open == nil).opacity(0).accessibilityHidden(true)
        }
        .onChange(of: picked == nil) { _, gone in if gone { open = nil } }
        .onAppear { if still { shown = 1 } else { withAnimation(.timingCurve(0.2, 0.7, 0.1, 1, duration: 0.7)) { shown = 1 } } }
    }

    private func pick(_ source: String?) {
        tip = nil
        withAnimation(still ? nil : Self.move) { open = source == open ? nil : source }
    }

    // MARK: - Rows

    private func rows(_ layout: DayLayout) -> some View {
        ZStack(alignment: .topLeading) {
            if guide == nil { Hours(layout: layout, side: side).frame(width: layout.size.width, height: layout.size.height, alignment: .topLeading) }
            ForEach(layout.rows, id: \.source.id) { row in
                let dim = open != nil && !row.opened
                Button { pick(row.source.name) } label: {
                    Boxes(source: row.source, opened: row.opened, layout: layout, side: side, tall: row.tall, shown: shown,
                          strength: !dim ? 1 : over == row.source.name ? 0.75 : 0.3)
                }
                .buttonStyle(.plain)
                .accessibilityLabel(row.source.title)
                .accessibilityValue(row.source.words)
                .accessibilityAddTraits(row.opened ? .isSelected : [])
                .offset(y: row.track)
                .zIndex(row.opened ? 1 : 0)
                if row.opened || row.source.name == guide?.source {
                    Brackets(side: side).frame(width: layout.size.width + 18, height: row.tall + 26).offset(x: -9, y: row.track - 18)
                        .allowsHitTesting(false).transition(.opacity)
                }
            }
            if let row = layout.rows.first, row.opened {
                Lanes(paint: Shell.look.paint(row.source.name), layout: layout, side: side)
                    .frame(width: layout.size.width, height: layout.size.height)
                    .id(row.source.name)
                    .transition(still ? .identity : .asymmetric(insertion: .opacity.animation(.easeOut(duration: 0.26).delay(0.16)), removal: .identity))
            }
            if guide == nil { Now(time: layout.now).frame(height: layout.size.height - 22 + 20).offset(x: layout.x(layout.now) - 1, y: -20).zIndex(2) }
        }
        .allowsHitTesting(guide == nil)
        .contentShape(Rectangle())
        .onContinuousHover { phase in
            switch phase {
            case .active(let point) where guide == nil:
                tip = layout.tip(at: point)
                over = layout.row(at: point)?.source.name
            default: (tip, over) = (nil, nil)
            }
        }
    }

    // MARK: - Left

    private var overview: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text("\(today.collectors.filter { $0.health == .ok }.count)").font(Shell.wide(76)).tracking(-1.5)
                Text("/\(today.collectors.count)").font(Shell.wide(26)).foregroundStyle(side.muted.color)
            }
            .frame(height: 68).offset(x: -3)
            .accessibilityHidden(true)
            Text(today.sentence).font(Shell.plain(17, 700)).padding(.top, 8).padding(.bottom, 22)
            let recorded = Shell.span(today.recordedMs), broken = Shell.span(today.brokenMs)
            Grid(alignment: .leading, horizontalSpacing: 10, verticalSpacing: 14) {
                GridRow {
                    figure("recorded", recorded.number, recorded.unit)
                    figure("failures", "\(today.readFailures)", Shell.say("times"))
                }
                GridRow {
                    figure("breaks", of: Shell.source("macos"), "\(today.breaks)", Shell.say("times"))
                    figure("broken", broken.number, broken.unit)
                }
            }
            let wrong = today.sources.filter { $0.health == .attention }.prefix(3)
            VStack(alignment: .leading, spacing: 8) {
                ForEach(wrong) { source in
                    note(source.downSince ?? source.stoppedUtcMs ?? source.sinceUtcMs, source.title) { Plate(text: source.words, side: side, size: 12) }
                }
                if !wrong.isEmpty && !today.issues.isEmpty {
                    Text(Shell.say("earlier")).font(Shell.plain(12)).foregroundStyle(side.muted.color).padding(.top, 8)
                }
                issues(today.issues, limit: wrong.isEmpty ? 3 : 4 - wrong.count) { Shell.source($0.source ?? "") }
            }
            .padding(.top, 22)
        }
        .frame(width: Self.left, alignment: .leading)
        .padding(.leading, 32).padding(.top, 60)
    }

    /// The one thing to do next.
    private func setUp(_ guide: Guide) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text("\(guide.number)").font(Shell.wide(76)).tracking(-1.5)
                Text("/\(guide.steps.count)").font(Shell.wide(26)).foregroundStyle(side.muted.color)
            }
            .frame(height: 68).offset(x: -3)
            .accessibilityElement(children: .combine)
            let words = words(guide)
            Text(words.title).font(Shell.plain(20, 700)).padding(.top, 10)
            Text(words.note).foregroundStyle(side.muted.color).lineSpacing(4).padding(.top, 10)
            HStack(spacing: 8) {
                switch guide.step {
                case .access, .browser:
                    Button(Shell.say(guide.step == .access ? "guide_open" : "guide_install")) { guide.step.map(help) }.buttonStyle(PlateStyle(side: side, first: true))
                    Button(Shell.say("guide_later"), action: later).buttonStyle(LinkStyle(side: side))
                default: Button(Shell.say(busy ? "starting" : "start"), action: start).buttonStyle(PlateStyle(side: side, first: true)).disabled(busy)
                }
            }
            .padding(.top, 20)
        }
        .fixedSize(horizontal: false, vertical: true)
        .frame(width: Self.left, alignment: .leading)
        .padding(.leading, 32).padding(.top, 60)
    }

    private func words(_ guide: Guide) -> (title: String, note: String) {
        switch guide.step {
        case .access: (Shell.say("guide_access"), Shell.say("guide_access_note"))
        case .browser where guide.elsewhere: (Shell.say("guide_elsewhere"), Shell.say("guide_elsewhere_note"))
        case .browser: (Shell.say("guide_browser"), Shell.say("guide_browser_note"))
        default: (Shell.say("guide_start"), Shell.say("guide_start_note"))
        }
    }

    private func figure(_ name: String, of source: String = "", _ number: String, _ unit: String) -> some View {
        VStack(alignment: .leading, spacing: 1) {
            Text(Shell.say(name, source)).font(Shell.plain(12)).foregroundStyle(side.muted.color)
            HStack(alignment: .firstTextBaseline, spacing: 3) {
                Text(number).font(Shell.wide(23)).tracking(-0.46)
                Text(unit).font(Shell.plain(12)).foregroundStyle(side.muted.color)
            }
        }
        .frame(width: (Self.left - 10) / 2, alignment: .leading)
        .accessibilityElement(children: .combine)
    }

    private func issues(_ all: [Issue], limit: Int, name: @escaping (Issue) -> String) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            ForEach(Array(all.prefix(limit).enumerated()), id: \.offset) { _, issue in
                let name = name(issue), what = (Shell.detail(issue.detail) ?? Shell.code(issue.code)) + (issue.count > 1 ? " ×\(issue.count)" : "")
                note(issue.atUtcMs, name.isEmpty ? what : name) { if !name.isEmpty { Text(what).foregroundStyle(side.muted.color).lineLimit(1) } }
            }
        }
    }

    /// When, what it is about, and under that what happened.
    private func note(_ time: Int64?, _ title: String, @ViewBuilder what: () -> some View) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 4) {
            Text(time.map(Shell.clock) ?? "").foregroundStyle(side.muted.color).frame(width: 38, alignment: .leading)
            VStack(alignment: .leading, spacing: 1) {
                Text(title).font(Shell.plain(12, 600)).lineLimit(1)
                what()
            }
        }
        .font(Shell.plain(12))
        .accessibilityElement(children: .combine)
    }

    @ViewBuilder
    private func detail(_ source: Source, _ layout: DayLayout) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            Button("‹ \(Shell.say("all_sources"))") { pick(nil) }.buttonStyle(LinkStyle(side: side)).offset(x: -6)
            HStack(spacing: 9) {
                Rectangle().fill(Shell.look.paint(source.name).color).frame(width: 14, height: 14).border(side.edge.color)
                Text(source.title).font(Shell.wide(source.title.count > 9 ? 24 : 32)).tracking(-0.6).lineLimit(1).minimumScaleFactor(0.6)
            }
            .frame(height: 36).padding(.top, 6)
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 6) { doing(source) }
                VStack(alignment: .leading, spacing: 5) { doing(source) }
            }
            .padding(.top, 6)
        }
        .frame(width: Self.left, alignment: .leading)
        .padding(.leading, 32).padding(.top, 48)
        ForEach(Array(layout.lanes.enumerated()), id: \.offset) { _, lane in
            HStack(spacing: 0) {
                Text(lane.channel.title).foregroundStyle(lane.channel.down == nil ? side.muted.color : side.ink.color).lineLimit(1)
                Spacer(minLength: 4)
                if let down = lane.channel.down { Plate(text: Shell.detail(down) ?? Shell.code("unavailable"), side: side, size: 11) }
                else if lane.channel.on.isEmpty { Text(Shell.say("reads", lane.channel.readCount.formatted(.number.locale(Locale(identifier: "en"))))).fixedSize() }
            }
            .font(Shell.plain(12))
            .accessibilityElement(children: .combine)
            .frame(width: Self.left, height: layout.laneStep)
            .offset(x: 32, y: Self.yard.top + lane.top + (DayLayout.laneTall - layout.laneStep) / 2)
        }
        // Under the channels, as many as there is room for above the buttons.
        let top = Self.yard.top + (layout.lanes.last.map { $0.top + layout.laneStep + 12 } ?? 88)
        let room = Self.yard.top + layout.size.height - 70 - top
        issues(source.issues, limit: max(0, min(3, Int(room / 38)))) { $0.scope.map(Shell.channel) ?? "" }
            .frame(width: Self.left, alignment: .leading)
            .offset(x: 32, y: top)
    }

    @ViewBuilder
    private func doing(_ source: Source) -> some View {
        if source.health == .attention { Plate(text: source.words, side: side) } else { Text(source.words).font(Shell.plain(13, 600)) }
        Text(Shell.say("since", Shell.clock(source.downSince ?? source.sinceUtcMs ?? source.stoppedUtcMs ?? 0)))
            .foregroundStyle(side.muted.color)
    }

    private var footer: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                if guide != nil {
                } else if let picked {
                    let logs = logs(picked.name), data = store("facts/\(picked.name)")
                    Button(Shell.say("log")) { logs.forEach { NSWorkspace.shared.open($0) } }.buttonStyle(PlateStyle(side: side)).disabled(logs.isEmpty)
                    if mayInstall, picked.name == "browser", !picked.seen || today.extension?.refused == true {
                        Button(Shell.say("guide_install")) { help(.browser) }.buttonStyle(PlateStyle(side: side, first: true))
                    } else {
                        Button(Shell.say("data")) { NSWorkspace.shared.open(data) }.buttonStyle(PlateStyle(side: side))
                            .disabled(!FileManager.default.fileExists(atPath: data.path))
                    }
                } else {
                    if lacksAccess { Button(Shell.say("guide_open")) { help(.access) }.buttonStyle(PlateStyle(side: side, first: true)) }
                    else if today.health != .ok { Button(Shell.say(today.loaded ? "restart" : "start"), action: start).buttonStyle(PlateStyle(side: side, first: true)) }
                    if today.loaded { Button(Shell.say("stop"), action: stop).buttonStyle(PlateStyle(side: side)) }
                }
            }
            .disabled(busy)
            HStack(spacing: 6) {
                if DevBadge.isDevBuild { Plate(text: "DEV", side: side, size: 10) }
                Text(today.version).font(Shell.plain(11)).foregroundStyle(side.muted.color).textSelection(.enabled)
            }
        }
    }

    private func store(_ path: String) -> URL { URL(fileURLWithPath: today.store, isDirectory: true).appendingPathComponent(path) }

    /// Both logs exist from the first start, so one of them is often empty; only those with output open.
    private func logs(_ source: String) -> [URL] {
        ["err", "out"].map { store("logs/\(source).\($0).log") }
            .filter { ((try? FileManager.default.attributesOfItem(atPath: $0.path)[.size]) as? Int ?? 0) > 0 }
    }
}

// MARK: - The floor and what stands on it

/// Dots on a floor that gets darker towards the viewer. A gradient and a tile, which take no bitmap of the window's size.
struct Floor: View {
    let side: Look.Side

    var body: some View {
        LinearGradient(stops: [.init(color: side.far.color, location: 0), .init(color: side.near.color, location: 0.7)],
                       startPoint: UnitPoint(x: 0.32, y: 0), endPoint: UnitPoint(x: 0.68, y: 1))
            .overlay { Image(nsImage: Self.tile(side.speck)).resizable(resizingMode: .tile) }
            .accessibilityHidden(true)
    }

    private static func tile(_ paint: Paint) -> NSImage {
        NSImage(size: NSSize(width: 22, height: 22), flipped: true) { _ in
            NSColor(paint.color).setFill()
            NSBezierPath(ovalIn: NSRect(x: 10, y: 10, width: 2, height: 2)).fill()
            return true
        }
    }
}

private struct Hours: View {
    let layout: DayLayout
    let side: Look.Side

    var body: some View {
        ZStack(alignment: .topLeading) {
            ForEach(Array(layout.day.hours.enumerated()), id: \.offset) { index, time in
                let x = layout.x(time), align: Alignment = index == 0 ? .bottomLeading : index == 8 ? .bottomTrailing : .bottom
                Rectangle().fill(side.line.color.opacity(0.5)).frame(width: 1, height: layout.size.height - 22)
                    .offset(x: min(x, layout.size.width - 1))
                Text(String(format: "%02d", index * 3)).font(Shell.wide(12)).foregroundStyle(side.muted.color).fixedSize()
                    .frame(width: 0, height: layout.size.height, alignment: align).offset(x: x)
            }
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}

/// A source's day on its belt: a box for each stretch it captured, seen from the front with its top and right side
/// showing, hatching where it broke off, and its name on the longest box. A box ends, side and all, where its stretch
/// ends, so gaps stay open and nothing reaches past the present.
private struct Boxes: View, Animatable {
    let source: Source
    let opened: Bool
    let layout: DayLayout
    let side: Look.Side
    var tall: CGFloat
    var shown: CGFloat
    /// Below 1 the boxes step back behind the opened source; the name stays readable.
    var strength: CGFloat

    var animatableData: AnimatablePair<CGFloat, AnimatablePair<CGFloat, CGFloat>> {
        get { AnimatablePair(tall, AnimatablePair(shown, strength)) }
        set { (tall, shown, strength) = (newValue.first, newValue.second.first, newValue.second.second) }
    }

    /// Room around the belt for the boxes' tops and sides.
    private static let around: CGFloat = 20

    var body: some View {
        Canvas { context, size in
            var g = context
            g.translateBy(x: Self.around, y: Self.around)
            let width = layout.size.width, paint = Shell.look.paint(source.name)
            let belt = CGRect(x: 0, y: 0, width: width, height: tall)
            g.fill(Path(belt), with: .color(side.belt.color))
            g.fill(Path(CGRect(x: 0, y: tall, width: width, height: 1)), with: .color(side.line.color))
            var moving = g
            if shown < 1 { moving.clip(to: Path(CGRect(x: -Self.around, y: -Self.around, width: (width + 2 * Self.around) * shown, height: tall + 2 * Self.around))) }
            var boxes = moving
            boxes.opacity = strength
            draw(boxes, paint)
            label(moving, paint)
        }
        .frame(width: layout.size.width + 2 * Self.around, height: tall + 2 * Self.around)
        .padding(-Self.around)
        .contentShape(Rectangle())
    }

    private func draw(_ g: GraphicsContext, _ paint: Paint) {
        let deep = 9 + 8 * min(1, max(0, (tall - 20) / 15)), up = deep * 0.5
        let top = paint.mixed(.white, 0.24).color, end = paint.mixed(.shade, 0.3).color
        for run in source.runs {
            let (x, width) = layout.run(run), right = x + width, out = min(deep * 0.62, width * 0.45), front = right - out
            g.fill(polygon((x, 0), (x + out, -up), (right, -up), (front, 0)), with: .color(top))
            g.fill(polygon((front, 0), (right, -up), (right, tall - up), (front, tall)), with: .color(end))
            g.fill(Path(CGRect(x: x, y: 0, width: front - x, height: tall)), with: .color(paint.color))
            var dark = Path(), light = Path()
            for rib in stride(from: x + 8, to: front - 1, by: 10) {
                dark.addRect(CGRect(x: rib, y: 0, width: 1, height: tall))
                light.addRect(CGRect(x: rib + 1, y: 0, width: 1, height: tall))
            }
            if front - x > 5 { for edge in [x, front - 2] { dark.addRect(CGRect(x: edge, y: 0, width: 2, height: tall)) } }
            g.fill(dark, with: .color(.black.opacity(0.13)))
            g.fill(light, with: .color(.white.opacity(0.1)))
        }
        if let since = source.downSince {
            // The source runs, one of its channels doesn't: a hatched foot since then.
            let foot = CGRect(x: layout.x(since), y: tall * 0.8, width: max(4, layout.x(layout.now) - layout.x(since)), height: tall * 0.2)
            g.fill(Path(foot), with: .color(side.paper.color))
            hatch(g, foot, side.ink.color, step: 7)
        }
        if let (x, width) = layout.gone(source) {
            let area = CGRect(x: x, y: 0, width: width, height: tall)
            if source.health == .attention { hatch(g, area, side.ink.color, step: 8.5) }
            g.stroke(Path(area.insetBy(dx: 0.5, dy: 0.5)), with: .color(source.health == .attention ? side.ink.color : side.muted.color),
                     style: StrokeStyle(lineWidth: 1, dash: source.health == .attention ? [] : [4, 3]))
        }
    }

    /// The name, and right after it what is wrong: words beside the name don't pass for a time of the day. The opened
    /// source says it under its title.
    private func label(_ g: GraphicsContext, _ paint: Paint) {
        let size = 13 + 12 * min(1, max(0, (tall - 20) / 22)), room = layout.size.width
        let name = Text(source.title).font(Shell.wide(size)).tracking(-0.02 * size)
        let wide = g.resolve(name).measure(in: CGSize(width: room, height: 100)).width
        let words = source.health == .attention && !opened ? Text(source.words).font(Shell.plain(12, 600)) : nil
        let plate = words.map { g.resolve($0).measure(in: CGSize(width: room / 2, height: tall)) } ?? .zero
        let all = wide + (words == nil ? 0 : plate.width + 28)
        let (x, onBox) = layout.name(source, wide: wide, all: all)
        let ink = !onBox || strength < 0.6 ? side.ink : paint.bright ? Shell.look.inkOnPaint : .white
        if !onBox, source.health == .attention, let (from, _) = layout.gone(source), x + wide > from {
            // Lines through a name make it hard to read.
            g.fill(Path(CGRect(x: x - 6, y: tall / 2 - size * 0.7, width: wide + 12, height: size * 1.4)), with: .color(side.paper.color))
        }
        g.draw(name.foregroundStyle(ink.color), at: CGPoint(x: x, y: tall / 2), anchor: .leading)
        if let words {
            // At the right edge it is cut short; what is beside the day says it in full.
            let box = CGRect(x: x + wide + 12, y: (tall - plate.height - 4) / 2, width: min(plate.width + 16, max(40, room - x - wide - 18)), height: plate.height + 4)
            g.fill(Path(box), with: .color(ink.color))
            g.draw(words.foregroundStyle((ink.bright ? Shell.look.inkOnPaint : .white).color), in: box.insetBy(dx: 8, dy: 2))
        }
    }
}

/// The opened source's channels: when each could be read, each read as a tick, hatched where it couldn't.
private struct Lanes: View {
    let paint: Paint
    let layout: DayLayout
    let side: Look.Side

    var body: some View {
        Canvas { g, size in
            let color = paint.mixed(side.ink, 0.18).color, tall = DayLayout.laneTall
            for lane in layout.lanes {
                g.fill(Path(CGRect(x: 0, y: lane.top, width: size.width, height: tall)), with: .color(side.belt.color))
                for run in lane.channel.on {
                    let (x, width) = layout.run(run)
                    g.fill(Path(CGRect(x: x, y: lane.top, width: width, height: tall)), with: .color(color))
                }
                if lane.channel.on.isEmpty {
                    var ticks = Path()
                    for read in lane.channel.reads { ticks.addRect(CGRect(x: layout.x(read), y: lane.top, width: 1, height: tall)) }
                    g.fill(ticks, with: .color(color.opacity(0.8)))
                }
                for gap in lane.channel.off {
                    let area = CGRect(x: layout.x(gap.start), y: lane.top, width: max(2, layout.x(gap.end) - layout.x(gap.start)), height: tall)
                    g.fill(Path(area), with: .color(area.width < 5 ? side.ink.color : side.paper.color))
                    if area.width >= 5 {
                        hatch(g, area, side.ink.color, step: 7)
                        g.stroke(Path(area.insetBy(dx: 0.5, dy: 0.5)), with: .color(side.ink.color), lineWidth: 1)
                    }
                }
            }
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}

/// The present: a yellow line with the time on top.
private struct Now: View {
    let time: Int64

    var body: some View {
        Rectangle().fill(Shell.look.now.color).frame(width: 2)
            .overlay(alignment: .top) {
                Text(Shell.clock(time)).font(Shell.wide(13)).foregroundStyle(Shell.look.inkOnPaint.color).fixedSize()
                    .padding(.horizontal, 6).padding(.vertical, 1).background(Shell.look.now.color).offset(y: -2)
            }
            .allowsHitTesting(false)
            .accessibilityHidden(true)
    }
}

/// Four corners around what is chosen or pointed at.
private struct Brackets: View {
    let side: Look.Side
    var body: some View { Canvas { g, size in g.fill(corners(CGRect(origin: .zero, size: size)), with: .color(side.ink.color)) } }
}

/// What the pointer is on: corners around it, and a line to a label that keeps clear of it.
private struct TipView: View {
    let tip: DayLayout.Tip
    let origin: CGPoint
    let side: Look.Side

    var body: some View {
        Canvas { g, size in
            let area = tip.area.offsetBy(dx: origin.x, dy: origin.y).insetBy(dx: -5, dy: -5)
            g.fill(corners(area), with: .color(side.ink.color))
            var words = Text(tip.title).font(Shell.plain(13, 700)).foregroundStyle(side.paper.color)
            if !tip.more.isEmpty { words = words + Text("   \(tip.more)").font(Shell.plain(13)).foregroundStyle(side.paper.color.opacity(0.75)) }
            let label = g.resolve(words), text = label.measure(in: CGSize(width: 384, height: 100))
            let box = CGSize(width: text.width + 16, height: text.height + 6)
            // To the right of it and above, unless the window ends there.
            let right = area.maxX + 30 + box.width < size.width - 12, above = area.minY - box.height > 24
            let from = CGPoint(x: right ? area.maxX : area.minX, y: above ? area.minY : area.maxY)
            let to = CGPoint(x: from.x + (right ? 18 : -18), y: from.y + (above ? -18 : 18))
            let left = max(8, right ? to.x + 8 : to.x - 8 - box.width)
            var line = Path()
            line.addLines([from, to, CGPoint(x: right ? left : left + box.width, y: to.y)])
            g.stroke(line, with: .color(side.ink.color), lineWidth: 1.5)
            let plate = CGRect(x: left, y: above ? to.y - box.height + 13 : to.y - 13, width: box.width, height: box.height)
            g.fill(Path(plate), with: .color(side.ink.color))
            g.draw(label, in: plate.insetBy(dx: 8, dy: 3))
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}

// MARK: - Parts

/// Words on a filled plate: what is wrong, never decoration.
struct Plate: View {
    let text: String
    let side: Look.Side
    var size: CGFloat = 13

    var body: some View {
        Text(text).font(Shell.plain(size, 600)).foregroundStyle(side.paper.color).lineLimit(1).minimumScaleFactor(0.8)
            .padding(.horizontal, size < 13 ? 5 : 8).padding(.vertical, size < 13 ? 0 : 2).background(side.ink.color)
    }
}

struct PlateStyle: ButtonStyle {
    let side: Look.Side
    var first = false

    func makeBody(configuration: Configuration) -> some View { Face(style: self, configuration: configuration) }

    private struct Face: View {
        let style: PlateStyle
        let configuration: Configuration
        @Environment(\.isEnabled) private var enabled
        @State private var over = false

        var body: some View {
            let side = style.side, lit = over && enabled, now = Shell.look.now
            configuration.label.font(Shell.plain(13, 600)).fixedSize()
                .foregroundStyle(style.first && lit ? Shell.look.inkOnPaint.color : style.first || lit ? side.paper.color : side.ink.color)
                .padding(.horizontal, 12).padding(.vertical, 6)
                .background(style.first && lit ? now.color : style.first || lit ? side.ink.color : .clear)
                .border(style.first ? (lit ? now.color : side.ink.color) : side.edge.color)
                .contentShape(Rectangle())
                .opacity(!enabled ? 0.4 : configuration.isPressed ? 0.7 : 1)
                .onHover { over = $0 }
        }
    }
}

private struct LinkStyle: ButtonStyle {
    let side: Look.Side
    @State private var over = false

    func makeBody(configuration: Configuration) -> some View {
        configuration.label.foregroundStyle(over ? side.paper.color : side.muted.color).padding(.horizontal, 6).padding(.vertical, 2)
            .background(over ? side.ink.color : .clear).contentShape(Rectangle()).onHover { over = $0 }
    }
}

private func polygon(_ points: (CGFloat, CGFloat)...) -> Path {
    Path { path in
        path.addLines(points.map { CGPoint(x: $0.0, y: $0.1) })
        path.closeSubpath()
    }
}

private func corners(_ area: CGRect) -> Path {
    Path { path in
        for x in [area.minX, area.maxX - 12] { for y in [area.minY, area.maxY - 2] { path.addRect(CGRect(x: x, y: y, width: 12, height: 2)) } }
        for x in [area.minX, area.maxX - 2] { for y in [area.minY, area.maxY - 12] { path.addRect(CGRect(x: x, y: y, width: 2, height: 12)) } }
    }
}

/// Slanted lines across an area, `step` apart along its edge.
private func hatch(_ g: GraphicsContext, _ area: CGRect, _ color: Color, step: CGFloat) {
    var lines = Path()
    for x in stride(from: area.minX - area.height, to: area.maxX, by: step) {
        lines.move(to: CGPoint(x: x, y: area.maxY))
        lines.addLine(to: CGPoint(x: x + area.height, y: area.minY))
    }
    var inside = g
    inside.clip(to: Path(area))
    inside.stroke(lines, with: .color(color), lineWidth: 1.5)
}
