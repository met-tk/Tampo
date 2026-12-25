using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace NihongoVocab.Installer
{
    /// <summary>安装状态枚举</summary>
    public enum InstallState
    {
        /// <summary>全新安装</summary>
        Fresh,
        /// <summary>升级安装（新版 > 已安装版本）</summary>
        Upgrade,
        /// <summary>重装修复（新版 == 已安装版本）</summary>
        Reinstall,
        /// <summary>降级安装（新版 < 已安装版本）</summary>
        Downgrade
    }

    public partial class MainWindow : Window
    {
        // ─── 常量与元数据 ────────────────────────────────────────────────────────
        private static readonly string NewVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.7.0";
        private const string RegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Tampo";

        // ─── 字段 ────────────────────────────────────────────────────────────────
        private string _targetDirectory;
        private readonly InstallerLocalization _loc;
        private InstallState _installState = InstallState.Fresh;
        private string? _existingVersion;
        private string? _existingInstallPath;

        // ─── 构造函数 ─────────────────────────────────────────────────────────────
        public MainWindow()
        {
            InitializeComponent();
            _loc = InstallerLocalization.Current;
            this.DataContext = _loc;

            // 1. 检查注册表中是否存在已安装版本
            DetectExistingInstallation();

            // 2. 决定默认路径
            if (!string.IsNullOrEmpty(_existingInstallPath) && Directory.Exists(_existingInstallPath))
            {
                _targetDirectory = _existingInstallPath;
            }
            else
            {
                _targetDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "Tampo");
            }
            InstallPathTextBox.Text = _targetDirectory;

            // 3. 根据安装状态更新 UI
            TargetVersionBadge.Text = $"v{NewVersion}";
            ApplyInstallStateUI();
        }

        // ─── 已安装检测 ────────────────────────────────────────────────────────────
        private void DetectExistingInstallation()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryKey)
                             ?? Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\NihongoVocab");
                if (key == null) return;

                _existingVersion = key.GetValue("DisplayVersion") as string;
                _existingInstallPath = key.GetValue("InstallLocation") as string;

                if (string.IsNullOrEmpty(_existingVersion)) return;

                int cmp = CompareVersions(NewVersion, _existingVersion);
                if (cmp > 0) _installState = InstallState.Upgrade;
                else if (cmp == 0) _installState = InstallState.Reinstall;
                else _installState = InstallState.Downgrade;
            }
            catch { }
        }

        /// <summary>简单版本字符串比较（主.次.修），返回正数代表 a > b</summary>
        private static int CompareVersions(string a, string b)
        {
            try
            {
                var va = Version.Parse(a.Trim());
                var vb = Version.Parse(b.Trim());
                return va.CompareTo(vb);
            }
            catch
            {
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        // ─── 根据状态更新界面 ──────────────────────────────────────────────────────
        private void ApplyInstallStateUI()
        {
            switch (_installState)
            {
                case InstallState.Fresh:
                    break;

                case InstallState.Upgrade:
                    ShowStatusBanner(
                        geometry: "M 8,13 L 8,3 M 4,7 L 8,3 L 12,7",
                        bgKey: "SuccessSoftBrush",
                        borderKey: "SuccessBorderBrush",
                        accentKey: "SuccessBrush",
                        title: _loc.UpgradeBannerTitle,
                        versionLine: $"v{_existingVersion} -> v{NewVersion}",
                        pathLine: $"{_loc.InstalledAt}: {_existingInstallPath}");
                    MainActionButton.ToolTip = _loc.UpgradeButton;
                    System.Windows.Automation.AutomationProperties.SetName(MainActionButton, _loc.UpgradeButton);
                    break;

                case InstallState.Reinstall:
                    ShowStatusBanner(
                        geometry: "M 13,8 A 5,5 0 1 1 11.5,4.4 M 12.8,2 L 12.8,5 L 9.8,5",
                        bgKey: "InfoSoftBrush",
                        borderKey: "InfoBorderBrush",
                        accentKey: "InfoBrush",
                        title: _loc.ReinstallBannerTitle,
                        versionLine: $"v{_existingVersion}",
                        pathLine: $"{_loc.InstalledAt}: {_existingInstallPath}");
                    MainActionButton.ToolTip = _loc.ReinstallButton;
                    System.Windows.Automation.AutomationProperties.SetName(MainActionButton, _loc.ReinstallButton);
                    break;

                case InstallState.Downgrade:
                    ShowStatusBanner(
                        geometry: "M 8,2 L 14.5,13.5 L 1.5,13.5 Z M 8,6.2 L 8,9.8 M 8,11.6 L 8,11.8",
                        bgKey: "WarningSoftBrush",
                        borderKey: "WarningBorderBrush",
                        accentKey: "WarningBrush",
                        title: _loc.DowngradeBannerTitle,
                        versionLine: $"v{_existingVersion} -> v{NewVersion}",
                        pathLine: $"{_loc.InstalledAt}: {_existingInstallPath}");
                    MainActionButton.ToolTip = _loc.DowngradeButton;
                    System.Windows.Automation.AutomationProperties.SetName(MainActionButton, _loc.DowngradeButton);
                    break;
            }
        }

        private void ShowStatusBanner(string geometry, string bgKey, string borderKey,
                                       string accentKey, string title,
                                       string versionLine, string pathLine)
        {
            StatusBannerBorder.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, bgKey);
            StatusBannerBorder.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, borderKey);
            StatusBannerIconPath.Data = Geometry.Parse(geometry);
            StatusBannerIconPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, accentKey);
            StatusBannerTitle.Text = title;
            StatusBannerTitle.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, accentKey);
            StatusBannerVersion.Text = versionLine;
            StatusBannerPath.Text = pathLine;
            StatusBannerBorder.Visibility = Visibility.Visible;
        }

        // ─── 窗口控制 ───────────────────────────────────────────────────────────────
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) this.DragMove();
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
            => this.WindowState = WindowState.Minimized;

        private void CloseButton_Click(object sender, RoutedEventArgs e)
            => this.Close();

        // ─── 浏览按钮 ─────────────────────────────────────────────────────────────
        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            string parentHint = Directory.Exists(_targetDirectory)
                ? Path.GetDirectoryName(_targetDirectory) ?? _targetDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

            var dialog = new OpenFolderDialog
            {
                Title = _loc.InstallPathLabel,
                InitialDirectory = parentHint
            };

            if (dialog.ShowDialog() == true)
            {
                // 强制追加 \Tampo 子目录，不污染父目录
                _targetDirectory = NormalizeSafeInstallDirectory(dialog.FolderName);
                InstallPathTextBox.Text = _targetDirectory;
            }
        }

        /// <summary>
        /// 规范化安装目录，确保手动输入的路径也必定落入独立的 \Tampo（或既有 \NihongoVocab）子文件夹中，
        /// 杜绝直接将磁盘根目录或桌面等父目录作为安装目录导致清理时误删其他文件。
        /// </summary>
        private static string NormalizeSafeInstallDirectory(string rawPath)
            => InstallEngine.NormalizeSafeInstallDirectory(rawPath);

        // ─── 安装按钮 ─────────────────────────────────────────────────────────────
        private async void InstallButton_Click(object sender, RoutedEventArgs e)
        {
            string installPath = InstallPathTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(installPath))
            {
                MessageBox.Show("Please specify a valid installation path.", "Tampo",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                _targetDirectory = NormalizeSafeInstallDirectory(installPath);
                InstallPathTextBox.Text = _targetDirectory;
            }
            catch
            {
                MessageBox.Show("Please specify a valid installation path.", "Tampo",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 关闭正在运行的 Tampo 进程
            if (!await PromptAndKillRunningProcess()) return;

            SetupStepPanel.Visibility = Visibility.Collapsed;
            ProgressStepPanel.Visibility = Visibility.Visible;

            bool success = await Task.Run(() => PerformInstall());

            ProgressStepPanel.Visibility = Visibility.Collapsed;
            if (success)
            {
                FinishStepPanel.Visibility = Visibility.Visible;
            }
            else
            {
                SetupStepPanel.Visibility = Visibility.Visible;
            }
        }

        private async Task<bool> PromptAndKillRunningProcess()
        {
            var procs = InstallEngine.FindRunningProcessesInDirectories(new[] { _targetDirectory, _existingInstallPath ?? string.Empty });
            if (procs.Count == 0) return true;

            string msg = "Tampo 及其后台同步服务正在运行。是否立即关闭它们以继续安装？";
            var result = MessageBox.Show(msg, "Tampo",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
            {
                foreach (var p in procs) p.Dispose();
                return false;
            }

            await Task.Run(() => InstallEngine.StopProcessesGracefully(procs));
            return true;
        }

        // ─── 核心安装流程 ──────────────────────────────────────────────────────────
        private bool PerformInstall()
        {
            bool createDesktop = false;
            bool createStartMenu = false;
            Dispatcher.Invoke(() =>
            {
                createDesktop = CreateDesktopShortcutCheckBox.IsChecked == true;
                createStartMenu = CreateStartMenuShortcutCheckBox.IsChecked == true;
            });

            var result = InstallEngine.Execute(new InstallOptions
            {
                TargetDirectory = _targetDirectory,
                PreviousInstallDirectory = _existingInstallPath,
                NewVersion = NewVersion,
                PortableMode = false,
                CreateDesktopShortcut = createDesktop,
                CreateStartMenuShortcut = createStartMenu,
                ProgressCallback = (pct, stage) =>
                {
                    string text = stage switch
                    {
                        "Extracting" => _loc.StatusExtracting,
                        "Switching" => _loc.CleaningOldFiles,
                        "Configuring" or "Shortcuts" or "Registry" => _loc.StatusConfiguring,
                        "Cleaning" => _loc.StatusCleaning,
                        "Done" => _loc.InstallSuccess,
                        _ => $"{_loc.StatusExtracting} {stage}"
                    };
                    UpdateProgress(pct, text);
                },
                CreateShortcutCallback = (lnk, mainExe, iconPath) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        ShortcutHelper.CreateShortcut(lnk, mainExe, _targetDirectory,
                            "Tampo - Modern Japanese Vocabulary & FSRS Memory Scheduler", iconPath);
                    });
                }
            });

            if (!result.Success)
            {
                Dispatcher.Invoke(() =>
                    MessageBox.Show($"Installation error:\n{result.ErrorMessage}", "Tampo",
                        MessageBoxButton.OK, MessageBoxImage.Error));
            }
            return result.Success;
        }

        // ─── 进度更新 ─────────────────────────────────────────────────────────────
        private void UpdateProgress(int percent, string status)
        {
            Dispatcher.Invoke(() =>
            {
                InstallProgressBar.Value = percent;
                ProgressStatusTextBlock.Text = status;
            });
        }

        // ─── 完成按钮 ─────────────────────────────────────────────────────────────
        private void FinishButton_Click(object sender, RoutedEventArgs e)
        {
            if (LaunchAppCheckBox.IsChecked == true)
            {
                string mainExe = Path.Combine(_targetDirectory, "Tampo.exe");
                if (!File.Exists(mainExe))
                {
                    string legacyExe = Path.Combine(_targetDirectory, "NihongoVocab.exe");
                    if (File.Exists(legacyExe)) mainExe = legacyExe;
                }
                if (File.Exists(mainExe))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = mainExe,
                        WorkingDirectory = _targetDirectory,
                        UseShellExecute = true
                    });
                }
            }
            this.Close();
        }
    }
}

