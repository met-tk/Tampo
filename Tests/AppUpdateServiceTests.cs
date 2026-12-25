using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NihongoVocab.Installer;
using NihongoVocab.Models;
using NihongoVocab.Services;

namespace Tampo.Tests
{
    public class AppUpdateServiceTests
    {
        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
            public ConcurrentQueue<string> RequestedUrls { get; } = new();

            public FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri != null)
                    RequestedUrls.Enqueue(request.RequestUri.AbsoluteUri);
                return _responder(request, cancellationToken);
            }
        }

        private static string Sha256Hex(byte[] bytes)
            => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        private static string BuildReleaseJson(
            string tag = "v1.6.4",
            string assetName = "Tampo_Setup_v1.6.4.exe",
            long size = 1024,
            string? sha256 = null,
            bool draft = false,
            bool prerelease = false,
            string? body = "修复若干问题\n优化更新体验")
        {
            string ver = tag.TrimStart('v');
            string digestPart = sha256 != null ? $",\"digest\":\"sha256:{sha256}\"" : string.Empty;
            string escapedBody = JsonSerializer.Serialize(body ?? string.Empty);
            return $$"""
            [
              {
                "tag_name": "{{tag}}",
                "html_url": "https://github.com/met-tk/Tampo/releases/tag/{{tag}}",
                "draft": {{draft.ToString().ToLowerInvariant()}},
                "prerelease": {{prerelease.ToString().ToLowerInvariant()}},
                "published_at": "2026-12-25T10:00:00Z",
                "body": {{escapedBody}},
                "assets": [
                  {
                    "name": "{{assetName}}",
                    "size": {{size}},
                    "state": "uploaded",
                    "browser_download_url": "https://github.com/met-tk/Tampo/releases/download/{{tag}}/{{assetName}}"{{digestPart}}
                  },
                  {
                    "name": "Tampo-v{{ver}}-SHA256SUMS.txt",
                    "size": 120,
                    "state": "uploaded",
                    "browser_download_url": "https://github.com/met-tk/Tampo/releases/download/{{tag}}/Tampo-v{{ver}}-SHA256SUMS.txt"
                  }
                ]
              }
            ]
            """;
        }

        [Theory]
        [InlineData("1.6.3", "1.6.4", -1)]
        [InlineData("v1.6.4", "1.6.4", 0)]
        [InlineData("1.7.0", "1.6.9", 1)]
        public void SemverCompare_Works(string a, string b, int expected)
        {
            Assert.Equal(expected, AppUpdateService.CompareSemver(a, b));
        }

        [Theory]
        [InlineData("https://api.github.com/repos/met-tk/Tampo/releases")]
        [InlineData("https://github.com/met-tk/Tampo/releases/latest/download/Tampo-updates.json")]
        [InlineData("https://objects.githubusercontent.com/github-production-release-asset/test")]
        public void ValidateTrustedGitHubUrl_AllowsOfficialHosts(string url)
        {
            Assert.StartsWith("https://", AppUpdateService.ValidateTrustedGitHubUrl(url));
        }

        [Theory]
        [InlineData("http://github.com/met-tk/Tampo/releases")]
        [InlineData("https://user:pass@github.com/met-tk/Tampo/releases")]
        [InlineData("https://evil.example.com/met-tk/Tampo/releases")]
        [InlineData("https://github.com:8443/met-tk/Tampo/releases")]
        public void ValidateTrustedGitHubUrl_RejectsUntrusted(string url)
        {
            Assert.Throws<InvalidOperationException>(() => AppUpdateService.ValidateTrustedGitHubUrl(url));
        }

        [Theory]
        [InlineData("https://github.com/met-tk/Tampo/releases/%2e%2e/other")]
        [InlineData("https://github.com/met-tk/Tampo/releases/tag%2fv1.7.0")]
        public void ValidateTrustedReleasePageUrl_RejectsEncodedTraversal(string url)
        {
            Assert.Throws<InvalidOperationException>(() => AppUpdateService.ValidateTrustedReleasePageUrl(url));
        }

        [Theory]
        [InlineData("https://127.0.0.1")]
        [InlineData("https://localhost")]
        [InlineData("https://internal.local")]
        [InlineData("https://mirror.example/path")]
        [InlineData("https://mirror.example?a=1")]
        [InlineData("https://github.com")]
        [InlineData("https://cdn.jsdelivr.net")]
        [InlineData("https://user@mirror.example")]
        public void ValidateMirrorBase_RejectsUnsafe(string mirror)
        {
            Assert.Throws<InvalidOperationException>(() => AppUpdateService.ValidateMirrorBase(mirror));
        }

        [Fact]
        public void ValidateMirrorRequestUrl_RejectsCrossHostRedirect()
        {
            Assert.Throws<InvalidOperationException>(() =>
                AppUpdateService.ValidateTrustedMirrorRequestUrl("https://evil.org/file.exe", "https://good.org"));
            Assert.Equal("https://good.org/a/b", AppUpdateService.ValidateTrustedMirrorRequestUrl("https://good.org/a/b", "https://good.org"));
        }

        [Fact]
        public void ParseMirrorHubNodes_FiltersSortsAndDedupsApex()
        {
            string json = """
            {
              "nodes": [
                {"domain": "a.dup.eu.org", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 200},
                {"domain": "b.dup.eu.org", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 100},
                {"domain": "fast.good.net", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 50},
                {"domain": "unverified.org", "category": "universal_proxy", "verified": false, "capabilities": ["release"], "latency_ms": 10},
                {"domain": "norelease.org", "category": "universal_proxy", "verified": true, "capabilities": ["raw"], "latency_ms": 10},
                {"domain": "blocked.com.cn", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 20}
              ]
            }
            """;
            using var doc = JsonDocument.Parse(json);
            var nodes = AppUpdateService.ParseMirrorHubNodes(doc.RootElement, new HashSet<string> { "blocked.com.cn" });
            Assert.Equal(2, nodes.Count);
            Assert.Equal("https://fast.good.net", nodes[0]);
            Assert.Equal("https://b.dup.eu.org", nodes[1]);
        }

        [Fact]
        public void SelectBestWindowsRelease_PrefersUpdateExeAndSkipsPrerelease()
        {
            string json = """
            [
              {
                "tag_name": "v1.7.0",
                "html_url": "https://github.com/met-tk/Tampo/releases/tag/v1.7.0",
                "draft": false,
                "prerelease": true,
                "assets": [
                  {"name": "Tampo_Setup_v1.7.0.exe", "size": 1000, "state": "uploaded", "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "browser_download_url": "https://github.com/met-tk/Tampo/releases/download/v1.7.0/Tampo_Setup_v1.7.0.exe"}
                ]
              },
              {
                "tag_name": "v1.6.4",
                "html_url": "https://github.com/met-tk/Tampo/releases/tag/v1.6.4",
                "draft": false,
                "prerelease": false,
                "assets": [
                  {"name": "Tampo_Setup_v1.6.4.exe", "size": 2000, "state": "uploaded", "digest": "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "browser_download_url": "https://github.com/met-tk/Tampo/releases/download/v1.6.4/Tampo_Setup_v1.6.4.exe"},
                  {"name": "Tampo_Update_v1.6.4.exe", "size": 2000, "state": "uploaded", "digest": "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", "browser_download_url": "https://github.com/met-tk/Tampo/releases/download/v1.6.4/Tampo_Update_v1.6.4.exe"}
                ]
              }
            ]
            """;
            using var doc = JsonDocument.Parse(json);
            var info = AppUpdateService.SelectBestWindowsRelease(doc.RootElement, "1.6.3", AppInstallMode.Installed);
            Assert.NotNull(info);
            Assert.Equal("1.6.4", info!.LatestVersion);
            Assert.Equal("Tampo_Update_v1.6.4.exe", info.AssetName);
            Assert.True(info.CanAutoUpdate);
        }

        [Fact]
        public async Task FindUpdateAsync_FallsBackFromApi429ToManifest()
        {
            string sha = new('a', 64);
            string manifest = BuildReleaseJson("v1.6.4", "Tampo_Setup_v1.6.4.exe", 1024, sha);
            var handler = new FakeHandler((req, ct) =>
            {
                if (req.RequestUri!.AbsoluteUri == AppUpdateService.ReleasesApiUrl)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                if (req.RequestUri.AbsoluteUri == AppUpdateService.ReleasesManifestUrl)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest, Encoding.UTF8, "application/json") });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var svc = new AppUpdateService("1.6.3", modeOverride: AppInstallMode.Installed, httpHandler: handler);
            var found = await svc.FindUpdateAsync();
            Assert.NotNull(found);
            Assert.Equal("1.6.4", found!.LatestVersion);
        }

        [Fact]
        public async Task FindUpdateAsync_FallsBackToOfficialManifestOn502()
        {
            string sha = new('d', 64);
            string manifest = BuildReleaseJson("v1.6.4", "Tampo_Setup_v1.6.4.exe", 1024, sha);
            var handler = new FakeHandler((req, ct) =>
            {
                if (req.RequestUri!.AbsoluteUri == AppUpdateService.ReleasesApiUrl)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                if (req.RequestUri.AbsoluteUri == AppUpdateService.ReleasesManifestUrl)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest, Encoding.UTF8, "application/json") });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var svc = new AppUpdateService("1.6.3", modeOverride: AppInstallMode.Installed, httpHandler: handler);
            var found = await svc.FindUpdateAsync();
            Assert.NotNull(found);
            Assert.Equal("1.6.4", found!.LatestVersion);
        }

        [Fact]
        public async Task FindUpdateAsync_RejectsSybilDynamicMirrorsWithoutBuiltInVote()
        {
            string sha = new('b', 64);
            string manifest = BuildReleaseJson("v1.6.4", "Tampo_Setup_v1.6.4.exe", 1024, sha);
            string hub = """
            {
              "nodes": [
                {"domain": "evil1.example.org", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 10},
                {"domain": "evil2.example.net", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 20}
              ]
            }
            """;

            var handler = new FakeHandler((req, ct) =>
            {
                string host = req.RequestUri!.Host;
                if (host is "api.github.com" or "github.com")
                    throw new HttpRequestException("offline");
                if (host == "cdn.jsdelivr.net")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(hub, Encoding.UTF8, "application/json") });
                if (host is "evil1.example.org" or "evil2.example.net")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest, Encoding.UTF8, "application/json") });
                throw new HttpRequestException("builtin down");
            });

            using var svc = new AppUpdateService(
                currentVersion: "1.6.3",
                modeOverride: AppInstallMode.Installed,
                httpHandler: handler,
                builtInMirrors: new[] { "https://builtin1.test.org", "https://builtin2.test.net" },
                mirrorListUrls: new[] { "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json" });

            await Assert.ThrowsAnyAsync<Exception>(() => svc.FindUpdateAsync());
        }

        [Fact]
        public async Task FindUpdateAsync_AcceptsBuiltInPlusDynamicConsensus()
        {
            string sha = new('c', 64);
            string manifest = BuildReleaseJson("v1.6.4", "Tampo_Setup_v1.6.4.exe", 1024, sha);
            string hub = """
            {
              "nodes": [
                {"domain": "dyn1.example.net", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 10}
              ]
            }
            """;

            var handler = new FakeHandler((req, ct) =>
            {
                string host = req.RequestUri!.Host;
                if (host is "api.github.com" or "github.com")
                    throw new HttpRequestException("offline");
                if (host == "cdn.jsdelivr.net")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(hub, Encoding.UTF8, "application/json") });
                if (host is "builtin1.test.org" or "dyn1.example.net")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest, Encoding.UTF8, "application/json") });
                throw new HttpRequestException("down");
            });

            using var svc = new AppUpdateService(
                currentVersion: "1.6.3",
                modeOverride: AppInstallMode.Installed,
                httpHandler: handler,
                builtInMirrors: new[] { "https://builtin1.test.org" },
                mirrorListUrls: new[] { "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json" });

            var info = await svc.FindUpdateAsync();
            Assert.NotNull(info);
            Assert.Equal("1.6.4", info!.LatestVersion);
            // 安全红线：Windows 无签名安装包禁止仅凭镜像共识提供的哈希静默自动执行
            Assert.False(info.CanAutoUpdate);
            Assert.Null(info.Sha256);
            Assert.Null(info.AssetUrl);
            Assert.Empty(info.MirrorBases);
        }

        [Fact]
        public async Task DownloadVerifiedAssetAsync_RacesMirrorsRejectsHtmlAndTamperedSha()
        {
            byte[] payload = Encoding.UTF8.GetBytes(new string('T', 8192));
            string validSha = Sha256Hex(payload);
            byte[] tampered = (byte[])payload.Clone();
            tampered[0] ^= 0xFF;

            string tempDir = Path.Combine(Path.GetTempPath(), $"tampo-upd-test-{Guid.NewGuid():N}");
            try
            {
                var handler = new FakeHandler((req, ct) =>
                {
                    string host = req.RequestUri!.Host;
                    if (host == "html.bad.org")
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("<html>blocked</html>", Encoding.UTF8, "text/html")
                        });
                    }
                    if (host == "tampered.bad.net")
                    {
                        var content = new ByteArrayContent(tampered);
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        content.Headers.ContentLength = tampered.Length;
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
                    }
                    if (host == "good.mirror.org")
                    {
                        var content = new ByteArrayContent(payload);
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        content.Headers.ContentLength = payload.Length;
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
                    }
                    throw new HttpRequestException("offline");
                });

                var info = new ReleaseUpdateInfo(
                    "1.6.3", "1.6.4", "v1.6.4",
                    "https://github.com/met-tk/Tampo/releases/tag/v1.6.4",
                    "notes", "", AppInstallMode.Installed, true,
                    "Tampo_Setup_v1.6.4.exe", payload.Length,
                    "https://github.com/met-tk/Tampo/releases/download/v1.6.4/Tampo_Setup_v1.6.4.exe",
                    validSha, null,
                    new[] { "https://html.bad.org", "https://tampered.bad.net", "https://good.mirror.org" });

                using var svc = new AppUpdateService(
                    "1.6.3",
                    dataDir: tempDir,
                    modeOverride: AppInstallMode.Installed,
                    httpHandler: handler,
                    builtInMirrors: Array.Empty<string>(),
                    mirrorListUrls: Array.Empty<string>());

                string file = await svc.DownloadVerifiedAssetAsync(info, tempDir, null, CancellationToken.None);
                Assert.True(File.Exists(file));
                Assert.Equal(validSha, Sha256Hex(await File.ReadAllBytesAsync(file)));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void InstallEngine_PortableAtomicSwapAndRollbackOnBadPayload()
        {
            string root = Path.Combine(Path.GetTempPath(), $"tampo-inst-test-{Guid.NewGuid():N}");
            string target = Path.Combine(root, "Tampo");
            try
            {
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "Tampo.exe"), "OLD_BINARY");
                File.WriteAllText(Path.Combine(target, "marker.txt"), "V1");

                using var validZipStream = new MemoryStream();
                using (var zip = new ZipArchive(validZipStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var e1 = zip.CreateEntry("Tampo.exe");
                    using (var w = new StreamWriter(e1.Open())) w.Write("NEW_BINARY");
                    var e2 = zip.CreateEntry("marker.txt");
                    using (var w = new StreamWriter(e2.Open())) w.Write("V2");
                }
                validZipStream.Position = 0;

                var okResult = InstallEngine.Execute(new InstallOptions
                {
                    TargetDirectory = target,
                    NewVersion = "1.6.4",
                    PortableMode = true,
                    PayloadZipStreamOverride = validZipStream,
                    SkipRegistryWrite = true,
                    SkipShortcuts = true
                });
                Assert.True(okResult.Success);
                Assert.Equal("V2", File.ReadAllText(Path.Combine(target, "marker.txt")));

                // Zip Slip payload must fail and preserve existing V2 files untouched.
                using var evilZipStream = new MemoryStream();
                using (var zip = new ZipArchive(evilZipStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var e1 = zip.CreateEntry("../escape.txt");
                    using (var w = new StreamWriter(e1.Open())) w.Write("BAD");
                }
                evilZipStream.Position = 0;

                var failResult = InstallEngine.Execute(new InstallOptions
                {
                    TargetDirectory = target,
                    NewVersion = "1.6.5",
                    PortableMode = true,
                    PayloadZipStreamOverride = evilZipStream,
                    SkipRegistryWrite = true,
                    SkipShortcuts = true
                });
                Assert.False(failResult.Success);
                Assert.Equal("V2", File.ReadAllText(Path.Combine(target, "marker.txt")));
                Assert.False(File.Exists(Path.Combine(root, "escape.txt")));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void InstallEngine_BlocksUserDataDirectoryAsTarget()
        {
            string fakeLocalAppData = Path.Combine(Path.GetTempPath(), $"tampo-data-guard-{Guid.NewGuid():N}");
            string dataDir = Path.Combine(fakeLocalAppData, "NihongoVocab");
            try
            {
                Directory.CreateDirectory(dataDir);
                Assert.Throws<InvalidOperationException>(() => InstallEngine.AssertNotUserDataDirectory(dataDir, fakeLocalAppData));
                Assert.Throws<InvalidOperationException>(() => InstallEngine.AssertNotUserDataDirectory(Path.Combine(dataDir, "Sub"), fakeLocalAppData));
                Assert.Throws<InvalidOperationException>(() => InstallEngine.AssertNotUserDataDirectory(fakeLocalAppData, fakeLocalAppData));
                Assert.Throws<InvalidOperationException>(() => InstallEngine.AssertNotUserDataDirectory(Path.Combine(fakeLocalAppData, "Tampo"), fakeLocalAppData));
                // 独立目录必须放行
                InstallEngine.AssertNotUserDataDirectory(Path.Combine(fakeLocalAppData, "Programs", "Tampo"), fakeLocalAppData);
            }
            finally
            {
                if (Directory.Exists(fakeLocalAppData)) Directory.Delete(fakeLocalAppData, recursive: true);
            }
        }

        [Fact]
        public void InstallEngine_LegacyInstallCleanupRemovesProgramAndPreservesUserFiles()
        {
            string root = Path.Combine(Path.GetTempPath(), $"tampo-legacy-clean-{Guid.NewGuid():N}");
            string oldPure = Path.Combine(root, "OldPure", "Tampo");
            string oldMixed = Path.Combine(root, "OldMixed", "Tampo");
            string newTarget = Path.Combine(root, "New", "Tampo");
            try
            {
                Directory.CreateDirectory(oldPure);
                File.WriteAllText(Path.Combine(oldPure, "Tampo.exe"), "old");
                File.WriteAllText(Path.Combine(oldPure, "resources.pri"), "old");

                Directory.CreateDirectory(oldMixed);
                File.WriteAllText(Path.Combine(oldMixed, "Tampo.exe"), "old");
                File.WriteAllText(Path.Combine(oldMixed, "my_notes.txt"), "keep me");

                Directory.CreateDirectory(newTarget);
                File.WriteAllText(Path.Combine(newTarget, "Tampo.exe"), "new");
                File.WriteAllText(Path.Combine(newTarget, "resources.pri"), "new");

                InstallEngine.CleanupLegacyInstallDirectory(oldPure, newTarget, Path.Combine(root, "LocalAppData"));
                Assert.False(Directory.Exists(oldPure));

                InstallEngine.CleanupLegacyInstallDirectory(oldMixed, newTarget, Path.Combine(root, "LocalAppData"));
                Assert.True(Directory.Exists(oldMixed));
                Assert.False(File.Exists(Path.Combine(oldMixed, "Tampo.exe")));
                Assert.Equal("keep me", File.ReadAllText(Path.Combine(oldMixed, "my_notes.txt")));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void InstallEngine_CleansStaleSiblingAndTempNetArtifactsAndPrunesPreBackups()
        {
            string root = Path.Combine(Path.GetTempPath(), $"tampo-junk-clean-{Guid.NewGuid():N}");
            string fakeTemp = Path.Combine(root, "temp");
            string fakeLocal = Path.Combine(root, "local");
            string fakeTarget = Path.Combine(root, "Programs", "Tampo");
            try
            {
                Directory.CreateDirectory(fakeTarget);
                Directory.CreateDirectory(Path.Combine(root, "Programs", ".Tampo_stage_old"));
                Directory.CreateDirectory(Path.Combine(root, "Programs", ".Tampo_previous_old"));

                string dotNetDir = Path.Combine(fakeTemp, ".net");
                string staleSetup = Path.Combine(dotNetDir, "Tampo_Setup_v1.6.2", "oldhash");
                string activeSetupParent = Path.Combine(dotNetDir, "TampoSetup");
                string activeHashDir = Path.Combine(activeSetupParent, "activehash");
                string staleHashDir = Path.Combine(activeSetupParent, "stalehash");
                string unrelated = Path.Combine(dotNetDir, "OtherApp");
                string staleUninstall = Path.Combine(fakeTemp, $"Tampo_Uninstall_{Guid.NewGuid():N}");
                Directory.CreateDirectory(staleSetup);
                Directory.CreateDirectory(activeHashDir);
                Directory.CreateDirectory(staleHashDir);
                Directory.CreateDirectory(unrelated);
                Directory.CreateDirectory(staleUninstall);

                InstallEngine.CleanupStaleSiblingStageDirs(fakeTarget);
                Assert.False(Directory.Exists(Path.Combine(root, "Programs", ".Tampo_stage_old")));
                Assert.False(Directory.Exists(Path.Combine(root, "Programs", ".Tampo_previous_old")));

                InstallEngine.CleanupTempInstallerArtifacts(null, fakeTemp, activeHashDir);
                Assert.False(Directory.Exists(Path.Combine(dotNetDir, "Tampo_Setup_v1.6.2")));
                Assert.False(Directory.Exists(staleHashDir));
                Assert.False(Directory.Exists(staleUninstall));
                Assert.True(Directory.Exists(activeHashDir));
                Assert.True(Directory.Exists(unrelated));

                string dataDir = Path.Combine(fakeLocal, "NihongoVocab");
                string backupDir = Path.Combine(dataDir, "Backups");
                Directory.CreateDirectory(backupDir);
                File.WriteAllText(Path.Combine(dataDir, "vocab.db"), "SQLITE_DATA");
                for (int i = 1; i <= 5; i++)
                {
                    string f = Path.Combine(backupDir, $"vocab_pre_update_v1.6.{i}_20261225_00000{i}.db");
                    File.WriteAllText(f, $"SNAP_{i}");
                    File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(-10 + i));
                }
                string? created = InstallEngine.CreatePreUpdateDatabaseBackup("1.7.0", null, fakeLocal);
                Assert.NotNull(created);
                var remaining = Directory.GetFiles(backupDir, "vocab_pre_update_*.db");
                Assert.Equal(3, remaining.Length);
                Assert.Contains(created!, remaining);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }
    }
}
