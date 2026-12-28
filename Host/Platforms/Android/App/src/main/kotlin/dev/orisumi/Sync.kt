package dev.orisumi

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

/** How far a running round has got. [records] counts what is new to the computer and is known from [Stage.SENDING] on. */
internal data class SyncProgress(val peer: String, val stage: Stage, val fraction: Float, val records: Long, val bytes: Long, val speed: Long) {
    /** In the order of the .NET SyncStage. */
    enum class Stage(val words: String) { CONNECTING("connecting"), COMPARING("comparing"), SENDING("sending") }
}

/** [reached] tells a computer that never answered from one that broke off. [sending] is the part of the time in which records went out. */
internal data class PeerResult(val peer: String, val outcome: String, val reached: Boolean,
                               val errorCode: String?, val errorSource: String?, val error: String?,
                               val records: Long, val bytes: Long, val milliseconds: Long, val sending: Long) {
    val sent get() = outcome == "completed"

    /** What kept it from getting everything, in the words of Host/Shell. */
    val trouble get() = when {
        sent -> null
        outcome == "stopped" -> "out_stopped"
        outcome == "busy" -> "out_busy"
        outcome == "refused" -> "out_refused"
        !reached -> "out_unreachable"
        else -> "out_broken"
    }

    val advice get() = when (trouble) {
        null -> null
        "out_busy" -> "busy_note"
        "out_unreachable" -> "unreachable_note"
        "out_refused" -> when (errorCode) {
            "protocol_mismatch" -> "refused_protocol"
            "contract_mismatch" -> "refused_contract"
            "instance_mismatch" -> "refused_instance"
            "source_not_subscribed" -> "refused_source"
            else -> "refused_other"
        }
        else -> "broken_note"
    }
}

/** A finished round. [problem] says why there was none. */
internal data class SyncRound(val at: Long, val peers: List<PeerResult>, val problem: String?) {
    /** The first computer that didn't get everything, or the one the round was stopped at. */
    val missed get() = peers.firstOrNull { it.trouble == "out_stopped" } ?: peers.firstOrNull { !it.sent }
    val trouble get() = if (problem != null) "out_none" else missed?.trouble
    val records get() = peers.sumOf { it.records }
    val bytes get() = peers.sumOf { it.bytes }
    /** Not for a round without anything new, which still talks a little. One that broke off can have sent something and nothing be stored yet. */
    val moved get() = records != 0L || peers.any { !it.sent && it.sending > 0 }
    /** What went out, over the time it took until the computer had it stored. */
    val speed get() = peers.sumOf { it.sending }.let { if (it > 0) bytes * 1000 / it else 0 }

    fun write(): String = JSONObject().put("at", at).put("problem", problem).put("peers", JSONArray(peers.map {
        JSONObject().put("peer", it.peer).put("outcome", it.outcome).put("reached", it.reached)
            .put("errorCode", it.errorCode).put("errorSource", it.errorSource).put("error", it.error)
            .put("records", it.records).put("bytes", it.bytes).put("milliseconds", it.milliseconds).put("sending", it.sending)
    })).toString()

    companion object {
        /** Null for one that another version wrote in its own way. */
        fun read(text: String): SyncRound? = try {
            parse(JSONObject(text))
        } catch (_: JSONException) {
            null
        }

        private fun parse(round: JSONObject): SyncRound {
            val peers = round.getJSONArray("peers")
            return SyncRound(round.getLong("at"), List(peers.length()) { i ->
                val peer = peers.getJSONObject(i)
                PeerResult(peer.getString("peer"), peer.getString("outcome"), peer.getBoolean("reached"),
                    peer.text("errorCode"), peer.text("errorSource"), peer.text("error"),
                    peer.getLong("records"), peer.getLong("bytes"), peer.getLong("milliseconds"), peer.getLong("sending"))
            }, round.text("problem"))
        }

        private fun JSONObject.text(key: String) = if (isNull(key)) null else getString(key)
    }
}
