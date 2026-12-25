using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NihongoVocab.Services;
using NihongoVocab.ViewModels;

namespace NihongoVocab.Views
{
    public sealed partial class SettingsPage : Page
    {
        public SettingsViewModel ViewModel { get; }
        private readonly DispatcherTimer _deviceRefreshTimer = new() { Interval = TimeSpan.FromSeconds(5) };
        private int _isLoadingPairedDevices;
        private bool _isUpdatingSyncUI;
        private bool _isUpdatingYomitanUI;
        private bool _isUpdatingUpdateToggleUI;

        public SettingsPage()
        {
            this.InitializeComponent();
            ViewModel = App.GetService<SettingsViewModel>();
            this.DataContext = ViewModel;
            _deviceRefreshTimer.Tick += async (_, _) =>
            {
                if (ReferenceEquals(Frame?.Content, this))
                    await LoadPairedDevicesAsync();
            };

            this.Loaded += async (s, e) =>
            {
                LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
                LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
                UpdateLocalizedStrings();
                UpdateYomitanUI();

                DatabaseService.DataChanged -= OnDatabaseDataChanged;
                DatabaseService.DataChanged += OnDatabaseDataChanged;
                DatabaseService.DeviceMetadataChanged -= OnDeviceMetadataChanged;
                DatabaseService.DeviceMetadataChanged += OnDeviceMetadataChanged;
                SyncServiceController.Instance.ServiceStatusChanged -= OnSyncServiceStatusChanged;
                SyncServiceController.Instance.ServiceStatusChanged += OnSyncServiceStatusChanged;
                var updateService = App.GetService<AppUpdateService>();
                updateService.StateChanged -= OnAppUpdateStateChanged;
                updateService.StateChanged += OnAppUpdateStateChanged;
                UpdateAppUpdateUI(updateService.CurrentState);

                await UpdateSyncServiceUIAsync();
                await LoadPairedDevicesAsync();
                await RefreshBackupsListAsync();
                if (ReferenceEquals(Frame?.Content, this))
                    _deviceRefreshTimer.Start();
            };
            this.Unloaded += (s, e) =>
            {
                _deviceRefreshTimer.Stop();
                LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
                DatabaseService.DataChanged -= OnDatabaseDataChanged;
                DatabaseService.DeviceMetadataChanged -= OnDeviceMetadataChanged;
                SyncServiceController.Instance.ServiceStatusChanged -= OnSyncServiceStatusChanged;
                try { App.GetService<AppUpdateService>().StateChanged -= OnAppUpdateStateChanged; } catch { }
            };
            UpdateLocalizedStrings();
        }

        private void OnLanguageChanged(object? sender, EventArgs e)
        {
            DispatcherQueue.TryEnqueue(UpdateLocalizedStrings);
        }

        private void UpdateLocalizedStrings()
        {
            var loc = LocalizationService.Instance;

            if (PageTitleTextBlock != null) PageTitleTextBlock.Text = loc.GetString("NavSettings", "设置");
            if (SectionAppearanceTextBlock != null) SectionAppearanceTextBlock.Text = loc.GetString("AppearanceAndLanguage", "外观与语言");
            if (ThemeLabelTextBlock != null) ThemeLabelTextBlock.Text = loc.GetString("ThemeSettings", "深浅主题");
            if (LanguageLabelTextBlock != null) LanguageLabelTextBlock.Text = loc.GetString("Language", "语言");
            if (DayRolloverLabelTextBlock != null) DayRolloverLabelTextBlock.Text = loc.GetString("DayRolloverLabel", "每日结算时刻");
            if (DayRolloverSubTextBlock != null) DayRolloverSubTextBlock.Text = loc.GetString("DayRolloverSubLabel", "跨零点熬夜学习时，在此时间前仍计入前一天（默认 04:00）");

            if (ThemeComboBox != null)
            {
                foreach (ComboBoxItem item in ThemeComboBox.Items)
                {
                    if (item.Tag is string tag)
                    {
                        item.Content = tag switch
                        {
                            "Default" => loc.GetString("ThemeDefault", "跟随系统"),
                            "Light" => loc.GetString("ThemeLight", "浅色模式"),
                            "Dark" => loc.GetString("ThemeDark", "深色模式"),
                            _ => item.Content
                        };
                    }
                }
            }

            if (SectionLogsTextBlock != null) SectionLogsTextBlock.Text = loc.GetString("SectionLogs", "运行日志");
            if (SectionYomitanTextBlock != null) SectionYomitanTextBlock.Text = loc.GetString("YomitanSettingsSection", "独立查词");
            if (YomitanMiddleClickLabelTextBlock != null) YomitanMiddleClickLabelTextBlock.Text = loc.GetString("YomitanMiddleClickLabel", "中键点击单词后自动查词");
            if (YomitanMiddleClickDescTextBlock != null) YomitanMiddleClickDescTextBlock.Text = loc.GetString("YomitanMiddleClickDesc", "在单词列表、学习记录和详情中的可点击单词上按鼠标中键，打开软件内置查词窗口。关闭后恢复中键复制。");
            if (LogPathLabelTextBlock != null) LogPathLabelTextBlock.Text = loc.GetString("LogPathLabel", "日志存储路径");
            if (OpenLogButton != null) OpenLogButton.Content = loc.GetString("ButtonOpenDirectory", "打开日志目录");
            if (LogPathTextBlock != null) LogPathTextBlock.Text = CrashLogger.GetLogPath();

            if (SectionDataTextBlock != null) SectionDataTextBlock.Text = loc.GetString("DataMaintenance", "数据安全与灾备恢复");
            if (DataSafetyDescTextBlock != null) DataSafetyDescTextBlock.Text = loc.GetString("DataSafetyDesc", "多重灾备保护：本地安全快照秒级还原与外部备份管理");
            if (SyncOnStudyLabelTextBlock != null) SyncOnStudyLabelTextBlock.Text = loc.GetString("SyncOnStudyLabel", "本地打卡后自动同步");
            if (SyncOnStudyDescTextBlock != null) SyncOnStudyDescTextBlock.Text = loc.GetString("SyncOnStudyDesc", "在电脑端完成单词打卡后，自动向局域网已连接的移动端广播数据变动；关闭后仅本地记录，不向手机广播");
            if (LocalBackupsTitleTextBlock != null) LocalBackupsTitleTextBlock.Text = loc.GetString("LocalBackupsTitle", "本地自动快照一键还原");
            if (LocalBackupsDescTextBlock != null) LocalBackupsDescTextBlock.Text = loc.GetString("LocalBackupsDesc", "系统在同步与数据变更前自动保存快照。在下方列表中可对任意历史快照一键安全还原或快速删除");
            if (NoSnapshotsTextBlock != null) NoSnapshotsTextBlock.Text = loc.GetString("NoSnapshotsText", "暂无可用备份快照。点击上方【创建快照】可立即生成本地备份。");
            if (CreateSnapshotButtonText != null) CreateSnapshotButtonText.Text = loc.GetString("ButtonCreateBackup", "创建快照");
            if (RestoreFromFileTitleTextBlock != null) RestoreFromFileTitleTextBlock.Text = loc.GetString("RestoreFromFileTitle", "从外部备份文件还原");
            if (RestoreFromFileDescTextBlock != null) RestoreFromFileDescTextBlock.Text = loc.GetString("RestoreFromFileDesc", "选择自定义位置的 Tampo SQLite 数据库备份文件 (.db) 恢复本地数据");
            if (BrowseAndRestoreButtonText != null) BrowseAndRestoreButtonText.Text = loc.GetString("ButtonRestoreFromFile", "浏览文件并还原...");
            if (ClearDataTitleTextBlock != null) ClearDataTitleTextBlock.Text = loc.GetString("ClearDataLabel", "清空所有词库与学习数据");
            if (ClearDataSubTextBlock != null) ClearDataSubTextBlock.Text = loc.GetString("ClearDataSubLabel", "重置本地 SQLite 数据库，将移除所有已导入词汇与复习进度。");
            if (ClearDataButtonText != null) ClearDataButtonText.Text = loc.GetString("ButtonClearAllData", "清空并重置");

            if (SectionAboutTextBlock != null) SectionAboutTextBlock.Text = loc.GetString("AboutTitle", "关于 Tampo");
            if (AboutVersionTextBlock != null)
            {
                string currentVer = App.GetService<AppUpdateService>().CurrentVersion;
                AboutVersionTextBlock.Text = loc.GetString("VersionLabel", $"版本: v{currentVer} (Windows App SDK / WinUI 3)");
            }
            if (SectionUpdatesTextBlock != null) SectionUpdatesTextBlock.Text = loc.GetString("SectionUpdates", "应用更新");
            if (AutoCheckUpdatesLabelTextBlock != null) AutoCheckUpdatesLabelTextBlock.Text = loc.GetString("AutoCheckUpdatesLabel", "自动检查更新");
            if (AutoCheckUpdatesDescTextBlock != null) AutoCheckUpdatesDescTextBlock.Text = loc.GetString("AutoCheckUpdatesDesc", "启动后每 6 小时静默检查一次；直连受阻时自动切换至多源共识镜像");
            if (CheckUpdateButton != null)
            {
                string checkTip = loc.GetString("TooltipCheckUpdates", "检查更新");
                ToolTipService.SetToolTip(CheckUpdateButton, checkTip);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CheckUpdateButton, checkTip);
            }
            if (ViewUpdateButton != null)
            {
                string viewTip = loc.GetString("TooltipViewNewVersion", "查看新版本");
                ToolTipService.SetToolTip(ViewUpdateButton, viewTip);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ViewUpdateButton, viewTip);
            }
            if (AutoCheckUpdatesToggleSwitch != null)
            {
                AutoCheckUpdatesToggleSwitch.OnContent = loc.GetString("ToggleOn", "开");
                AutoCheckUpdatesToggleSwitch.OffContent = loc.GetString("ToggleOff", "关");
            }
            try { UpdateAppUpdateUI(App.GetService<AppUpdateService>().CurrentState); } catch { }
            if (AboutArchTextBlock != null) AboutArchTextBlock.Text = loc.GetString("ArchLabel", "架构: x64 Self-Contained 独立部署");
            if (AboutEngineTextBlock != null) AboutEngineTextBlock.Text = loc.GetString("EngineLabel", "算法引擎: FSRS v4.5 (Free Spaced Repetition Scheduler)");
            if (AuthorLinkButton != null) AuthorLinkButton.Content = loc.GetString("AuthorLinkText", "找我玩");
            if (AboutContactLabel != null) AboutContactLabel.Text = loc.GetString("AboutContactLabel", "问题反馈与联系:");

            // 音效与提示设置本地化
            if (SectionSoundTextBlock != null) SectionSoundTextBlock.Text = loc.GetString("SectionSound", "音效与提示");
            if (SoundToggleSubTextBlock != null) SoundToggleSubTextBlock.Text = loc.GetString("SoundToggleSub", "开启打卡标记与中键复制时的音频反馈提示");
            if (StudyMarkSoundLabelTextBlock != null) StudyMarkSoundLabelTextBlock.Text = loc.GetString("StudyMarkSoundLabel", "【学习】单词打卡标记音效");
            if (CopySoundLabelTextBlock != null) CopySoundLabelTextBlock.Text = loc.GetString("CopySoundLabel", "鼠标中键复制单词音效");
            if (TestStudyMarkSoundText != null) TestStudyMarkSoundText.Text = loc.GetString("ButtonTestSound", "试听");
            if (TestCopySoundText != null) TestCopySoundText.Text = loc.GetString("ButtonTestSound", "试听");
            if (ImportStudyMarkSoundText != null) ImportStudyMarkSoundText.Text = loc.GetString("ButtonImportAudio", "导入音频...");
            if (ImportCopySoundText != null) ImportCopySoundText.Text = loc.GetString("ButtonImportAudio", "导入音频...");
            if (ResetStudyMarkSoundText != null) ResetStudyMarkSoundText.Text = loc.GetString("ButtonResetDefault", "恢复默认");
            if (ResetCopySoundText != null) ResetCopySoundText.Text = loc.GetString("ButtonResetDefault", "恢复默认");

            // 局域网同步守护服务本地化
            if (LanSyncSectionTextBlock != null) LanSyncSectionTextBlock.Text = loc.GetString("LanSyncSectionTitle", "局域网同步守护服务");
            if (LanSyncDescTextBlock != null) LanSyncDescTextBlock.Text = loc.GetString("LanSyncDesc", "后台静默常驻运行，支持移动端在局域网内自动互联与无感双向合并同步");
            if (SyncAutostartLabelTextBlock != null) SyncAutostartLabelTextBlock.Text = loc.GetString("SyncAutostartLabel", "开机自启动守护服务");
            if (SyncAutostartDescTextBlock != null) SyncAutostartDescTextBlock.Text = loc.GetString("SyncAutostartDesc", "Windows 开机后自动在后台静默运行同步服务，手机端可随时即刻同步，无需先手动打开电脑主程序");
            if (PairingCodeSectionTitle != null) PairingCodeSectionTitle.Text = loc.GetString("PairingSectionTitle", "绑定新移动设备");
            if (PairingCodeDescTextBlock != null) PairingCodeDescTextBlock.Text = loc.GetString("PairingSectionDesc", "此 6 位配对码有效期为 5 分钟。在手机端输入后即可建立长效免密绑定，后续无需再手动配置 IP 或配对码");
            if (GeneratePairingCodeButtonText != null) GeneratePairingCodeButtonText.Text = loc.GetString("ButtonGeneratePairingCode", "生成 6 位配对码");
            if (PairedDevicesTitleTextBlock != null) PairedDevicesTitleTextBlock.Text = loc.GetString("PairedDevicesTitle", "已绑定设备管理");
            if (PairedDevicesDescTextBlock != null) PairedDevicesDescTextBlock.Text = loc.GetString("PairedDevicesDesc", "已获得长期同步授权的移动设备。解除绑定后，该设备将失去同步权限并需重新配对");
            if (RefreshDevicesButtonText != null) RefreshDevicesButtonText.Text = loc.GetString("ButtonRefreshList", "刷新列表");
            if (NoDevicesTextBlock != null) NoDevicesTextBlock.Text = loc.GetString("NoDevicesText", "暂无已绑定设备。请点击上方【生成 6 位配对码】并在手机端输入完成首次绑定。");
            if (CopyPairingCodeText != null) CopyPairingCodeText.Text = loc.GetString("ButtonCopy", "复制");
            if (RegeneratePairingCodeText != null) RegeneratePairingCodeText.Text = loc.GetString("ButtonRegeneratePairingCode", "换一个");
            if (OpenBackupsFolderButton != null) ToolTipService.SetToolTip(OpenBackupsFolderButton, loc.GetString("TooltipOpenBackupsFolder", "打开快照目录"));

            // ToggleSwitch On/Off 本地化（适配日文 オン/オフ 与英文 On/Off）
            string toggleOn = loc.GetString("ToggleOn", "开");
            string toggleOff = loc.GetString("ToggleOff", "关");
            if (SoundToggleSwitch != null) { SoundToggleSwitch.OnContent = toggleOn; SoundToggleSwitch.OffContent = toggleOff; }
            if (SyncServiceToggleSwitch != null) { SyncServiceToggleSwitch.OnContent = toggleOn; SyncServiceToggleSwitch.OffContent = toggleOff; }
            if (SyncAutostartToggleSwitch != null) { SyncAutostartToggleSwitch.OnContent = toggleOn; SyncAutostartToggleSwitch.OffContent = toggleOff; }
            if (SyncOnStudyToggleSwitch != null) { SyncOnStudyToggleSwitch.OnContent = toggleOn; SyncOnStudyToggleSwitch.OffContent = toggleOff; }

            if (PairingServerEndpointTextBlock != null && (PairingServerEndpointTextBlock.Text.Contains("...") || PairingServerEndpointTextBlock.Text.Contains("…") || PairingServerEndpointTextBlock.Text.Contains("获取中") || PairingServerEndpointTextBlock.Text.Contains("取得中") || PairingServerEndpointTextBlock.Text.Contains("Fetching")))
            {
                PairingServerEndpointTextBlock.Text = loc.GetString("PairingServerEndpointFetching", "服务地址: 获取中...");
            }

            UpdateSoundUI();
        }

        private void UpdateYomitanUI()
        {
            if (YomitanMiddleClickToggleSwitch == null) return;
            _isUpdatingYomitanUI = true;
            try
            {
                YomitanMiddleClickToggleSwitch.IsOn = MiddleClickLookupService.IsEnabled;
                string toggleOn = LocalizationService.Instance.GetString("ToggleOn", "开");
                string toggleOff = LocalizationService.Instance.GetString("ToggleOff", "关");
                YomitanMiddleClickToggleSwitch.OnContent = toggleOn;
                YomitanMiddleClickToggleSwitch.OffContent = toggleOff;
            }
            finally
            {
                _isUpdatingYomitanUI = false;
            }
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            // 初始化 ComboBox 选中状态
            string currentLang = LocalizationService.Instance.CurrentLanguage;
            foreach (ComboBoxItem item in LanguageComboBox.Items)
            {
                if (item.Tag?.ToString() == currentLang)
                {
                    LanguageComboBox.SelectedItem = item;
                    break;
                }
            }

            ThemeComboBox.SelectedIndex = ViewModel.CurrentTheme switch
            {
                ElementTheme.Light => 1,
                ElementTheme.Dark => 2,
                _ => 0
            };

            int currentRollover = Math.Clamp(UserPreferenceService.Instance.GetInt("App_DayRolloverHour", FsrsEngine.DayRolloverHour), 0, 6);
            if (DayRolloverComboBox != null && currentRollover >= 0 && currentRollover < DayRolloverComboBox.Items.Count)
            {
                DayRolloverComboBox.SelectedIndex = currentRollover;
            }
            UpdateYomitanUI();
        }

        private void YomitanMiddleClickToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingYomitanUI || YomitanMiddleClickToggleSwitch == null) return;
            _ = MiddleClickLookupService.SetEnabledAsync(YomitanMiddleClickToggleSwitch.IsOn);
        }

        private void DayRolloverComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DayRolloverComboBox.SelectedItem is ComboBoxItem item && item.Tag is string hourStr && int.TryParse(hourStr, out int hour))
            {
                if (hour != FsrsEngine.DayRolloverHour)
                {
                    ViewModel.SetDayRolloverHour(hour);
                }
            }
        }

        private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ThemeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string themeStr)
            {
                ElementTheme theme = themeStr switch
                {
                    "Light" => ElementTheme.Light,
                    "Dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default
                };
                if (ViewModel.CurrentTheme != theme)
                    ViewModel.SetTheme(theme);
            }
        }

        private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LanguageComboBox.SelectedItem is ComboBoxItem item && item.Tag is string langTag)
            {
                if (langTag != LocalizationService.Instance.CurrentLanguage)
                {
                    ViewModel.SetLanguage(langTag);
                }
            }
        }

        private void OpenLogDirectory_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string logFile = CrashLogger.GetLogPath();
                string? dir = Path.GetDirectoryName(logFile);
                if (Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.OpenLogDirectory_Click");
            }
        }

        private async void ClearAllData_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var loc = LocalizationService.Instance;
                var confirmDialog = new ContentDialog
                {
                    Title = loc.GetString("ClearDataDialogTitle", "警告：确认清除所有导入记录？"),
                    Content = DialogHelper.CreateTextBlockContent(loc.GetString("ClearDataDialogContent", "此操作将永久清空本地数据库中的所有已导入单词、全部自定义词单以及历史 FSRS 复习打卡日志。数据将无法恢复。\n\n是否确认继续清空？")),
                    PrimaryButtonText = loc.GetString("ButtonConfirmClear", "确认清空"),
                    CloseButtonText = loc.GetString("ButtonCancel", "取消"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                };

                MainWindow.RegisterActiveDialog(confirmDialog);
                var res = await confirmDialog.ShowAsync();
                MainWindow.UnregisterActiveDialog(confirmDialog);

                if (res == ContentDialogResult.Primary)
                {
                    await ExecuteWithMaintenanceGuardAsync(async () =>
                    {
                        await ViewModel.ClearAllDataAsync();
                        await RefreshBackupsListAsync();
                    });

                    var tip = new ContentDialog
                    {
                        Title = loc.GetString("ButtonConfirm", "确定"),
                        Content = DialogHelper.CreateTextBlockContent(loc.GetString("MsgClearDataSuccess", "所有单词、词单及复习数据已完全清空，同步纪元已重置。")),
                        CloseButtonText = loc.GetString("ButtonClose", "关闭"),
                        XamlRoot = this.XamlRoot,
                        RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                    };
                    MainWindow.RegisterActiveDialog(tip);
                    await tip.ShowAsync();
                    MainWindow.UnregisterActiveDialog(tip);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.ClearAllData_Click");
            }
        }

        #region 数据安全与灾备恢复交互逻辑


        private async void RestoreSnapshotItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string backupPath && File.Exists(backupPath))
            {
                await RestoreSpecificSnapshotAsync(backupPath);
            }
        }

        private async Task ExecuteWithMaintenanceGuardAsync(Func<Task> action)
        {
            await SyncServiceController.Instance.SetMaintenanceModeAsync(true);
            bool wasRunning = await SyncServiceController.Instance.IsServiceRunningAsync();
            try
            {
                if (wasRunning && !await SyncServiceController.Instance.StopServiceAsync())
                    throw new InvalidOperationException("无法停止同步服务，已取消数据库维护。");
                await action();
            }
            finally
            {
                if (wasRunning)
                {
                    await SyncServiceController.Instance.StartServiceAsync();
                }
                await SyncServiceController.Instance.SetMaintenanceModeAsync(false);
            }
        }

        private async Task RestoreSpecificSnapshotAsync(string backupPath)
        {
            try
            {
                var loc = LocalizationService.Instance;
                DateTime snapshotWriteTime = File.GetLastWriteTime(backupPath);
                string formattedTime = snapshotWriteTime.ToString("yyyy-MM-dd HH:mm:ss");
                var confirmDialog = new ContentDialog
                {
                    Title = loc.GetString("RestoreConfirmTitle", "确认还原此数据库快照？"),
                    Content = DialogHelper.CreateTextBlockContent(string.Format(
                        loc.GetString("RestoreConfirmContent", "此操作将当前数据库内容替换为所选快照的状态。在覆盖前，系统会自动为您生成一份当前的紧急备份镜像。\n\n还原目标：{0}\n快照时间：{1}\n\n是否确认继续还原？"),
                        Path.GetFileName(backupPath),
                        formattedTime)),
                    PrimaryButtonText = loc.GetString("ButtonConfirmRestore", "确认还原"),
                    CloseButtonText = loc.GetString("ButtonCancel", "取消"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                };

                MainWindow.RegisterActiveDialog(confirmDialog);
                var res = await confirmDialog.ShowAsync();
                MainWindow.UnregisterActiveDialog(confirmDialog);

                if (res == ContentDialogResult.Primary)
                {
                    bool success = false;
                    await ExecuteWithMaintenanceGuardAsync(async () =>
                    {
                        success = await _dbService.RestoreFromBackupFileAsync(backupPath, promoteEpoch: true, snapshotTime: snapshotWriteTime);
                    });

                    var tip = new ContentDialog
                    {
                        Title = success ? loc.GetString("RestoreSuccessTitle", "快照还原成功") : loc.GetString("RestoreFailedTitle", "还原失败"),
                        Content = DialogHelper.CreateTextBlockContent(success
                            ? loc.GetString("RestoreSuccessMsg", "数据库已成功还原，所有词单、生词与学习进度已刷新，并已建立全新权威纪元锁定防覆盖。")
                            : string.Format(loc.GetString("RestoreFailedMsg", "数据库还原失败: {0}"), loc.GetString("RestoreSnapshotErrorDetail", "请查看运行日志"))),
                        CloseButtonText = loc.GetString("ButtonClose", "关闭"),
                        XamlRoot = this.XamlRoot,
                        RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                    };
                    MainWindow.RegisterActiveDialog(tip);
                    await tip.ShowAsync();
                    MainWindow.UnregisterActiveDialog(tip);

                    await RefreshBackupsListAsync();
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.RestoreSpecificSnapshotAsync");
            }
        }

        private async void CreateSnapshot_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var backupPath = await _dbService.CreateAutomaticBackupAsync();
                var loc = LocalizationService.Instance;
                var tip = new ContentDialog
                {
                    Title = backupPath != null ? loc.GetString("BackupSuccessTitle", "快照创建成功") : loc.GetString("BackupFailedTitle", "快照创建失败"),
                    Content = DialogHelper.CreateTextBlockContent(backupPath != null
                        ? string.Format(loc.GetString("BackupSuccessMsg", "数据安全快照已成功创建：\n{0}"), Path.GetFileName(backupPath))
                        : string.Format(loc.GetString("BackupFailedMsg", "创建备份快照失败: {0}"), loc.GetString("BackupErrorDetail", "请检查磁盘空间或日志"))),
                    CloseButtonText = loc.GetString("ButtonClose", "关闭"),
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                };
                MainWindow.RegisterActiveDialog(tip);
                await tip.ShowAsync();
                MainWindow.UnregisterActiveDialog(tip);

                await RefreshBackupsListAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.CreateSnapshot_Click");
            }
        }

        private async void BrowseAndRestore_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                picker.FileTypeFilter.Add(".db");
                picker.FileTypeFilter.Add(".sqlite");
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;

                var file = await picker.PickSingleFileAsync();
                if (file != null && !string.IsNullOrWhiteSpace(file.Path) && File.Exists(file.Path))
                {
                    var loc = LocalizationService.Instance;
                    var confirmDialog = new ContentDialog
                    {
                        Title = loc.GetString("RestoreExternalConfirmTitle", "确认从外部数据库文件还原？"),
                        Content = DialogHelper.CreateTextBlockContent(string.Format(loc.GetString("RestoreExternalConfirmMsg", "即将导入外部文件并恢复：\n{0}\n\n当前数据库将被该文件覆盖（系统会在还原前自动生成一份 pre_restore 紧急恢复文件，并生成新同步纪元防止手机反向覆写）。\n\n是否确认继续？"), file.Path)),
                        PrimaryButtonText = loc.GetString("ButtonConfirmRestore", "确认还原"),
                        CloseButtonText = loc.GetString("ButtonCancel", "取消"),
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = this.XamlRoot,
                        RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                    };

                    MainWindow.RegisterActiveDialog(confirmDialog);
                    var res = await confirmDialog.ShowAsync();
                    MainWindow.UnregisterActiveDialog(confirmDialog);

                    if (res == ContentDialogResult.Primary)
                    {
                        bool success = false;
                        await ExecuteWithMaintenanceGuardAsync(async () =>
                        {
                            success = await _dbService.RestoreFromBackupFileAsync(file.Path, promoteEpoch: true);
                        });

                        var tip = new ContentDialog
                        {
                            Title = success ? loc.GetString("RestoreSuccessTitle", "数据库还原成功") : loc.GetString("RestoreFailedTitle", "还原失败"),
                            Content = DialogHelper.CreateTextBlockContent(success
                                ? loc.GetString("RestoreSuccessMsg", "外部数据库已成功还原，所有词单、生词与学习进度已刷新，并已建立全新权威纪元锁定防覆盖。")
                                : string.Format(loc.GetString("RestoreFailedMsg", "数据库还原失败: {0}"), loc.GetString("RestoreExternalErrorDetail", "请确认文件是否为有效的 SQLite 数据库"))),
                            CloseButtonText = loc.GetString("ButtonClose", "关闭"),
                            XamlRoot = this.XamlRoot,
                            RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                        };
                        MainWindow.RegisterActiveDialog(tip);
                        await tip.ShowAsync();
                        MainWindow.UnregisterActiveDialog(tip);

                        await RefreshBackupsListAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.BrowseAndRestore_Click");
            }
        }

        private async Task RefreshBackupsListAsync()
        {
            try
            {
                var loc = LocalizationService.Instance;
                string badgeAuto = loc.GetString("SnapshotTypeAuto", "自动快照");
                string badgePrePull = loc.GetString("SnapshotTypePrePull", "拉取前镜像");
                string badgePreRestore = loc.GetString("SnapshotTypePreRestore", "还原前镜像");
                string badgeManual = loc.GetString("SnapshotTypeManual", "手动快照");
                string restoreText = loc.GetString("ButtonRestore", "还原");
                string deleteText = loc.GetString("ButtonDelete", "删除");

                var items = await Task.Run(() =>
                {
                    var backups = _dbService.GetAvailableBackups();
                    var list = new List<BackupSnapshotItem>(backups.Count);
                    foreach (var bPath in backups)
                    {
                        try
                        {
                            var fi = new FileInfo(bPath);
                            string sizeStr = fi.Length >= 1024 * 1024
                                ? $"{(fi.Length / (1024.0 * 1024.0)):F2} MB"
                                : $"{(fi.Length / 1024.0):F1} KB";

                            string fn = fi.Name;
                            string badge;
                            if (fn.StartsWith("vocab_auto_"))
                                badge = badgeAuto;
                            else if (fn.Contains("pre_pull"))
                                badge = badgePrePull;
                            else if (fn.Contains("pre_restore"))
                                badge = badgePreRestore;
                            else
                                badge = badgeManual;

                            list.Add(new BackupSnapshotItem
                            {
                                FilePath = bPath,
                                FileName = fn,
                                FormattedTime = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                                FormattedSize = sizeStr,
                                BadgeText = badge,
                                CreationTime = fi.LastWriteTime,
                                ActionRestoreText = restoreText,
                                ActionDeleteText = deleteText
                            });
                        }
                        catch { }
                    }
                    return list;
                });

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (BackupSnapshotsListView == null || NoSnapshotsPanel == null) return;

                    if (items.Count == 0)
                    {
                        BackupSnapshotsListView.ItemsSource = null;
                        BackupSnapshotsListView.Visibility = Visibility.Collapsed;
                        NoSnapshotsPanel.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        BackupSnapshotsListView.ItemsSource = items;
                        BackupSnapshotsListView.Visibility = Visibility.Visible;
                        NoSnapshotsPanel.Visibility = Visibility.Collapsed;
                    }
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.RefreshBackupsListAsync");
            }
        }

        private async void DeleteSnapshotItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string backupPath && File.Exists(backupPath))
            {
                await DeleteSpecificSnapshotAsync(backupPath);
            }
        }

        private async Task DeleteSpecificSnapshotAsync(string backupPath)
        {
            var loc = LocalizationService.Instance;
            try
            {
                string fileName = Path.GetFileName(backupPath);
                bool deleted = _dbService.DeleteBackupFile(backupPath);
                await RefreshBackupsListAsync();

                if (!deleted)
                {
                    var failDialog = new ContentDialog
                    {
                        Title = loc.GetString("DeleteSnapshotFailedTitle", "删除快照失败"),
                        Content = DialogHelper.CreateTextBlockContent(string.Format(
                            loc.GetString("DeleteSnapshotFailedMsg", "未能成功删除快照文件：{0}"),
                            fileName)),
                        CloseButtonText = loc.GetString("ButtonClose", "关闭"),
                        XamlRoot = this.XamlRoot,
                        RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                    };
                    MainWindow.RegisterActiveDialog(failDialog);
                    await failDialog.ShowAsync();
                    MainWindow.UnregisterActiveDialog(failDialog);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.DeleteSpecificSnapshotAsync");
            }
        }

        private void OpenBackupsFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = _dbService.GetBackupsDirectoryPath();
                if (Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{dir}\"",
                        UseShellExecute = true
                    });
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.OpenBackupsFolder_Click");
            }
        }

        #endregion

        #region 提示音设置交互逻辑
        private void UpdateSoundUI()
        {
            var loc = LocalizationService.Instance;
            var sound = SoundService.Instance;

            if (SoundToggleSwitch != null)
            {
                SoundToggleSwitch.IsOn = sound.IsEnabled;
            }

            if (StudyMarkSoundDescTextBlock != null)
            {
                if (string.IsNullOrWhiteSpace(sound.StudyMarkSoundPath) || !File.Exists(sound.StudyMarkSoundPath))
                {
                    StudyMarkSoundDescTextBlock.Text = loc.GetString("SoundDefaultStudyDesc", "当前音效：Windows 默认通知音效");
                }
                else
                {
                    StudyMarkSoundDescTextBlock.Text = string.Format(loc.GetString("SoundCustomDescFormat", "当前自定义音频：{0}"), Path.GetFileName(sound.StudyMarkSoundPath));
                }
            }

            if (CopySoundDescTextBlock != null)
            {
                if (string.IsNullOrWhiteSpace(sound.CopySoundPath) || !File.Exists(sound.CopySoundPath))
                {
                    CopySoundDescTextBlock.Text = loc.GetString("SoundDefaultCopyDesc", "当前音效：Windows 默认提示音效");
                }
                else
                {
                    CopySoundDescTextBlock.Text = string.Format(loc.GetString("SoundCustomDescFormat", "当前自定义音频：{0}"), Path.GetFileName(sound.CopySoundPath));
                }
            }
        }

        private void SoundToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (SoundToggleSwitch != null)
            {
                SoundService.Instance.IsEnabled = SoundToggleSwitch.IsOn;
            }
        }

        private void TestStudyMarkSound_Click(object sender, RoutedEventArgs e)
        {
            SoundService.Instance.TestPlay(SoundService.Instance.StudyMarkSoundPath, true);
        }

        private async void ImportStudyMarkSound_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                picker.FileTypeFilter.Add(".wav");
                picker.FileTypeFilter.Add(".mp3");
                picker.FileTypeFilter.Add(".m4a");
                picker.FileTypeFilter.Add(".wma");
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.MusicLibrary;

                var file = await picker.PickSingleFileAsync();
                if (file != null && !string.IsNullOrWhiteSpace(file.Path))
                {
                    SoundService.Instance.StudyMarkSoundPath = file.Path;
                    UpdateSoundUI();
                    SoundService.Instance.TestPlay(file.Path, true);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.ImportStudyMarkSound_Click");
            }
        }

        private void ResetStudyMarkSound_Click(object sender, RoutedEventArgs e)
        {
            SoundService.Instance.StudyMarkSoundPath = string.Empty;
            UpdateSoundUI();
        }

        private void TestCopySound_Click(object sender, RoutedEventArgs e)
        {
            SoundService.Instance.TestPlay(SoundService.Instance.CopySoundPath, false);
        }

        private async void ImportCopySound_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                picker.FileTypeFilter.Add(".wav");
                picker.FileTypeFilter.Add(".mp3");
                picker.FileTypeFilter.Add(".m4a");
                picker.FileTypeFilter.Add(".wma");
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.MusicLibrary;

                var file = await picker.PickSingleFileAsync();
                if (file != null && !string.IsNullOrWhiteSpace(file.Path))
                {
                    SoundService.Instance.CopySoundPath = file.Path;
                    UpdateSoundUI();
                    SoundService.Instance.TestPlay(file.Path, false);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.ImportCopySound_Click");
            }
        }

        private void ResetCopySound_Click(object sender, RoutedEventArgs e)
        {
            SoundService.Instance.CopySoundPath = string.Empty;
            UpdateSoundUI();
        }

        private async void AboutContactLinkButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var uri = new Uri("mailto:yunotaketo@gmail.com?subject=Tampo%20Feedback");
                bool launched = await Windows.System.Launcher.LaunchUriAsync(uri);
                if (!launched)
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "mailto:yunotaketo@gmail.com",
                        UseShellExecute = true
                    };
                    System.Diagnostics.Process.Start(psi);
                }
            }
            catch
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "mailto:yunotaketo@gmail.com",
                        UseShellExecute = true
                    };
                    System.Diagnostics.Process.Start(psi);
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "SettingsPage.AboutContactLinkButton_Click");
                }
            }
        }
        #endregion

        #region 局域网同步守护服务交互

        private readonly DatabaseService _dbService = App.GetService<DatabaseService>();

        private void OnDatabaseDataChanged()
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                await LoadPairedDevicesAsync();
                await RefreshBackupsListAsync();
            });
        }

        private void OnDeviceMetadataChanged()
        {
            DispatcherQueue.TryEnqueue(async () => await LoadPairedDevicesAsync());
        }

        private void OnSyncServiceStatusChanged(bool isRunning)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateSyncStatusUI(isRunning);
            });
        }

        private async Task UpdateSyncServiceUIAsync()
        {
            bool isRunning = await SyncServiceController.Instance.IsServiceRunningAsync();
            _isUpdatingSyncUI = true;
            try
            {
                UpdateSyncStatusUI(isRunning);
                if (SyncAutostartToggleSwitch != null)
                {
                    SyncAutostartToggleSwitch.IsOn = SyncServiceController.Instance.IsAutostartEnabled();
                }
                if (SyncOnStudyToggleSwitch != null)
                {
                    SyncOnStudyToggleSwitch.IsOn = UserPreferenceService.Instance.GetBool("Sync_AutoSyncOnStudy", true);
                }
            }
            finally
            {
                _isUpdatingSyncUI = false;
            }
        }

        private void UpdateSyncStatusUI(bool isRunning)
        {
            if (SyncServiceToggleSwitch != null && SyncServiceToggleSwitch.IsOn != isRunning)
            {
                bool prevGuard = _isUpdatingSyncUI;
                _isUpdatingSyncUI = true;
                try
                {
                    SyncServiceToggleSwitch.IsOn = isRunning;
                }
                finally
                {
                    _isUpdatingSyncUI = prevGuard;
                }
            }

            if (SyncServiceStatusDot != null)
            {
                SyncServiceStatusDot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    isRunning ? Microsoft.UI.Colors.LimeGreen : Microsoft.UI.Colors.Gray);
            }

            if (SyncServiceStatusText != null)
            {
                SyncServiceStatusText.Text = isRunning
                    ? LocalizationService.Instance.GetString("LanSyncStatusRunning", "运行中 (52080)")
                    : LocalizationService.Instance.GetString("LanSyncStatusStopped", "已停止");
            }
        }

        private async void SyncServiceToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingSyncUI) return;
            if (sender is ToggleSwitch ts)
            {
                try
                {
                    bool target = ts.IsOn;
                    bool current = await SyncServiceController.Instance.IsServiceRunningAsync();
                    if (target && !current)
                    {
                        await SyncServiceController.Instance.StartServiceAsync();
                    }
                    else if (!target && current)
                    {
                        await SyncServiceController.Instance.StopServiceAsync();
                    }
                    await UpdateSyncServiceUIAsync();
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "SettingsPage.SyncServiceToggleSwitch_Toggled");
                }
            }
        }

        private void SyncAutostartToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingSyncUI) return;
            if (sender is ToggleSwitch ts)
            {
                SyncServiceController.Instance.SetAutostart(ts.IsOn);
            }
        }

        private void SyncOnStudyToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingSyncUI) return;
            if (sender is ToggleSwitch ts)
            {
                DatabaseService.IsAutoSyncOnStudyEnabled = ts.IsOn;
                UserPreferenceService.Instance.SetBool("Sync_AutoSyncOnStudy", ts.IsOn);
            }
        }

        private async void GeneratePairingCode_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 配对码仅用于首次换取长期令牌，短时有效。
                string code = await _dbService.CreatePairingCodeAsync();
                if (code.Length == 6)
                {
                    PairingCodeTextBlock.Text = $"{code.Substring(0, 3)} {code.Substring(3)}";
                }
                else
                {
                    PairingCodeTextBlock.Text = code;
                }
                PairingCodeTextBlock.Opacity = 1.0;
                PairingCodeDisplayPanel.Visibility = Visibility.Visible;

                // 显示电脑本机当前活动局域网 IP
                var endpoints = LanSyncService.GetNetworkEndpoints();
                string primaryIp = endpoints.FirstOrDefault(ep => !ep.IpAddress.StartsWith("127."))?.IpAddress ?? "127.0.0.1";
                if (PairingServerEndpointTextBlock != null)
                {
                    PairingServerEndpointTextBlock.Text = string.Format(LocalizationService.Instance.GetString("PairingServerEndpointFormat", "本机服务地址: {0}:52080"), primaryIp);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.GeneratePairingCode_Click");
            }
        }

        private void CopyPairingCode_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string text = PairingCodeTextBlock?.Text?.Replace(" ", string.Empty) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(text) && text != "------")
                {
                    ClipboardHelper.CopyText(text);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.CopyPairingCode_Click");
            }
        }

        private async void RefreshDevices_Click(object sender, RoutedEventArgs e)
        {
            await LoadPairedDevicesAsync();
        }

        private async Task LoadPairedDevicesAsync()
        {
            if (Interlocked.Exchange(ref _isLoadingPairedDevices, 1) != 0) return;
            try
            {
                var devices = await _dbService.GetPairedDevicesAsync();
                try
                {
                    var liveDevices = await SyncServiceController.Instance.GetConnectedDevicesStatusAsync();
                    var liveMap = liveDevices.ToDictionary(d => d.Id, d => d);
                    foreach (var d in devices)
                    {
                        if (liveMap.TryGetValue(d.Id, out var live))
                        {
                            d.IsOnline = live.IsOnline;
                            if (!string.IsNullOrWhiteSpace(live.ClientIp)) d.ClientIp = live.ClientIp;
                            if (!string.IsNullOrWhiteSpace(live.DeviceModel)) d.DeviceModel = live.DeviceModel;
                        }
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "SettingsPage.LoadPairedDevicesAsync.LiveStatus");
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (devices != null && devices.Count > 0)
                    {
                        if (NoDevicesPanel != null) NoDevicesPanel.Visibility = Visibility.Collapsed;
                        if (PairedDevicesListView != null)
                        {
                            PairedDevicesListView.Visibility = Visibility.Visible;
                            PairedDevicesListView.ItemsSource = null;
                            PairedDevicesListView.ItemsSource = devices;
                        }
                    }
                    else
                    {
                        if (NoDevicesPanel != null) NoDevicesPanel.Visibility = Visibility.Visible;
                        if (PairedDevicesListView != null)
                        {
                            PairedDevicesListView.Visibility = Visibility.Collapsed;
                            PairedDevicesListView.ItemsSource = null;
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.LoadPairedDevicesAsync");
            }
            finally
            {
                Interlocked.Exchange(ref _isLoadingPairedDevices, 0);
            }
        }

        private async void PullFromSpecificDevice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string deviceId)
            {
                btn.IsEnabled = false;
                try
                {
                    var loc = LocalizationService.Instance;
                    bool isRunning = await SyncServiceController.Instance.IsServiceRunningAsync();
                    if (!isRunning)
                    {
                        var tip = new ContentDialog
                        {
                            Title = loc.GetString("SyncServiceNotRunningTitle", "局域网同步服务未启动"),
                            Content = DialogHelper.CreateTextBlockContent(loc.GetString("SyncServiceNotRunningMsg", "局域网同步服务当前未运行，请先在上方开启【局域网同步守护服务】后再执行拉取。")),
                            CloseButtonText = loc.GetString("ButtonClose", "关闭"),
                            XamlRoot = this.XamlRoot,
                            RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                        };
                        MainWindow.RegisterActiveDialog(tip);
                        await tip.ShowAsync();
                        MainWindow.UnregisterActiveDialog(tip);
                        return;
                    }

                    var devices = await _dbService.GetPairedDevicesAsync();
                    var targetDevice = devices.FirstOrDefault(d => d.Id == deviceId);
                    string devName = targetDevice?.DisplayTitle ?? targetDevice?.DeviceName ?? "Mobile";

                    // 1. 先生成独立安全快照 (pre_pull)
                    await _dbService.CreatePrePullBackupAsync(devName);
                    await RefreshBackupsListAsync();

                    // 2. 发起定向拉取指令
                    var (success, notified, msg) = await SyncServiceController.Instance.RequestMobilePushAsync(deviceId);

                    string displayMsg = success
                        ? (notified > 0
                            ? string.Format(loc.GetString("PullTargetSentMsg", "已成功向设备【{0}】发送全量推送指令。\n手机端将在数秒内将最新全量词库及复习日志推回电脑并安全合并。"), devName)
                            : string.Format(loc.GetString("PullTargetOfflineMsg", "设备【{0}】当前未与电脑建立实时连接。\n请在手机上打开 Tampo 并保持在同一 WiFi 局域网下，然后重试。"), devName))
                        : string.Format(loc.GetString("PullRequestFailedMsg", "发送拉取指令失败：{0}"), msg);

                    var resultDialog = new ContentDialog
                    {
                        Title = success ? loc.GetString("PullRequestSuccessTitle", "已发送拉取请求") : loc.GetString("PullRequestFailedTitle", "拉取请求未完成"),
                        Content = DialogHelper.CreateTextBlockContent(displayMsg),
                        CloseButtonText = loc.GetString("ButtonClose", "关闭"),
                        XamlRoot = this.XamlRoot,
                        RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                    };
                    MainWindow.RegisterActiveDialog(resultDialog);
                    await resultDialog.ShowAsync();
                    MainWindow.UnregisterActiveDialog(resultDialog);
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "SettingsPage.PullFromSpecificDevice_Click");
                }
                finally
                {
                    btn.IsEnabled = true;
                }
            }
        }

        private async void EditDeviceAlias_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string deviceId)
            {
                try
                {
                    var loc = LocalizationService.Instance;
                    var devices = await _dbService.GetPairedDevicesAsync();
                    var targetDevice = devices.FirstOrDefault(d => d.Id == deviceId);
                    if (targetDevice == null) return;

                    var inputBox = new TextBox
                    {
                        Text = targetDevice.CustomAlias ?? targetDevice.DeviceName,
                        PlaceholderText = loc.GetString("DeviceAliasPlaceholder", "例如：我的主力机、小米 13..."),
                        MaxLength = 30
                    };

                    var dialog = new ContentDialog
                    {
                        Title = loc.GetString("EditDeviceAliasTitle", "设置设备备注名称"),
                        Content = inputBox,
                        PrimaryButtonText = loc.GetString("ButtonSave", "保存"),
                        CloseButtonText = loc.GetString("ButtonCancel", "取消"),
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = this.XamlRoot,
                        RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                    };

                    MainWindow.RegisterActiveDialog(dialog);
                    var res = await dialog.ShowAsync();
                    MainWindow.UnregisterActiveDialog(dialog);

                    if (res == ContentDialogResult.Primary)
                    {
                        string newAlias = inputBox.Text?.Trim() ?? string.Empty;
                        await _dbService.UpdateDeviceCustomAliasAsync(deviceId, newAlias);
                        await LoadPairedDevicesAsync();
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "SettingsPage.EditDeviceAlias_Click");
                }
            }
        }

        private async void UnbindDevice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string deviceId)
            {
                try
                {
                    var loc = LocalizationService.Instance;
                    var confirmDialog = new ContentDialog
                    {
                        Title = loc.GetString("UnbindDialogTitle", "确认解除设备绑定？"),
                        Content = DialogHelper.CreateTextBlockContent(loc.GetString("UnbindDialogContent", "解除绑定后，该手机设备将无法再同步数据，后续同步请求将返回 401 鉴权失败。\n\n是否确认解除绑定？")),
                        PrimaryButtonText = loc.GetString("ButtonUnbind", "解除绑定"),
                        CloseButtonText = loc.GetString("ButtonCancel", "取消"),
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = this.XamlRoot,
                        RequestedTheme = Converters.ThemeHelper.GetActualTheme()
                    };

                    MainWindow.RegisterActiveDialog(confirmDialog);
                    var res = await confirmDialog.ShowAsync();
                    MainWindow.UnregisterActiveDialog(confirmDialog);

                    if (res == ContentDialogResult.Primary)
                    {
                        await _dbService.DeletePairedDeviceAsync(deviceId);
                        await LoadPairedDevicesAsync();
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "SettingsPage.UnbindDevice_Click");
                }
            }
        }

        #endregion

        #region 应用自动更新

        private void OnAppUpdateStateChanged(Models.UpdateStateSnapshot snapshot)
        {
            DispatcherQueue.TryEnqueue(() => UpdateAppUpdateUI(snapshot));
        }

        private void UpdateAppUpdateUI(Models.UpdateStateSnapshot snapshot)
        {
            if (UpdateCurrentVersionTextBlock == null) return;
            var loc = LocalizationService.Instance;
            var updateService = App.GetService<AppUpdateService>();

            UpdateCurrentVersionTextBlock.Text = $"v{snapshot.CurrentVersion}";
            if (UpdateModeBadgeTextBlock != null)
                UpdateModeBadgeTextBlock.Text = UpdateDialogHelper.GetModeLabel(snapshot.Mode, loc);

            bool checking = snapshot.Phase == Models.UpdatePhase.Checking;
            if (CheckUpdateButton != null) CheckUpdateButton.IsEnabled = !snapshot.IsBusy;
            if (CheckUpdateIcon != null) CheckUpdateIcon.Visibility = checking ? Visibility.Collapsed : Visibility.Visible;
            if (CheckUpdateSpinner != null)
            {
                CheckUpdateSpinner.IsActive = checking;
                CheckUpdateSpinner.Visibility = checking ? Visibility.Visible : Visibility.Collapsed;
            }

            bool hasUpdate = snapshot.Update != null;
            if (ViewUpdateButton != null)
                ViewUpdateButton.Visibility = hasUpdate ? Visibility.Visible : Visibility.Collapsed;

            if (UpdateStatusTextBlock != null)
            {
                if (checking)
                    UpdateStatusTextBlock.Text = loc.GetString("UpdateStatusChecking", "正在检查更新...");
                else if (snapshot.Phase == Models.UpdatePhase.Error && !string.IsNullOrWhiteSpace(snapshot.Error))
                    UpdateStatusTextBlock.Text = snapshot.Error;
                else if (hasUpdate && snapshot.Update != null)
                    UpdateStatusTextBlock.Text = string.Format(loc.GetString("UpdateStatusAvailableFormat", "发现新版本 v{0}"), snapshot.Update.LatestVersion);
                else if (snapshot.Phase == Models.UpdatePhase.UpToDate)
                    UpdateStatusTextBlock.Text = loc.GetString("UpdateStatusUpToDate", "当前已是最新版本");
                else if (!string.IsNullOrWhiteSpace(snapshot.LastFailedInstallLog))
                    UpdateStatusTextBlock.Text = $"上次更新未完成：{snapshot.LastFailedInstallLog}";
                else
                    UpdateStatusTextBlock.Text = "GitHub Releases";
            }

            if (AutoCheckUpdatesToggleSwitch != null)
            {
                _isUpdatingUpdateToggleUI = true;
                try
                {
                    AutoCheckUpdatesToggleSwitch.IsOn = updateService.AutoCheckEnabled;
                }
                finally
                {
                    _isUpdatingUpdateToggleUI = false;
                }
            }
        }

        private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var updateService = App.GetService<AppUpdateService>();
                var snap = await updateService.CheckForUpdatesAsync(silent: false);
                if (snap.Update != null && App.MainWindowInstance != null)
                {
                    await App.MainWindowInstance.OpenUpdateDialogAsync();
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.CheckUpdateButton_Click");
            }
        }

        private async void ViewUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.MainWindowInstance != null)
            {
                await App.MainWindowInstance.OpenUpdateDialogAsync();
            }
        }

        private void AutoCheckUpdatesToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUpdateToggleUI || AutoCheckUpdatesToggleSwitch == null) return;
            try
            {
                App.GetService<AppUpdateService>().AutoCheckEnabled = AutoCheckUpdatesToggleSwitch.IsOn;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SettingsPage.AutoCheckUpdatesToggleSwitch_Toggled");
            }
        }

        #endregion
    }

    public class BackupSnapshotItem
    {
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string FormattedTime { get; set; } = string.Empty;
        public string FormattedSize { get; set; } = string.Empty;
        public string BadgeText { get; set; } = string.Empty;
        public DateTime CreationTime { get; set; }
        public string ActionRestoreText { get; set; } = string.Empty;
        public string ActionDeleteText { get; set; } = string.Empty;
    }
}
