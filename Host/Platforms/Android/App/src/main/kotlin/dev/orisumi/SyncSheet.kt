package dev.orisumi

import android.content.res.ColorStateList
import android.view.View
import android.view.WindowManager
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.TextView
import androidx.core.widget.doAfterTextChanged
import com.google.android.material.bottomsheet.BottomSheetBehavior
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.google.android.material.color.MaterialColors
import com.google.android.material.progressindicator.LinearProgressIndicator
import com.google.android.material.textfield.TextInputLayout
import dev.orisumi.ui.R
import java.time.LocalDate
import kotlin.math.roundToInt
import androidx.appcompat.R as A
import com.google.android.material.R as M

/**
 * Sync is off until a peer is saved here. What a round is doing comes from the app, whoever started it.
 * The activity keeps one of these and reopens it, so what was typed survives a stray swipe.
 */
internal class SyncSheet(private val host: MainActivity) {
    private val app = host.application as Orisumi

    /** What is stored, or null when it could not be read. */
    private var saved: String? = null
    private var loading = true
    private var saving = false
    private var saveProblem: String? = null
    private var stopping = false

    private val sheet: View = host.layoutInflater.inflate(R.layout.sync, null)
    private val status: TextView = sheet.findViewById(R.id.status)
    private val round: View = sheet.findViewById(R.id.round)
    private val outcome: ImageView = sheet.findViewById(R.id.outcome)
    private val headline: TextView = sheet.findViewById(R.id.headline)
    private val percent: TextView = sheet.findViewById(R.id.percent)
    private val progress: LinearProgressIndicator = sheet.findViewById(R.id.progress)
    private val explanation: TextView = sheet.findViewById(R.id.explanation)
    private val figures: View = sheet.findViewById(R.id.figures)
    private val records: TextView = sheet.findViewById(R.id.records)
    private val bytes: TextView = sheet.findViewById(R.id.bytes)
    private val recordsLabel: TextView = sheet.findViewById(R.id.records_label)
    private val pace: TextView = sheet.findViewById(R.id.pace)
    private val paceLabel: TextView = sheet.findViewById(R.id.pace_label)
    private val field: TextInputLayout = sheet.findViewById(R.id.peers_field)
    private val peers: EditText = sheet.findViewById(R.id.peers)
    private val off: Button = sheet.findViewById(R.id.off)
    private val start: Button = sheet.findViewById(R.id.start)
    private val stop: Button = sheet.findViewById(R.id.stop)

    private val dialog = BottomSheetDialog(host).apply {
        setContentView(sheet)
        behavior.skipCollapsed = true
        @Suppress("DEPRECATION")
        window?.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE)
    }

    init {
        peers.doAfterTextChanged {
            field.error = null
            update()
        }
        off.setOnClickListener { store("") {} }
        start.setOnClickListener { if (app.progress == null) begin() }
        stop.setOnClickListener { stop() }
    }

    fun open() {
        if (dialog.isShowing) return
        dialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
        dialog.show()
        saveProblem = null
        update()
        if (saving) return
        app.syncPeers { stored ->
            // Keep what was typed and not saved yet.
            if (stored != null && (loading || typed() == saved.orEmpty())) peers.setText(stored)
            saved = stored
            loading = false
            update()
        }
    }

    fun dismiss() = dialog.dismiss()

    /** The sheet while it is open. */
    val shown get() = sheet.takeIf { dialog.isShowing }

    private fun isOn() = !saved.isNullOrEmpty()

    /** Chinese keyboards type full-width punctuation. */
    private fun typed() = peers.text.split(SEPARATORS).filter(String::isNotEmpty).joinToString(",").replace('：', ':')

    private fun begin() {
        val addresses = typed()
        if (addresses.isEmpty()) {
            field.error = "请先填写电脑地址"
            peers.requestFocus()
            return
        }
        host.withLocalNetwork { if (addresses == saved) startRound() else store(addresses, ::startRound) }
    }

    /** What was typed stays in the field, so turning sync off can be undone by saving again. */
    private fun store(addresses: String, then: () -> Unit) {
        if (saving) return
        saving = true
        update()
        app.saveSync(addresses) { stored, problem ->
            saving = false
            if (stored) {
                saved = addresses
                saveProblem = problem
                then()
            } else {
                field.error = problem
                if (!dialog.isShowing && problem != null) host.tell(problem)
            }
            update()
        }
    }

    private fun startRound() {
        app.syncNow(typed().substringBefore(',')) {
            val finished = app.lastRound
            if (!dialog.isShowing && finished != null) host.tell(finished.summary(), ::open)
        }
    }

    private fun stop() {
        stopping = true
        app.cancelSync()
        update()
    }

    private fun SyncRound.summary() = if (failed || stopped || records == 0L) headline
        else listOfNotNull(headline, records?.let { "${count(it)} 条" }, host.size(bytes)).joinToString(" · ")

    // What is shown

    fun update() {
        status.text = when {
            loading -> "正在读取…"
            saving -> "正在保存…"
            saveProblem != null -> saveProblem
            saved == null -> "无法读取同步设置。可以重新填写并保存，或直接关闭同步。"
            isOn() -> "已开启，后台约每 30 分钟同步一次"
            else -> "未开启，不会连接其他设备"
        }
        status.setTextColor(color(if (!loading && !saving && (saveProblem != null || saved == null)) A.attr.colorError
            else M.attr.colorOnSurfaceVariant))

        val running = app.progress
        if (running == null) stopping = false
        val last = app.lastRound
        round.visibility = visibleIf(running != null || last != null)
        if (running != null) showRunning(running) else if (last != null) showFinished(last)

        val idle = !loading && !saving && running == null
        peers.isEnabled = idle
        // Also when the settings cannot be read.
        off.visibility = visibleIf(!loading && running == null && (saved == null || isOn()))
        off.isEnabled = !saving
        // Stopping has a place of its own, so a second tap on the start cannot stop the round, nor a late stop begin another.
        start.visibility = visibleIf(running == null)
        start.isEnabled = idle
        start.text = if (!loading && (!isOn() || typed() != saved)) "保存并同步" else "立即同步"
        stop.visibility = visibleIf(running != null)
        stop.isEnabled = !stopping
        stop.text = if (stopping) "正在停止" else "停止"
    }

    private fun showRunning(now: SyncProgress) {
        val sending = now.stage == SyncProgress.Stage.SENDING
        outcome.visibility = View.GONE
        headline.text = now.headline
        percent.text = if (sending) "${(now.fraction * 100).toInt()}%" else ""
        explanation.visibility = View.GONE

        // The bar has to be out of sight to change its kind.
        if (progress.visibility != View.VISIBLE || progress.isIndeterminate == sending) {
            progress.visibility = View.INVISIBLE
            progress.isIndeterminate = !sending
            progress.progress = 0
            progress.visibility = View.VISIBLE
        }
        if (sending) progress.setProgressCompat((now.fraction * progress.max).roundToInt(), true)

        figures.visibility = View.VISIBLE
        records.text = if (sending && now.records != null) "${count(now.records)} 条" else NONE
        bytes.text = if (sending) host.size(now.bytes) else NONE
        pace.text = if (sending && now.speed > 0) "${host.size(now.speed)}/秒" else NONE
        recordsLabel.text = "要发的记录"
        paceLabel.text = "速度"
    }

    private fun showFinished(last: SyncRound) {
        outcome.visibility = View.VISIBLE
        outcome.setImageResource(if (last.failed) R.drawable.failed else if (last.stopped) R.drawable.stopped else R.drawable.done)
        outcome.imageTintList = ColorStateList.valueOf(color(
            if (last.failed) A.attr.colorError else if (last.stopped) M.attr.colorOnSurfaceVariant else A.attr.colorPrimary))
        headline.text = last.headline
        val at = last.at.atPhoneZone()
        percent.text = listOfNotNull(at.format(if (at.toLocalDate() == LocalDate.now()) MINUTE else DAY_AND_MINUTE),
            seconds(last.milliseconds).takeIf { last.milliseconds >= 50 }).joinToString(" · ")
        progress.visibility = View.GONE
        explanation.visibility = visibleIf(last.advice.isNotEmpty())
        explanation.text = last.advice

        figures.visibility = visibleIf(last.moved)
        records.text = last.records?.let { "${count(it)} 条" } ?: NONE
        bytes.text = host.size(last.bytes)
        pace.text = if (last.speed > 0) "${host.size(last.speed)}/秒" else NONE
        recordsLabel.text = "电脑已收到"
        paceLabel.text = "平均速度"
    }

    private fun color(attribute: Int) = MaterialColors.getColor(sheet, attribute)

    private companion object {
        const val NONE = "—"
        val SEPARATORS = Regex("[,，、;；\\s]+")
    }
}
