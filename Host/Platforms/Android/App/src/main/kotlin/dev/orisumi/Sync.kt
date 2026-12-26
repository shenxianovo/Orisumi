package dev.orisumi

import android.content.Context
import android.text.format.Formatter
import java.text.NumberFormat
import java.util.Locale

/** How far a running round has got. [records] is null when the computer does not say what it already has. */
internal data class SyncProgress(val peer: String, val stage: Stage, val fraction: Float, val records: Long?, val bytes: Long, val speed: Long) {
    /** In the order of the .NET SyncStage. */
    enum class Stage { CONNECTING, COMPARING, SENDING }

    val headline get() = when (stage) {
        Stage.CONNECTING -> "正在连接 $peer"
        Stage.COMPARING -> "正在和 $peer 核对"
        Stage.SENDING -> "正在发到 $peer"
    }
}

/** [reached] tells a computer that never answered from one that broke off. [sending] is the part of the time in which records went out. */
internal data class PeerResult(val peer: String, val outcome: String, val reached: Boolean, val error: String?,
                               val records: Long?, val bytes: Long, val milliseconds: Long, val sending: Long) {
    val sent get() = outcome == "completed"
    val stopped get() = outcome == "stopped"

    val headline get() = when {
        sent -> if (records == 0L) "$peer 已是最新" else "已发到 $peer"
        stopped -> "已停止"
        outcome == "busy" -> "$peer 正忙"
        outcome == "refused" -> "$peer 没有接收"
        !reached -> "连不上 $peer"
        else -> "和 $peer 的同步断了"
    }

    val advice get() = when {
        sent -> null
        outcome == "busy" -> "它正在和其他设备同步，过一会儿再试。"
        outcome == "refused" -> when {
            error == "Protocol mismatch" -> "同步协议不同，请先更新两边的程序。"
            error == "Segment contract mismatch" -> "两边的分段格式不同，请先完成数据迁移。"
            error == "Instance mismatch" -> "正式版只和正式版同步，开发版只和开发版同步。"
            error == "Not subscribed to android" -> "电脑 sync.json 的 sources 名单里没有 android。"
            else -> "电脑给出的原因：$error"
        }
        !reached && !stopped -> "请确认手机和电脑都连着 Tailscale，电脑上的 Orisumi 正在运行。"
        else -> "没发完的记录下次会补上。"
    }
}

/** A finished round. [problem] says why there was none. */
internal data class SyncRound(val at: Long, val peers: List<PeerResult>, val problem: String?) {
    private val only get() = peers.singleOrNull()
    val stopped get() = peers.any { it.stopped }
    val failed get() = problem != null || !stopped && peers.any { !it.sent }
    val records get() = if (peers.any { it.records == null }) null else peers.sumOf { it.records!! }
    val bytes get() = peers.sumOf { it.bytes }
    val milliseconds get() = peers.sumOf { it.milliseconds }
    /** Not for a round without anything new, which still talks a little. One that broke off can have sent something and nothing be stored yet. */
    val moved get() = records != 0L || peers.any { !it.sent && it.sending > 0 }
    /** What went out, over the time it took until the computer had it stored. */
    val speed get() = peers.sumOf { it.sending }.let { if (it > 0) bytes * 1000 / it else 0 }

    val headline: String get() = when {
        problem != null -> "同步没有开始"
        only != null -> only!!.headline
        stopped -> "已停止"
        failed -> "${peers.size} 台电脑中有 ${peers.count { !it.sent }} 台没有收到"
        records == 0L -> "${peers.size} 台电脑都已是最新"
        else -> "已发到 ${peers.size} 台电脑"
    }

    val advice get() = problem ?: only?.let { it.advice.orEmpty() }
        ?: peers.filter { !it.sent }.joinToString("\n") { "${it.headline}。${it.advice}" }
}

internal fun count(records: Long): String = NumberFormat.getIntegerInstance(Locale.CHINA).format(records)
internal fun Context.size(bytes: Long): String = Formatter.formatShortFileSize(this, bytes)
internal fun seconds(milliseconds: Long) = String.format(Locale.CHINA, "%.1f 秒", milliseconds / 1000.0)
