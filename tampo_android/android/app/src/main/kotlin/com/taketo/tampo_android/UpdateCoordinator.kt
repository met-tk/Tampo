package com.taketo.tampo_android

import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import io.flutter.plugin.common.EventChannel
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import okhttp3.Call
import java.io.File
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference

internal class UpdateCoordinator(private val activity: Activity) : MethodChannel.MethodCallHandler, EventChannel.StreamHandler {
    companion object {
        const val METHOD_CHANNEL = "com.taketo.tampo_android/updater"
        const val EVENT_CHANNEL = "com.taketo.tampo_android/updater_events"
        const val REQ_INSTALL_PERMISSION = 4201
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private val checkExecutor = Executors.newSingleThreadExecutor()
    private val downloadExecutor = Executors.newCachedThreadPool()
    private val stateLock = Any()
    private val updateGeneration = AtomicLong(0L)
    private val activeCheckCall = AtomicReference<Call?>()
    @Volatile private var activeDownloadCall = AtomicReference<Call?>()
    @Volatile private var activeCancelGroup: AppUpdater.DownloadCancelGroup? = null
    @Volatile private var activeCancelled = AtomicBoolean(false)
    @Volatile private var activeDownloadGen = 0L
    @Volatile private var activeUpdateInfo: AppUpdater.UpdateInfo? = null
    @Volatile private var pendingInstallApk: File? = null
    @Volatile private var manualCheck = false
    @Volatile private var phase = "idle"
    @Volatile private var receivedBytes = 0L
    @Volatile private var totalBytes = 0L
    @Volatile private var percent: Int? = null
    @Volatile private var speedBps = 0L
    @Volatile private var errorMessage = ""
    @Volatile private var eventSink: EventChannel.EventSink? = null
    private var pendingPermResult: MethodChannel.Result? = null

    init {
        checkExecutor.execute { AppUpdater.cleanupStaleUpdates(activity.applicationContext) }
    }

    private fun getCurrentVersionName(): String {
        return try {
            val info = activity.packageManager.getPackageInfo(activity.packageName, 0)
            info.versionName ?: "1.0.0"
        } catch (_: Exception) {
            "1.0.0"
        }
    }

    override fun onListen(arguments: Any?, events: EventChannel.EventSink?) {
        eventSink = events
        val snap = buildStateMap()
        mainHandler.post { eventSink?.success(snap) }
    }

    override fun onCancel(arguments: Any?) {
        eventSink = null
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "getAppVersion" -> result.success(getCurrentVersionName())
            "getUpdateState" -> result.success(buildStateMap())
            "checkForUpdates" -> handleCheckForUpdates(call.argument<Boolean>("silent") == true, result)
            "startUpdate" -> handleStartUpdate(result)
            "cancelUpdate" -> handleCancelUpdate(result)
            "openReleaseUrl" -> handleOpenReleaseUrl(call.argument<String>("url"), result)
            else -> result.notImplemented()
        }
    }

    private fun handleCheckForUpdates(silent: Boolean, result: MethodChannel.Result) {
        synchronized(stateLock) {
            if (phase == "checking") {
                if (!silent) manualCheck = true
                result.success(buildStateMap())
                return
            }
            if (phase == "downloading" || phase == "verifying" || phase == "installing") {
                result.success(buildStateMap())
                return
            }
            manualCheck = !silent
            emitState("checking", 0L, 0L, null, 0L, "")
        }

        val currentVersion = getCurrentVersionName()
        val isDebug = AppUpdater.isDebuggable(activity.applicationContext)
        checkExecutor.execute {
            try {
                val found = AppUpdater.checkForUpdates(
                    currentVersion = currentVersion,
                    activeCall = activeCheckCall,
                    isDebugBuild = isDebug
                )
                synchronized(stateLock) {
                    if (phase != "checking") {
                        mainHandler.post { result.success(buildStateMap()) }
                        return@execute
                    }
                    val prev = activeUpdateInfo
                    if (found == null || prev == null || found.assetUrl != prev.assetUrl ||
                        found.assetSha256 == null || found.assetSha256 != prev.assetSha256
                    ) {
                        pendingInstallApk = null
                    }
                    activeUpdateInfo = found
                    emitState(if (found == null) "up-to-date" else "available", 0L, 0L, null, 0L, "")
                }
                mainHandler.post { result.success(buildStateMap()) }
            } catch (err: Exception) {
                synchronized(stateLock) {
                    if (phase != "checking") {
                        mainHandler.post { result.success(buildStateMap()) }
                        return@execute
                    }
                    if (!manualCheck) {
                        emitState(if (activeUpdateInfo != null) "available" else "idle", 0L, 0L, null, 0L, "")
                    } else {
                        val msg = if (!err.message.isNullOrBlank()) err.message!! else "检查更新失败"
                        emitState("error", 0L, 0L, null, 0L, msg)
                    }
                }
                mainHandler.post { result.success(buildStateMap()) }
            }
        }
    }

    private fun handleStartUpdate(result: MethodChannel.Result) {
        val target: AppUpdater.UpdateInfo
        val gen: Long
        val taskCancelled = AtomicBoolean(false)
        val taskCall = AtomicReference<Call?>()
        val taskCancelGroup = AppUpdater.DownloadCancelGroup(taskCancelled)
        val verified: File?
        synchronized(stateLock) {
            if (phase == "checking" || phase == "downloading" || phase == "verifying" || phase == "installing") {
                result.success(buildStateMap())
                return
            }
            val currentInfo = activeUpdateInfo
            if (currentInfo == null) {
                emitState("error", 0L, 0L, null, 0L, "暂无可下载的更新")
                result.success(buildStateMap())
                return
            }
            target = currentInfo
            gen = updateGeneration.incrementAndGet()
            activeCancelled = taskCancelled
            activeDownloadCall = taskCall
            activeCancelGroup = taskCancelGroup
            activeDownloadGen = gen
            verified = pendingInstallApk
            if (verified != null && verified.isFile) {
                emitState("installing", 0L, 0L, 100, 0L, "")
            } else {
                pendingInstallApk = null
                emitState("downloading", 0L, target.assetSize, 0, 0L, "")
            }
        }

        if (verified != null && verified.isFile) {
            mainHandler.post { launchInstallerOrRequestPerm(result, verified, gen, taskCancelled) }
            return
        }

        val subdir = "gen-$gen"
        downloadExecutor.execute {
            synchronized(stateLock) {
                if (gen != updateGeneration.get() || taskCancelled.get()) {
                    mainHandler.post { result.success(buildStateMap()) }
                    return@execute
                }
            }
            try {
                val apk = AppUpdater.downloadAndVerifyApk(
                    context = activity.applicationContext,
                    info = target,
                    progressCallback = { rec, tot, pct, spd ->
                        synchronized(stateLock) {
                            if (gen == updateGeneration.get() && !taskCancelled.get()) {
                                emitState(if (pct == 100) "verifying" else "downloading", rec, tot, pct, spd, "")
                            }
                        }
                    },
                    cancelGroup = taskCancelGroup,
                    cancelled = taskCancelled,
                    activeCall = taskCall,
                    updateSubdirName = subdir
                )
                synchronized(stateLock) {
                    if (gen != updateGeneration.get() || taskCancelled.get()) {
                        AppUpdater.cleanupUpdateSubdir(activity.applicationContext, subdir)
                        mainHandler.post { result.success(buildStateMap()) }
                        return@execute
                    }
                    pendingInstallApk = apk
                }
                mainHandler.post { launchInstallerOrRequestPerm(result, apk, gen, taskCancelled) }
            } catch (err: Exception) {
                synchronized(stateLock) {
                    if (gen != updateGeneration.get()) {
                        AppUpdater.cleanupUpdateSubdir(activity.applicationContext, subdir)
                        mainHandler.post { result.success(buildStateMap()) }
                        return@execute
                    }
                    if (taskCancelled.get()) {
                        emitState(if (activeUpdateInfo != null) "available" else "idle", 0L, 0L, null, 0L, "")
                    } else {
                        val msg = if (!err.message.isNullOrBlank()) err.message!! else "更新下载失败"
                        emitState("error", 0L, 0L, null, 0L, msg)
                    }
                }
                mainHandler.post { result.success(buildStateMap()) }
            }
        }
    }

    private fun handleCancelUpdate(result: MethodChannel.Result) {
        val prevGen: Long
        val prevGroup: AppUpdater.DownloadCancelGroup?
        val prevCancelled: AtomicBoolean
        val prevCallRef: AtomicReference<Call?>
        synchronized(stateLock) {
            if (phase != "downloading" && phase != "verifying") {
                result.success(buildStateMap())
                return
            }
            prevGen = activeDownloadGen
            updateGeneration.incrementAndGet()
            prevGroup = activeCancelGroup
            prevCancelled = activeCancelled
            prevCallRef = activeDownloadCall
            pendingInstallApk = null
            emitState(if (activeUpdateInfo != null) "available" else "idle", 0L, 0L, null, 0L, "")
        }
        prevGroup?.cancelAll()
        prevCancelled.set(true)
        prevCallRef.getAndSet(null)?.cancel()
        if (prevGen > 0L) {
            val staleSubdir = "gen-$prevGen"
            try {
                checkExecutor.execute { AppUpdater.cleanupUpdateSubdir(activity.applicationContext, staleSubdir) }
            } catch (_: RuntimeException) {
            }
        }
        result.success(buildStateMap())
    }

    private fun handleOpenReleaseUrl(rawUrl: String?, result: MethodChannel.Result) {
        try {
            val safeUrl = AppUpdater.trustedReleasePageUrl(rawUrl)
            val intent = Intent(Intent.ACTION_VIEW, Uri.parse(safeUrl)).apply {
                addCategory(Intent.CATEGORY_BROWSABLE)
            }
            activity.startActivity(intent)
            result.success(true)
        } catch (err: Exception) {
            result.error("OPEN_URL_FAILED", err.message ?: "无法打开发布页", null)
        }
    }

    private fun launchInstallerOrRequestPerm(
        result: MethodChannel.Result?,
        apk: File?,
        gen: Long,
        taskCancelled: AtomicBoolean
    ) {
        if (gen != updateGeneration.get() || taskCancelled.get()) {
            result?.success(buildStateMap())
            return
        }
        if (apk == null || !apk.isFile) {
            pendingInstallApk = null
            emitState("error", 0L, 0L, null, 0L, "安装包已被清理，请重新下载")
            result?.success(buildStateMap())
            return
        }
        val ctx = activity.applicationContext
        emitState("installing", 0L, 0L, 100, 0L, "")
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !ctx.packageManager.canRequestPackageInstalls()) {
            try {
                pendingPermResult = result
                val permIntent = Intent(
                    Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                    Uri.parse("package:${ctx.packageName}")
                )
                @Suppress("DEPRECATION")
                activity.startActivityForResult(permIntent, REQ_INSTALL_PERMISSION)
            } catch (err: Exception) {
                pendingPermResult = null
                emitState("error", 0L, 0L, null, 0L, "无法打开安装权限设置：${err.message}")
                result?.success(buildStateMap())
            }
            return
        }
        try {
            activity.startActivity(AppUpdater.buildInstallIntent(ctx, apk))
            emitState(if (activeUpdateInfo != null) "available" else "idle", 0L, 0L, null, 0L, "")
            result?.success(buildStateMap())
        } catch (err: Exception) {
            emitState("error", 0L, 0L, null, 0L, "无法启动系统安装程序：${err.message}")
            result?.success(buildStateMap())
        }
    }

    fun onActivityResult(requestCode: Int): Boolean {
        if (requestCode != REQ_INSTALL_PERMISSION) return false
        val pendingResult = pendingPermResult
        pendingPermResult = null
        val granted = Build.VERSION.SDK_INT < Build.VERSION_CODES.O ||
            activity.packageManager.canRequestPackageInstalls()
        if (granted) {
            val verified: File?
            val gen: Long
            val cancelled: AtomicBoolean
            synchronized(stateLock) {
                verified = pendingInstallApk
                gen = updateGeneration.get()
                cancelled = activeCancelled
            }
            launchInstallerOrRequestPerm(pendingResult, verified, gen, cancelled)
        } else {
            emitState("error", 0L, 0L, null, 0L, "请允许 Tampo 安装应用，返回后继续安装")
            pendingResult?.success(buildStateMap())
        }
        return true
    }

    private fun buildStateMap(): Map<String, Any?> {
        synchronized(stateLock) {
            val verified = pendingInstallApk
            val info = activeUpdateInfo
            val updateMap = info?.let {
                mapOf(
                    "currentVersion" to it.currentVersion,
                    "latestVersion" to it.latestVersion,
                    "tagName" to it.tagName,
                    "releaseUrl" to it.releaseUrl,
                    "notes" to it.notes,
                    "publishedAt" to it.publishedAt,
                    "assetName" to it.assetName,
                    "assetSize" to it.assetSize
                )
            }
            return mapOf(
                "phase" to phase,
                "currentVersion" to getCurrentVersionName(),
                "readyToInstall" to (verified != null && verified.isFile),
                "receivedBytes" to receivedBytes,
                "totalBytes" to totalBytes,
                "percent" to percent,
                "speedBps" to speedBps,
                "error" to errorMessage,
                "update" to updateMap
            )
        }
    }

    private fun emitState(
        nextPhase: String,
        nextReceived: Long,
        nextTotal: Long,
        nextPercent: Int?,
        nextSpeed: Long,
        nextError: String
    ) {
        val snapshot: Map<String, Any?>
        synchronized(stateLock) {
            phase = nextPhase
            receivedBytes = nextReceived
            totalBytes = nextTotal
            percent = nextPercent
            speedBps = nextSpeed
            errorMessage = nextError
            snapshot = buildStateMap()
        }
        mainHandler.post { eventSink?.success(snapshot) }
    }

    fun dispose() {
        updateGeneration.incrementAndGet()
        activeCancelGroup?.cancelAll()
        activeCancelled.set(true)
        activeCheckCall.getAndSet(null)?.cancel()
        activeDownloadCall.getAndSet(null)?.cancel()
        pendingInstallApk = null
        pendingPermResult = null
        eventSink = null
        checkExecutor.shutdownNow()
        downloadExecutor.shutdownNow()
    }
}
