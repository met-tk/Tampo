using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using Microsoft.Win32;

namespace NihongoVocab.Installer
{
    public sealed class InstallOptions
    {
        public string TargetDirectory { get; init; } = string.Empty;
        public string? PreviousInstallDirectory { get; init; }
        public string NewVersion { get; init; } = "1.0.0";
        public string? ExpectedVersion { get; init; }
        public bool PortableMode { get; init; }
        public bool SkipPreUpdateBackup { get; init; }
        public bool CreateDesktopShortcut { get; init; }
        public bool CreateStartMenuShortcut { get; init; }
        public string? SelfExecutablePath { get; init; }
        public Stream? PayloadZipStreamOverride { get; init; }
        public bool SkipRegistryWrite { get; init; }
        public bool SkipShortcuts { get; init; }
        public bool SkipTempCleanup { get; init; }
        public string? LocalAppDataOverride { get; init; }
        public string? TempRootOverride { get; init; }
        public string? CurrentBaseDirOverride { get; init; }
        public Action<int, string>? ProgressCallback { get; init; }
        public Action<string>? LogCallback { get; init; }
        public Action<string, string, string>? CreateShortcutCallback { get; init; }
    }

    public sealed class InstallResult
    {
        public bool Success { get; init; }
        public string? ErrorMessage { get; init; }
        public string? MainExecutablePath { get; init; }
        public string? PreUpdateBackupPath { get; init; }
    }

    /// <summary>
    /// 与 UI 解耦的核心安装与原子替换引擎，供交互式安装器与静默自动更新器共同复用。
    /// 安全防线：
    /// 1. 严禁符号链接/目录联接与 Zip Slip 路径穿越，解压硬上限 2 GB；
    /// 2. 硬拦截将用户数据目录（%LOCALAPPDATA%\NihongoVocab / Tampo）作为安装目标；
    /// 3. 覆盖升级前自动创建 SQLite 安全快照（滚动保留最近 3 份）；
    /// 4. 同卷暂存解压 -> 原子目录切换 -> 异常自动无损回滚；
    /// 5. 安装成功后自动清理换目录旧程序文件（保留用户无关文件）、崩溃残留目录、旧名快捷方式与 %TEMP%\.net\ 历史自解压垃圾。
    /// </summary>
    public static class InstallEngine
    {
        public const string RegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Tampo";
        public const string LegacyRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NihongoVocab";
        public const string SyncAutostartRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string SyncAutostartValueName = "TampoSyncService";
        public const long MaxExtractedBytes = 2L * 1024L * 1024L * 1024L;
        public const int MaxPreUpdateBackups = 3;

        private static readonly HashSet<string> KnownLegacyProgramEntries = new(StringComparer.OrdinalIgnoreCase)
        {
            "Tampo.exe",
            "Tampo.dll",
            "Tampo.pri",
            "Tampo.deps.json",
            "Tampo.runtimeconfig.json",
            "NihongoVocab.exe",
            "NihongoVocab.dll",
            "NihongoVocab.pri",
            "NihongoVocab.deps.json",
            "NihongoVocab.runtimeconfig.json",
            "TampoSyncService.exe",
            "Uninstall.exe",
            "resources.pri",
            "Assets",
            "Views",
            "Controls"
        };

        private static readonly string[] TempNetManagedPrefixes =
        {
            "Tampo_Setup_v",
            "Tampo_Update_v",
            "TampoSetup",
            "TampoUninstall",
            "UninstallRunner"
        };

        public static string NormalizeSafeInstallDirectory(string rawPath)
        {
            string fullPath = Path.GetFullPath(rawPath.Trim());
            string? rootPath = Path.GetPathRoot(fullPath);
            if (!string.Equals(fullPath, rootPath, StringComparison.OrdinalIgnoreCase))
                fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leafName = Path.GetFileName(fullPath);
            if (!string.Equals(leafName, "Tampo", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(leafName, "NihongoVocab", StringComparison.OrdinalIgnoreCase))
            {
                fullPath = Path.Combine(fullPath, "Tampo");
            }
            return fullPath;
        }

        private static string GetEffectiveLocalAppData(string? overridePath)
        {
            return string.IsNullOrWhiteSpace(overridePath)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : overridePath;
        }

        /// <summary>
        /// 硬拦截将用户数据目录及其子目录/父目录作为程序安装目录，杜绝覆盖安装冲毁用户词库与备份。
        /// </summary>
        public static void AssertNotUserDataDirectory(string targetDir, string? localAppDataOverride = null)
        {
            string localAppData = GetEffectiveLocalAppData(localAppDataOverride);
            if (string.IsNullOrWhiteSpace(localAppData)) return;

            string normTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normTargetWithSep = normTarget + Path.DirectorySeparatorChar;

            foreach (string name in new[] { "NihongoVocab", "Tampo" })
            {
                string dataDir = Path.GetFullPath(Path.Combine(localAppData, name))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string dataDirWithSep = dataDir + Path.DirectorySeparatorChar;

                if (string.Equals(normTarget, dataDir, StringComparison.OrdinalIgnoreCase) ||
                    normTargetWithSep.StartsWith(dataDirWithSep, StringComparison.OrdinalIgnoreCase) ||
                    dataDirWithSep.StartsWith(normTargetWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("安装目录不能与 Tampo 用户数据目录重合，请选择其他安装位置。");
                }
            }
        }

        /// <summary>
        /// 在覆盖升级前创建 SQLite 词库安全快照（原子写入 .tmp -> Move），滚动仅保留最近 3 份升级前快照。
        /// </summary>
        public static string? CreatePreUpdateDatabaseBackup(
            string versionLabel,
            Action<string>? log = null,
            string? localAppDataOverride = null)
        {
            try
            {
                string localAppData = GetEffectiveLocalAppData(localAppDataOverride);
                if (string.IsNullOrWhiteSpace(localAppData)) return null;

                string dataDir = Path.Combine(localAppData, "NihongoVocab");
                string dbPath = Path.Combine(dataDir, "vocab.db");
                if (!File.Exists(dbPath)) return null;

                if (HasReparsePointInPath(dataDir) || (File.GetAttributes(dbPath) & FileAttributes.ReparsePoint) != 0)
                {
                    log?.Invoke("检测到数据目录或数据库存在符号链接，跳过自动快照。");
                    return null;
                }

                string backupDir = Path.Combine(dataDir, "Backups");
                Directory.CreateDirectory(backupDir);
                if ((File.GetAttributes(backupDir) & FileAttributes.ReparsePoint) != 0) return null;

                string safeVer = SanitizeVersionToken(versionLabel);
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string fileName = $"vocab_pre_update_v{safeVer}_{stamp}.db";
                string backupPath = Path.Combine(backupDir, fileName);
                string tempPath = backupPath + ".tmp_" + Guid.NewGuid().ToString("N");

                File.Copy(dbPath, tempPath, overwrite: true);
                File.Move(tempPath, backupPath, overwrite: true);

                PrunePreUpdateBackups(backupDir, MaxPreUpdateBackups);
                log?.Invoke($"已创建升级前数据库安全快照：{fileName}");
                return backupPath;
            }
            catch (Exception ex)
            {
                log?.Invoke($"创建升级前数据库快照失败（不阻断安装）：{ex.Message}");
                return null;
            }
        }

        public static void PrunePreUpdateBackups(string backupDir, int keepCount = MaxPreUpdateBackups)
        {
            try
            {
                if (!Directory.Exists(backupDir)) return;
                if ((File.GetAttributes(backupDir) & FileAttributes.ReparsePoint) != 0) return;

                var files = new DirectoryInfo(backupDir)
                    .GetFiles("vocab_pre_update_*.db")
                    .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                for (int i = Math.Max(0, keepCount); i < files.Count; i++)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
            catch { }
        }

        private static string SanitizeVersionToken(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "0.0.0";
            var chars = raw.Trim().TrimStart('v', 'V')
                .Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '_')
                .ToArray();
            return chars.Length > 0 ? new string(chars) : "0.0.0";
        }

        public static bool HasReparsePointInPath(string path)
        {
            string current = Path.GetFullPath(path);
            while (true)
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                string? parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }
            return false;
        }

        public static List<Process> FindRunningProcessesInDirectories(IEnumerable<string> directories)
        {
            var normalizedDirs = directories
                .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
                .Select(d => Path.GetFullPath(d).TrimEnd('\\', '/') + Path.DirectorySeparatorChar)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var procs = new List<Process>();
            var procIds = new HashSet<int>();
            if (normalizedDirs.Count == 0) return procs;

            foreach (var p in Process.GetProcesses())
            {
                bool kept = false;
                try
                {
                    if (p.Id == Environment.ProcessId) continue;
                    string? modulePath = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(modulePath) &&
                        normalizedDirs.Any(dir => modulePath.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) &&
                        procIds.Add(p.Id))
                    {
                        procs.Add(p);
                        kept = true;
                    }
                }
                catch
                {
                    // 忽略无权限访问的系统进程
                }
                finally
                {
                    if (!kept) p.Dispose();
                }
            }
            return procs;
        }

        public static void StopProcessesGracefully(IReadOnlyList<Process> procs, Action<string>? log = null)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
                http.PostAsync("http://127.0.0.1:52080/api/control/stop", null).GetAwaiter().GetResult();
            }
            catch
            {
                // 守护服务可能已停止，忽略连接错误
            }

            foreach (var p in procs)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        log?.Invoke($"终止残留进程 PID={p.Id}");
                        p.Kill();
                        p.WaitForExit(3000);
                    }
                }
                catch
                {
                    // 忽略进程已退出的竞态
                }
                finally
                {
                    p.Dispose();
                }
            }

            Thread.Sleep(300);
        }

        public static InstallResult Execute(InstallOptions options)
        {
            if (options == null || string.IsNullOrWhiteSpace(options.TargetDirectory))
                return new InstallResult { Success = false, ErrorMessage = "Invalid installation directory." };

            string targetDir;
            try
            {
                targetDir = Path.GetFullPath(options.TargetDirectory.Trim())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex)
            {
                return new InstallResult { Success = false, ErrorMessage = ex.Message };
            }

            string? rootPath = Path.GetPathRoot(targetDir);
            if (string.IsNullOrEmpty(rootPath) ||
                string.Equals(targetDir + Path.DirectorySeparatorChar, rootPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(targetDir, rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                return new InstallResult { Success = false, ErrorMessage = "Installation directory cannot be a drive root." };
            }

            string? stagingDirectory = null;
            string? previousDirectory = null;
            string? preBackupPath = null;
            bool installed = false;
            try
            {
                options.ProgressCallback?.Invoke(5, "Extracting");
                options.LogCallback?.Invoke($"开始安装到目标目录：{targetDir}（Portable={options.PortableMode}）");

                AssertNotUserDataDirectory(targetDir, options.LocalAppDataOverride);

                if (HasReparsePointInPath(targetDir))
                {
                    throw new InvalidDataException("Installation directory cannot be a symbolic link or junction.");
                }

                bool isExistingTampo = Directory.Exists(targetDir) &&
                    (File.Exists(Path.Combine(targetDir, "Tampo.exe")) ||
                     File.Exists(Path.Combine(targetDir, "NihongoVocab.exe")) ||
                     File.Exists(Path.Combine(targetDir, "Uninstall.exe")));

                if (Directory.Exists(targetDir) &&
                    Directory.EnumerateFileSystemEntries(targetDir).Any() &&
                    !isExistingTampo)
                {
                    throw new InvalidDataException("Installation directory contains files unrelated to Tampo.");
                }

                if (isExistingTampo && !options.SkipPreUpdateBackup)
                {
                    preBackupPath = CreatePreUpdateDatabaseBackup(options.NewVersion, options.LogCallback, options.LocalAppDataOverride);
                }

                string parentDirectory = Path.GetDirectoryName(targetDir)
                    ?? throw new InvalidDataException("Invalid installation directory.");
                Directory.CreateDirectory(parentDirectory);
                stagingDirectory = Path.Combine(parentDirectory, $".Tampo_stage_{Guid.NewGuid():N}");
                Directory.CreateDirectory(stagingDirectory);

                Stream? zipStream = options.PayloadZipStreamOverride;
                bool ownsStream = false;
                if (zipStream == null)
                {
                    var assembly = Assembly.GetExecutingAssembly();
                    foreach (var name in assembly.GetManifestResourceNames())
                    {
                        if (name.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase))
                        {
                            zipStream = assembly.GetManifestResourceStream(name);
                            ownsStream = true;
                            break;
                        }
                    }
                }
                if (zipStream == null)
                    throw new FileNotFoundException("Missing payload.zip resource.");

                string fullTargetRoot = Path.GetFullPath(stagingDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                try
                {
                    using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: !ownsStream);
                    if (archive.Entries.Count == 0)
                        throw new InvalidDataException("Installer payload is empty.");

                    long extractedBytes = 0;
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.Length < 0 || entry.Length > MaxExtractedBytes - extractedBytes)
                            throw new InvalidDataException("Installer payload exceeds the maximum extracted size.");
                        extractedBytes += entry.Length;
                    }

                    int total = Math.Max(1, archive.Entries.Count);
                    int done = 0;
                    foreach (var entry in archive.Entries)
                    {
                        string dest = Path.GetFullPath(Path.Combine(stagingDirectory, entry.FullName));
                        if (!dest.StartsWith(fullTargetRoot, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Blocked unsafe zip entry path: {entry.FullName}");

                        if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\")))
                        {
                            Directory.CreateDirectory(dest);
                            continue;
                        }

                        string? dir = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                            Directory.CreateDirectory(dir);

                        entry.ExtractToFile(dest, overwrite: true);
                        done++;
                        int pct = 20 + (int)(done / (double)total * 55);
                        options.ProgressCallback?.Invoke(pct, $"({done}/{total})");
                    }
                }
                finally
                {
                    if (ownsStream) zipStream.Dispose();
                }

                string stagedMainExe = Path.Combine(stagingDirectory, "Tampo.exe");
                if (!File.Exists(stagedMainExe))
                    stagedMainExe = Path.Combine(stagingDirectory, "NihongoVocab.exe");
                if (!File.Exists(stagedMainExe))
                    throw new InvalidDataException("Installer payload does not contain the application executable.");

                if (!string.IsNullOrWhiteSpace(options.ExpectedVersion))
                {
                    VerifyExecutableVersion(stagedMainExe, options.ExpectedVersion, options.LogCallback);
                }

                options.ProgressCallback?.Invoke(78, "Switching");
                options.LogCallback?.Invoke("暂存包校验完成，开始同卷原子目录切换。");
                if (Directory.Exists(targetDir))
                {
                    previousDirectory = Path.Combine(parentDirectory, $".Tampo_previous_{Guid.NewGuid():N}");
                    Directory.Move(targetDir, previousDirectory);
                }
                Directory.Move(stagingDirectory, targetDir);
                stagingDirectory = null;

                options.ProgressCallback?.Invoke(80, "Configuring");
                string mainExe = Path.Combine(targetDir, "Tampo.exe");
                if (!File.Exists(mainExe))
                {
                    string legacyExe = Path.Combine(targetDir, "NihongoVocab.exe");
                    if (File.Exists(legacyExe)) mainExe = legacyExe;
                }

                if (!options.PortableMode)
                {
                    string uninstallExe = Path.Combine(targetDir, "Uninstall.exe");
                    if (!File.Exists(uninstallExe))
                    {
                        string selfExe = options.SelfExecutablePath ?? string.Empty;
                        if (string.IsNullOrEmpty(selfExe))
                        {
                            using var currentProcess = Process.GetCurrentProcess();
                            selfExe = currentProcess.MainModule?.FileName ?? string.Empty;
                        }
                        if (File.Exists(selfExe))
                            File.Copy(selfExe, uninstallExe, overwrite: false);
                    }

                    string iconPath = Path.Combine(targetDir, "Assets", "AppIcon.ico");
                    if (!File.Exists(iconPath)) iconPath = mainExe;

                    if (!options.SkipShortcuts && options.CreateShortcutCallback != null)
                    {
                        options.ProgressCallback?.Invoke(88, "Shortcuts");
                        if (options.CreateDesktopShortcut)
                        {
                            string lnk = Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Tampo.lnk");
                            options.CreateShortcutCallback(lnk, mainExe, iconPath);
                        }
                        if (options.CreateStartMenuShortcut)
                        {
                            string lnk = Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Tampo.lnk");
                            options.CreateShortcutCallback(lnk, mainExe, iconPath);
                        }
                    }

                    if (!options.SkipRegistryWrite)
                    {
                        options.ProgressCallback?.Invoke(94, "Registry");
                        RegisterWindowsUninstallInfo(targetDir, mainExe, uninstallExe, options.NewVersion);
                    }
                }
                else
                {
                    options.LogCallback?.Invoke("便携更新模式：跳过快捷方式与卸载注册表写入。");
                }

                installed = true;

                // 清理工作必须在回滚逻辑不再需要 previousDirectory 前将本次旧版副本先清掉，避免遗留历史垃圾。
                if (previousDirectory != null && Directory.Exists(previousDirectory))
                {
                    DeleteDirectoryWithoutFollowingLinks(previousDirectory);
                    previousDirectory = null;
                }

                options.ProgressCallback?.Invoke(97, "Cleaning");
                CleanupAfterSuccessfulInstall(
                    targetDir,
                    options.PreviousInstallDirectory,
                    options.PortableMode,
                    options.LocalAppDataOverride,
                    options.TempRootOverride,
                    options.CurrentBaseDirOverride,
                    options.SkipRegistryWrite,
                    options.SkipShortcuts,
                    options.SkipTempCleanup,
                    options.LogCallback);

                options.ProgressCallback?.Invoke(100, "Done");
                options.LogCallback?.Invoke("安装与历史垃圾清理完成。");
                return new InstallResult
                {
                    Success = true,
                    MainExecutablePath = mainExe,
                    PreUpdateBackupPath = preBackupPath
                };
            }
            catch (Exception ex)
            {
                options.LogCallback?.Invoke($"安装失败：{ex.Message}");
                return new InstallResult { Success = false, ErrorMessage = ex.Message };
            }
            finally
            {
                try
                {
                    if (stagingDirectory != null && Directory.Exists(stagingDirectory))
                        DeleteDirectoryWithoutFollowingLinks(stagingDirectory);

                    if (previousDirectory != null && Directory.Exists(previousDirectory))
                    {
                        if (installed)
                        {
                            DeleteDirectoryWithoutFollowingLinks(previousDirectory);
                        }
                        else
                        {
                            if (Directory.Exists(targetDir))
                                DeleteDirectoryWithoutFollowingLinks(targetDir);
                            Directory.Move(previousDirectory, targetDir);
                            options.LogCallback?.Invoke("已自动回滚至更新前版本目录。");
                        }
                    }
                }
                catch (Exception cleanupError)
                {
                    options.LogCallback?.Invoke($"清理或回滚异常：{cleanupError.Message}");
                    Debug.WriteLine($"Installation cleanup or rollback failed: {cleanupError}");
                }
            }
        }

        private static void CleanupAfterSuccessfulInstall(
            string targetDir,
            string? previousInstallDir,
            bool portableMode,
            string? localAppDataOverride,
            string? tempRootOverride,
            string? currentBaseDirOverride,
            bool skipRegistryWrite,
            bool skipShortcuts,
            bool skipTempCleanup,
            Action<string>? log)
        {
            // 1. 若用户原本已开启同步守护服务开机自启且非便携模式，则自动迁移自启路径至新目录。
            if (!portableMode && !skipRegistryWrite && OperatingSystem.IsWindows())
            {
                UpdateSyncAutostartPathIfEnabled(targetDir, log);
            }

            // 2. 若本次属于换目录升级，安全清理旧安装目录中的程序文件（绝不误删用户无关文件）。
            if (!string.IsNullOrWhiteSpace(previousInstallDir))
            {
                CleanupLegacyInstallDirectory(previousInstallDir, targetDir, localAppDataOverride, log);
            }

            // 3. 清理同级父目录因历史崩溃遗留的 .Tampo_stage_* 与 .Tampo_previous_* 目录。
            CleanupStaleSiblingStageDirs(targetDir, log);

            // 4. 清理旧品牌遗留快捷方式 NihongoVocab.lnk。
            if (!portableMode && !skipShortcuts)
            {
                CleanupLegacyShortcuts(log);
            }

            // 5. 清理 %TEMP% 下的历史自解压缓存与旧卸载壳目录。
            if (!skipTempCleanup)
            {
                CleanupTempInstallerArtifacts(log, tempRootOverride, currentBaseDirOverride);
            }
        }

        private static void UpdateSyncAutostartPathIfEnabled(string targetDir, Action<string>? log)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                using var runKey = Registry.CurrentUser.OpenSubKey(SyncAutostartRunKeyPath, writable: true);
                if (runKey == null) return;
                object? existing = runKey.GetValue(SyncAutostartValueName);
                if (existing == null) return;

                string syncExe = Path.Combine(targetDir, "TampoSyncService.exe");
                if (File.Exists(syncExe))
                {
                    runKey.SetValue(SyncAutostartValueName, $"\"{syncExe}\"", RegistryValueKind.String);
                    log?.Invoke($"已迁移后台同步服务开机自启路径至：{syncExe}");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"更新同步服务自启路径失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 换目录升级后安全清理旧安装目录。若仅包含 Tampo 程序资产则整目录删除；
        /// 若发现任何用户自行放入的无关文件或子目录，则仅删除已知程序文件并保留用户文件。
        /// </summary>
        public static void CleanupLegacyInstallDirectory(
            string oldDir,
            string newTargetDir,
            string? localAppDataOverride = null,
            Action<string>? log = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(oldDir) || !Directory.Exists(oldDir)) return;

                string normOld = Path.GetFullPath(oldDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string normNew = Path.GetFullPath(newTargetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(normOld, normNew, StringComparison.OrdinalIgnoreCase)) return;

                // 防止新旧目录存在包含关系导致误删新安装目录
                if (normOld.StartsWith(normNew + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    normNew.StartsWith(normOld + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                string? rootPath = Path.GetPathRoot(normOld)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(normOld, rootPath, StringComparison.OrdinalIgnoreCase)) return;
                if (HasReparsePointInPath(normOld)) return;

                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(normOld, desktop, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(normOld, profile, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(normOld, documents, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // 严禁清理用户数据目录
                try { AssertNotUserDataDirectory(normOld, localAppDataOverride); }
                catch { return; }

                bool looksLikeTampoDir = File.Exists(Path.Combine(normOld, "Tampo.exe")) ||
                                         File.Exists(Path.Combine(normOld, "NihongoVocab.exe"));
                if (!looksLikeTampoDir) return;

                // 构建已知程序资产顶层条目集合（新安装目录顶层名 + 历史遗留已知名称）
                var knownNames = new HashSet<string>(KnownLegacyProgramEntries, StringComparer.OrdinalIgnoreCase);
                if (Directory.Exists(normNew))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(normNew))
                    {
                        string name = Path.GetFileName(entry);
                        if (!string.IsNullOrEmpty(name)) knownNames.Add(name);
                    }
                }

                var oldEntries = new DirectoryInfo(normOld).EnumerateFileSystemInfos().ToList();
                bool hasUnknownUserFiles = oldEntries.Any(e => !knownNames.Contains(e.Name));

                if (!hasUnknownUserFiles)
                {
                    DeleteDirectoryWithoutFollowingLinks(normOld);
                    log?.Invoke($"已彻底清理旧安装目录：{normOld}");
                }
                else
                {
                    int removedCount = 0;
                    foreach (var entry in oldEntries)
                    {
                        if (!knownNames.Contains(entry.Name)) continue;
                        try
                        {
                            if (entry is DirectoryInfo childDir)
                                DeleteDirectoryWithoutFollowingLinks(childDir.FullName);
                            else
                            {
                                if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                                    entry.Attributes = FileAttributes.Normal;
                                entry.Delete();
                            }
                            removedCount++;
                        }
                        catch { }
                    }
                    log?.Invoke($"旧安装目录含用户其他文件，已仅移除 {removedCount} 项旧程序资产并完整保留用户文件：{normOld}");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"清理旧安装目录时出错（已跳过）：{ex.Message}");
            }
        }

        public static void CleanupStaleSiblingStageDirs(string targetDir, Action<string>? log = null)
        {
            try
            {
                string? parent = Path.GetDirectoryName(Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;

                foreach (var dir in Directory.EnumerateDirectories(parent))
                {
                    string name = Path.GetFileName(dir);
                    if (!name.StartsWith(".Tampo_stage_", StringComparison.Ordinal) &&
                        !name.StartsWith(".Tampo_previous_", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    try
                    {
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                        DeleteDirectoryWithoutFollowingLinks(dir);
                        log?.Invoke($"已清理历史崩溃残留目录：{name}");
                    }
                    catch { }
                }
            }
            catch { }
        }

        public static void CleanupLegacyShortcuts(Action<string>? log = null)
        {
            try
            {
                string[] legacyLinks =
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NihongoVocab.lnk"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NihongoVocab.lnk")
                };
                foreach (var lnk in legacyLinks)
                {
                    if (File.Exists(lnk) && (File.GetAttributes(lnk) & FileAttributes.ReparsePoint) == 0)
                    {
                        File.Delete(lnk);
                        log?.Invoke($"已清理旧名快捷方式：{Path.GetFileName(lnk)}");
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 清理 %TEMP%\Tampo_Uninstall_* 与 %TEMP%\.net\ 下非当前活跃的历史单文件自解压目录。
        /// 兼容 .NET 8 单文件自解压机制（同时识别 AppContext.BaseDirectory 与 NATIVE_DLL_SEARCH_DIRECTORIES）。
        /// </summary>
        public static void CleanupTempInstallerArtifacts(
            Action<string>? log = null,
            string? tempRootOverride = null,
            string? currentBaseDirOverride = null)
        {
            try
            {
                string tempRoot = string.IsNullOrWhiteSpace(tempRootOverride)
                    ? Path.GetTempPath()
                    : tempRootOverride;
                if (string.IsNullOrWhiteSpace(tempRoot) || !Directory.Exists(tempRoot)) return;
                string normTemp = Path.GetFullPath(tempRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                var activeDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddActive(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw)) return;
                    try { activeDirs.Add(Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
                    catch { }
                }

                AddActive(string.IsNullOrWhiteSpace(currentBaseDirOverride) ? AppContext.BaseDirectory : currentBaseDirOverride);
                if (string.IsNullOrWhiteSpace(currentBaseDirOverride) &&
                    AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string nativeDirs)
                {
                    foreach (var d in nativeDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                        AddActive(d);
                }

                bool IsActivePath(string candidate)
                {
                    string sep = candidate + Path.DirectorySeparatorChar;
                    return activeDirs.Any(a =>
                        string.Equals(a, candidate, StringComparison.OrdinalIgnoreCase) ||
                        a.StartsWith(sep, StringComparison.OrdinalIgnoreCase));
                }

                // 1. 清理过期的 %TEMP%\Tampo_Uninstall_* 脱壳目录
                foreach (var dir in Directory.EnumerateDirectories(normTemp, "Tampo_Uninstall_*"))
                {
                    try
                    {
                        string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (IsActivePath(full) || HasReparsePointInPath(full)) continue;
                        string leaf = Path.GetFileName(full);
                        if (!leaf.StartsWith("Tampo_Uninstall_", StringComparison.Ordinal)) continue;
                        string suffix = leaf["Tampo_Uninstall_".Length..];
                        if (!Guid.TryParseExact(suffix, "N", out _)) continue;
                        DeleteDirectoryWithoutFollowingLinks(full);
                        log?.Invoke($"已清理历史卸载临时目录：{leaf}");
                    }
                    catch { }
                }

                // 2. 清理 %TEMP%\.net\ 下的历史单文件自解压哈希子目录（跳过当前运行中进程目录）
                string dotNetTemp = Path.Combine(normTemp, ".net");
                if (!Directory.Exists(dotNetTemp) || HasReparsePointInPath(dotNetTemp))
                    return;

                foreach (var dir in Directory.EnumerateDirectories(dotNetTemp))
                {
                    try
                    {
                        string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string leaf = Path.GetFileName(full);
                        bool matchesManaged = TempNetManagedPrefixes.Any(prefix =>
                            leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                        if (!matchesManaged || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) continue;

                        foreach (var sub in Directory.EnumerateDirectories(full))
                        {
                            try
                            {
                                string subFull = Path.GetFullPath(sub).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                                if (IsActivePath(subFull)) continue;
                                if ((File.GetAttributes(subFull) & FileAttributes.ReparsePoint) != 0) continue;
                                DeleteDirectoryWithoutFollowingLinks(subFull);
                                log?.Invoke($"已清理历史自解压缓存：.net\\{leaf}\\{Path.GetFileName(subFull)}");
                            }
                            catch { }
                        }

                        if (!IsActivePath(full) && !Directory.EnumerateFileSystemEntries(full).Any())
                        {
                            Directory.Delete(full, recursive: false);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void VerifyExecutableVersion(string exePath, string expectedVersion, Action<string>? log)
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            string actual = $"{info.FileMajorPart}.{info.FileMinorPart}.{Math.Max(0, info.FileBuildPart)}";
            if (!Version.TryParse(expectedVersion.Trim().TrimStart('v', 'V'), out var expVer))
                throw new InvalidDataException($"目标版本号格式无效：{expectedVersion}");
            string expected3 = $"{expVer.Major}.{expVer.Minor}.{Math.Max(0, expVer.Build)}";
            if (!string.Equals(actual, expected3, StringComparison.Ordinal))
            {
                log?.Invoke($"主程序版本校验失败：预期 {expected3}，实际 {actual}");
                throw new InvalidDataException($"更新包内程序版本 ({actual}) 与预期版本 ({expected3}) 不一致，已中止更新。");
            }
            log?.Invoke($"主程序版本校验通过：{actual}");
        }

        public static void DeleteDirectoryWithoutFollowingLinks(string dir)
        {
            var root = new DirectoryInfo(dir);
            if (!root.Exists) return;
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                root.Delete();
                return;
            }
            foreach (var entry in root.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo child)
                {
                    DeleteDirectoryWithoutFollowingLinks(child.FullName);
                }
                else
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                        entry.Attributes = FileAttributes.Normal;
                    entry.Delete();
                }
            }
            root.Delete();
        }

        public static void RegisterWindowsUninstallInfo(string targetDir, string mainExe, string uninstallExe, string version)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                if (key == null) return;

                string installDate = DateTime.Now.ToString("yyyyMMdd");
                key.SetValue("DisplayName", "Tampo");
                key.SetValue("DisplayVersion", version);
                key.SetValue("Publisher", "taketo");
                key.SetValue("InstallLocation", targetDir);
                key.SetValue("InstallDate", installDate);
                key.SetValue("UninstallString", $"\"{uninstallExe}\" --uninstall");
                key.SetValue("QuietUninstallString", $"\"{uninstallExe}\" --uninstall --quiet");
                key.SetValue("DisplayIcon", $"{mainExe},0");
                key.SetValue("EstimatedSize", 350000);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);

                try
                {
                    Registry.CurrentUser.DeleteSubKeyTree(LegacyRegistryKeyPath, throwOnMissingSubKey: false);
                }
                catch { }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Registry write failed: {ex.Message}");
            }
        }
    }
}
