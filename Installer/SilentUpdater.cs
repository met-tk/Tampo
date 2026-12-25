using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace NihongoVocab.Installer
{
    /// <summary>
    /// 静默自动更新协调器（--update --quiet）。
    /// 执行双向握手（ready -> running）、独占 worker.lock、等待父进程退出、
    /// 调用 InstallEngine 原子替换、安全清理历史版本垃圾并可选重启主程序。
    /// </summary>
    public static class SilentUpdater
    {
        private sealed class CliArgs
        {
            public string TargetDir { get; set; } = string.Empty;
            public int ParentPid { get; set; }
            public string ExpectedVersion { get; set; } = string.Empty;
            public string ReadyFile { get; set; } = string.Empty;
            public string RunningFile { get; set; } = string.Empty;
            public string LogPath { get; set; } = string.Empty;
            public bool PortableMode { get; set; }
            public bool SkipPreBackup { get; set; }
            public bool Relaunch { get; set; }
        }

        public static int Run(string[] rawArgs)
        {
            var args = ParseArgs(rawArgs);
            string updatesDir = string.Empty;
            if (!string.IsNullOrEmpty(args.RunningFile))
                updatesDir = Path.GetDirectoryName(Path.GetFullPath(args.RunningFile)) ?? string.Empty;
            else if (!string.IsNullOrEmpty(args.ReadyFile))
                updatesDir = Path.GetDirectoryName(Path.GetFullPath(args.ReadyFile)) ?? string.Empty;

            if (string.IsNullOrWhiteSpace(args.LogPath) && !string.IsNullOrEmpty(updatesDir))
            {
                string logDir = Path.Combine(Path.GetDirectoryName(updatesDir) ?? updatesDir, "logs");
                args.LogPath = Path.Combine(logDir, "update.log");
            }

            void WriteLog(string message)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(args.LogPath)) return;
                    string? dir = Path.GetDirectoryName(args.LogPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(args.LogPath, $"{DateTimeOffset.Now:O} {message}\r\n", Encoding.UTF8);
                }
                catch { }
            }

            void WriteFailureMarker(string message)
            {
                try
                {
                    if (string.IsNullOrEmpty(updatesDir)) return;
                    Directory.CreateDirectory(updatesDir);
                    File.WriteAllText(Path.Combine(updatesDir, "failed.txt"), message, Encoding.UTF8);
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(args.TargetDir) || !Path.IsPathRooted(args.TargetDir))
            {
                WriteLog("参数错误：缺少有效的绝对目标目录 --target-dir。");
                return 2;
            }

            string targetDir;
            try
            {
                targetDir = Path.GetFullPath(args.TargetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(targetDir, Path.GetPathRoot(targetDir)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("目标目录不能为磁盘根目录。");
                InstallEngine.AssertNotUserDataDirectory(targetDir);
                if (!Directory.Exists(targetDir))
                    throw new DirectoryNotFoundException($"目标目录不存在：{targetDir}");
                if (InstallEngine.HasReparsePointInPath(targetDir))
                    throw new InvalidOperationException("目标目录不能是符号链接或目录联接。");
                if (!File.Exists(Path.Combine(targetDir, "Tampo.exe")) &&
                    !File.Exists(Path.Combine(targetDir, "NihongoVocab.exe")))
                    throw new InvalidOperationException("目标目录不包含 Tampo 主程序，已拒绝更新。");
            }
            catch (Exception ex)
            {
                WriteLog($"目标目录校验失败：{ex.Message}");
                WriteFailureMarker(ex.Message);
                return 3;
            }

            FileStream? lockStream = null;
            bool committed = false;
            int exitCode = 1;
            try
            {
                if (!string.IsNullOrEmpty(updatesDir))
                {
                    Directory.CreateDirectory(updatesDir);
                    string lockPath = Path.Combine(updatesDir, "worker.lock");
                    lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                }

                WriteLog($"静默更新助手已启动，目标版本 {args.ExpectedVersion}，Portable={args.PortableMode}");

                // 双向握手：必须等主程序将 ready 重命名为 running 后才触碰安装目录。
                if (!string.IsNullOrWhiteSpace(args.ReadyFile) && !string.IsNullOrWhiteSpace(args.RunningFile))
                {
                    string readyDir = Path.GetDirectoryName(Path.GetFullPath(args.ReadyFile)) ?? string.Empty;
                    if (!string.IsNullOrEmpty(readyDir)) Directory.CreateDirectory(readyDir);
                    string selfPid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
                    string readyTmp = args.ReadyFile + ".tmp";
                    File.WriteAllText(readyTmp, selfPid, Encoding.UTF8);
                    File.Move(readyTmp, args.ReadyFile, overwrite: true);

                    bool confirmed = false;
                    for (int i = 0; i < 1200; i++)
                    {
                        if (File.Exists(args.RunningFile))
                        {
                            try
                            {
                                string markerPid = File.ReadAllText(args.RunningFile, Encoding.UTF8).Trim();
                                if (string.Equals(markerPid, selfPid, StringComparison.Ordinal))
                                {
                                    confirmed = true;
                                    break;
                                }
                            }
                            catch (IOException) { }
                        }
                        if (!File.Exists(args.ReadyFile) && !File.Exists(args.RunningFile))
                        {
                            WriteLog("握手取消：ready 与 running 文件均已移除。");
                            return 5;
                        }
                        Thread.Sleep(50);
                    }
                    if (!confirmed)
                    {
                        try { if (File.Exists(args.ReadyFile)) File.Delete(args.ReadyFile); } catch { }
                        WriteLog("握手超时：未收到主程序确认标记。");
                        return 6;
                    }
                }

                committed = true;

                // 等待父进程退出（最多 60 秒）
                if (args.ParentPid > 0)
                {
                    try
                    {
                        using var parent = Process.GetProcessById(args.ParentPid);
                        if (!parent.WaitForExit(60_000))
                        {
                            throw new TimeoutException("Tampo 主程序仍未退出，更新已取消。");
                        }
                    }
                    catch (ArgumentException)
                    {
                        // 父进程已提前退出
                    }
                }

                // 再次确认目标目录内无残留进程占用句柄（最多等待 10 秒）
                for (int i = 0; i < 100; i++)
                {
                    var remaining = InstallEngine.FindRunningProcessesInDirectories(new[] { targetDir });
                    if (remaining.Count == 0) break;
                    if (i == 99)
                    {
                        WriteLog($"检测到 {remaining.Count} 个残留进程占用目标目录，尝试优雅终止。");
                        InstallEngine.StopProcessesGracefully(remaining, WriteLog);
                    }
                    else
                    {
                        foreach (var p in remaining) p.Dispose();
                        Thread.Sleep(100);
                    }
                }

                string? previousInstallDir = null;
                if (!args.PortableMode && OperatingSystem.IsWindows())
                {
                    try
                    {
                        using var key = Registry.CurrentUser.OpenSubKey(InstallEngine.RegistryKeyPath)
                                        ?? Registry.CurrentUser.OpenSubKey(InstallEngine.LegacyRegistryKeyPath);
                        previousInstallDir = key?.GetValue("InstallLocation") as string;
                    }
                    catch { }
                }

                string newVersion = !string.IsNullOrWhiteSpace(args.ExpectedVersion)
                    ? args.ExpectedVersion.Trim().TrimStart('v', 'V')
                    : (typeof(SilentUpdater).Assembly.GetName().Version?.ToString(3) ?? "1.0.0");

                var result = InstallEngine.Execute(new InstallOptions
                {
                    TargetDirectory = targetDir,
                    PreviousInstallDirectory = previousInstallDir,
                    NewVersion = newVersion,
                    ExpectedVersion = args.ExpectedVersion,
                    PortableMode = args.PortableMode,
                    SkipPreUpdateBackup = args.SkipPreBackup,
                    SkipShortcuts = true,
                    LogCallback = WriteLog
                });

                if (!result.Success)
                {
                    WriteFailureMarker(result.ErrorMessage ?? "未知安装错误");
                    exitCode = 10;
                }
                else
                {
                    exitCode = 0;
                    WriteLog("静默更新成功完成。");
                }
            }
            catch (Exception ex)
            {
                WriteLog($"静默更新异常：{ex.Message}");
                if (committed) WriteFailureMarker(ex.Message);
                exitCode = 11;
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(args.RunningFile) && File.Exists(args.RunningFile))
                        File.Delete(args.RunningFile);
                }
                catch { }
                try { lockStream?.Dispose(); } catch { }

                if (committed && args.Relaunch)
                {
                    try
                    {
                        string mainExe = Path.Combine(targetDir, "Tampo.exe");
                        if (!File.Exists(mainExe)) mainExe = Path.Combine(targetDir, "NihongoVocab.exe");
                        if (File.Exists(mainExe))
                        {
                            WriteLog($"重新启动主程序：{mainExe}");
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = mainExe,
                                WorkingDirectory = targetDir,
                                UseShellExecute = true
                            });
                        }
                    }
                    catch (Exception launchEx)
                    {
                        WriteLog($"重新启动主程序失败：{launchEx.Message}");
                    }
                }
            }

            return exitCode;
        }

        private static CliArgs ParseArgs(string[] rawArgs)
        {
            var result = new CliArgs();
            for (int i = 0; i < rawArgs.Length; i++)
            {
                string key = rawArgs[i];
                if (string.Equals(key, "--portable", StringComparison.OrdinalIgnoreCase))
                {
                    result.PortableMode = true;
                }
                else if (string.Equals(key, "--skip-pre-backup", StringComparison.OrdinalIgnoreCase))
                {
                    result.SkipPreBackup = true;
                }
                else if (string.Equals(key, "--relaunch", StringComparison.OrdinalIgnoreCase))
                {
                    result.Relaunch = true;
                }
                else if (string.Equals(key, "--target-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Length)
                {
                    result.TargetDir = rawArgs[++i];
                }
                else if (string.Equals(key, "--parent-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Length)
                {
                    if (int.TryParse(rawArgs[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid))
                        result.ParentPid = pid;
                }
                else if (string.Equals(key, "--expected-version", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Length)
                {
                    result.ExpectedVersion = rawArgs[++i];
                }
                else if (string.Equals(key, "--ready-file", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Length)
                {
                    result.ReadyFile = rawArgs[++i];
                }
                else if (string.Equals(key, "--running-file", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Length)
                {
                    result.RunningFile = rawArgs[++i];
                }
                else if (string.Equals(key, "--log", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Length)
                {
                    result.LogPath = rawArgs[++i];
                }
            }
            return result;
        }
    }
}
