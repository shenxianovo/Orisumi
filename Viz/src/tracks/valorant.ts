// Matches, put together from what the client wrote down in the course of each.
import { duration } from "../data"
import { track, words, type Rec } from "./track"

export type Match = { result?: string; rounds: { n: number; end: number }[] } // counted from one

// The names of the Chinese client. The log has those the maps, modes and agents were made under.
const names = (text: string) => new Map(text.trim().split(/\s+/).map((p) => p.split(":") as [string, string]))
const maps = names("abilitydraft:异变轮战 ascent:亚海悬城 bonsai:霓虹町 canyon:裂变峡谷 duality:源工重镇 foxtrot:微风岛屿 infinity:幽邃地窟 jam:莲华古城 juliett:日落之城 pitt:深海明珠 plummet:天枢云阙 port:森寒冬港 rook:盐海矿镇 triad:隐世修所 skirmish_a:斗牛1 skirmish_b:斗牛2 skirmish_c:斗牛3 skirmish_d:斗牛4 skirmish_e:斗牛5 hurm_alley:商街 hurm_bowl:古城 hurm_helix:渔市 hurm_hightide:乱次元 hurm_yard:小镇 range:靶场 rangev2:靶场")
const modes = names("bomb:标准 gungameteams:武装升级 skirmish:斗牛 abilitydraftarena:异变轮战 deathmatch:乱斗 hurm:团队乱斗 quickbomb:爆能快攻 swiftplay:极速 oneforall:克隆 snowballfight:雪球大战 shootingrange:靶场")
const agents = names("aggrobot:盖可 bountyhunter:黑梦 breach:铁臂 cable:钢锁 cashew:钛狐 clay:雷兹 deadeye:尚勃勒 grenadier:K/O guide:斯凯 gumshoe:零 hunter:猎枭 iris:迷核 killjoy:奇乐 mage:海神 nox:维斯 pandemic:蝰蛇 paprika:遐思 phoenix:不死鸟 pine:禁灭 rift:星礈 sarge:炼狱 sequoia:壹决 smonk:暮蝶 sprinter:霓虹 stealth:夜露 terra:幻棱 thorne:贤者 vampire:芮娜 wraith:幽影 wushu:捷风 abilitydraftagent:")
const called = (list: Map<string, string>, name: string | null | undefined) => list.get(name?.toLowerCase() ?? "") ?? name ?? ""

const results: Record<string, string> = { win: "胜", loss: "负", draw: "平" }
const tints: Record<string, string> = { win: "#8fe3c4", loss: "#f0a79c" }

export type Game = {
  id: string; at: number; end: number; map: string | null; mode: string | null; agent: string | null
  result: string | null; rounds: Match["rounds"]
}

export function matchOf(game: Game): Rec<Match> {
  const { id, at, end, rounds } = game, result = game.result ?? undefined
  const map = called(maps, game.map), mode = called(modes, game.mode?.replace(/_?GameMode.*$/, ""))
  return {
    id, at, end, key: valorant.key, label: valorant.name,
    text: words(map, called(agents, game.agent)), note: words(results[result ?? ""], mode !== map && mode, duration(end - at)),
    more: { result, rounds },
  }
}

export const valorant = track<Match>({
  key: "valorant", name: "VALORANT", paint: "#8f2431", unit: "局",
  shape: { block: (r) => ({ tint: tints[r.more!.result ?? ""] ?? "#cfd4d9", names: [r.text, r.text.split("　").at(-1)!, results[r.more!.result ?? ""] ?? ""], cuts: r.more!.rounds.slice(0, -1).map((c) => c.end) }) },
  tally: (records) => words(...Object.entries(results).map(([key, name]) => { const n = records.filter((r) => r.more!.result === key).length; return n > 0 && `${n} ${name}` })),
  app: { name: /^valorant$/i, says: (r, ms) => { const round = r.more!.rounds.find((c) => c.end > ms); return words(r.text, round && `第 ${round.n} 回合`) } },
})
