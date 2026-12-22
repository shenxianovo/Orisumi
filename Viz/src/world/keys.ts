// Where every key is, by the codes each system gives it: virtual key codes on macOS, scan codes on Windows (256 more for an
// extended one). Both follow the place of the key and not what is written on it: next to the space bar is Command on one and
// Alt on the other. Until the middle of August 2026 Windows only told what is written on it. The buttons of a mouse come after
// the keys.
export type Key = { label: string; name: string; x: number; y: number; w: number; d: number } // in widths of a letter key, from the middle of the board
type Row = [label: string, width: number, mac: number[], windows: number[]][]
const e = 256
const letters = (text: string, mac: number[], from: number): Row => [...text].map((c, i) => [c, 1, [mac[i]], [from + i]])

const rows: Row[] = [
  [["Esc", 1, [53], [1]], ...[122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111].map((m, i): Row[number] => [`F${i + 1}`, 1, [m], [i < 10 ? 59 + i : 77 + i]]), ["Prt", 1, [105], [55 + e]], ["Ins", 1, [114], [82 + e]], ["Del", 1, [117], [83 + e]]],
  [["`", 1, [50], [41]], ["1", 1, [18, 83], [2, 79]], ["2", 1, [19, 84], [3, 80]], ["3", 1, [20, 85], [4, 81]], ["4", 1, [21, 86], [5, 75]], ["5", 1, [23, 87], [6, 76]], ["6", 1, [22, 88], [7, 77]], ["7", 1, [26, 89], [8, 71]], ["8", 1, [28, 91], [9, 72]], ["9", 1, [25, 92], [10, 73]], ["0", 1, [29, 82], [11, 82]], ["-", 1, [27, 78], [12, 74]], ["=", 1, [24, 81, 69], [13, 78]], ["Back", 2, [51], [14]], ["Home", 1, [115], [71 + e]]],
  [["Tab", 1.5, [48], [15]], ...letters("QWERTYUIOP[]", [12, 13, 14, 15, 17, 16, 32, 34, 31, 35, 33, 30], 16), ["\\", 1.5, [42], [43]], ["PgUp", 1, [116], [73 + e]]],
  [["Caps", 1.75, [57], [58]], ...letters("ASDFGHJKL;'", [0, 1, 2, 3, 5, 4, 38, 40, 37, 41, 39], 30), ["Enter", 2.25, [36, 76], [28, 28 + e]], ["PgDn", 1, [121], [81 + e]]],
  [["Shift", 2.25, [56], [42]], ...letters("ZXCVBNM", [6, 7, 8, 9, 11, 45, 46], 44), [",", 1, [43], [51]], [".", 1, [47, 65], [52, 83]], ["/", 1, [44, 75], [53, 53 + e]], ["Shift", 1.75, [60], [54]], ["↑", 1, [126], [72 + e]], ["End", 1, [119], [79 + e]]],
  [["Ctrl", 1.25, [59], [29]], ["Win", 1.25, [58], [91 + e]], ["Alt", 1.25, [55], [56]], ["", 6.25, [49], [57]], ["Alt", 1, [54], [56 + e]], ["Fn", 1, [61, 63], [92 + e]], ["Ctrl", 1, [62], [29 + e]], ["←", 1, [123], [75 + e]], ["↓", 1, [125], [80 + e]], ["→", 1, [124], [77 + e]]],
]

const names: Record<string, string> = { "": "空格", Win: "Win ⌥", Alt: "Alt ⌘", Back: "Backspace", Prt: "PrtSc", Caps: "Caps Lock" }
const low = 0.62 // the row of function keys
export const board = { w: 16, d: rows.length - 1 + low }
export const mouse = board.w / 2 + 2.35 // where it lies
const [mac, windows] = [new Map<number, number>(), new Map<number, number>()]
const onBoard = rows.flatMap((row, r) => {
  let x = -board.w / 2
  return row.map(([label, w, m, s]) => { const at = x + w / 2; x += w; return { label, name: names[label] ?? label, x: at, y: (r ? low + r - 0.5 : low / 2) - board.d / 2, w, d: r ? 1 : low, m, s } })
}).map(({ m, s, ...key }, i): Key => { for (const c of m) mac.set(c, i); for (const c of s) windows.set(c, i); return key })

const labels = onBoard.map((k) => k.label)
const written = new Map<number, number>([
  ...[..."0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"].map((c): [number, string] => [c.charCodeAt(0), c]), ...Array.from({ length: 12 }, (_, i): [number, string] => [112 + i, `F${i + 1}`]),
  ...([[8, "Back"], [9, "Tab"], [13, "Enter"], [20, "Caps"], [27, "Esc"], [32, ""], [33, "PgUp"], [34, "PgDn"], [35, "End"], [36, "Home"], [37, "←"], [38, "↑"], [39, "→"], [40, "↓"], [44, "Prt"], [45, "Ins"], [46, "Del"], [91, "Win"],
    [160, "Shift"], [162, "Ctrl"], [164, "Alt"], [186, ";"], [187, "="], [188, ","], [189, "-"], [190, "."], [191, "/"], [192, "`"], [219, "["], [220, "\\"], [221, "]"], [222, "'"], [243, "`"], [244, "`"]] as [number, string][]),
].map(([code, label]) => [code, labels.indexOf(label)]))
for (const [code, label] of [[161, "Shift"], [163, "Ctrl"], [165, "Alt"]] as const) written.set(code, labels.lastIndexOf(label))

export const button = onBoard.length // the first of the mouse
export const keys: Key[] = [...onBoard,
  { label: "", name: "左键", x: mouse - 0.68, y: -1.35, w: 1.3, d: 2.3 }, { label: "", name: "右键", x: mouse + 0.68, y: -1.35, w: 1.3, d: 2.3 }, { label: "", name: "中键", x: mouse, y: -1.35, w: 0.3, d: 1 }]

export type Code = { code?: number; scan_code?: number | null; is_extended?: number | null; button?: number }
// Some have none, like the ones for the volume, and the buttons at the side of a mouse.
export function keyOf(source: string, { button: b, code = -1, scan_code, is_extended }: Code): number | undefined {
  if (b !== undefined) return b < keys.length - button ? button + b : undefined
  return source === "macos" ? mac.get(code) : typeof scan_code === "number" ? windows.get(scan_code + (is_extended ? e : 0)) : written.get(code)
}
