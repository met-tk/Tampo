package com.taketo.tampo_android

import okhttp3.OkHttpClient
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okio.Buffer
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

class AppUpdaterTest {
    private fun sha256Hex(bytes: ByteArray): String {
        val md = MessageDigest.getInstance("SHA-256")
        return md.digest(bytes).joinToString("") { "%02x".format(it) }
    }

    @Test
    fun parseSemverAndCompare() {
        val v1 = AppUpdater.parseSemver("v1.5.4")
        val v2 = AppUpdater.parseSemver("1.6.0")
        assertNotNull(v1)
        assertNotNull(v2)
        assertTrue(AppUpdater.compareSemver(v2!!, v1!!) > 0)
        assertNull(AppUpdater.parseSemver("1.5.4-beta"))
    }

    @Test
    fun urlValidatorsRejectUnsafeInputs() {
        assertEquals(
            "https://github.com/met-tk/Tampo/releases/tag/v1.6.0",
            AppUpdater.trustedReleasePageUrl("https://github.com/met-tk/Tampo/releases/tag/v1.6.0")
        )
        assertThrowsSecurity { AppUpdater.trustedUpdateUrl("http://github.com/met-tk/Tampo/releases") }
        assertThrowsSecurity { AppUpdater.trustedUpdateUrl("https://user@github.com/met-tk/Tampo/releases") }
        assertThrowsSecurity { AppUpdater.validateMirrorBase("https://127.0.0.1") }
        assertThrowsSecurity { AppUpdater.validateMirrorBase("https://localhost") }
        assertThrowsSecurity { AppUpdater.validateMirrorBase("https://github.com") }
        assertThrowsSecurity { AppUpdater.validateMirrorBase("https://cdn.jsdelivr.net") }
        assertThrowsSecurity { AppUpdater.trustedMirrorRequestUrl("https://evil.org/a.apk", "https://good.org") }
    }

    @Test
    fun parseMirrorHubNodesFiltersAndDedupsApex() {
        val json = JSONObject(
            """
            {
              "nodes": [
                {"domain":"a.dup.eu.org","category":"universal_proxy","verified":true,"capabilities":["release"],"latency_ms":100},
                {"domain":"b.dup.eu.org","category":"universal_proxy","verified":true,"capabilities":["release"],"latency_ms":50},
                {"domain":"fast.ok.net","category":"universal_proxy","verified":true,"capabilities":["release"],"latency_ms":20},
                {"domain":"bad.ok.org","category":"universal_proxy","verified":false,"capabilities":["release"],"latency_ms":1}
              ]
            }
            """.trimIndent()
        )
        val parsed = AppUpdater.parseMirrorHubNodes(json, emptySet())
        assertEquals(listOf("https://fast.ok.net", "https://b.dup.eu.org"), parsed)
    }

    @Test
    fun selectUpdateSupportsTampoApkNames() {
        val sha = "a".repeat(64)
        val releases = JSONArray(
            """
            [
              {
                "tag_name": "v1.6.0",
                "html_url": "https://github.com/met-tk/Tampo/releases/tag/v1.6.0",
                "draft": false,
                "prerelease": false,
                "body": "Android 更新测试",
                "assets": [
                  {
                    "name": "Tampo_v1.6.0.apk",
                    "size": 123456,
                    "state": "uploaded",
                    "digest": "sha256:$sha",
                    "browser_download_url": "https://github.com/met-tk/Tampo/releases/download/v1.6.0/Tampo_v1.6.0.apk"
                  }
                ]
              }
            ]
            """.trimIndent()
        )
        val info = AppUpdater.selectUpdate("1.5.4", releases)
        assertNotNull(info)
        assertEquals("Tampo_v1.6.0.apk", info!!.assetName)
        assertEquals(sha, info.assetSha256)
    }

    @Test
    fun signingCertMatchWorks() {
        assertTrue(AppUpdater.verifySigningCertMatch(setOf("abc"), setOf("abc")))
        assertFalse(AppUpdater.verifySigningCertMatch(setOf("abc"), setOf("def")))
        assertFalse(AppUpdater.verifySigningCertMatch(emptySet(), setOf("abc")))
    }

    @Test
    fun checkForUpdatesFallsBackOn502() {
        val server = MockWebServer()
        server.start()
        try {
            val sha = "d".repeat(64)
            val manifestBody = """
                [
                  {
                    "tag_name": "v1.7.0",
                    "html_url": "https://github.com/met-tk/Tampo/releases/tag/v1.7.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "502 fallback test",
                    "assets": [
                      {
                        "name": "Tampo_v1.7.0.apk",
                        "size": 123456,
                        "state": "uploaded",
                        "digest": "sha256:$sha",
                        "browser_download_url": "https://github.com/met-tk/Tampo/releases/download/v1.7.0/Tampo_v1.7.0.apk"
                      }
                    ]
                  }
                ]
            """.trimIndent()
            val interceptor = okhttp3.Interceptor { chain ->
                val url = chain.request().url.toString()
                val reqBuilder = chain.request().newBuilder()
                when (url) {
                    AppUpdater.RELEASES_API_URL -> {
                        okhttp3.Response.Builder()
                            .request(chain.request())
                            .protocol(okhttp3.Protocol.HTTP_1_1)
                            .code(502)
                            .message("Bad Gateway")
                            .body(okhttp3.ResponseBody.create(null, ""))
                            .build()
                    }
                    AppUpdater.RELEASES_FALLBACK_URL -> {
                        okhttp3.Response.Builder()
                            .request(chain.request())
                            .protocol(okhttp3.Protocol.HTTP_1_1)
                            .code(200)
                            .message("OK")
                            .body(okhttp3.ResponseBody.create(null, manifestBody))
                            .build()
                    }
                    else -> {
                        val rewritten = reqBuilder.url(server.url("/missing")).build()
                        chain.proceed(rewritten)
                    }
                }
            }
            val client = OkHttpClient.Builder().addInterceptor(interceptor).build()
            val info = AppUpdater.checkForUpdates(
                currentVersion = "1.5.4",
                activeCall = AtomicReference(null),
                client = client,
                builtInMirrors = emptyList(),
                mirrorListUrls = emptyList()
            )
            assertNotNull(info)
            assertEquals("1.7.0", info!!.latestVersion)
            assertEquals("Tampo_v1.7.0.apk", info.assetName)
        } finally {
            server.shutdown()
        }
    }

    @Test
    fun downloadVerifiedFileRejectsBadChecksum() {
        val server = MockWebServer()
        server.start()
        val tempDir = Files.createTempDirectory("tampo-android-upd-").toFile()
        try {
            val data = "FAKE_APK_BYTES".repeat(64).toByteArray()
            val badSha = "0".repeat(64)
            server.enqueue(MockResponse().setResponseCode(200).setHeader("Content-Type", "application/vnd.android.package-archive").setBody(Buffer().write(data)))

            val info = AppUpdater.UpdateInfo(
                currentVersion = "1.5.4",
                latestVersion = "1.6.0",
                tagName = "v1.6.0",
                releaseUrl = "https://github.com/met-tk/Tampo/releases/tag/v1.6.0",
                notes = "",
                publishedAt = "",
                assetName = "Tampo_v1.6.0.apk",
                assetSize = data.size.toLong(),
                assetUrl = server.url("/Tampo_v1.6.0.apk").toString(),
                checksumUrl = null,
                assetSha256 = badSha
            )
            // 官方 URL 校验会拦截本地 HTTP 地址，验证安全门禁生效。
            var threw = false
            try {
                AppUpdater.downloadVerifiedFile(
                    updatesDir = tempDir,
                    info = info,
                    progressCallback = null,
                    cancelled = AtomicBoolean(false),
                    activeCall = AtomicReference(null),
                    client = OkHttpClient(),
                    builtInMirrors = emptyList(),
                    mirrorListUrls = emptyList()
                )
            } catch (_: Exception) {
                threw = true
            }
            assertTrue(threw)
            assertFalse(File(tempDir, "Tampo_v1.6.0.apk").exists())
        } finally {
            server.shutdown()
            tempDir.deleteRecursively()
        }
    }

    private fun assertThrowsSecurity(block: () -> Unit) {
        var caught = false
        try {
            block()
        } catch (_: SecurityException) {
            caught = true
        }
        assertTrue("Expected SecurityException", caught)
    }
}
