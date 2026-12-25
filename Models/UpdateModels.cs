using System;
using System.Collections.Generic;

namespace NihongoVocab.Models
{
    /// <summary>应用当前运行模式</summary>
    public enum AppInstallMode
    {
        /// <summary>开发调试目录，仅提示版本与跳转发布页</summary>
        Dev,
        /// <summary>标准安装目录，支持静默原子升级</summary>
        Installed,
        /// <summary>便携运行目录，支持原地静默升级且不写注册表</summary>
        Portable
    }

    /// <summary>自动更新状态机阶段</summary>
    public enum UpdatePhase
    {
        Idle,
        Checking,
        UpToDate,
        Available,
        Downloading,
        Verifying,
        Installing,
        Error
    }

    /// <summary>经官方直连或多源镜像共识校验后的可更新版本元数据</summary>
    public sealed record ReleaseUpdateInfo(
        string CurrentVersion,
        string LatestVersion,
        string TagName,
        string ReleaseUrl,
        string Notes,
        string PublishedAt,
        AppInstallMode Mode,
        bool CanAutoUpdate,
        string AssetName,
        long AssetSize,
        string? AssetUrl,
        string? Sha256,
        string? ChecksumUrl,
        IReadOnlyList<string> MirrorBases
    );

    /// <summary>对外公开的更新状态快照</summary>
    public sealed record UpdateStateSnapshot(
        UpdatePhase Phase,
        AppInstallMode Mode,
        string CurrentVersion,
        ReleaseUpdateInfo? Update,
        long ReceivedBytes,
        long TotalBytes,
        int? Percent,
        long SpeedBytesPerSec,
        string Error,
        string? LastFailedInstallLog
    )
    {
        public bool IsBusy => Phase is UpdatePhase.Checking
            or UpdatePhase.Downloading
            or UpdatePhase.Verifying
            or UpdatePhase.Installing;
    }

    /// <summary>自适应并发竞速下载策略参数</summary>
    public sealed record UpdateDownloadPolicy(
        int ConnectTimeoutMs = 8000,
        int ResponseHeaderTimeoutMs = 10000,
        int ReadStallTimeoutMs = 15000,
        int InitialConcurrency = 3,
        int MaxConcurrency = 5,
        int HedgeDelayMs = 2500,
        long ValidProgressBytes = 128L * 1024L,
        long FastLeaderMinBytes = 2L * 1024L * 1024L,
        long FastLeaderRateBps = 512L * 1024L,
        long SlowLeaderRateBps = 128L * 1024L,
        int SlowLeaderWindowMs = 4000,
        int LeaderStallMs = 6000,
        int FailedMirrorCooldownMs = 5 * 60_000
    )
    {
        public static UpdateDownloadPolicy WindowsDefault { get; } = new();
    }
}
