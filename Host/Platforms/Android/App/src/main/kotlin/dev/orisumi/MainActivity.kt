package dev.orisumi

import android.Manifest
import android.content.pm.PackageManager
import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import androidx.activity.enableEdgeToEdge
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.snackbar.Snackbar
import java.time.LocalDate
import rikka.shizuku.Shizuku

class MainActivity : AppCompatActivity() {
    private lateinit var timeline: TimelineView
    private var sync: SyncSheet? = null
    // Leave today unpinned so returning after midnight follows the new day.
    private var selected: LocalDate? = null
    private var request = 0

    override fun onCreate(savedInstanceState: Bundle?) {
        enableEdgeToEdge()
        super.onCreate(savedInstanceState)
        selected = savedInstanceState?.getString("day")?.let(LocalDate::parse)
        timeline = TimelineView(this, { day ->
            selected = day.takeUnless { it == LocalDate.now() }
            refresh()
        }, { refresh() }, ::access, ::allowTouch, { refresh(it) }, ::openSync)
        setContentView(timeline.root)
        Shizuku.addRequestPermissionResultListener(touchAnswered)
    }

    override fun onResume() {
        super.onResume()
        val app = application as Orisumi
        app.onCaptureChanged = { refresh(collect = false, problem = it) }
        app.onSyncChanged = ::showSync
        showSync()
        refresh()
    }

    override fun onPause() {
        val app = application as Orisumi
        app.onCaptureChanged = null
        app.onSyncChanged = null
        super.onPause()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putString("day", selected?.toString())
        super.onSaveInstanceState(outState)
    }

    override fun onDestroy() {
        sync?.dismiss()
        Shizuku.removeRequestPermissionResultListener(touchAnswered)
        super.onDestroy()
    }

    private val touchAnswered = Shizuku.OnRequestPermissionResultListener { _, _ -> refresh() }

    /** Shizuku asks once. After a refusal, or while it is not running, only its own app can change that. */
    private fun allowTouch() {
        if (Shizuku.pingBinder() && !Shizuku.shouldShowRequestPermissionRationale()) Shizuku.requestPermission(2)
        else Touch.manager(this)?.let(::startActivity)
    }

    private fun openSync() = (sync ?: SyncSheet(this).also { sync = it }).open()

    private fun showSync() {
        timeline.showSyncing((application as Orisumi).progress != null)
        sync?.update()
    }

    /** Over the sync sheet when that is open, where it would otherwise be covered. */
    fun tell(words: String, onMore: (() -> Unit)? = null) {
        if (isDestroyed) return
        val bar = Snackbar.make(sync?.shown ?: timeline.root, words, Snackbar.LENGTH_LONG).setTextMaxLines(4)
        if (onMore != null) bar.setAction("查看") { onMore() }
        bar.show()
    }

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
            tell("没有本地网络权限，可能连不上局域网里的电脑。")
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
        tell("请在系统设置中搜索「使用情况访问权限」，允许 ${appName(packageName)}。")
    }
}
