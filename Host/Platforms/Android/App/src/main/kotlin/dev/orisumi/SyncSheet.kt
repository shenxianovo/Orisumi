package dev.orisumi

import android.app.Dialog
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.text.format.Formatter
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.ScrollView
import dev.orisumi.ui.R

/**
 * Sync is off until a peer is saved here. What a round is doing comes from the app, whoever started it.
 * The activity keeps one of these and reopens it, so what was typed survives leaving it.
 */
internal class SyncSheet(private val host: MainActivity) {
    private val app = host.application as Orisumi
    private val side = host.side

    /** What is stored, or null when it could not be read. */
    private var saved: String? = null
    private var loading = true
    private var saving = false
    /** One of the phone's words. */
    private var problem: String? = null
    private var stopping = false

    private val headline = host.text(size = 14f, face = Shell.bold)
    private val plate = host.plate()
    private val moment = host.text(size = 13f, paint = side.muted)
    private val progress = Progress(host)
    private val advice = host.text(size = 13f, paint = side.muted)
    private val records = Figure(host, Shell.phone("fig_records"))
    private val bytes = Figure(host, Shell.phone("fig_bytes"))
    private val speed = Figure(host, Shell.phone("fig_speed"))
    private val figures = host.figures(records, bytes, speed)
    private val round = host.column(
        host.row(headline, plate, moment.at(start = 8)),
        progress.at(width = MATCH_PARENT, height = host.dp(3), top = 12),
        advice.wide(top = 8),
        figures.wide(top = 16),
    )
    private val peers = EditText(host).apply {
        typeface = Shell.bold
        textSize = 16f
        setTextColor(side.ink)
        setSingleLine()
        inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
        imeOptions = EditorInfo.IME_ACTION_DONE
        importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
        background = host.pressable(side.belt, side.belt, side.edge)
        setPadding(host.dp(12), host.dp(12), host.dp(12), host.dp(12))
        contentDescription = Shell.phone("peers")
        addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(text: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(text: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(text: Editable?) {
                problem = null
                update()
            }
        })
    }
    private val wrong = host.plate()
    private val off = host.act(Shell.phone("turn_off")) { store("") {} }
    private val start = host.act(first = true) { if (app.progress == null) begin() }
    private val stop = host.act { halt() }

    private val dialog = Dialog(host, R.style.Sheet).apply {
        setContentView(ScrollView(host).apply {
            addView(host.column(
                host.text(Shell.phone("sync"), 26f, face = Shell.wide, fixed = true).apply { isAccessibilityHeading = true },
                round.wide(top = 18),
                host.text(Shell.phone("peers"), 12f, side.muted).wide(top = 24),
                peers.wide(top = 6),
                wrong.at(top = 8),
                host.text(Shell.phone("peers_note"), 12f, side.muted).apply { setLineSpacing(0f, 1.25f) }.wide(top = 10),
                host.row(off, View(host).at(width = 0, height = 1, weight = 1f), start, stop).wide(top = 20),
            ).apply { setPadding(host.dp(20), host.dp(24), host.dp(20), host.dp(24)) })
        })
        window?.apply {
            setGravity(Gravity.BOTTOM)
            setLayout(MATCH_PARENT, WRAP_CONTENT)
        }
    }

    fun open() {
        if (dialog.isShowing) return
        problem = null
        // The screen behind has read them already, unless that is still going on.
        if (loading) host.peers?.let { stored ->
            saved = stored
            loading = false
            peers.setText(stored)
        }
        dialog.show()
        update()
        if (saving) return
        app.syncPeers { stored ->
            // Keep what was typed and not saved yet.
            if (stored != null && (loading || typed() == saved.orEmpty())) peers.setText(stored)
            saved = stored
            loading = false
            problem = "peers_unreadable".takeIf { stored == null }
            host.know(stored)
        }
    }

    fun dismiss() = dialog.dismiss()

    private fun isOn() = !saved.isNullOrEmpty()

    /** Chinese keyboards type full-width punctuation. */
    private fun typed() = peers.text.split(SEPARATORS).filter(String::isNotEmpty).joinToString(",").replace('：', ':')

    private fun begin() {
        val addresses = typed()
        if (addresses.isEmpty()) {
            problem = "peers_empty"
            peers.requestFocus()
            return update()
        }
        host.withLocalNetwork { if (addresses == saved) startRound() else store(addresses, ::startRound) }
    }

    /** What was typed stays in the field, so turning sync off can be undone by saving again. */
    private fun store(addresses: String, then: () -> Unit) {
        if (saving) return
        saving = true
        update()
        app.saveSync(addresses) { stored, trouble ->
            saving = false
            problem = trouble
            if (stored) {
                saved = addresses
                host.know(addresses)
                then()
            } else if (!dialog.isShowing && trouble != null) host.tell(Shell.phone(trouble))
            update()
        }
    }

    private fun startRound() = app.syncNow(typed().substringBefore(',')) {}

    private fun halt() {
        stopping = true
        app.stopSync()
        update()
    }

    // What is shown

    fun update() {
        val running = app.progress
        if (running == null) stopping = false
        val last = app.lastRound(saved)
        round.show(running != null || last != null)
        if (running != null) show(running) else if (last != null) show(last)
        wrong.show(problem != null)
        wrong.text = problem?.let(Shell::phone)

        val idle = !loading && !saving && running == null
        peers.isEnabled = idle
        // Also when the settings cannot be read.
        off.show(!loading && running == null && (saved == null || isOn()))
        off.isEnabled = !saving
        // Stopping has a place of its own, so a second tap on the start cannot stop the round, nor a late stop begin another.
        start.show(running == null)
        start.isEnabled = idle
        start.alpha = if (idle) 1f else 0.4f
        start.text = Shell.phone(if (!loading && (!isOn() || typed() != saved)) "save_sync" else "sync_now")
        stop.show(running != null)
        stop.isEnabled = !stopping
        stop.text = if (stopping) Shell.say("stopping") else Shell.phone("stop_sync")
    }

    private fun show(now: SyncProgress) {
        val sending = now.stage == SyncProgress.Stage.SENDING
        plate.show(false)
        headline.show(true)
        headline.text = now.peer.ifEmpty { saved.orEmpty().replace(",", ", ") }
        moment.text = Shell.phone(now.stage.words) + if (sending) " ${(now.fraction * 100).toInt()}%" else ""
        progress.show(true)
        progress.share = now.fraction
        advice.show(false)
        figures.show(sending)
        fill(now.records, now.bytes, now.speed)
    }

    private fun show(last: SyncRound) {
        val trouble = last.trouble
        val missed = last.missed
        plate.show(trouble != null)
        plate.text = trouble?.let { words -> listOfNotNull(missed?.peer?.takeIf { last.problem == null }, Shell.phone(words)).joinToString(" · ") }
        headline.show(trouble == null)
        headline.text = Shell.phone("sent_at", Shell.moment(last.at))
        moment.text = if (trouble == null) "" else Shell.moment(last.at)
        progress.show(false)
        // Each computer that missed something has its own reason.
        advice.text = if (last.problem != null) Shell.phone(last.problem) else last.peers.filter { it.advice != null }
            .joinToString("\n") { (if (last.peers.size > 1) "${it.peer}: " else "") + Shell.phone(it.advice!!, it.error.orEmpty()) }
        advice.show(advice.text.isNotEmpty())
        figures.show(last.moved)
        fill(last.records, last.bytes, last.speed)
    }

    private fun fill(count: Long, size: Long, pace: Long) {
        records.set(Shell.count(count) to "")
        bytes.set(size(size))
        speed.set(size(pace).let { (number, unit) -> number to "$unit/s" })
    }

    /** "1.2" and "MB". */
    private fun size(bytes: Long) = Formatter.formatShortFileSize(host, bytes).replace('\u00a0', ' ').let { text ->
        val end = text.indexOfLast { it.isDigit() } + 1
        text.take(end) to text.drop(end).trim()
    }

    private companion object {
        val SEPARATORS = Regex("[,，、;；\\s]+")
    }
}
