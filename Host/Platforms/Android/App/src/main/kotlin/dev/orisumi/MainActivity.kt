package dev.orisumi

import android.Manifest
import android.app.Activity
import android.content.pm.PackageManager
import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.WindowInsets
import android.widget.FrameLayout
import android.widget.Toast
import java.time.LocalDate

class MainActivity : Activity() {
    private lateinit var timeline: TimelineView
    private var sync: SyncDialog? = null
    // Leave today unpinned so returning after midnight follows the new day.
    private var selected: LocalDate? = null
    private var request = 0

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        selected = savedInstanceState?.getString("day")?.let(LocalDate::parse)
        timeline = TimelineView(this, { day ->
            selected = day.takeUnless { it == LocalDate.now() }
            refresh()
        }, { refresh() }, ::access, { refresh(it) }, ::openSync)
        val frame = FrameLayout(this)
        if (Build.VERSION.SDK_INT >= 30) {
            @Suppress("DEPRECATION")
            if (Build.VERSION.SDK_INT < 35) window.setDecorFitsSystemWindows(false)
            frame.setOnApplyWindowInsetsListener { view, insets ->
                val pad = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout())
                view.setPadding(pad.left, pad.top, pad.right, pad.bottom)
                WindowInsets.CONSUMED
            }
        }
        frame.addView(timeline.root)
        setContentView(frame)
    }

    override fun onResume() {
        super.onResume()
        (application as Orisumi).onCaptureChanged = { refresh(collect = false, problem = it) }
        refresh()
    }

    override fun onPause() {
        (application as Orisumi).onCaptureChanged = null
        super.onPause()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putString("day", selected?.toString())
        super.onSaveInstanceState(outState)
    }

    override fun onDestroy() {
        sync?.dismiss()
        super.onDestroy()
    }

    private fun openSync() = (sync ?: SyncDialog(this).also { sync = it }).open()

    private var pendingNetwork: (() -> Unit)? = null

    fun withLocalNetwork(action: () -> Unit) {
        if (Build.VERSION.SDK_INT < 37 ||
            checkSelfPermission(Manifest.permission.ACCESS_LOCAL_NETWORK) == PackageManager.PERMISSION_GRANTED) {
            action()
            return
        }
        pendingNetwork = action
        requestPermissions(arrayOf(Manifest.permission.ACCESS_LOCAL_NETWORK), 1)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode != 1) return
        val action = pendingNetwork
        pendingNetwork = null
        if (grantResults.firstOrNull() != PackageManager.PERMISSION_GRANTED)
            Toast.makeText(this, "未授权本地网络，局域网对端可能无法连接。", Toast.LENGTH_LONG).show()
        action?.invoke()
    }

    private fun refresh(pause: Boolean? = null, collect: Boolean = true, problem: String? = null) {
        val id = ++request
        (application as Orisumi).refresh(selected ?: LocalDate.now(), pause, collect, problem) { state ->
            if (!isDestroyed && !isFinishing && request == id) {
                if (state == null) timeline.unavailable() else timeline.render(state)
            }
        }
    }

    private fun access() {
        val action = Settings.ACTION_USAGE_ACCESS_SETTINGS
        for (intent in listOf(Intent(action, Uri.parse("package:$packageName")), Intent(action))) {
            try {
                startActivity(intent)
                return
            } catch (_: ActivityNotFoundException) {
                // Some vendor settings apps only expose the full list.
            }
        }
        Toast.makeText(this, "请在系统设置中搜索「使用情况访问权限」，允许 ${appName(packageName)}。", Toast.LENGTH_LONG).show()
    }
}
