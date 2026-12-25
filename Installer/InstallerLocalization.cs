using System;
using System.Globalization;

namespace NihongoVocab.Installer
{
    public class InstallerLocalization
    {
        public static InstallerLocalization Current { get; } = Detect();

        public string SetupTitle { get; set; } = "";
        public string SetupSubtitle { get; set; } = "";
        public string InstallPathLabel { get; set; } = "";
        public string BrowseButton { get; set; } = "";
        public string DesktopShortcut { get; set; } = "";
        public string StartMenuShortcut { get; set; } = "";
        public string InstallButton { get; set; } = "";
        public string InstallingTitle { get; set; } = "";
        public string StatusExtracting { get; set; } = "";
        public string StatusConfiguring { get; set; } = "";
        public string StatusCleaning { get; set; } = "";
        public string InstallSuccess { get; set; } = "";
        public string InstallSuccessDesc { get; set; } = "";
        public string LaunchApp { get; set; } = "";
        public string FinishButton { get; set; } = "";
        public string CloseButton { get; set; } = "";
        public string MinimizeButton { get; set; } = "";
        public string CancelButton { get; set; } = "";
        public string DataProtectionNotice { get; set; } = "";

        public string UninstallTitle { get; set; } = "";
        public string UninstallSubtitle { get; set; } = "";
        public string UninstallOptions { get; set; } = "";
        public string KeepUserData { get; set; } = "";
        public string KeepUserDataDesc { get; set; } = "";
        public string ConfirmDeleteDataWarning { get; set; } = "";
        public string ConfirmUninstallButton { get; set; } = "";
        public string UninstallingTitle { get; set; } = "";
        public string UninstallSuccess { get; set; } = "";
        public string UninstallSuccessDesc { get; set; } = "";

        // 升级 / 重装 / 降级
        public string UpgradeBannerTitle { get; set; } = "";
        public string ReinstallBannerTitle { get; set; } = "";
        public string DowngradeBannerTitle { get; set; } = "";
        public string InstalledAt { get; set; } = "";
        public string UpgradeButton { get; set; } = "";
        public string ReinstallButton { get; set; } = "";
        public string DowngradeButton { get; set; } = "";
        public string CleaningOldFiles { get; set; } = "";

        private static InstallerLocalization Detect()
        {
            string culture = CultureInfo.CurrentUICulture.Name.ToLowerInvariant();
            string ver = typeof(InstallerLocalization).Assembly.GetName().Version?.ToString(3) ?? "1.7.0";
            if (culture.StartsWith("ja"))
            {
                return new InstallerLocalization
                {
                    SetupTitle = "Tampo セットアップ",
                    SetupSubtitle = $"v{ver} 現代的な日本語語彙・FSRS記憶学習ツール",
                    InstallPathLabel = "インストール先フォルダー",
                    BrowseButton = "フォルダーを参照",
                    DesktopShortcut = "デスクトップ",
                    StartMenuShortcut = "スタートメニュー",
                    InstallButton = "今すぐインストール",
                    InstallingTitle = "Tampo をセットアップしています...",
                    StatusExtracting = "コアコンポーネントを展開中...",
                    StatusConfiguring = "ショートカットと設定を反映中...",
                    StatusCleaning = "古い一時ファイルと旧構成を整理中...",
                    InstallSuccess = "完了しました",
                    InstallSuccessDesc = "Tampo の配置が完了し、不要な旧ファイルは整理されました。",
                    LaunchApp = "完了後に Tampo を起動する",
                    FinishButton = "完了",
                    CloseButton = "閉じる",
                    MinimizeButton = "最小化",
                    CancelButton = "キャンセル",
                    DataProtectionNotice = "単語帳と学習履歴データは安全に保護され、アップグレード前に自動バックアップされます。",
                    UninstallTitle = "Tampo のアンインストール",
                    UninstallSubtitle = "コンピューターから Tampo プログラムを削除します。",
                    UninstallOptions = "データ保護",
                    KeepUserData = "単語帳と学習履歴データベースを保持する（推奨）",
                    KeepUserDataDesc = "チェックを入れるとローカル単語データとバックアップが保持され、再インストール時に引き継がれます。",
                    ConfirmDeleteDataWarning = "ユーザーデータの保持が無効になっています。すべての単語帳、学習履歴、ローカル辞書データが完全に削除されます。\n\n続行しますか？",
                    ConfirmUninstallButton = "アンインストールを実行",
                    UninstallingTitle = "プログラムと一時ファイルを削除中...",
                    UninstallSuccess = "アンインストール完了",
                    UninstallSuccessDesc = "Tampo および関連プログラムファイルが削除されました。",
                    UpgradeBannerTitle = "既存バージョンを検出",
                    ReinstallBannerTitle = "同じバージョンがインストール済み",
                    DowngradeBannerTitle = "ダウングレードの確認",
                    InstalledAt = "現在の配置先",
                    UpgradeButton = "今すぐアップグレード",
                    ReinstallButton = "修復再インストール",
                    DowngradeButton = "ダウングレードを続行",
                    CleaningOldFiles = "旧バージョンを切り替え中..."
                };
            }
            else if (culture.StartsWith("zh"))
            {
                return new InstallerLocalization
                {
                    SetupTitle = "Tampo 安装程序",
                    SetupSubtitle = $"v{ver} 现代日语生词与 FSRS 记忆宝库",
                    InstallPathLabel = "安装目录",
                    BrowseButton = "浏览目录",
                    DesktopShortcut = "桌面快捷方式",
                    StartMenuShortcut = "开始菜单",
                    InstallButton = "开始安装",
                    InstallingTitle = "正在部署 Tampo...",
                    StatusExtracting = "正在解压并校验核心组件...",
                    StatusConfiguring = "正在更新注册表与系统入口...",
                    StatusCleaning = "正在清理历史残留与临时缓存...",
                    InstallSuccess = "部署完成",
                    InstallSuccessDesc = "Tampo 已就绪，历史临时文件已自动清理。",
                    LaunchApp = "立即启动 Tampo",
                    FinishButton = "完成",
                    CloseButton = "关闭",
                    MinimizeButton = "最小化",
                    CancelButton = "取消",
                    DataProtectionNotice = "个人词库与学习记录已受保护，覆盖升级前将自动创建安全快照。",
                    UninstallTitle = "卸载 Tampo",
                    UninstallSubtitle = "移除程序文件并清理系统临时缓存。",
                    UninstallOptions = "数据保护",
                    KeepUserData = "保留生词本、学习记录与本地词典数据（推荐）",
                    KeepUserDataDesc = "勾选后个人数据将被完整保留，后续重新安装可直接恢复使用。",
                    ConfirmDeleteDataWarning = "您已取消勾选保留用户数据。继续卸载将永久清空所有生词本、复习记录、备份快照与本地词典。\n\n是否确认继续？",
                    ConfirmUninstallButton = "确认卸载",
                    UninstallingTitle = "正在卸载并清理程序残留...",
                    UninstallSuccess = "卸载完成",
                    UninstallSuccessDesc = "Tampo 程序文件与系统入口已移除。",
                    UpgradeBannerTitle = "检测到已安装的旧版本",
                    ReinstallBannerTitle = "检测到相同版本",
                    DowngradeBannerTitle = "检测到版本降级",
                    InstalledAt = "当前安装位置",
                    UpgradeButton = "开始升级",
                    ReinstallButton = "修复重装",
                    DowngradeButton = "继续降级",
                    CleaningOldFiles = "正在原子切换新版本..."
                };
            }
            else
            {
                return new InstallerLocalization
                {
                    SetupTitle = "Tampo Setup",
                    SetupSubtitle = $"v{ver} Modern Japanese Vocabulary & FSRS Memory Scheduler",
                    InstallPathLabel = "Installation Directory",
                    BrowseButton = "Browse folder",
                    DesktopShortcut = "Desktop shortcut",
                    StartMenuShortcut = "Start menu",
                    InstallButton = "Install",
                    InstallingTitle = "Deploying Tampo...",
                    StatusExtracting = "Extracting and verifying components...",
                    StatusConfiguring = "Updating registry and shortcuts...",
                    StatusCleaning = "Cleaning old files and temp caches...",
                    InstallSuccess = "All set",
                    InstallSuccessDesc = "Tampo is ready and stale temporary files have been cleaned up.",
                    LaunchApp = "Launch Tampo now",
                    FinishButton = "Finish",
                    CloseButton = "Close",
                    MinimizeButton = "Minimize",
                    CancelButton = "Cancel",
                    DataProtectionNotice = "Vocabulary and study data are protected with an automatic backup before upgrading.",
                    UninstallTitle = "Uninstall Tampo",
                    UninstallSubtitle = "Remove program files and clean temporary caches.",
                    UninstallOptions = "Data Protection",
                    KeepUserData = "Keep vocabulary database, study history, and dictionaries (Recommended)",
                    KeepUserDataDesc = "When checked, your personal data remains intact for future reinstallation.",
                    ConfirmDeleteDataWarning = "Keeping user data is unchecked. Continuing will permanently delete all vocabulary, review history, backups, and local dictionaries.\n\nContinue anyway?",
                    ConfirmUninstallButton = "Confirm uninstall",
                    UninstallingTitle = "Removing program files and leftovers...",
                    UninstallSuccess = "Uninstalled",
                    UninstallSuccessDesc = "Tampo program files and system entries have been removed.",
                    UpgradeBannerTitle = "Existing installation detected",
                    ReinstallBannerTitle = "Same version already installed",
                    DowngradeBannerTitle = "Downgrade warning",
                    InstalledAt = "Installed at",
                    UpgradeButton = "Upgrade",
                    ReinstallButton = "Repair install",
                    DowngradeButton = "Continue downgrade",
                    CleaningOldFiles = "Switching to the new version..."
                };
            }
        }
    }
}
