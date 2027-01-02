package dev.orisumi

import android.content.Context
import android.media.MediaMetadata
import android.media.session.MediaController
import android.media.session.MediaSession
import android.media.session.MediaSessionManager
import android.media.session.PlaybackState
import android.media.session.PlaybackState.*
import android.os.Build
import kotlin.math.abs
import org.json.JSONArray
import org.json.JSONObject

internal fun playbackName(state: Int) = when (state) {
    STATE_NONE -> "none"
    STATE_STOPPED -> "stopped"
    STATE_PAUSED -> "paused"
    STATE_PLAYING -> "playing"
    STATE_FAST_FORWARDING -> "fast_forwarding"
    STATE_REWINDING -> "rewinding"
    STATE_BUFFERING -> "buffering"
    STATE_ERROR -> "error"
    STATE_CONNECTING -> "connecting"
    STATE_SKIPPING_TO_PREVIOUS -> "skipping_to_previous"
    STATE_SKIPPING_TO_NEXT -> "skipping_to_next"
    STATE_SKIPPING_TO_QUEUE_ITEM -> "skipping_to_queue_item"
    else -> "code_$state"
}

internal fun mediaDuration(value: Long?) = value?.takeIf { it > 0 }

internal data class MediaReading(
    val state: String, val speed: Float?, val positionMs: Long?, val updateTime: Long,
    val title: String, val artist: String, val album: String, val durationMs: Long?
) {
    // Compare elapsed-realtime positions to the last emitted observation, never to the wall clock.
    fun changedFrom(last: MediaReading): Boolean {
        if (copy(positionMs = last.positionMs, updateTime = last.updateTime) != last) return true
        if (positionMs == null || last.positionMs == null) return positionMs != last.positionMs
        val moving = state == "playing" || state == "fast_forwarding" || state == "rewinding"
        val advance = if (moving && speed != null) (updateTime - last.updateTime) * speed.toDouble() else 0.0
        return abs(positionMs - last.positionMs - advance) >= 2_000
    }

    fun json(key: String, packageName: String) = JSONObject()
        .put("key", key).put("packageName", packageName).put("state", state).put("speed", speed)
        .put("positionMs", positionMs).put("title", title).put("artist", artist).put("album", album)
        .put("durationMs", durationMs)
}

private fun reading(state: PlaybackState?, metadata: MediaMetadata?) = MediaReading(
    playbackName(state?.state ?: STATE_NONE), state?.playbackSpeed?.takeIf { it.isFinite() },
    state?.position?.takeIf { it >= 0 }, state?.lastPositionUpdateTime ?: 0,
    metadata?.getString(MediaMetadata.METADATA_KEY_TITLE)
        ?: metadata?.getString(MediaMetadata.METADATA_KEY_DISPLAY_TITLE).orEmpty(),
    metadata?.getString(MediaMetadata.METADATA_KEY_ARTIST).orEmpty(),
    metadata?.getString(MediaMetadata.METADATA_KEY_ALBUM).orEmpty(),
    mediaDuration(metadata?.getLong(MediaMetadata.METADATA_KEY_DURATION))
)

internal class MediaSessions(
    private val context: Context, private val recording: () -> Boolean, private val send: (JSONObject) -> Unit
) : MediaFeed, MediaSessionManager.OnActiveSessionsChangedListener {
    private val manager = context.getSystemService(MediaSessionManager::class.java)!!
    private val active = mutableMapOf<MediaSession.Token, Session>()
    private var listening = false
    private var snapshotPending = true

    private inline fun <T> read(block: () -> T): T? = try {
        block()
    } catch (_: RuntimeException) {
        if (recording()) send(listenerEvent("error").put("scope", "media_session"))
        null
    }

    override fun start(): JSONArray? {
        manager.addOnActiveSessionsChangedListener(this, context.listenerComponent)
        listening = true
        return reconcile(manager.getActiveSessions(context.listenerComponent))
    }

    // Copy last emitted values while on the main looper, before queuing the read.
    override fun snapshot() = JSONArray(active.values.map { it.json() })

    override fun stop() {
        listening = false
        read { manager.removeOnActiveSessionsChangedListener(this) }
        for (session in active.values) session.unregister()
        active.clear()
    }

    override fun onActiveSessionsChanged(controllers: List<MediaController>?) {
        if (!listening || !recording()) return
        read {
            reconcile(checkNotNull(controllers))?.let { send(listenerEvent("media_snapshot").put("media", it)) }
        }
    }

    private fun reconcile(controllers: List<MediaController>): JSONArray? {
        val tokens = controllers.mapTo(mutableSetOf()) { it.sessionToken }
        for (token in active.keys - tokens) remove(token)
        for (controller in controllers) {
            val token = controller.sessionToken
            if (token in active) continue
            snapshotPending = true
            val pkg = checkNotNull(controller.packageName)
            val tag = if (Build.VERSION.SDK_INT >= 30) controller.tag.orEmpty() else ""
            val base = "$pkg/$tag"
            var key = base
            if (tag.isBlank() || active.values.any { it.key == key }) {
                val fallback = "$base#${token.hashCode().toUInt().toString(16)}"
                key = fallback
                var index = 1
                while (active.values.any { it.key == key }) key = "$fallback-${++index}"
            }
            val session = Session(controller, key, pkg)
            session.register()
            active[token] = session
        }
        if (!snapshotPending) return null
        // Reuse previously emitted positions. A list change must not advance other sessions.
        return snapshot().also { snapshotPending = false }
    }

    private fun remove(token: MediaSession.Token) {
        val session = active.remove(token) ?: return
        session.unregister()
        send(listenerEvent("media_gone").put("key", session.key))
    }

    private inner class Session(val controller: MediaController, val key: String, val pkg: String) : MediaController.Callback() {
        private var state: PlaybackState? = null
        private var metadata: MediaMetadata? = null
        private lateinit var last: MediaReading
        private val current get() = listening && recording() && active[controller.sessionToken] === this

        fun register() {
            try {
                controller.registerCallback(this)
                state = controller.playbackState
                metadata = controller.metadata
                last = reading(state, metadata)
            } catch (e: RuntimeException) {
                unregister()
                throw e
            }
        }

        fun unregister() {
            read { controller.unregisterCallback(this) }
        }

        fun json() = last.json(key, pkg)

        private fun update() {
            read {
                val next = reading(state, metadata)
                if (next.changedFrom(last)) {
                    last = next
                    send(listenerEvent("media_state").put("session", json()))
                }
            }
        }

        override fun onPlaybackStateChanged(state: PlaybackState?) {
            if (!current) return
            this.state = state
            update()
        }

        override fun onMetadataChanged(metadata: MediaMetadata?) {
            if (!current) return
            this.metadata = metadata
            update()
        }

        override fun onSessionDestroyed() {
            if (current) remove(controller.sessionToken)
        }
    }
}
