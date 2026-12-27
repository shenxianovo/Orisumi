import CoreGraphics

/// Where everything stands on the day's floor: one row per source on one time axis, and under the opened one its
/// channels. Free of views, so it can be tested.
struct DayLayout {
    struct Row { let source: Source; let top, box, tall: CGFloat; let opened: Bool; var track: CGFloat { top + box - tall } }
    struct Lane { let channel: Channel; let top: CGFloat }
    struct Tip: Equatable { let area: CGRect; let title: String; var more = "" }

    static let laneTall: CGFloat = 9
    /// Room under the rows for the hours.
    static let foot: CGFloat = 30
    private static let laneLimit = 13

    let size: CGSize
    let day: Day
    let now: Int64
    let rows: [Row]
    let lanes: [Lane]
    let laneStep: CGFloat

    init(_ today: Today, size: CGSize, open: String?) {
        self.size = size
        day = today.day
        now = today.generatedAtUtcMs
        let all = today.sources, room = size.height - Self.foot
        let picked = all.first { $0.name == open }
        let shown = Array((picked?.channels ?? []).prefix(Self.laneLimit))
        laneStep = shown.count > 9 ? 17 : 21
        let under = CGFloat(shown.count) * laneStep
        // Opened: its own row of 74, its channels, and the others in what is left.
        let step = picked == nil ? min(66, room / CGFloat(max(1, all.count))) : min(35, (room - 86 - under) / CGFloat(max(1, all.count - 1)))
        var y: CGFloat = 0, placed: [Row] = [], channels: [Lane] = []
        for source in (picked.map { [$0] } ?? []) + all.filter({ $0.name != picked?.name }) {
            let mine = source.name == picked?.name
            let row = Row(source: source, top: y, box: mine ? 74 : step, tall: mine ? 42 : picked == nil ? min(44, step - 17) : min(20, step - 8), opened: mine)
            placed.append(row)
            y += row.box
            if mine {
                let first = y + 14, apart = laneStep
                channels = shown.enumerated().map { Lane(channel: $1, top: first + CGFloat($0) * apart) }
                y += under + 12
            }
        }
        (rows, lanes) = (placed, channels)
    }

    func x(_ time: Int64) -> CGFloat { CGFloat(time - day.start) / CGFloat(day.end - day.start) * size.width }

    func run(_ run: [Int64]) -> (left: CGFloat, width: CGFloat) { (x(run[0]), max(1.5, x(run[1]) - x(run[0]) - 0.7)) }

    /// The stretch since a source stopped.
    func gone(_ source: Source) -> (left: CGFloat, width: CGFloat)? {
        source.stoppedUtcMs.map { (x($0) + 1.5, max(4, x(now) - x($0) - 1.5)) }
    }

    /// Where a row's name goes, `wide` by itself and `all` with what follows it: on the longest box, or else on the open
    /// belt after the last one or before the first.
    func name(_ source: Source, wide: CGFloat, all: CGFloat) -> (x: CGFloat, onBox: Bool) {
        guard let first = source.runs.first, let last = source.runs.last, let longest = source.runs.max(by: { $0[1] - $0[0] < $1[1] - $1[0] }).map(run) else { return (13, false) }
        if longest.width > wide + 36 { return (longest.left + 13, true) }
        let after = x(last[1]) + 22
        return (after + all + 6 > size.width && x(first[0]) > all + 28 ? 13 : min(after, size.width - all - 6), false)
    }

    /// The row a point is on, its box's top face included.
    func row(at point: CGPoint) -> Row? { rows.first { point.x >= 0 && point.x <= size.width && point.y >= $0.track - 8 && point.y <= $0.track + $0.tall } }

    func tip(at point: CGPoint) -> Tip? {
        if let row = row(at: point) {
            for run in row.source.runs.reversed() {
                let (left, width) = self.run(run)
                if point.x >= left - 1, point.x <= left + width + 1 {
                    return Tip(area: CGRect(x: left, y: row.track, width: width, height: row.tall), title: range(run[0], run[1]), more: Shell.spanText(run[1] - run[0]))
                }
            }
            if let (left, width) = gone(row.source), point.x >= left, point.x <= left + width {
                return Tip(area: CGRect(x: left, y: row.track, width: width, height: row.tall), title: range(row.source.stoppedUtcMs!, now), more: row.source.words)
            }
            return nil
        }
        guard let lane = lanes.first(where: { point.y >= $0.top - 3 && point.y <= $0.top + Self.laneTall + 3 }) else { return nil }
        let area = { (start: Int64, end: Int64) in CGRect(x: x(start), y: lane.top, width: max(3, x(end) - x(start)), height: Self.laneTall) }
        // A gap can be a pixel wide on top of what it interrupts; it answers first and a little further out.
        if let gap = lane.channel.off.first(where: { point.x >= x($0.start) - 2 && point.x <= x($0.end) + 2 }) {
            return Tip(area: area(gap.start, gap.end), title: "\(lane.channel.title)　\(range(gap.start, gap.end))", more: Shell.detail(gap.reason) ?? Shell.code("unavailable"))
        }
        if let on = lane.channel.on.first(where: { point.x >= x($0[0]) && point.x <= x($0[1]) }) {
            return Tip(area: area(on[0], on[1]), title: "\(lane.channel.title)　\(range(on[0], on[1]))", more: Shell.spanText(on[1] - on[0]))
        }
        return nil
    }

    private func range(_ start: Int64, _ end: Int64) -> String { "\(Shell.clock(start)) – \(end >= now ? Shell.say("now") : Shell.clock(end))" }
}
