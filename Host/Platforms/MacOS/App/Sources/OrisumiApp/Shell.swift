import AppKit
import CoreText
import SwiftUI

// The words, paints and typeface the Mac, Windows and Android shells share (Host/Shell).

struct Words: Decodable {
    let languages: [String]
    let source, channel, code, ui: [String: [String]]
}

struct Look: Decodable {
    struct Source: Decodable { let name: String; let paint: Paint }
    struct Side: Decodable { let ink, paper, muted, far, near, speck, belt, line, edge: Paint }

    let sources: [Source]
    let now, inkOnPaint, other: Paint
    let dark, light: Side

    func paint(_ source: String) -> Paint { sources.first { $0.name == source }?.paint ?? other }
    /// The order sources stand in: the computer first, then what the person works with.
    func order(_ source: String) -> Int { sources.firstIndex { $0.name == source } ?? sources.count }
    func side(_ scheme: ColorScheme) -> Side { scheme == .dark ? dark : light }
}

/// `#rrggbb` or `#rrggbbaa`.
struct Paint: Decodable, Equatable {
    let red, green, blue, alpha: Double

    init(from decoder: Decoder) throws {
        let text = try decoder.singleValueContainer().decode(String.self)
        guard let value = UInt32(text.dropFirst(), radix: 16), text.count == 7 || text.count == 9 else {
            throw DecodingError.dataCorrupted(.init(codingPath: decoder.codingPath, debugDescription: "Not a paint: \(text)"))
        }
        let all = text.count == 7 ? value << 8 | 0xff : value
        let part = { (shift: UInt32) in Double(all >> shift & 0xff) / 255 }
        (red, green, blue, alpha) = (part(24), part(16), part(8), part(0))
    }

    private init(_ red: Double, _ green: Double, _ blue: Double) { (self.red, self.green, self.blue, alpha) = (red, green, blue, 1) }
    static let white = Paint(1, 1, 1)
    /// What the far side of a box turns towards.
    static let shade = Paint(0x1a / 255, 0x1d / 255, 0x22 / 255)

    var color: Color { Color(.sRGB, red: red, green: green, blue: blue, opacity: alpha) }
    var bright: Bool { red * 0.3 + green * 0.59 + blue * 0.11 > 0.62 }

    func mixed(_ other: Paint, _ share: Double) -> Paint {
        Paint(red + (other.red - red) * share, green + (other.green - green) * share, blue + (other.blue - blue) * share)
    }
}

enum Shell {
    static let words: Words = read("text")
    static let look: Look = read("look")
    /// Which of the languages is shown: the first of the person's that there is, otherwise English.
    static var language = pick(Locale.preferredLanguages, from: words.languages)

    static func pick(_ preferred: [String], from languages: [String]) -> Int {
        for language in preferred {
            if let index = languages.firstIndex(where: { language == $0 || language.hasPrefix("\($0)-") }) { return index }
        }
        return languages.firstIndex(of: "en")!
    }

    /// Beside the program in the bundle; a debug build reads the checkout.
    static func file(_ name: String, _ type: String) -> URL {
        if let url = Bundle.main.url(forResource: name, withExtension: type) { return url }
        #if DEBUG
        return (0..<6).reduce(URL(fileURLWithPath: #filePath)) { url, _ in url.deletingLastPathComponent() }
            .appendingPathComponent("Shell/\(name).\(type)")
        #else
        fatalError("\(name).\(type) is missing from the app.")
        #endif
    }

    private static func read<Value: Decodable>(_ name: String) -> Value {
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        do { return try decoder.decode(Value.self, from: Data(contentsOf: file(name, "json"))) }
        catch { fatalError("\(name).json: \(error)") }
    }

    // MARK: - Words

    static func say(_ key: String, _ value: String = "") -> String { word(words.ui[key], key).replacingOccurrences(of: "{}", with: value) }
    static func source(_ name: String) -> String { word(words.source[name], name) }
    static func channel(_ scope: String) -> String { word(words.channel[scope], scope) }
    static func code(_ code: String) -> String { word(words.code[code], code) }

    /// A count in a sentence; only English says one differently.
    static func count(_ key: String, _ count: Int) -> String { say(count == 1 && words.ui["\(key)_one"] != nil ? "\(key)_one" : key, "\(count)") }

    /// A collector's detail is a code with words, or its own text. That text is Chinese or a system's error number:
    /// readers of Chinese get the sentence it opens with, the rest is in the log.
    static func detail(_ text: String?) -> String? {
        guard let text else { return nil }
        if words.code[text] != nil { return code(text) }
        guard words.languages[language] == "zh", text.unicodeScalars.contains(where: { (0x4e00...0x9fff).contains($0.value) }) else { return nil }
        return text.split(separator: "：").first.map(String.init)
    }

    private static func word(_ all: [String]?, _ key: String) -> String {
        if let all { return all[language] }
        // A code no one has worded yet, such as `some_new_code`.
        let plain = key.replacingOccurrences(of: "_", with: " ")
        return plain.prefix(1).uppercased() + plain.dropFirst()
    }

    // MARK: - Times

    static func clock(_ time: Int64) -> String {
        let parts = Calendar.current.dateComponents([.hour, .minute], from: Date(timeIntervalSince1970: Double(time) / 1000))
        return String(format: "%02d:%02d", parts.hour!, parts.minute!)
    }

    /// "19.7" and "hours": the largest unit alone.
    static func span(_ milliseconds: Int64) -> (number: String, unit: String) {
        let minutes = Double(milliseconds) / 60_000
        if minutes >= 60 { return (String(format: "%.1f", minutes / 60), say("hours")) }
        return minutes >= 1 || milliseconds == 0 ? ("\(Int(minutes.rounded()))", say("minutes")) : ("\(max(1, Int((minutes * 60).rounded())))", say("seconds"))
    }

    static func spanText(_ milliseconds: Int64) -> String { let (number, unit) = span(milliseconds); return "\(number) \(unit)" }

    // MARK: - Type

    /// Archivo at its widest and heaviest, for names and numbers.
    static func wide(_ size: CGFloat) -> Font { font(size, weight: 800, width: 125) }
    /// At 425 its strokes are about as thick as those of the Chinese and Japanese beside it.
    static func plain(_ size: CGFloat, _ weight: CGFloat = 425) -> Font { font(size, weight: weight, width: 100) }

    private static var fonts: [String: Font] = [:]
    private static let registered: Void = { CTFontManagerRegisterFontsForURL(file("Archivo", "ttf") as CFURL, .process, nil) }()

    private static func font(_ size: CGFloat, weight: CGFloat, width: CGFloat) -> Font {
        // Sizes in between show for a moment while a row opens; whole points look the same and stay few.
        let size = size.rounded(), key = "\(size)/\(weight)/\(width)/\(language)"
        if let font = fonts[key] { return font }
        _ = registered
        let axis = { (tag: String) in tag.utf8.reduce(0) { $0 << 8 | Int($1) } }
        // Archivo has no Chinese or Japanese; the same characters are drawn differently in the two.
        let chinese = weight > 600 ? "PingFangSC-Semibold" : weight > 500 ? "PingFangSC-Medium" : "PingFangSC-Regular"
        let japanese = weight > 600 ? "HiraginoSans-W7" : weight > 500 ? "HiraginoSans-W6" : "HiraginoSans-W4"
        let other = words.languages[language] == "ja" ? [japanese, chinese] : [chinese]
        let descriptor = CTFontDescriptorCreateWithAttributes([
            kCTFontNameAttribute: "Archivo-SemiBold",
            kCTFontVariationAttribute: [axis("wght"): weight, axis("wdth"): width],
            kCTFontCascadeListAttribute: other.map { CTFontDescriptorCreateWithNameAndSize($0 as CFString, size) },
            kCTFontFeatureSettingsAttribute: [[kCTFontOpenTypeFeatureTag: "tnum", kCTFontOpenTypeFeatureValue: 1]],
        ] as CFDictionary)
        let font = Font(CTFontCreateWithFontDescriptor(descriptor, size, nil))
        fonts[key] = font
        return font
    }
}
