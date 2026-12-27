package dev.orisumi

import android.content.Context
import android.content.res.Configuration
import android.graphics.Typeface
import dev.orisumi.ui.R
import java.time.Instant
import java.time.ZoneId
import java.time.ZonedDateTime
import java.util.Locale
import kotlin.math.max
import kotlin.math.roundToInt
import org.json.JSONObject

/** The words, paints and typeface the Mac, Windows and Android shells share (Host/Shell). */
internal object Shell {
    private lateinit var words: JSONObject
    private lateinit var languages: List<String>
    /** The capture worker names apps in it too. */
    @Volatile private var language = 0

    lateinit var look: Look
        private set
    /** Archivo at its widest and heaviest, for names and numbers. */
    lateinit var wide: Typeface
        private set
    lateinit var plain: Typeface
        private set
    lateinit var bold: Typeface
        private set

    val locale: Locale get() = Locale.forLanguageTag(languages[language])

    fun open(context: Context) {
        fun read(name: String) = JSONObject(context.assets.open("$name.json").use { it.readBytes().decodeToString() })
        // Archivo has no Chinese or Japanese. The system's typeface fills in, at the weight in [other].
        fun font(weight: Int, width: Int, other: Int = weight) = Typeface.Builder(context.assets, "Archivo.ttf")
            .setFontVariationSettings("'wght' $weight, 'wdth' $width").setWeight(other).setFallback("sans-serif").build()
        words = read("text")
        languages = words.getJSONArray("languages").let { all -> List(all.length(), all::getString) }
        look = Look.read(read("look"))
        wide = font(800, 125)
        plain = font(500, 100)
        // The system's typeface looks regular at 600.
        bold = font(600, 100, other = 700)
        follow(context)
    }

    fun follow(context: Context) {
        language = languages.indexOf(context.getString(R.string.language))
    }

    fun say(key: String, value: String = "") = word("ui", key, value)
    fun code(key: String) = word("code", key, "")
    fun phone(key: String, value: String = "") = word("phone", key, value)

    private fun word(group: String, key: String, value: String) =
        words.getJSONObject(group).getJSONArray(key).getString(language).replace("{}", value)

    // Times

    fun clock(time: Long) = time.atPhoneZone().let { String.format(Locale.ROOT, "%02d:%02d", it.hour, it.minute) }

    /** With the day where it isn't today. */
    fun moment(time: Long): String {
        val at = time.atPhoneZone()
        return if (at.toLocalDate() == ZonedDateTime.now().toLocalDate()) clock(time) else "${at.monthValue}.${at.dayOfMonth} ${clock(time)}"
    }

    /** "6.2" and "hours": the largest unit alone. */
    fun span(milliseconds: Long): Pair<String, String> {
        val minutes = milliseconds / 60_000.0
        return when {
            minutes >= 60 -> String.format(Locale.ROOT, "%.1f", minutes / 60) to say("hours")
            minutes >= 1 || milliseconds == 0L -> "${minutes.roundToInt()}" to say("minutes")
            else -> "${max(1, (minutes * 60).roundToInt())}" to say("seconds")
        }
    }

    fun count(number: Long): String = String.format(Locale.ROOT, "%,d", number)
}

internal fun Long.atPhoneZone(): ZonedDateTime = Instant.ofEpochMilli(this).atZone(ZoneId.systemDefault())

internal class Look(val dark: Side, val light: Side, val apps: List<Int>, val greys: List<Int>, val now: Int, val inkOnPaint: Int, val other: Int) {
    class Side(paints: Map<String, Int>) {
        val ink: Int by paints
        val paper: Int by paints
        val muted: Int by paints
        val far: Int by paints
        val near: Int by paints
        val speck: Int by paints
        val belt: Int by paints
        val line: Int by paints
        val edge: Int by paints
    }

    fun side(context: Context) =
        if (context.resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK == Configuration.UI_MODE_NIGHT_YES) dark else light

    companion object {
        fun read(json: JSONObject): Look {
            fun side(name: String) = json.getJSONObject(name).let { all -> Side(all.keys().asSequence().associateWith { paint(all.getString(it)) }) }
            fun paints(name: String) = json.getJSONArray(name).let { all -> List(all.length()) { paint(all.getString(it)) } }
            return Look(side("dark"), side("light"), paints("apps"), paints("greys"),
                paint(json.getString("now")), paint(json.getString("ink_on_paint")), paint(json.getString("other")))
        }
    }
}
