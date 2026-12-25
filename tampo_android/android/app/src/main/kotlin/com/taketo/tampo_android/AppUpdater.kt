package com.taketo.tampo_android

import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.system.Os
import android.system.OsConstants
import androidx.core.content.FileProvider
import androidx.core.content.pm.PackageInfoCompat
import okhttp3.Call
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.util.ArrayDeque
import java.util.Collections
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.ExecutorCompletionService
import java.util.concurrent.Executors
import java.util.concurrent.Future
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference
import java.util.regex.Pattern

internal object AppUpdater {
    const val GITHUB_OWNER = "met-tk"
    const val GITHUB_REPO = "Tampo"
    const val RELEASES_API_URL = "https://api.github.com/repos/$GITHUB_OWNER/$GITHUB_REPO/releases?per_page=30"
    const val RELEASES_PAGE_PREFIX = "/$GITHUB_OWNER/$GITHUB_REPO/releases"
    const val RELEASES_FALLBACK_URL = "https://github.com$RELEASES_PAGE_PREFIX/latest/download/Tampo-updates.json"

    val BUILT_IN_MIRRORS: List<String> = Collections.unmodifiableList(
        listOf(
            "https://hk.gh-proxy.org",
            "https://ghproxy.icu",
            "https://fastfile.asfd.cn",
            "https://gh.monlor.com",
            "https://github.ihnic.com",
            "https://github.880824.xyz",
            "https://gh-proxy.gdpicp.top",
            "https://git.yylx.win"
        )
    )

    val MIRRORHUB_LIST_URLS: List<String> = Collections.unmodifiableList(
        listOf(
            "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json",
            "https://fastly.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json",
            "https://gcore.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json"
        )
    )

    private val TRUSTED_JSDELIVR_HOSTS = setOf("cdn.jsdelivr.net", "fastly.jsdelivr.net", "gcore.jsdelivr.net")
    private const val TRUSTED_JSDELIVR_PATH = "/gh/mihsian77/MirrorHub@main/active-nodes.json"
    private val SECOND_LEVEL_SUFFIXES = setOf(
        "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn", "co.uk", "eu.org", "nyc.mn", "dpdns.org", "xx.kg"
    )
    private val RESERVED_HOST_SUFFIXES = arrayOf(".local", ".internal", ".localhost", ".lan", ".home", ".arpa")
    private val PUBLIC_DOMAIN_PATTERN = Pattern.compile("^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$")
    private val IPV4_PATTERN = Pattern.compile("^\\d{1,3}(?:\\.\\d{1,3}){3}$")
    private val SEMVER_PATTERN = Pattern.compile("^v?(\\d+)\\.(\\d+)\\.(\\d+)$")
    private val HEX_SHA256_PATTERN = Pattern.compile("^[0-9a-fA-F]{64}$")
    private val SHA256_DIGEST = Pattern.compile("^sha256:([0-9a-fA-F]{64})$")
    private val SHA256_LINE_PATTERN = Pattern.compile("^([0-9a-fA-F]{64})\\s+\\*?(.+)$")
    private val USER_INFO_PREFIX = Pattern.compile("(?i)^https://[^/?#]*@.*")

    private const val MAX_REDIRECTS = 5
    private const val MAX_RELEASES_JSON_BYTES = 2L * 1024L * 1024L
    private const val MAX_CHECKSUMS_BYTES = 256L * 1024L
    private const val MAX_MIRROR_LIST_BYTES = 64L * 1024L
    private const val MAX_APK_BYTES = 256L * 1024L * 1024L
    private const val MIRROR_CONSENSUS_COUNT = 2
    private const val MIRROR_CONCURRENCY = 4
    private const val MAX_DYNAMIC_MIRRORS = 12
    private const val MAX_DOWNLOAD_MIRRORS = 10
    private const val MAX_DYNAMIC_DOWNLOAD_MIRRORS = 6
    private const val MAX_GLOBAL_RACER_THREADS = 24
    private const val FAILED_MIRROR_COOLDOWN_MS = 5L * 60_000L
    private const val PROGRESS_THROTTLE_MS = 120L

    private val RECENT_FAILED_MIRRORS = ConcurrentHashMap<String, Long>()
    private val GLOBAL_ACTIVE_RACERS = AtomicInteger(0)

    private val HTTP_CLIENT: OkHttpClient = OkHttpClient.Builder()
        .followRedirects(false)
        .followSslRedirects(false)
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(45, TimeUnit.SECONDS)
        .build()

    val DEFAULT_DOWNLOAD_POLICY = DownloadPolicy(
        connectTimeoutMs = 6_000L,
        readTimeoutMs = 10_000L,
        finalReadTimeoutMs = 20_000L,
        responseHeaderTimeoutMs = 10_000L,
        lowSpeedGraceMs = 4_000L,
        lowSpeedWindowMs = 4_000L,
        minBytesPerSec = 32L * 1024L,
        initialConcurrency = 4,
        maxConcurrency = 6,
        hedgeDelayMs = 2_000L,
        validProgressBytes = 64L * 1024L,
        fastLeaderMinBytes = 512L * 1024L,
        fastLeaderRateBps = 192L * 1024L,
        slowLeaderRateBps = 64L * 1024L,
        slowLeaderWindowMs = 2_000L,
        leaderStallMs = 5_000L
    )

    fun interface ProgressCallback {
        fun onProgress(receivedBytes: Long, totalBytes: Long, percent: Int?, speedBps: Long)
    }

    fun interface UrlValidator {
        fun validate(value: String): String
    }

    data class UpdateInfo(
        val currentVersion: String,
        val latestVersion: String,
        val tagName: String,
        val releaseUrl: String,
        val notes: String,
        val publishedAt: String,
        val assetName: String,
        val assetSize: Long,
        val assetUrl: String,
        val checksumUrl: String?,
        val assetSha256: String?,
        val mirrorBases: List<String> = emptyList()
    ) {
        fun withMirrorBases(bases: List<String>): UpdateInfo = copy(mirrorBases = bases.toList())
    }

    data class DownloadPolicy(
        val connectTimeoutMs: Long,
        val readTimeoutMs: Long,
        val finalReadTimeoutMs: Long,
        val responseHeaderTimeoutMs: Long,
        val lowSpeedGraceMs: Long,
        val lowSpeedWindowMs: Long,
        val minBytesPerSec: Long,
        val initialConcurrency: Int = 4,
        val maxConcurrency: Int = 6,
        val hedgeDelayMs: Long = 2_000L,
        val validProgressBytes: Long = 64L * 1024L,
        val fastLeaderMinBytes: Long = 512L * 1024L,
        val fastLeaderRateBps: Long = 192L * 1024L,
        val slowLeaderRateBps: Long = 64L * 1024L,
        val slowLeaderWindowMs: Long = 2_000L,
        val leaderStallMs: Long = 5_000L
    )

    class DownloadCancelGroup(cancelled: AtomicBoolean? = null) {
        private val cancelledFlag = cancelled ?: AtomicBoolean(false)
        private val calls: MutableSet<Call> = Collections.newSetFromMap(ConcurrentHashMap())

        fun isCancelled(): Boolean = cancelledFlag.get()

        fun register(call: Call?) {
            if (call == null) return
            calls.add(call)
            if (cancelledFlag.get()) {
                call.cancel()
                calls.remove(call)
            }
        }

        fun unregister(call: Call?) {
            if (call != null) calls.remove(call)
        }

        fun cancelAll() {
            cancelledFlag.set(true)
            val snapshot = ArrayList(calls)
            calls.clear()
            for (c in snapshot) c.cancel()
        }
    }

    private class InvalidResponse(message: String) : IOException(message)
    private class ChecksumMismatchException(message: String) : SecurityException(message)

    private data class MirrorVote(
        val mirrorBase: String,
        val apex: String,
        val key: String,
        val info: UpdateInfo?
    )

    private data class MirrorConsensusResult(val matched: Boolean, val info: UpdateInfo?)

    private data class CandidateSource(
        val mirrorBase: String?,
        val url: String,
        val apex: String,
        val validator: UrlValidator,
        val isOfficial: Boolean,
        val cooling: Boolean
    )

    private class RacerState(
        val slot: Int,
        val source: CandidateSource,
        val partFile: File,
        initialHeaderDeadlineMs: Long
    ) {
        val workerCancelled = AtomicBoolean(false)
        val headersValid = AtomicBoolean(false)
        val finished = AtomicBoolean(false)
        val headerTimedOut = AtomicBoolean(false)
        val readTimedOut = AtomicBoolean(false)
        val activeCall = AtomicReference<Call?>()
        val headerDeadlineMs = AtomicLong(initialHeaderDeadlineMs)
        val lastProgressMs = AtomicLong(0L)
        val receivedBytes = AtomicLong(0L)
        val totalBytes = AtomicLong(0L)
        val recentRateBps = AtomicLong(0L)
        val slowSinceMs = AtomicLong(0L)

        fun cancel() {
            workerCancelled.set(true)
            activeCall.get()?.cancel()
        }
    }

    private class RaceEvent(
        val type: Int,
        val racer: RacerState?,
        val error: Exception?,
        val dynamicBases: List<String>?
    ) {
        companion object {
            const val HEADER_VALID = 1
            const val PROGRESS = 2
            const val SUCCEEDED = 3
            const val FAILED = 4
            const val DYNAMIC_READY = 5
        }
    }

    fun clearRecentFailedMirrors() {
        RECENT_FAILED_MIRRORS.clear()
    }

    private fun monotonicNowMs(): Long = System.nanoTime() / 1_000_000L

    fun cleanupStaleUpdates(context: Context?, keepSubdirName: String? = null) {
        if (context == null) return
        try {
            val updatesDir = File(context.cacheDir, "updates")
            if (!updatesDir.exists()) return
            if (keepSubdirName.isNullOrEmpty()) {
                deleteRecursivelySafe(updatesDir)
                return
            }
            updatesDir.listFiles()?.forEach { child ->
                if (keepSubdirName != child.name) {
                    deleteRecursivelySafe(child)
                }
            }
        } catch (_: Exception) {
        }
    }

    fun cleanupUpdateSubdir(context: Context?, subdirName: String?) {
        if (context == null || subdirName == null || !subdirName.matches(Regex("^gen-\\d+$"))) return
        try {
            val updatesDir = File(context.cacheDir, "updates")
            val target = File(updatesDir, subdirName)
            if (!target.exists()) return
            val canonicalUpdates = updatesDir.canonicalPath + File.separator
            if (!isSymbolicLinkSafe(target) && target.canonicalPath.startsWith(canonicalUpdates)) {
                deleteRecursivelySafe(target)
            }
        } catch (_: Exception) {
        }
    }

    private fun isSymbolicLinkSafe(target: File): Boolean {
        return try {
            OsConstants.S_ISLNK(Os.lstat(target.path).st_mode)
        } catch (_: Throwable) {
            false
        }
    }

    private fun deleteRecursivelySafe(target: File?) {
        if (target == null || !target.exists()) return
        if (isSymbolicLinkSafe(target)) {
            target.delete()
            return
        }
        if (target.isDirectory) {
            target.listFiles()?.forEach { deleteRecursivelySafe(it) }
        }
        target.delete()
    }

    fun parseSemver(raw: String?): IntArray? {
        if (raw == null) return null
        val m = SEMVER_PATTERN.matcher(raw.trim())
        if (!m.matches()) return null
        return try {
            intArrayOf(m.group(1)!!.toInt(), m.group(2)!!.toInt(), m.group(3)!!.toInt())
        } catch (_: NumberFormatException) {
            null
        }
    }

    fun compareSemver(a: IntArray, b: IntArray): Int {
        for (i in 0..2) {
            if (a[i] > b[i]) return 1
            if (a[i] < b[i]) return -1
        }
        return 0
    }

    fun trustedUpdateUrl(value: String?): String {
        val url = value?.toHttpUrlOrNull()
        if (url == null || !url.scheme.equals("https", ignoreCase = true) || url.port != 443) {
            throw SecurityException("只允许从 HTTPS 安全域名获取更新")
        }
        if (url.username.isNotEmpty() || url.password.isNotEmpty()) {
            throw SecurityException("更新地址不能包含凭据信息")
        }
        val host = url.host.lowercase(Locale.ROOT)
        val allowed = host == "api.github.com" || host == "github.com" || host.endsWith(".githubusercontent.com")
        if (!allowed) {
            throw SecurityException("只允许从 GitHub 官方安全域名获取更新")
        }
        return url.toString()
    }

    fun mirrorApex(hostname: String?): String {
        if (hostname == null) return ""
        var host = hostname.trim().lowercase(Locale.ROOT)
        while (host.endsWith(".")) host = host.substring(0, host.length - 1)
        val parts = host.split('.').filter { it.isNotEmpty() }
        if (parts.size <= 2) return host
        val tail2 = "${parts[parts.size - 2]}.${parts[parts.size - 1]}"
        return if (SECOND_LEVEL_SUFFIXES.contains(tail2) && parts.size >= 3) {
            "${parts[parts.size - 3]}.$tail2"
        } else {
            tail2
        }
    }

    fun validateMirrorBase(value: String?): String {
        if (value == null) throw SecurityException("镜像地址无效")
        val trimmed = value.trim()
        if (trimmed.isEmpty() || trimmed.contains('?') || trimmed.contains('#') || USER_INFO_PREFIX.matcher(trimmed).matches()) {
            throw SecurityException("镜像地址不能包含查询参数、片段或凭据")
        }
        val url = trimmed.toHttpUrlOrNull() ?: throw SecurityException("镜像地址无效")
        if (!url.scheme.equals("https", ignoreCase = true) || url.port != 443 ||
            url.username.isNotEmpty() || url.password.isNotEmpty() ||
            url.query != null || url.fragment != null
        ) {
            throw SecurityException("镜像地址不符合安全要求")
        }
        val path = url.encodedPath
        if (path != "/" && path.isNotEmpty()) throw SecurityException("镜像地址不能包含路径")
        val host = url.host.lowercase(Locale.ROOT)
        if (IPV4_PATTERN.matcher(host).matches() || host.contains(':') ||
            !PUBLIC_DOMAIN_PATTERN.matcher(host).matches() || host == "localhost"
        ) {
            throw SecurityException("镜像域名无效")
        }
        if (RESERVED_HOST_SUFFIXES.any { host.endsWith(it) }) {
            throw SecurityException("镜像域名无效")
        }
        if (host == "github.com" || host.endsWith(".github.com") ||
            host == "githubusercontent.com" || host.endsWith(".githubusercontent.com") ||
            host == "jsdelivr.net" || host.endsWith(".jsdelivr.net")
        ) {
            throw SecurityException("镜像地址不能指向官方域名")
        }
        return "https://$host"
    }

    fun trustedJsDelivrUrl(value: String?): String {
        if (value == null || USER_INFO_PREFIX.matcher(value).matches()) {
            throw SecurityException("动态节点列表地址不受信任")
        }
        val url = value.toHttpUrlOrNull() ?: throw SecurityException("动态节点列表地址不受信任")
        if (!url.scheme.equals("https", ignoreCase = true) || url.port != 443 ||
            url.username.isNotEmpty() || url.password.isNotEmpty() ||
            !TRUSTED_JSDELIVR_HOSTS.contains(url.host.lowercase(Locale.ROOT)) ||
            url.encodedPath != TRUSTED_JSDELIVR_PATH ||
            url.query != null || url.fragment != null
        ) {
            throw SecurityException("动态节点列表地址不受信任")
        }
        return url.toString()
    }

    fun trustedMirrorRequestUrl(value: String?, mirrorBase: String): String {
        val base = validateMirrorBase(mirrorBase)
        val baseUrl = base.toHttpUrlOrNull() ?: throw SecurityException("镜像地址无效")
        if (value == null || USER_INFO_PREFIX.matcher(value).matches()) {
            throw SecurityException("镜像请求不允许包含凭据")
        }
        val url = value.toHttpUrlOrNull() ?: throw SecurityException("镜像请求地址无效")
        if (!url.scheme.equals("https", ignoreCase = true) || url.port != 443 ||
            url.username.isNotEmpty() || url.password.isNotEmpty() ||
            !baseUrl.host.equals(url.host, ignoreCase = true)
        ) {
            throw SecurityException("镜像请求不允许跨站重定向")
        }
        return url.toString()
    }

    fun parseMirrorHubNodes(json: JSONObject?, excludedApexes: Set<String> = emptySet()): List<String> {
        if (json == null) return emptyList()
        val nodes = json.optJSONArray("nodes") ?: return emptyList()
        data class DynamicNode(val base: String, val apex: String, val latency: Double)
        val candidates = ArrayList<DynamicNode>()
        for (i in 0 until nodes.length()) {
            val node = nodes.optJSONObject(i) ?: continue
            val verified = node.opt("verified")
            if (node.optString("category") != "universal_proxy" || verified !is Boolean || !verified) continue
            val caps = node.optJSONArray("capabilities") ?: continue
            var supportsRelease = false
            for (j in 0 until caps.length()) {
                if (caps.optString(j) == "release") {
                    supportsRelease = true
                    break
                }
            }
            if (!supportsRelease) continue
            val domain = node.optString("domain", "").trim()
            if (domain.isEmpty()) continue
            val base = try {
                validateMirrorBase("https://$domain")
            } catch (_: Exception) {
                continue
            }
            val parsed = base.toHttpUrlOrNull() ?: continue
            var latency = node.optDouble("latency_ms", Double.MAX_VALUE)
            if (latency.isNaN() || latency < 0) latency = Double.MAX_VALUE
            candidates.add(DynamicNode(base, mirrorApex(parsed.host), latency))
        }
        candidates.sortBy { it.latency }
        val seen = HashSet(excludedApexes)
        val result = ArrayList<String>()
        for (item in candidates) {
            if (!seen.add(item.apex)) continue
            result.add(item.base)
            if (result.size >= MAX_DYNAMIC_MIRRORS) break
        }
        return result
    }

    fun trustedReleasePageUrl(value: String?): String {
        val url = value?.toHttpUrlOrNull() ?: throw SecurityException("发布页地址必须是 GitHub Releases 页面")
        if (!url.scheme.equals("https", ignoreCase = true) || url.port != 443 ||
            url.username.isNotEmpty() || url.password.isNotEmpty() ||
            !url.host.equals("github.com", ignoreCase = true)
        ) {
            throw SecurityException("发布页地址必须是 GitHub Releases 页面")
        }
        val path = url.encodedPath
        if (path.contains("%2e", ignoreCase = true) || path.contains("%2f", ignoreCase = true) ||
            (path != RELEASES_PAGE_PREFIX && !path.startsWith("$RELEASES_PAGE_PREFIX/"))
        ) {
            throw SecurityException("发布页地址必须属于当前仓库")
        }
        return url.toString()
    }

    fun parseSha256Sums(text: String?, filename: String?): String? {
        if (text == null || filename.isNullOrEmpty()) return null
        for (rawLine in text.split(Regex("\\r?\\n"))) {
            val line = rawLine.trim()
            if (line.isEmpty()) continue
            val m = SHA256_LINE_PATTERN.matcher(line)
            if (!m.matches()) continue
            if (filename == m.group(2)?.trim()) {
                return m.group(1)?.lowercase(Locale.ROOT)
            }
        }
        return null
    }

    fun summarizeReleaseNotes(body: String?): String {
        if (body.isNullOrBlank()) return ""
        val kept = ArrayList<String>()
        for (raw in body.split(Regex("\\r?\\n"))) {
            val cleaned = raw
                .replace(Regex("[\\x00-\\x08\\x0b\\x0c\\x0e-\\x1f\\x7f]"), "")
                .replace(Regex("^\\s*#{1,6}\\s*"), "")
                .replace(Regex("!?\\[([^\\]]*)\\]\\(https?://[^)]+\\)"), "$1")
                .replace("**", "")
                .replace("`", "")
                .trim()
            if (cleaned.isEmpty()) continue
            kept.add(cleaned)
            if (kept.size >= 12) break
        }
        val joined = kept.joinToString("\n")
        return if (joined.length > 1200) joined.substring(0, 1199) + "..." else joined
    }

    fun verifySigningCertMatch(installedCertSha256: Set<String>, apkCertSha256: Set<String>): Boolean {
        if (installedCertSha256.isEmpty() || apkCertSha256.isEmpty()) return false
        return installedCertSha256 == apkCertSha256
    }

    fun selectUpdate(currentVersion: String, releases: JSONArray, requireAndroidRelease: Boolean = false, isDebugBuild: Boolean = false): UpdateInfo? {
        val current = parseSemver(currentVersion) ?: throw IllegalArgumentException("当前应用版本号格式无效")
        var bestVersion: IntArray? = null
        var best: UpdateInfo? = null
        for (i in 0 until releases.length()) {
            val rel = releases.optJSONObject(i) ?: continue
            if (rel.optBoolean("draft") || rel.optBoolean("prerelease")) continue
            val tag = rel.optString("tag_name", "").trim()
            val parsed = parseSemver(tag) ?: continue
            if (bestVersion != null && compareSemver(parsed, bestVersion) <= 0) continue

            val version = "${parsed[0]}.${parsed[1]}.${parsed[2]}"
            val page = "https://github.com$RELEASES_PAGE_PREFIX/tag/$tag"
            val assets = rel.optJSONArray("assets") ?: continue
            if (page != rel.optString("html_url")) continue

            val candidateNames = if (isDebugBuild) {
                listOf(
                    "Tampo-$version-android-debug.apk",
                    "Tampo-$version-android.apk",
                    "Tampo_v$version.apk",
                    "Tampo-$version-android-release.apk"
                )
            } else {
                listOf(
                    "Tampo-$version-android-release.apk",
                    "Tampo-$version-android.apk",
                    "Tampo_v$version.apk"
                )
            }

            var apk: JSONObject? = null
            var chosenName = ""
            for (name in candidateNames) {
                val found = findAsset(assets, tag, name)
                if (found != null) {
                    apk = found
                    chosenName = name
                    break
                }
            }
            if (apk == null) continue

            val size = apk.optLong("size")
            if (size <= 0L || size > MAX_APK_BYTES) continue
            val digestMatcher = SHA256_DIGEST.matcher(apk.optString("digest", ""))
            val sha256 = if (digestMatcher.matches()) digestMatcher.group(1)!!.lowercase(Locale.ROOT) else null
            val sums = findAsset(assets, tag, "Tampo-v$version-SHA256SUMS.txt")
                ?: findAsset(assets, tag, "Tampo-$version-SHA256SUMS.txt")
                ?: findAsset(assets, tag, "${chosenName.removeSuffix(".apk")}-SHA256.txt")
            if (sha256 == null && sums == null) continue

            bestVersion = parsed
            best = UpdateInfo(
                currentVersion = currentVersion,
                latestVersion = version,
                tagName = tag,
                releaseUrl = page,
                notes = summarizeReleaseNotes(if (rel.isNull("body")) "" else rel.optString("body")),
                publishedAt = rel.optString("published_at", ""),
                assetName = chosenName,
                assetSize = size,
                assetUrl = apk.optString("browser_download_url"),
                checksumUrl = sums?.optString("browser_download_url"),
                assetSha256 = sha256
            )
        }
        if (requireAndroidRelease && best == null) {
            throw IllegalArgumentException("更新清单中缺少可验证的 Android 版本")
        }
        return if (bestVersion != null && compareSemver(bestVersion, current) > 0) best else null
    }

    private fun findAsset(assets: JSONArray, tag: String, name: String): JSONObject? {
        val url = "https://github.com$RELEASES_PAGE_PREFIX/download/$tag/$name"
        for (i in 0 until assets.length()) {
            val asset = assets.optJSONObject(i) ?: continue
            if (name == asset.optString("name") &&
                "uploaded" == asset.optString("state", "uploaded") &&
                url == asset.optString("browser_download_url")
            ) {
                return asset
            }
        }
        return null
    }

    private fun executeWithRedirects(
        client: OkHttpClient,
        startUrl: String,
        accept: String,
        userAgent: String,
        activeCall: AtomicReference<Call?>? = null,
        candidateCall: AtomicReference<Call?>? = null,
        cancelGroup: DownloadCancelGroup? = null,
        validator: UrlValidator = UrlValidator { trustedUpdateUrl(it) },
        cancelled: AtomicBoolean? = null
    ): Response {
        var current = validator.validate(startUrl)
        for (redirect in 0..MAX_REDIRECTS) {
            if ((cancelled != null && cancelled.get()) ||
                (cancelGroup != null && cancelGroup.isCancelled()) ||
                Thread.currentThread().isInterrupted
            ) {
                throw IOException("更新请求已取消")
            }
            val request = Request.Builder()
                .url(current)
                .header("Accept", accept)
                .header("User-Agent", userAgent)
                .get()
                .build()
            val call = client.newCall(request)
            candidateCall?.set(call)
            activeCall?.set(call)
            cancelGroup?.register(call)
            if ((cancelled != null && cancelled.get()) ||
                (cancelGroup != null && cancelGroup.isCancelled()) ||
                Thread.currentThread().isInterrupted
            ) {
                call.cancel()
                cancelGroup?.unregister(call)
                throw IOException("更新请求已取消")
            }
            val response = try {
                call.execute()
            } catch (err: IOException) {
                cancelGroup?.unregister(call)
                throw err
            }
            val code = response.code
            if (code in listOf(301, 302, 303, 307, 308)) {
                val location = response.header("Location")
                response.close()
                cancelGroup?.unregister(call)
                if ((cancelled != null && cancelled.get()) ||
                    (cancelGroup != null && cancelGroup.isCancelled()) ||
                    Thread.currentThread().isInterrupted
                ) {
                    throw IOException("更新请求已取消")
                }
                if (location.isNullOrBlank()) throw InvalidResponse("更新重定向缺少目标地址")
                val resolved = current.toHttpUrlOrNull()?.resolve(location)
                    ?: throw InvalidResponse("更新重定向地址无效")
                current = validator.validate(resolved.toString())
                continue
            }
            if (!response.isSuccessful) {
                response.close()
                cancelGroup?.unregister(call)
                if (code == 403 || code == 429) throw IOException("GitHub 接口请求受限 (HTTP $code)")
                if (code in 500..599) throw IOException("GitHub 服务暂时不可用 (HTTP $code)")
                throw InvalidResponse("GitHub 更新检查失败 (HTTP $code)")
            }
            return response
        }
        throw InvalidResponse("更新重定向次数过多")
    }

    private fun readLimitedBytes(response: Response, maxBytes: Long): ByteArray {
        val body = response.body ?: return ByteArray(0)
        val contentLength = body.contentLength()
        if (contentLength > maxBytes) throw InvalidResponse("更新响应体积超出限制")
        body.byteStream().use { input ->
            ByteArrayOutputStream().use { output ->
                val buf = ByteArray(16 * 1024)
                var total = 0L
                while (true) {
                    val read = input.read(buf)
                    if (read == -1) break
                    total += read
                    if (total > maxBytes) throw InvalidResponse("更新响应体积超出限制")
                    output.write(buf, 0, read)
                }
                return output.toByteArray()
            }
        }
    }

    private fun fetchReleases(client: OkHttpClient, url: String, version: String, activeCall: AtomicReference<Call?>?): JSONArray {
        val accept = if (RELEASES_API_URL == url) "application/vnd.github+json" else "*/*"
        executeWithRedirects(client, url, accept, "Tampo-Android/$version", activeCall).use { res ->
            return JSONArray(String(readLimitedBytes(res, MAX_RELEASES_JSON_BYTES), StandardCharsets.UTF_8))
        }
    }

    private fun probeMirrorManifest(
        mirrorClient: OkHttpClient,
        mirrorBase: String,
        currentVersion: String,
        isDebugBuild: Boolean,
        callRef: AtomicReference<Call?>,
        batchCancelled: AtomicBoolean
    ): MirrorVote? {
        return try {
            if (batchCancelled.get() || Thread.currentThread().isInterrupted) return null
            val url = "$mirrorBase/$RELEASES_FALLBACK_URL"
            val manifest = executeWithRedirects(
                client = mirrorClient,
                startUrl = url,
                accept = "*/*",
                userAgent = "Tampo-Android/$currentVersion",
                activeCall = callRef,
                validator = UrlValidator { trustedMirrorRequestUrl(it, mirrorBase) },
                cancelled = batchCancelled
            ).use { res ->
                JSONArray(String(readLimitedBytes(res, MAX_RELEASES_JSON_BYTES), StandardCharsets.UTF_8))
            }
            if (batchCancelled.get() || Thread.currentThread().isInterrupted) return null
            val latestAny = selectUpdate("0.0.0", manifest, requireAndroidRelease = true, isDebugBuild = isDebugBuild) ?: return null
            val found = selectUpdate(currentVersion, manifest, requireAndroidRelease = false, isDebugBuild = isDebugBuild)
            if (found != null && found.assetSha256 == null) return null
            val baseUrl = mirrorBase.toHttpUrlOrNull() ?: return null
            val key = if (found != null) {
                "update:${found.tagName}|${found.latestVersion}|${found.assetName}|${found.assetSha256!!.lowercase(Locale.ROOT)}"
            } else {
                "uptodate:${latestAny.tagName}|${latestAny.latestVersion}"
            }
            MirrorVote(mirrorBase, mirrorApex(baseUrl.host), key, found)
        } catch (_: Exception) {
            null
        }
    }

    private fun fetchDynamicMirrors(
        listClient: OkHttpClient,
        mirrorListUrls: List<String>,
        currentVersion: String,
        excludedApexes: Set<String>,
        activeCall: AtomicReference<Call?>?,
        cancelGroup: DownloadCancelGroup?,
        cancelled: AtomicBoolean?
    ): List<String> {
        for (listUrl in mirrorListUrls) {
            if ((cancelled != null && cancelled.get()) ||
                (cancelGroup != null && cancelGroup.isCancelled()) ||
                Thread.currentThread().isInterrupted
            ) {
                return emptyList()
            }
            val callRef = AtomicReference<Call?>()
            try {
                executeWithRedirects(
                    client = listClient,
                    startUrl = listUrl,
                    accept = "application/json",
                    userAgent = "Tampo-Android/$currentVersion",
                    activeCall = activeCall,
                    candidateCall = callRef,
                    cancelGroup = cancelGroup,
                    validator = UrlValidator { trustedJsDelivrUrl(it) },
                    cancelled = cancelled
                ).use { res ->
                    val json = JSONObject(String(readLimitedBytes(res, MAX_MIRROR_LIST_BYTES), StandardCharsets.UTF_8))
                    val nodes = parseMirrorHubNodes(json, excludedApexes)
                    if (nodes.isNotEmpty()) return nodes
                }
            } catch (_: Exception) {
                if ((cancelled != null && cancelled.get()) ||
                    (cancelGroup != null && cancelGroup.isCancelled()) ||
                    Thread.currentThread().isInterrupted
                ) {
                    return emptyList()
                }
            } finally {
                callRef.get()?.let { cancelGroup?.unregister(it) }
            }
        }
        return emptyList()
    }

    private fun findUpdateViaMirrors(
        client: OkHttpClient,
        currentVersion: String,
        rawBuiltInMirrors: List<String>,
        mirrorListUrls: List<String>,
        isDebugBuild: Boolean,
        activeCall: AtomicReference<Call?>?
    ): MirrorConsensusResult {
        val validBuiltIns = rawBuiltInMirrors.mapNotNull {
            try { validateMirrorBase(it) } catch (_: Exception) { null }
        }
        val builtInSet = validBuiltIns.toSet()
        val mirrorClient = client.newBuilder()
            .connectTimeout(8, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .callTimeout(12, TimeUnit.SECONDS)
            .build()
        val listClient = client.newBuilder()
            .connectTimeout(6, TimeUnit.SECONDS)
            .readTimeout(6, TimeUnit.SECONDS)
            .callTimeout(8, TimeUnit.SECONDS)
            .build()

        val votes = HashMap<String, MutableList<MirrorVote>>()
        val triedApexes = HashSet<String>()
        val failedMirrors = HashSet<String>()

        val builtInResult = probeMirrorBatches(
            mirrorClient, validBuiltIns, validBuiltIns, builtInSet, currentVersion, isDebugBuild, votes, triedApexes, failedMirrors
        )
        if (builtInResult.matched) return builtInResult
        if (Thread.currentThread().isInterrupted) return MirrorConsensusResult(false, null)

        // 抗女巫攻击门槛：若没有任何内置镜像成功返回有效清单，绝不单凭第三方动态列表两票放行更新。
        val hasAnyBuiltInVote = votes.values.any { list -> list.any { builtInSet.contains(it.mirrorBase) } }
        if (!hasAnyBuiltInVote) return MirrorConsensusResult(false, null)

        val dynamicMirrors = fetchDynamicMirrors(listClient, mirrorListUrls, currentVersion, triedApexes, activeCall, null, null)
        if (dynamicMirrors.isNotEmpty()) {
            return probeMirrorBatches(
                mirrorClient, dynamicMirrors, validBuiltIns, builtInSet, currentVersion, isDebugBuild, votes, triedApexes, failedMirrors
            )
        }
        return MirrorConsensusResult(false, null)
    }

    private fun probeMirrorBatches(
        mirrorClient: OkHttpClient,
        candidates: List<String>,
        validBuiltIns: List<String>,
        builtInSet: Set<String>,
        currentVersion: String,
        isDebugBuild: Boolean,
        votes: MutableMap<String, MutableList<MirrorVote>>,
        triedApexes: MutableSet<String>,
        failedMirrors: MutableSet<String>
    ): MirrorConsensusResult {
        var i = 0
        while (i < candidates.size) {
            if (Thread.currentThread().isInterrupted) return MirrorConsensusResult(false, null)
            val batch = candidates.subList(i, minOf(candidates.size, i + MIRROR_CONCURRENCY))
            for (base in batch) base.toHttpUrlOrNull()?.let { triedApexes.add(mirrorApex(it.host)) }

            val executor = Executors.newFixedThreadPool(minOf(MIRROR_CONCURRENCY, batch.size))
            val completion = ExecutorCompletionService<MirrorVote?>(executor)
            val batchCancelled = AtomicBoolean(false)
            val callRefs = CopyOnWriteArrayList<AtomicReference<Call?>>()
            val futureToBase = HashMap<Future<MirrorVote?>, String>()
            try {
                for (base in batch) {
                    val ref = AtomicReference<Call?>()
                    callRefs.add(ref)
                    val f = completion.submit { probeMirrorManifest(mirrorClient, base, currentVersion, isDebugBuild, ref, batchCancelled) }
                    futureToBase[f] = base
                }
                for (done in batch.indices) {
                    val finished = completion.take()
                    val base = futureToBase[finished]
                    val vote = try { finished.get() } catch (_: Exception) { null }
                    if (vote == null) {
                        if (base != null && !batchCancelled.get()) failedMirrors.add(base)
                        continue
                    }
                    val bucket = votes.getOrPut(vote.key) { ArrayList() }
                    if (bucket.none { it.apex == vote.apex }) bucket.add(vote)
                    val hasBuiltIn = bucket.any { builtInSet.contains(it.mirrorBase) }
                    if (bucket.size >= MIRROR_CONSENSUS_COUNT && hasBuiltIn) {
                        batchCancelled.set(true)
                        for (r in callRefs) r.get()?.cancel()
                        val winner = bucket[0].info ?: return MirrorConsensusResult(true, null)
                        val dlBases = LinkedHashSet<String>()
                        for (v in bucket) dlBases.add(v.mirrorBase)
                        for (b in validBuiltIns) {
                            if (!failedMirrors.contains(b)) dlBases.add(b)
                            if (dlBases.size >= MAX_DOWNLOAD_MIRRORS) break
                        }
                        return MirrorConsensusResult(true, winner.withMirrorBases(dlBases.take(MAX_DOWNLOAD_MIRRORS)))
                    }
                }
            } catch (_: InterruptedException) {
                batchCancelled.set(true)
                Thread.currentThread().interrupt()
                return MirrorConsensusResult(false, null)
            } finally {
                batchCancelled.set(true)
                for (r in callRefs) r.get()?.cancel()
                executor.shutdownNow()
            }
            i += MIRROR_CONCURRENCY
        }
        return MirrorConsensusResult(false, null)
    }

    fun checkForUpdates(
        currentVersion: String,
        activeCall: AtomicReference<Call?>?,
        client: OkHttpClient = HTTP_CLIENT,
        builtInMirrors: List<String> = BUILT_IN_MIRRORS,
        mirrorListUrls: List<String> = MIRRORHUB_LIST_URLS,
        isDebugBuild: Boolean = false
    ): UpdateInfo? {
        val metaClient = client.newBuilder()
            .connectTimeout(8, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .callTimeout(12, TimeUnit.SECONDS)
            .build()
        try {
            return selectUpdate(
                currentVersion,
                fetchReleases(metaClient, RELEASES_API_URL, currentVersion, activeCall),
                requireAndroidRelease = false,
                isDebugBuild = isDebugBuild
            )
        } catch (apiError: IOException) {
            val req = activeCall?.get()
            if (apiError is InvalidResponse || (activeCall != null && (req == null || req.isCanceled()))) {
                throw apiError
            }
            client.connectionPool.evictAll()
            var fallbackErr: Exception? = null
            try {
                val manifest = fetchReleases(metaClient, RELEASES_FALLBACK_URL, currentVersion, activeCall)
                return selectUpdate(currentVersion, manifest, requireAndroidRelease = true, isDebugBuild = isDebugBuild)
            } catch (err: Exception) {
                fallbackErr = err
                if (err is InvalidResponse || err is SecurityException || err is JSONException || err is IllegalArgumentException) {
                    apiError.addSuppressed(err)
                    throw apiError
                }
                val fbReq = activeCall?.get()
                if (activeCall != null && (fbReq == null || fbReq.isCanceled())) {
                    apiError.addSuppressed(err)
                    throw apiError
                }
                client.connectionPool.evictAll()
            }
            val consensus = findUpdateViaMirrors(client, currentVersion, builtInMirrors, mirrorListUrls, isDebugBuild, activeCall)
            if (consensus.matched) return consensus.info
            if (fallbackErr != null) apiError.addSuppressed(fallbackErr)
            throw apiError
        } finally {
            activeCall?.set(null)
        }
    }

    private fun validateApkResponseHeader(apkRes: Response, expectedAssetSize: Long) {
        val body = apkRes.body ?: throw InvalidResponse("安装包响应内容为空")
        val contentType = apkRes.header("Content-Type", "")
        if (!contentType.isNullOrEmpty()) {
            val media = contentType.lowercase(Locale.ROOT).substringBefore(';').trim()
            if (media.startsWith("text/") || media == "application/json" ||
                media == "application/xml" || media == "application/xhtml+xml"
            ) {
                throw InvalidResponse("下载源返回了非安装包内容 ($media)")
            }
        }
        val headerLen = body.contentLength()
        if (headerLen > MAX_APK_BYTES) throw InvalidResponse("APK 安装包体积超出安全限制")
        if (headerLen >= 0L && expectedAssetSize > 0L && headerLen != expectedAssetSize) {
            throw InvalidResponse("安装包体积与发布清单不匹配")
        }
    }

    private fun fetchOfficialChecksum(
        client: OkHttpClient,
        watchdog: ScheduledExecutorService,
        policy: DownloadPolicy,
        info: UpdateInfo,
        userAgent: String,
        cancelled: AtomicBoolean?,
        activeCall: AtomicReference<Call?>?,
        cancelGroup: DownloadCancelGroup
    ): String {
        val sumUrl = info.checksumUrl ?: throw IOException("缺少安装包 SHA-256 校验值")
        val callRef = AtomicReference<Call?>()
        val timedOut = AtomicBoolean(false)
        val done = AtomicBoolean(false)
        val deadline = monotonicNowMs() + policy.responseHeaderTimeoutMs
        val tickMs = maxOf(20L, minOf(250L, policy.responseHeaderTimeoutMs / 4L))
        val guard: ScheduledFuture<*> = watchdog.scheduleAtFixedRate({
            if (done.get()) return@scheduleAtFixedRate
            if (cancelGroup.isCancelled()) {
                callRef.get()?.cancel()
                return@scheduleAtFixedRate
            }
            if (monotonicNowMs() >= deadline) {
                timedOut.set(true)
                callRef.get()?.cancel()
            }
        }, tickMs, tickMs, TimeUnit.MILLISECONDS)
        try {
            executeWithRedirects(
                client, sumUrl, "*/*", userAgent, activeCall, callRef, cancelGroup,
                UrlValidator { trustedUpdateUrl(it) }, cancelled
            ).use { res ->
                if (timedOut.get()) throw IOException("下载源连接超时")
                val sumBytes = readLimitedBytes(res, MAX_CHECKSUMS_BYTES)
                return parseSha256Sums(String(sumBytes, StandardCharsets.UTF_8), info.assetName)
                    ?: throw IOException("校验清单中缺少 APK 的 SHA-256 校验值")
            }
        } catch (err: IOException) {
            if (cancelGroup.isCancelled()) throw err
            if (timedOut.get()) throw IOException("下载源连接超时", err)
            throw err
        } finally {
            done.set(true)
            guard.cancel(false)
            callRef.get()?.let {
                cancelGroup.unregister(it)
                activeCall?.compareAndSet(it, null)
            }
        }
    }

    private fun isCoolingMirror(base: String, now: Long): Boolean {
        val failedAt = RECENT_FAILED_MIRRORS[base] ?: return false
        if (now - failedAt < FAILED_MIRROR_COOLDOWN_MS) return true
        RECENT_FAILED_MIRRORS.remove(base, failedAt)
        return false
    }

    private fun addMirrorCandidates(
        rawBases: List<String>,
        maxMirrors: Int,
        assetUrl: String,
        now: Long,
        seenUrls: MutableSet<String>,
        seenApexes: MutableSet<String>,
        healthyOut: MutableList<CandidateSource>,
        coolingOut: MutableList<CandidateSource>
    ) {
        var added = 0
        for (raw in rawBases) {
            if (added >= maxMirrors) break
            val base = try { validateMirrorBase(raw) } catch (_: Exception) { continue }
            val fullUrl = "$base/$assetUrl"
            if (!seenUrls.add(fullUrl)) continue
            val apex = base.toHttpUrlOrNull()?.let { mirrorApex(it.host) } ?: base
            seenApexes.add(apex)
            val cooling = isCoolingMirror(base, now)
            val src = CandidateSource(
                mirrorBase = base,
                url = fullUrl,
                apex = apex,
                validator = UrlValidator { trustedMirrorRequestUrl(it, base) },
                isOfficial = false,
                cooling = cooling
            )
            if (cooling) coolingOut.add(src) else healthyOut.add(src)
            added++
        }
    }

    private fun pollDistinctApex(queue: ArrayDeque<CandidateSource>, activeApexes: Set<String>): CandidateSource? {
        if (queue.isEmpty()) return null
        var chosen: CandidateSource? = null
        val skipped = ArrayList<CandidateSource>()
        while (!queue.isEmpty()) {
            val c = queue.pollFirst()!!
            if (!activeApexes.contains(c.apex)) {
                chosen = c
                break
            }
            skipped.add(c)
        }
        for (idx in skipped.indices.reversed()) queue.addFirst(skipped[idx])
        return chosen
    }

    private fun pollNextCandidate(
        healthyQueue: ArrayDeque<CandidateSource>,
        coolingQueue: ArrayDeque<CandidateSource>,
        activeApexes: Set<String>,
        preferDistinctApex: Boolean
    ): CandidateSource? {
        if (preferDistinctApex) {
            pollDistinctApex(healthyQueue, activeApexes)?.let { return it }
            pollDistinctApex(coolingQueue, activeApexes)?.let { return it }
        }
        return healthyQueue.pollFirst() ?: coolingQueue.pollFirst()
    }

    private fun runRacer(
        client: OkHttpClient,
        watchdog: ScheduledExecutorService,
        policy: DownloadPolicy,
        state: RacerState,
        finalFile: File,
        expectedAssetSize: Long,
        expectedSha: String,
        userAgent: String,
        cancelGroup: DownloadCancelGroup,
        wonRace: AtomicBoolean,
        raceClosed: AtomicBoolean,
        promotionLock: Any,
        events: LinkedBlockingQueue<RaceEvent>
    ) {
        val tickMs = maxOf(20L, minOf(250L, minOf(policy.responseHeaderTimeoutMs, policy.finalReadTimeoutMs) / 4L))
        val guard: ScheduledFuture<*> = watchdog.scheduleAtFixedRate({
            if (state.finished.get()) return@scheduleAtFixedRate
            if (cancelGroup.isCancelled() || state.workerCancelled.get()) {
                state.activeCall.get()?.cancel()
                return@scheduleAtFixedRate
            }
            val now = monotonicNowMs()
            if (!state.headersValid.get()) {
                if (now >= state.headerDeadlineMs.get()) {
                    state.headerTimedOut.set(true)
                    state.activeCall.get()?.cancel()
                }
                return@scheduleAtFixedRate
            }
            if (now - state.lastProgressMs.get() >= policy.finalReadTimeoutMs) {
                state.readTimedOut.set(true)
                state.activeCall.get()?.cancel()
            }
        }, tickMs, tickMs, TimeUnit.MILLISECONDS)

        var promoted = false
        try {
            if (state.partFile.exists()) state.partFile.delete()
            if (cancelGroup.isCancelled() || state.workerCancelled.get()) throw IOException("更新请求已取消")
            executeWithRedirects(
                client = client,
                startUrl = state.source.url,
                accept = "*/*",
                userAgent = userAgent,
                activeCall = null,
                candidateCall = state.activeCall,
                cancelGroup = cancelGroup,
                validator = state.source.validator,
                cancelled = state.workerCancelled
            ).use { apkRes ->
                if (state.headerTimedOut.get()) throw IOException("下载源连接超时")
                if (cancelGroup.isCancelled() || state.workerCancelled.get()) throw IOException("更新请求已取消")
                validateApkResponseHeader(apkRes, expectedAssetSize)

                val headerLen = apkRes.body!!.contentLength()
                val totalBytes = if (headerLen > 0L) headerLen else maxOf(0L, expectedAssetSize)
                val nowInit = monotonicNowMs()
                state.totalBytes.set(totalBytes)
                state.lastProgressMs.set(nowInit)
                state.headersValid.set(true)
                events.offer(RaceEvent(RaceEvent.HEADER_VALID, state, null, null))

                val digest = MessageDigest.getInstance("SHA-256")
                var received = 0L
                var sampleStartMs = nowInit
                var sampleStartBytes = 0L
                var lastEmitMs = 0L
                val rateSampleWindowMs = maxOf(150L, minOf(1_000L, policy.slowLeaderWindowMs / 2L))

                apkRes.body!!.byteStream().use { input ->
                    FileOutputStream(state.partFile).use { output ->
                        val buffer = ByteArray(32 * 1024)
                        while (true) {
                            val count = input.read(buffer)
                            if (count == -1) break
                            if (cancelGroup.isCancelled() || state.workerCancelled.get()) throw IOException("更新请求已取消")
                            if (state.readTimedOut.get()) throw IOException("下载源响应停滞")
                            received += count
                            val now = monotonicNowMs()
                            state.receivedBytes.set(received)
                            state.lastProgressMs.set(now)
                            if (received > MAX_APK_BYTES) throw InvalidResponse("APK 安装包体积超出安全限制")
                            val elapsed = now - sampleStartMs
                            if (elapsed >= rateSampleWindowMs) {
                                state.recentRateBps.set(((received - sampleStartBytes) * 1000L) / maxOf(1L, elapsed))
                                sampleStartMs = now
                                sampleStartBytes = received
                            } else if (sampleStartBytes == 0L && now > nowInit) {
                                state.recentRateBps.set((received * 1000L) / maxOf(1L, now - nowInit))
                            }
                            digest.update(buffer, 0, count)
                            output.write(buffer, 0, count)
                            if (lastEmitMs == 0L || now - lastEmitMs >= PROGRESS_THROTTLE_MS) {
                                lastEmitMs = now
                                events.offer(RaceEvent(RaceEvent.PROGRESS, state, null, null))
                            }
                        }
                        if (cancelGroup.isCancelled() || state.workerCancelled.get()) throw IOException("更新请求已取消")
                        if (state.readTimedOut.get()) throw IOException("下载源响应停滞")
                        output.fd.sync()
                    }
                }

                if (expectedAssetSize > 0L && received != expectedAssetSize) throw InvalidResponse("安装包下载不完整")
                if (!MessageDigest.isEqual(digest.digest(), hexToBytes(expectedSha))) {
                    throw ChecksumMismatchException("安装包 SHA-256 校验失败，文件可能已损坏")
                }
                synchronized(promotionLock) {
                    if (cancelGroup.isCancelled() || state.workerCancelled.get() || raceClosed.get()) {
                        throw IOException("更新请求已取消")
                    }
                    if (!wonRace.compareAndSet(false, true)) throw IOException("其他下载源已率先完成")
                    if (!state.partFile.renameTo(finalFile)) {
                        if (!finalFile.exists() || !finalFile.delete() || !state.partFile.renameTo(finalFile)) {
                            wonRace.set(false)
                            throw InvalidResponse("无法保存已校验的安装包")
                        }
                    }
                    promoted = true
                }
                state.finished.set(true)
                events.offer(RaceEvent(RaceEvent.SUCCEEDED, state, null, null))
            }
        } catch (err: Exception) {
            val wrapped = if (err is IOException && state.headerTimedOut.get() && !cancelGroup.isCancelled() && !state.workerCancelled.get()) {
                IOException("下载源连接超时", err)
            } else if (err is IOException && state.readTimedOut.get() && !cancelGroup.isCancelled() && !state.workerCancelled.get()) {
                IOException("下载源响应停滞", err)
            } else {
                err
            }
            state.finished.set(true)
            events.offer(RaceEvent(RaceEvent.FAILED, state, wrapped, null))
        } finally {
            state.finished.set(true)
            guard.cancel(false)
            state.activeCall.get()?.let { cancelGroup.unregister(it) }
            if (!promoted && state.partFile.exists()) state.partFile.delete()
            GLOBAL_ACTIVE_RACERS.decrementAndGet()
        }
    }

    fun downloadVerifiedFile(
        updatesDir: File,
        info: UpdateInfo,
        progressCallback: ProgressCallback?,
        cancelled: AtomicBoolean?,
        activeCall: AtomicReference<Call?>?,
        externalCancelGroup: DownloadCancelGroup? = null,
        client: OkHttpClient = HTTP_CLIENT,
        builtInMirrors: List<String> = BUILT_IN_MIRRORS,
        mirrorListUrls: List<String> = MIRRORHUB_LIST_URLS,
        policy: DownloadPolicy = DEFAULT_DOWNLOAD_POLICY
    ): File {
        if (!updatesDir.mkdirs() && !updatesDir.isDirectory) throw IOException("无法创建临时更新目录")
        val cancelGroup = externalCancelGroup ?: DownloadCancelGroup(cancelled)
        val downloadClient = client.newBuilder()
            .connectTimeout(policy.connectTimeoutMs, TimeUnit.MILLISECONDS)
            .readTimeout(policy.finalReadTimeoutMs, TimeUnit.MILLISECONDS)
            .build()
        val listClient = client.newBuilder()
            .connectTimeout(6, TimeUnit.SECONDS)
            .readTimeout(6, TimeUnit.SECONDS)
            .callTimeout(8, TimeUnit.SECONDS)
            .build()
        val watchdog = Executors.newSingleThreadScheduledExecutor { r ->
            Thread(r, "tampo-update-watchdog").apply { isDaemon = true }
        }
        val threadSeq = AtomicInteger(1)
        val racerPool = Executors.newCachedThreadPool { r ->
            Thread(r, "tampo-update-racer-${threadSeq.getAndIncrement()}").apply { isDaemon = true }
        }
        val userAgent = "Tampo-Android/${info.currentVersion}"
        val inFlight = ArrayList<RacerState>()
        val promotionLock = Any()
        val raceClosed = AtomicBoolean(false)
        var finalFile: File? = null
        var won = false
        try {
            if (cancelGroup.isCancelled()) throw IOException("用户取消更新")
            if (info.assetName.isEmpty() || info.assetName.contains('/') || info.assetName.contains('\\') || info.assetName.contains("..")) {
                throw SecurityException("非法安装包文件名")
            }
            val canonicalDir = updatesDir.canonicalPath + File.separator
            finalFile = File(updatesDir, info.assetName)
            if (!finalFile.canonicalPath.startsWith(canonicalDir)) throw SecurityException("非法安装包文件名")
            if (finalFile.exists()) finalFile.delete()

            progressCallback?.onProgress(0L, maxOf(0L, info.assetSize), null, 0L)

            val expectedSha = info.assetSha256 ?: fetchOfficialChecksum(
                downloadClient, watchdog, policy, info, userAgent, cancelled, activeCall, cancelGroup
            )
            if (!HEX_SHA256_PATTERN.matcher(expectedSha).matches()) {
                throw SecurityException("安装包 SHA-256 校验值格式无效")
            }
            if (cancelGroup.isCancelled()) throw IOException("用户取消更新")

            val now = monotonicNowMs()
            if (RECENT_FAILED_MIRRORS.size > 128) {
                RECENT_FAILED_MIRRORS.entries.removeIf { now - it.value >= FAILED_MIRROR_COOLDOWN_MS }
            }
            val healthyQueue = ArrayDeque<CandidateSource>()
            val coolingQueue = ArrayDeque<CandidateSource>()
            val seenUrls = HashSet<String>()
            val seenApexes = HashSet<String>()
            val healthyMirrors = ArrayList<CandidateSource>()
            val coolingMirrors = ArrayList<CandidateSource>()
            val official = CandidateSource(null, info.assetUrl, "github.com", UrlValidator { trustedUpdateUrl(it) }, true, false)

            if (info.mirrorBases.isNotEmpty()) {
                val combined = ArrayList<String>(info.mirrorBases).apply { addAll(builtInMirrors) }
                addMirrorCandidates(combined, MAX_DOWNLOAD_MIRRORS, info.assetUrl, now, seenUrls, seenApexes, healthyMirrors, coolingMirrors)
                healthyQueue.addAll(healthyMirrors)
                if (seenUrls.add(official.url)) healthyQueue.add(official)
                coolingQueue.addAll(coolingMirrors)
            } else {
                if (seenUrls.add(official.url)) healthyQueue.add(official)
                addMirrorCandidates(builtInMirrors, MAX_DOWNLOAD_MIRRORS, info.assetUrl, now, seenUrls, seenApexes, healthyMirrors, coolingMirrors)
                healthyQueue.addAll(healthyMirrors)
                coolingQueue.addAll(coolingMirrors)
            }

            val hasMirrorLists = mirrorListUrls.isNotEmpty()
            if (healthyQueue.isEmpty() && coolingQueue.isEmpty() && !hasMirrorLists) {
                throw IOException("缺少可用的下载源")
            }

            val events = LinkedBlockingQueue<RaceEvent>()
            val wonRace = AtomicBoolean(false)
            val slotSeq = AtomicInteger(0)
            var dynamicStarted = false
            var dynamicDone = !hasMirrorLists
            var lastFailure: Exception? = null
            var leader: RacerState? = null
            var loserCutActive = false
            val raceStartMs = monotonicNowMs()
            var lastLaunchMs = raceStartMs
            var rehedgeProtectUntilMs = 0L
            var maxEmittedBytes = 0L
            var maxEmittedPercent: Int? = null
            var lastProgressEmitMs = 0L
            var hasValidProgress = false

            fun launch(src: CandidateSource): Boolean {
                if (GLOBAL_ACTIVE_RACERS.get() >= MAX_GLOBAL_RACER_THREADS) return false
                val slot = slotSeq.getAndIncrement()
                val partFile = File(updatesDir, "${info.assetName}.r$slot.part")
                if (!partFile.canonicalPath.startsWith(canonicalDir)) return false
                val state = RacerState(slot, src, partFile, monotonicNowMs() + policy.responseHeaderTimeoutMs)
                inFlight.add(state)
                GLOBAL_ACTIVE_RACERS.incrementAndGet()
                return try {
                    racerPool.execute {
                        runRacer(
                            downloadClient, watchdog, policy, state, finalFile, info.assetSize, expectedSha,
                            userAgent, cancelGroup, wonRace, raceClosed, promotionLock, events
                        )
                    }
                    true
                } catch (_: RuntimeException) {
                    GLOBAL_ACTIVE_RACERS.decrementAndGet()
                    inFlight.remove(state)
                    false
                }
            }

            fun triggerDynamic() {
                if (GLOBAL_ACTIVE_RACERS.get() >= MAX_GLOBAL_RACER_THREADS) {
                    dynamicStarted = true
                    dynamicDone = true
                    return
                }
                dynamicStarted = true
                val excludeSnapshot = HashSet(seenApexes)
                GLOBAL_ACTIVE_RACERS.incrementAndGet()
                try {
                    racerPool.execute {
                        try {
                            val nodes = fetchDynamicMirrors(listClient, mirrorListUrls, info.currentVersion, excludeSnapshot, null, cancelGroup, cancelled)
                            events.offer(RaceEvent(RaceEvent.DYNAMIC_READY, null, null, nodes))
                        } finally {
                            GLOBAL_ACTIVE_RACERS.decrementAndGet()
                        }
                    }
                } catch (_: RuntimeException) {
                    GLOBAL_ACTIVE_RACERS.decrementAndGet()
                    dynamicDone = true
                }
            }

            val activeApexes = HashSet<String>()
            repeat(policy.initialConcurrency) {
                if (healthyQueue.isNotEmpty()) {
                    val next = pollDistinctApex(healthyQueue, activeApexes) ?: healthyQueue.pollFirst()
                    if (next != null) {
                        if (launch(next)) {
                            activeApexes.add(next.apex)
                            lastLaunchMs = monotonicNowMs()
                        } else if (GLOBAL_ACTIVE_RACERS.get() >= MAX_GLOBAL_RACER_THREADS) {
                            healthyQueue.addFirst(next)
                            return@repeat
                        }
                    }
                } else if (inFlight.isEmpty() && coolingQueue.isNotEmpty()) {
                    val next = pollDistinctApex(coolingQueue, activeApexes) ?: coolingQueue.pollFirst()
                    if (next != null) {
                        if (launch(next)) {
                            activeApexes.add(next.apex)
                            lastLaunchMs = monotonicNowMs()
                        } else if (GLOBAL_ACTIVE_RACERS.get() >= MAX_GLOBAL_RACER_THREADS) {
                            coolingQueue.addFirst(next)
                            return@repeat
                        }
                    }
                }
            }

            if (inFlight.isEmpty() && hasMirrorLists && !cancelGroup.isCancelled()) {
                triggerDynamic()
            } else if (inFlight.isEmpty() && GLOBAL_ACTIVE_RACERS.get() >= MAX_GLOBAL_RACER_THREADS) {
                throw IOException("网络请求繁忙，请稍后重试")
            }

            while (inFlight.isNotEmpty() || healthyQueue.isNotEmpty() || coolingQueue.isNotEmpty() || !dynamicDone) {
                if (cancelGroup.isCancelled()) throw IOException("用户取消更新")
                val batch = ArrayList<RaceEvent>()
                val evFirst = events.poll(120L, TimeUnit.MILLISECONDS)
                if (evFirst != null) {
                    batch.add(evFirst)
                    events.drainTo(batch)
                }
                for (ev in batch) {
                    when (ev.type) {
                        RaceEvent.DYNAMIC_READY -> {
                            dynamicDone = true
                            val bases = ev.dynamicBases
                            if (!bases.isNullOrEmpty()) {
                                val dh = ArrayList<CandidateSource>()
                                val dc = ArrayList<CandidateSource>()
                                addMirrorCandidates(bases, MAX_DYNAMIC_DOWNLOAD_MIRRORS, info.assetUrl, monotonicNowMs(), seenUrls, seenApexes, dh, dc)
                                healthyQueue.addAll(dh)
                                coolingQueue.addAll(dc)
                            }
                        }
                        RaceEvent.SUCCEEDED -> {
                            if (cancelGroup.isCancelled()) throw IOException("用户取消更新")
                            won = true
                            ev.racer?.source?.let { src ->
                                if (!src.isOfficial && src.mirrorBase != null) RECENT_FAILED_MIRRORS.remove(src.mirrorBase)
                            }
                            for (other in inFlight) if (other !== ev.racer) other.cancel()
                            val totalDone = maxOf(ev.racer?.receivedBytes?.get() ?: 0L, info.assetSize)
                            progressCallback?.onProgress(totalDone, totalDone, 100, ev.racer?.recentRateBps?.get() ?: 0L)
                            return finalFile
                        }
                        RaceEvent.FAILED -> {
                            val failed = ev.racer ?: continue
                            inFlight.remove(failed)
                            if (failed === leader) {
                                leader = null
                                loserCutActive = false
                            }
                            if (!failed.workerCancelled.get() && !cancelGroup.isCancelled()) {
                                lastFailure = ev.error ?: IOException("下载源失败")
                                if (!failed.source.isOfficial && failed.source.mirrorBase != null) {
                                    RECENT_FAILED_MIRRORS[failed.source.mirrorBase] = monotonicNowMs()
                                }
                            }
                        }
                    }
                }

                if (cancelGroup.isCancelled()) throw IOException("用户取消更新")
                val tickNow = monotonicNowMs()
                activeApexes.clear()
                var best: RacerState? = null
                for (r in inFlight) {
                    if (r.workerCancelled.get()) continue
                    activeApexes.add(r.source.apex)
                    if (r.headersValid.get()) {
                        val bytes = r.receivedBytes.get()
                        if (bytes >= minOf(policy.validProgressBytes, maxOf(1L, info.assetSize))) {
                            hasValidProgress = true
                        }
                        if (best == null || bytes > best.receivedBytes.get()) best = r
                    }
                }
                if (best != null) leader = best

                if (progressCallback != null && leader != null && leader!!.headersValid.get()) {
                    val rec = leader!!.receivedBytes.get()
                    val total = maxOf(leader!!.totalBytes.get(), info.assetSize)
                    val speed = leader!!.recentRateBps.get()
                    if (rec > maxEmittedBytes && (lastProgressEmitMs == 0L || tickNow - lastProgressEmitMs >= PROGRESS_THROTTLE_MS)) {
                        maxEmittedBytes = rec
                        lastProgressEmitMs = tickNow
                        val pct = if (total > 0L) minOf(99, Math.round(rec * 100.0 / total).toInt()) else null
                        if (pct != null && (maxEmittedPercent == null || pct > maxEmittedPercent!!)) {
                            maxEmittedPercent = pct
                        }
                        progressCallback.onProgress(maxEmittedBytes, total, maxEmittedPercent, speed)
                    }
                }

                val leaderIdleMs = leader?.let { tickNow - it.lastProgressMs.get() } ?: 0L
                if (leader != null && !loserCutActive && leaderIdleMs < policy.leaderStallMs &&
                    tickNow >= rehedgeProtectUntilMs &&
                    leader!!.receivedBytes.get() >= policy.fastLeaderMinBytes &&
                    leader!!.recentRateBps.get() >= policy.fastLeaderRateBps
                ) {
                    loserCutActive = true
                    leader!!.slowSinceMs.set(0L)
                    for (other in inFlight) if (other !== leader) other.cancel()
                }

                var liveCount = inFlight.count { !it.workerCancelled.get() }
                var leaderStruggling = false
                if (leader != null && (loserCutActive || (hasValidProgress && liveCount == 1)) && tickNow >= rehedgeProtectUntilMs) {
                    val rate = leader!!.recentRateBps.get()
                    if (leaderIdleMs >= policy.leaderStallMs) {
                        leaderStruggling = true
                    } else if (rate in 1 until policy.slowLeaderRateBps) {
                        val slowStart = leader!!.slowSinceMs.get()
                        if (slowStart == 0L) leader!!.slowSinceMs.set(tickNow)
                        else if (tickNow - slowStart >= policy.slowLeaderWindowMs) leaderStruggling = true
                    } else {
                        leader!!.slowSinceMs.set(0L)
                    }
                }

                val needDynamic = hasMirrorLists && !dynamicStarted && (
                    (inFlight.isEmpty() && healthyQueue.isEmpty() && coolingQueue.isEmpty()) ||
                        (!hasValidProgress && (tickNow - raceStartMs >= policy.hedgeDelayMs || healthyQueue.isEmpty())) ||
                        leaderStruggling
                    )
                if (needDynamic) triggerDynamic()

                val targetToLaunch = when {
                    leaderStruggling && leader != null -> {
                        loserCutActive = false
                        leader!!.recentRateBps.set(0L)
                        leader!!.slowSinceMs.set(0L)
                        rehedgeProtectUntilMs = tickNow + policy.hedgeDelayMs
                        minOf(2, minOf(maxOf(0, policy.maxConcurrency - liveCount), maxOf(0, (policy.maxConcurrency + 2) - inFlight.size)))
                    }
                    liveCount == 0 -> minOf(policy.initialConcurrency, maxOf(0, policy.maxConcurrency - inFlight.size))
                    !hasValidProgress && !loserCutActive && tickNow - lastLaunchMs >= policy.hedgeDelayMs && inFlight.size < policy.maxConcurrency -> 1
                    !hasValidProgress && !loserCutActive && liveCount < policy.initialConcurrency && healthyQueue.isNotEmpty() && inFlight.size < policy.maxConcurrency -> 1
                    else -> 0
                }
                repeat(targetToLaunch) {
                    val allowCooling = liveCount == 0 || !hasValidProgress || leaderStruggling
                    val next = (if (allowCooling) pollNextCandidate(healthyQueue, coolingQueue, activeApexes, true)
                    else pollDistinctApex(healthyQueue, activeApexes)) ?: healthyQueue.pollFirst() ?: return@repeat
                    if (!launch(next)) {
                        if (next.cooling) coolingQueue.addFirst(next) else healthyQueue.addFirst(next)
                        return@repeat
                    }
                    activeApexes.add(next.apex)
                    liveCount++
                    lastLaunchMs = monotonicNowMs()
                }
                if (inFlight.isEmpty() && GLOBAL_ACTIVE_RACERS.get() >= MAX_GLOBAL_RACER_THREADS &&
                    (healthyQueue.isNotEmpty() || coolingQueue.isNotEmpty())
                ) {
                    throw IOException("网络请求繁忙，请稍后重试")
                }
            }
            throw lastFailure ?: IOException("所有下载源均失败")
        } finally {
            for (r in inFlight) r.cancel()
            synchronized(promotionLock) {
                raceClosed.set(true)
                if (!won && finalFile != null && finalFile.exists()) finalFile.delete()
            }
            racerPool.shutdownNow()
            watchdog.shutdownNow()
            try { racerPool.awaitTermination(500L, TimeUnit.MILLISECONDS) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
        }
    }

    @Suppress("DEPRECATION")
    private fun extractCertSha256Set(pkgInfo: PackageInfo): Set<String> {
        val out = HashSet<String>()
        try {
            val sigs = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                val info = pkgInfo.signingInfo
                if (info == null) emptyArray()
                else if (info.hasMultipleSigners()) info.apkContentsSigners
                else info.signingCertificateHistory
            } else {
                pkgInfo.signatures ?: emptyArray()
            }
            val md = MessageDigest.getInstance("SHA-256")
            for (sig in sigs) {
                if (sig == null) continue
                out.add(md.digest(sig.toByteArray()).joinToString("") { "%02x".format(it) })
            }
        } catch (_: Exception) {
        }
        return out
    }

    @Suppress("DEPRECATION")
    fun downloadAndVerifyApk(
        context: Context,
        info: UpdateInfo,
        progressCallback: ProgressCallback?,
        cancelGroup: DownloadCancelGroup?,
        cancelled: AtomicBoolean,
        activeCall: AtomicReference<Call?>,
        updateSubdirName: String
    ): File {
        if (!updateSubdirName.matches(Regex("^gen-\\d+$"))) throw SecurityException("非法更新目录名")
        cleanupStaleUpdates(context, updateSubdirName)
        val updatesDir = File(File(context.cacheDir, "updates"), updateSubdirName)
        if (!updatesDir.mkdirs() && !updatesDir.isDirectory) throw IOException("无法创建临时更新目录")

        var success = false
        try {
            val finalFile = downloadVerifiedFile(
                updatesDir, info, progressCallback, cancelled, activeCall, cancelGroup,
                HTTP_CLIENT, BUILT_IN_MIRRORS, MIRRORHUB_LIST_URLS, DEFAULT_DOWNLOAD_POLICY
            )

            val pm = context.packageManager
            val sigFlag = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                PackageManager.GET_SIGNING_CERTIFICATES
            } else {
                PackageManager.GET_SIGNATURES
            }
            val apk = pm.getPackageArchiveInfo(finalFile.path, sigFlag)
            val installed = pm.getPackageInfo(context.packageName, sigFlag)

            if (apk == null ||
                context.packageName != apk.packageName ||
                info.latestVersion != apk.versionName ||
                PackageInfoCompat.getLongVersionCode(apk) <= PackageInfoCompat.getLongVersionCode(installed)
            ) {
                throw SecurityException("安装包与当前应用或发布版本不匹配，请查看发布页")
            }
            if (!verifySigningCertMatch(extractCertSha256Set(installed), extractCertSha256Set(apk))) {
                throw SecurityException("安装包签名证书与当前应用不一致，已拒绝安装")
            }
            success = true
            return finalFile
        } finally {
            if (!success) cleanupUpdateSubdir(context, updateSubdirName)
        }
    }

    fun buildInstallIntent(context: Context, apkFile: File): Intent {
        val contentUri: Uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apkFile)
        return Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(contentUri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
    }

    fun isDebuggable(context: Context): Boolean {
        return (context.applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE) != 0
    }

    private fun hexToBytes(hex: String): ByteArray {
        val result = ByteArray(hex.length / 2)
        for (i in result.indices) {
            result[i] = hex.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
        return result
    }
}
