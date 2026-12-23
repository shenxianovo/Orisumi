// Matches, put together from what the client wrote down in the course of each.
import { clock, duration } from "../data"
import { track, words, type EventLine, type Rec } from "./track"

type Line = EventLine<{ match_id?: string | null; round?: number; map?: string | null; mode?: string | null; agent?: string | null; result?: "win" | "loss" | "draw" | null }>
type Match = { result?: string; rounds: { n: number; end: number }[] } // counted from one

// The names of the Chinese client. The log has those the maps, modes and agents were made under.
const names = (text: string) => new Map(text.trim().split(/\s+/).map((p) => p.split(":") as [string, string]))
const maps = names("abilitydraft:异变轮战 ascent:亚海悬城 bonsai:霓虹町 canyon:裂变峡谷 duality:源工重镇 foxtrot:微风岛屿 infinity:幽邃地窟 jam:莲华古城 juliett:日落之城 pitt:深海明珠 plummet:天枢云阙 port:森寒冬港 rook:盐海矿镇 triad:隐世修所 skirmish_a:斗牛1 skirmish_b:斗牛2 skirmish_c:斗牛3 skirmish_d:斗牛4 skirmish_e:斗牛5 hurm_alley:商街 hurm_bowl:古城 hurm_helix:渔市 hurm_hightide:乱次元 hurm_yard:小镇 range:靶场 rangev2:靶场")
const modes = names("bomb:标准 gungameteams:武装升级 skirmish:斗牛 abilitydraftarena:异变轮战 deathmatch:乱斗 hurm:团队乱斗 quickbomb:爆能快攻 swiftplay:极速 oneforall:克隆 snowballfight:雪球大战 shootingrange:靶场")
const agents = names("aggrobot:盖可 bountyhunter:黑梦 breach:铁臂 cable:钢锁 cashew:钛狐 clay:雷兹 deadeye:尚勃勒 grenadier:K/O guide:斯凯 gumshoe:零 hunter:猎枭 iris:迷核 killjoy:奇乐 mage:海神 nox:维斯 pandemic:蝰蛇 paprika:遐思 phoenix:不死鸟 pine:禁灭 rift:星礈 sarge:炼狱 sequoia:壹决 smonk:暮蝶 sprinter:霓虹 stealth:夜露 terra:幻棱 thorne:贤者 vampire:芮娜 wraith:幽影 wushu:捷风 abilitydraftagent:")
const called = (list: Map<string, string>, name: string | null | undefined) => list.get(name?.toLowerCase() ?? "") ?? name ?? ""

const results: Record<string, string> = { win: "胜", loss: "负", draw: "平" }
const tints: Record<string, string> = { win: "#8fe3c4", loss: "#f0a79c" }

function matchOf(id: string, lines: Line[]): Rec<Match>[] {
  const of = (kind: string) => lines.filter((l) => l.kind === kind)
  const [first] = of("game_entered"), [ended] = of("match_ended")
  if (!first) return [] // called off while the agents were being picked
  // One that was left and joined again is still the same.
  const at = Date.parse(first.at), end = Date.parse((ended ?? lines.at(-1)!).at)
  const played = of("round_ended").map((l) => ({ n: l.data!.round! + 1, end: Date.parse(l.at) }))
  // The last round mostly ends with the match and is not told by itself. A few seconds after one are none: a team gave up.
  const rounds = played.length && ended ? [...played.filter((r) => r.end < end - 30_000), { n: played.at(-1)!.n + Number(played.at(-1)!.end < end - 30_000), end }] : played
  const told = (what: "map" | "mode" | "agent") => lines.findLast((l) => l.data?.[what])?.data?.[what]
  const map = called(maps, told("map")), mode = called(modes, told("mode")?.replace(/_?GameMode.*$/, "")), won = ended?.data?.result ?? undefined
  const result = results[won ?? ""]
  return [{
    id: `match ${id}`, at, end, key: "valorant", label: "VALORANT",
    text: words(map, called(agents, told("agent"))), note: words(result, mode !== map && mode, duration(end - at)),
    more: { result: won, rounds: rounds.length > 1 ? rounds : [] },
  }]
}

export const valorant = track<Match>({
  key: "valorant", name: "VALORANT", unit: "局",
  shape: { block: (r) => ({ tint: tints[r.more!.result ?? ""] ?? "#cfd4d9", names: [r.text, r.text.split("　").at(-1)!, results[r.more!.result ?? ""] ?? ""], cuts: r.more!.rounds.slice(0, -1).map((c) => c.end) }) },
  reads: { valorant: ["game_entered", "map_loaded", "agent", "round_ended", "match_ended", "game_left"] },
  records: (lines: Line[]) => [...Map.groupBy(lines.filter((l) => l.data?.match_id), (l) => l.data!.match_id!)].flatMap(([id, list]) => matchOf(id, list)),
  tally: (records) => words(...Object.entries(results).map(([key, name]) => { const n = records.filter((r) => r.more!.result === key).length; return n > 0 && `${n} ${name}` })),
  More: Rounds,
  app: { name: /^valorant$/i, says: (r, ms) => { const round = r.more!.rounds.find((c) => c.end > ms); return words(r.text, round && `第 ${round.n} 回合`) } },
})

// How long each round took.
function Rounds({ record: { at, more } }: { record: Rec<Match> }) {
  const list = more!.rounds.map(({ n, end }, i) => ({ n, end, ms: end - (more!.rounds[i - 1]?.end ?? at) }))
  if (!list.length) return null
  const most = Math.max(...list.map((r) => r.ms))
  return (
    <div className="mt-1.5">
      <ul className="flex h-12 items-end gap-px border-b border-ink">
        {list.map(({ n, end, ms }) => <li key={n} title={`第 ${n} 回合　${Math.floor(ms / 60_000)}:${String(Math.floor(ms / 1000) % 60).padStart(2, "0")}　${clock(end)} 结束`} className="grow bg-ink hover:bg-you" style={{ height: `${(ms / most) * 100}%` }} />)}
      </ul>
      <p className="flex justify-between text-[11px] leading-5 text-muted"><span>{list[0].n}</span><span>{list.at(-1)!.n} 回合</span></p>
    </div>
  )
}
