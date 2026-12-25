using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NihongoVocab.Models;

namespace NihongoVocab.Services
{
    /// <summary>
    /// 响应式应用更新对话框构建器（严格零 emoji、纯图标操作按钮、实时进度订阅与释放）。
    /// </summary>
    public static class UpdateDialogHelper
    {
        public static async Task ShowUpdateDialogAsync(AppUpdateService service, XamlRoot xamlRoot, DispatcherQueue dispatcher)
        {
            if (service == null || xamlRoot == null) return;
            var initial = service.CurrentState;
            var info = initial.Update;
            if (info == null) return;

            var loc = LocalizationService.Instance;
            var root = new StackPanel { Spacing = 14, MinWidth = 280, MaxWidth = 460 };

            // 顶部标题栏：图标 + 版本跃迁 + 模式徽章 + 体积 + 纯图标关闭按钮
            var headerGrid = new Grid { ColumnSpacing = 10 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var headIcon = new FontIcon
            {
                Glyph = "\uE896",
                FontSize = 20,
                VerticalAlignment = VerticalAlignment.Center
            };
            headIcon.Foreground = Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var accentRes)
                && accentRes is Brush accentBrush ? accentBrush : new SolidColorBrush(Colors.DodgerBlue);
            Grid.SetColumn(headIcon, 0);
            headerGrid.Children.Add(headIcon);

            var titleStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var titleText = new TextBlock
            {
                Text = loc.GetString("UpdateDialogTitle", "发现新版本"),
                FontSize = 16,
                FontWeight = FontWeights.SemiBold
            };
            var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var versionText = new TextBlock
            {
                Text = $"v{info.CurrentVersion} -> v{info.LatestVersion}",
                FontSize = 12,
                Opacity = 0.78
            };
            var modeBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Background = Application.Current.Resources.TryGetValue("LayerFillColorDefaultBrush", out var layerRes)
                    && layerRes is Brush layerBrush ? layerBrush : new SolidColorBrush(Colors.Transparent),
                Child = new TextBlock
                {
                    Text = GetModeLabel(info.Mode, loc),
                    FontSize = 11,
                    Opacity = 0.85
                }
            };
            metaRow.Children.Add(versionText);
            metaRow.Children.Add(modeBadge);
            if (info.AssetSize > 0)
            {
                metaRow.Children.Add(new TextBlock
                {
                    Text = AppUpdateService.FormatBytes(info.AssetSize),
                    FontSize = 12,
                    Opacity = 0.65
                });
            }
            titleStack.Children.Add(titleText);
            titleStack.Children.Add(metaRow);
            Grid.SetColumn(titleStack, 1);
            headerGrid.Children.Add(titleStack);

            var closeButton = CreateIconButton("\uE711", loc.GetString("ButtonClose", "关闭"), subtle: true);
            Grid.SetColumn(closeButton, 2);
            headerGrid.Children.Add(closeButton);
            root.Children.Add(headerGrid);

            // 更新说明区（纯文本，可滚动）
            string notesText = string.IsNullOrWhiteSpace(info.Notes)
                ? string.Format(loc.GetString("UpdateDefaultNotesFormat", "GitHub 已发布 Tampo v{0}。"), info.LatestVersion)
                : info.Notes;
            var notesBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Background = Application.Current.Resources.TryGetValue("LayerFillColorDefaultBrush", out var notesBgRes)
                    && notesBgRes is Brush notesBgBrush ? notesBgBrush : new SolidColorBrush(Colors.Transparent),
                Child = new ScrollViewer
                {
                    MaxHeight = 200,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock
                    {
                        Text = notesText,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 12.5,
                        LineHeight = 20,
                        Opacity = 0.9,
                        IsTextSelectionEnabled = true
                    }
                }
            };
            root.Children.Add(notesBorder);

            // 提示文字
            var hintText = new TextBlock
            {
                Text = info.CanAutoUpdate
                    ? loc.GetString("UpdateAutoHint", "下载并校验后，Tampo 会自动重启并完成更新。")
                    : initial.Mode == AppInstallMode.Dev
                        ? loc.GetString("UpdateDevHint", "当前为开发运行模式，请前往 GitHub 发布页手动获取更新包。")
                        : loc.GetString("UpdateManualHint", "当前版本信息来自镜像兜底通道，为保障安全请前往 GitHub 发布页手动下载更新。"),
                FontSize = 11.5,
                Opacity = 0.62,
                TextWrapping = TextWrapping.Wrap
            };
            root.Children.Add(hintText);

            // 进度区
            var progressPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
            var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 6 };
            var progressText = new TextBlock { FontSize = 11.5, Opacity = 0.78, TextWrapping = TextWrapping.Wrap };
            progressPanel.Children.Add(progressBar);
            progressPanel.Children.Add(progressText);
            root.Children.Add(progressPanel);

            // 错误区
            var errorBorder = new Border
            {
                Visibility = Visibility.Collapsed,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                BorderThickness = new Thickness(1),
                BorderBrush = Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var critRes)
                    && critRes is Brush critBrush ? critBrush : new SolidColorBrush(Colors.IndianRed)
            };
            var errorText = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = errorBorder.BorderBrush
            };
            errorBorder.Child = errorText;
            root.Children.Add(errorBorder);

            // 底部纯图标操作栏
            var actionGrid = new Grid();
            actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var openReleaseBtn = CreateIconButton("\uE8A7", loc.GetString("TooltipOpenReleasePage", "在浏览器查看发布页"), subtle: true);
            var ignoreBtn = CreateIconButton("\uED1A", loc.GetString("TooltipIgnoreVersion", "忽略此版本"), subtle: true);
            leftActions.Children.Add(openReleaseBtn);
            leftActions.Children.Add(ignoreBtn);
            Grid.SetColumn(leftActions, 0);
            actionGrid.Children.Add(leftActions);

            var rightActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var cancelDownloadBtn = CreateIconButton("\uE711", loc.GetString("TooltipCancelDownload", "取消下载"), subtle: false);
            cancelDownloadBtn.Visibility = Visibility.Collapsed;
            var primaryActionBtn = CreateIconButton(
                info.CanAutoUpdate ? "\uE896" : "\uE8A7",
                info.CanAutoUpdate
                    ? loc.GetString("TooltipStartUpdate", "立即更新")
                    : loc.GetString("TooltipOpenReleasePage", "在浏览器查看发布页"),
                subtle: false,
                accent: true);
            rightActions.Children.Add(cancelDownloadBtn);
            rightActions.Children.Add(primaryActionBtn);
            Grid.SetColumn(rightActions, 1);
            actionGrid.Children.Add(rightActions);
            root.Children.Add(actionGrid);

            var dialog = new ContentDialog
            {
                Content = root,
                XamlRoot = xamlRoot
            };
            DialogHelper.ApplyTheme(dialog, xamlRoot);

            bool dialogIsBusy = false;
            void UpdateVisualState(UpdateStateSnapshot snap)
            {
                dialogIsBusy = snap.IsBusy;
                bool applying = snap.Phase is UpdatePhase.Verifying or UpdatePhase.Installing;
                headIcon.Glyph = applying ? "\uE72C" : "\uE896";
                closeButton.IsEnabled = !dialogIsBusy;
                ignoreBtn.IsEnabled = !dialogIsBusy;
                hintText.Visibility = dialogIsBusy ? Visibility.Collapsed : Visibility.Visible;
                progressPanel.Visibility = dialogIsBusy ? Visibility.Visible : Visibility.Collapsed;

                if (snap.Phase == UpdatePhase.Downloading)
                {
                    progressBar.IsIndeterminate = !snap.Percent.HasValue;
                    if (snap.Percent.HasValue) progressBar.Value = snap.Percent.Value;
                    string pct = snap.Percent.HasValue ? $" {snap.Percent.Value}%" : string.Empty;
                    string sizeInfo = snap.TotalBytes > 0
                        ? $"{AppUpdateService.FormatBytes(snap.ReceivedBytes)} / {AppUpdateService.FormatBytes(snap.TotalBytes)}"
                        : AppUpdateService.FormatBytes(snap.ReceivedBytes);
                    string speedInfo = snap.SpeedBytesPerSec > 0
                        ? $" ({AppUpdateService.FormatBytes(snap.SpeedBytesPerSec)}/s)"
                        : string.Empty;
                    progressText.Text = $"{loc.GetString("UpdateDownloadingLabel", "正在下载更新包")}{pct} · {sizeInfo}{speedInfo}";
                }
                else if (snap.Phase == UpdatePhase.Verifying)
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = 100;
                    progressText.Text = loc.GetString("UpdateVerifyingLabel", "正在校验 SHA-256 完整性...");
                }
                else if (snap.Phase == UpdatePhase.Installing)
                {
                    progressBar.IsIndeterminate = true;
                    progressText.Text = loc.GetString("UpdateInstallingLabel", "正在交接静默安装并准备重启...");
                }

                bool hasErr = snap.Phase == UpdatePhase.Error && !string.IsNullOrWhiteSpace(snap.Error);
                errorBorder.Visibility = hasErr ? Visibility.Visible : Visibility.Collapsed;
                errorText.Text = hasErr ? snap.Error : string.Empty;

                if (snap.Phase == UpdatePhase.Downloading)
                {
                    cancelDownloadBtn.Visibility = Visibility.Visible;
                    cancelDownloadBtn.IsEnabled = true;
                    primaryActionBtn.Visibility = Visibility.Collapsed;
                }
                else if (snap.Phase is UpdatePhase.Verifying or UpdatePhase.Installing or UpdatePhase.Checking)
                {
                    cancelDownloadBtn.Visibility = Visibility.Collapsed;
                    primaryActionBtn.Visibility = Visibility.Visible;
                    primaryActionBtn.IsEnabled = false;
                }
                else
                {
                    cancelDownloadBtn.Visibility = Visibility.Collapsed;
                    primaryActionBtn.Visibility = Visibility.Visible;
                    primaryActionBtn.IsEnabled = true;
                    bool canAuto = snap.Update?.CanAutoUpdate ?? info.CanAutoUpdate;
                    string tip = canAuto
                        ? (hasErr ? loc.GetString("TooltipRetryUpdate", "重试更新") : loc.GetString("TooltipStartUpdate", "立即更新"))
                        : loc.GetString("TooltipOpenReleasePage", "在浏览器查看发布页");
                    ToolTipService.SetToolTip(primaryActionBtn, tip);
                    AutomationProperties.SetName(primaryActionBtn, tip);
                    if (primaryActionBtn.Content is FontIcon fi)
                        fi.Glyph = canAuto ? "\uE896" : "\uE8A7";
                }
            }

            void OnStateChanged(UpdateStateSnapshot snap)
            {
                dispatcher.TryEnqueue(() => UpdateVisualState(snap));
            }

            dialog.Closing += (s, args) =>
            {
                if (dialogIsBusy) args.Cancel = true;
            };

            closeButton.Click += (s, e) =>
            {
                if (!dialogIsBusy) dialog.Hide();
            };

            openReleaseBtn.Click += (s, e) =>
            {
                OpenValidatedReleaseUrl(service.CurrentState.Update?.ReleaseUrl ?? info.ReleaseUrl);
            };

            ignoreBtn.Click += (s, e) =>
            {
                if (dialogIsBusy) return;
                service.IgnoreVersion(info.LatestVersion);
                dialog.Hide();
            };

            cancelDownloadBtn.Click += async (s, e) =>
            {
                cancelDownloadBtn.IsEnabled = false;
                await service.CancelUpdateAsync();
            };

            primaryActionBtn.Click += async (s, e) =>
            {
                bool canAuto = service.CurrentState.Update?.CanAutoUpdate ?? info.CanAutoUpdate;
                if (!canAuto)
                {
                    OpenValidatedReleaseUrl(service.CurrentState.Update?.ReleaseUrl ?? info.ReleaseUrl);
                    return;
                }
                await service.StartUpdateAsync();
            };

            UpdateVisualState(initial);
            service.StateChanged += OnStateChanged;
            MainWindow.RegisterActiveDialog(dialog);
            try
            {
                await dialog.ShowAsync();
            }
            finally
            {
                service.StateChanged -= OnStateChanged;
                MainWindow.UnregisterActiveDialog(dialog);
            }
        }

        public static string GetModeLabel(AppInstallMode mode, LocalizationService loc) => mode switch
        {
            AppInstallMode.Installed => loc.GetString("UpdateModeInstalled", "安装版"),
            AppInstallMode.Portable => loc.GetString("UpdateModePortable", "便携版"),
            _ => loc.GetString("UpdateModeDev", "开发版")
        };

        public static void OpenValidatedReleaseUrl(string? rawUrl)
        {
            try
            {
                string safeUrl = AppUpdateService.ValidateTrustedReleasePageUrl(rawUrl);
                Process.Start(new ProcessStartInfo
                {
                    FileName = safeUrl,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "UpdateDialogHelper.OpenValidatedReleaseUrl");
            }
        }

        private static Button CreateIconButton(string glyph, string label, bool subtle, bool accent = false)
        {
            var btn = new Button
            {
                Width = 34,
                Height = 32,
                Padding = new Thickness(0),
                Content = new FontIcon { Glyph = glyph, FontSize = 14 }
            };
            if (accent && Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accStyle) && accStyle is Style s1)
            {
                btn.Style = s1;
            }
            else if (subtle && Application.Current.Resources.TryGetValue("SubtleButtonStyle", out var subStyle) && subStyle is Style s2)
            {
                btn.Style = s2;
            }
            ToolTipService.SetToolTip(btn, label);
            AutomationProperties.SetName(btn, label);
            return btn;
        }
    }
}
