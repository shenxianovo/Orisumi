package dev.orisumi

import android.app.AlertDialog
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.WindowManager
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Toast

/**
 * Sync is off until a peer is saved here.
 * The activity keeps one of these and reopens it, so a round still running cannot be started twice.
 */
internal class SyncDialog(private val host: MainActivity) {
    private val app = host.application as Orisumi
    private val builder = AlertDialog.Builder(host)
    private val context = builder.context

    /** What is stored, or null when it could not be read. */
    private var saved: String? = null
    private var loading = false
    private var saving = false
    private var syncing = false
    private var lastResult: String? = null

    private val status = context.text(15f, bold = true)
    private val message = context.text(14f).apply {
        setPadding(0, context.dp(8), 0, 0)
        accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
    }
    private val off = Button(context, null, android.R.attr.borderlessButtonStyle).apply {
        text = "关闭同步"
        setTextColor(Palette.ALERT)
        minHeight = context.dp(48)
        setPadding(0, 0, context.dp(16), 0)
        setOnClickListener { turnOff() }
    }
    private val peers = field("例如 my-mac,my-pc")

    private val scroll = ScrollView(context).apply { addView(form()) }
    private val dialog = builder
        .setTitle("同步")
        .setView(scroll)
        .setPositiveButton("保存", null)
        .setNegativeButton("返回", null)
        .setNeutralButton("立即同步", null)
        .create()
        .apply {
            // A stray tap outside must not throw away what was typed.
            setCanceledOnTouchOutside(false)
            @Suppress("DEPRECATION")
            window?.setSoftInputMode(
                WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE or
                    WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_HIDDEN
            )
            create()
        }
    private val save: Button = dialog.getButton(AlertDialog.BUTTON_POSITIVE)
    private val sync: Button = dialog.getButton(AlertDialog.BUTTON_NEUTRAL)

    init {
        // Set on the buttons themselves, so that a tap does not close the dialog.
        save.setOnClickListener { store() }
        sync.setOnClickListener {
            if (typed() == saved && isOn()) host.withLocalNetwork(::startRound) else store(::startRound)
        }
        peers.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(s: Editable?) = update()
        })
    }

    fun open() {
        if (dialog.isShowing) return
        dialog.show()
        if (loading || saving || syncing) return
        loading = true
        say(lastResult?.let { "上次手动同步：$it" }.orEmpty())
        update()
        app.syncPeers { stored ->
            loading = false
            if (stored != null) peers.setText(stored)
            saved = stored
            if (stored == null) say("可以重新填写并保存，或直接关闭同步。", Palette.ALERT)
            update()
        }
    }

    fun dismiss() = dialog.dismiss()

    private fun isOn() = !saved.isNullOrEmpty()

    /** Chinese keyboards type full-width punctuation. */
    private fun typed() = peers.text.split(SEPARATORS).filter(String::isNotEmpty).joinToString(",").replace('：', ':')

    private fun store(then: () -> Unit = { say("已保存。") }) {
        val addresses = typed()
        if (addresses.isEmpty()) {
            peers.requestFocus()
            return say(if (isOn()) "请填写对端地址。要停用，请按「关闭同步」。" else "请先填写对端地址。", Palette.ALERT)
        }
        host.withLocalNetwork { write(addresses, "没有保存", then) }
    }

    /** What was typed stays in the form, so a mistaken tap can be undone by saving again. */
    private fun turnOff() = write("", "没能关闭同步") {
        say(if (peers.text.isBlank()) "同步已关闭。" else "同步已关闭。按「保存」会用下面的设置重新开启。")
    }

    private fun write(addresses: String, failure: String, then: () -> Unit) {
        if (saving) return
        saving = true
        say("正在保存…")
        update()
        app.saveSync(addresses) { error ->
            saving = false
            if (error == null) {
                saved = addresses
                then()
            } else {
                say("$failure：$error", Palette.ALERT)
                tellIfClosed("$failure：$error")
            }
            update()
        }
    }

    private fun startRound() {
        if (syncing) return
        syncing = true
        say("正在同步，数据多时需要一些时间，可以先返回。")
        update()
        val started = app.syncNow { result ->
            syncing = false
            lastResult = result
            say(result)
            tellIfClosed(result)
            update()
        }
        if (!started) {
            syncing = false
            say("已有同步任务在运行。")
            update()
        }
    }

    private fun tellIfClosed(result: String) {
        if (!dialog.isShowing && !host.isDestroyed) Toast.makeText(host, result, Toast.LENGTH_LONG).show()
    }

    private fun say(words: String, color: Int = Palette.INK) {
        message.text = words
        message.setTextColor(color)
        message.visibility = visibleIf(words.isNotEmpty())
        if (words.isNotEmpty()) scroll.post { scroll.smoothScrollTo(0, 0) }
    }

    private fun update() {
        val (line, color) = when {
            loading -> "正在读取…" to Palette.MUTED
            saved == null -> "无法读取同步设置" to Palette.ALERT
            isOn() -> "已开启，后台约每 30 分钟发送一次" to Palette.GOOD
            else -> "未开启，不会连接其他设备" to Palette.MUTED
        }
        status.text = line
        status.setTextColor(color)
        // Stopping stays possible while a round runs, and when the settings cannot be read.
        off.visibility = visibleIf(!loading && (saved == null || isOn()))
        off.isEnabled = !saving

        val idle = !loading && !saving && !syncing
        peers.isEnabled = idle
        save.isEnabled = idle
        sync.isEnabled = idle
        sync.text = when {
            syncing -> "同步中"
            idle && typed() != saved -> "保存并同步"
            else -> "立即同步"
        }
    }

    private fun form() = LinearLayout(context).apply {
        orientation = LinearLayout.VERTICAL
        setPadding(context.dp(24), context.dp(12), context.dp(24), context.dp(12))
        addView(status, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        addView(message, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        addView(off, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT))
        ask(
            "对端地址", peers,
            "电脑在 Tailscale 里的名称，多个用逗号分隔。\n" +
                "手机只把自己的记录发过去，不接收其他设备的数据。传输没有应用层加密，只填可信网络里的地址。",
        )
    }

    private fun LinearLayout.ask(title: String, field: EditText, help: String) {
        addView(context.text(14f, bold = true).apply {
            text = title
            labelFor = field.id
            setPadding(0, context.dp(16), 0, 0)
        }, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        addView(field, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        addView(context.text(13f, Palette.MUTED).apply { text = help }, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
    }

    // Not the URI type: its keyboards put a slash where the comma is.
    private fun field(example: String) =
        EditText(context).apply {
            id = View.generateViewId()
            hint = example
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            textSize = 16f
            minHeight = context.dp(48)
            importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
        }

    private companion object {
        val SEPARATORS = Regex("[,，、;；\\s]+")
    }
}
