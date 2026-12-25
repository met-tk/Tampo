using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NihongoVocab.Services
{
    /// <summary>
    /// 统一弹窗与排版辅助类：彻底规范化换行符号，确保所有提示弹窗文本折行与排版工整美观
    /// </summary>
    public static class DialogHelper
    {
        /// <summary>
        /// 创建支持多行自动折行、识别真实与转义换行符的弹窗内容控件
        /// </summary>
        public static TextBlock CreateTextBlockContent(string rawText, double fontSize = 13, double lineHeight = 22)
        {
            if (string.IsNullOrEmpty(rawText))
            {
                return new TextBlock { Text = string.Empty };
            }

            // 深度清洗各类转义换行符号
            string clean = rawText
                .Replace("\\r\\n", "\n")
                .Replace("\\n", "\n")
                .Replace("\r\n", "\n");

            return new TextBlock
            {
                Text = clean,
                TextWrapping = TextWrapping.Wrap,
                FontSize = fontSize,
                LineHeight = lineHeight
            };
        }

        private static readonly Windows.Foundation.TypedEventHandler<ContentDialog, ContentDialogOpenedEventArgs> _dialogOpenedHandler = (s, e) =>
        {
            ApplyResponsiveSizing(s, s.XamlRoot);
            ApplySmokeLayer(s);
            s.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                ApplyResponsiveSizing(s, s.XamlRoot);
                ApplySmokeLayer(s);
            });
        };
        private static readonly RoutedEventHandler _dialogLoadedHandler = (s, e) =>
        {
            if (s is ContentDialog cd)
            {
                ApplyResponsiveSizing(cd, cd.XamlRoot);
                ApplySmokeLayer(cd);
                cd.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    ApplyResponsiveSizing(cd, cd.XamlRoot);
                    ApplySmokeLayer(cd);
                });
            }
        };
        private static readonly Windows.Foundation.TypedEventHandler<FrameworkElement, object> _dialogThemeChangedHandler = (s, e) =>
        {
            if (s is ContentDialog cd) ApplySmokeLayer(cd);
        };
        private static readonly Windows.Foundation.TypedEventHandler<ContentDialog, ContentDialogClosedEventArgs> _dialogClosedHandler = (s, e) =>
        {
            if (s is ContentDialog cd)
            {
                cd.Loaded -= _dialogLoadedHandler;
                cd.Opened -= _dialogOpenedHandler;
                cd.ActualThemeChanged -= _dialogThemeChangedHandler;
                cd.Closed -= _dialogClosedHandler;
            }
        };

        /// <summary>
        /// 统一为所有 ContentDialog 注入当前运行时的深浅主题，确保暗黑模式下彻底消除白底并正常反色
        /// </summary>
        public static ContentDialog ApplyTheme(ContentDialog dialog, XamlRoot? xamlRoot = null)
        {
            if (dialog == null) return dialog!;
            try
            {
                if (xamlRoot != null)
                {
                    dialog.XamlRoot = xamlRoot;
                }
                var targetTheme = Converters.ThemeHelper.GetActualTheme();
                dialog.RequestedTheme = targetTheme;
                if (dialog.Content is FrameworkElement fe)
                {
                    fe.RequestedTheme = targetTheme;
                }

                // 挂载生命周期与主题变动事件，确保弹窗呈现及主题切换时精准覆写底层 SmokeLayerBackground
                dialog.Loaded -= _dialogLoadedHandler;
                dialog.Loaded += _dialogLoadedHandler;
                dialog.Opened -= _dialogOpenedHandler;
                dialog.Opened += _dialogOpenedHandler;
                dialog.ActualThemeChanged -= _dialogThemeChangedHandler;
                dialog.ActualThemeChanged += _dialogThemeChangedHandler;
                dialog.Closed -= _dialogClosedHandler;
                dialog.Closed += _dialogClosedHandler;

                // 立即执行一次响应式尺寸约束与遮罩画刷设置
                ApplyResponsiveSizing(dialog, dialog.XamlRoot);
                ApplySmokeLayer(dialog);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DialogHelper.ApplyTheme");
            }
            return dialog;
        }

        /// <summary>
        /// 按宿主 XamlRoot 实际尺寸动态约束 ContentDialog 最大/最小宽高，避免窄窗下二级弹窗超宽被截断
        /// </summary>
        public static void ApplyResponsiveSizing(ContentDialog dialog, XamlRoot? xamlRoot = null)
        {
            if (dialog == null) return;
            try
            {
                var root = xamlRoot ?? dialog.XamlRoot;
                if (root == null || root.Size.Width <= 0 || root.Size.Height <= 0) return;

                double maxWidth = Math.Max(240d, Math.Floor(root.Size.Width - 24d));
                double maxHeight = Math.Max(220d, Math.Floor(root.Size.Height - 24d));
                double minWidth = Math.Min(320d, maxWidth);

                dialog.Resources["ContentDialogMinWidth"] = minWidth;
                dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
                dialog.Resources["ContentDialogMaxHeight"] = maxHeight;
                if (maxWidth < 380d)
                {
                    dialog.Resources["ContentDialogPadding"] = new Thickness(16);
                }

                dialog.MaxWidth = maxWidth;
                dialog.MaxHeight = maxHeight;

                ApplyResponsiveSizingToVisualTree(dialog, minWidth, maxWidth, maxHeight);
                var popups = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root);
                if (popups != null)
                {
                    foreach (var popup in popups)
                    {
                        if (popup?.Child != null)
                        {
                            ApplyResponsiveSizingToVisualTree(popup.Child, minWidth, maxWidth, maxHeight);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DialogHelper.ApplyResponsiveSizing");
            }
        }

        private static void ApplyResponsiveSizingToVisualTree(DependencyObject parent, double minWidth, double maxWidth, double maxHeight)
        {
            if (parent == null) return;
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is FrameworkElement fe && (fe.Name == "BackgroundElement" || fe.Name == "DialogSpace"))
                {
                    fe.MaxWidth = maxWidth;
                    fe.MaxHeight = maxHeight;
                    if (fe.MinWidth > minWidth)
                    {
                        fe.MinWidth = minWidth;
                    }
                }
                ApplyResponsiveSizingToVisualTree(child, minWidth, maxWidth, maxHeight);
            }
        }

        /// <summary>
        /// 针对暗色与浅色模式，动态覆写 ContentDialog 内部及宿主 Popup 的 SmokeLayerBackground 遮罩画刷，彻底清除白雾滤镜
        /// </summary>
        public static void ApplySmokeLayer(ContentDialog dialog)
        {
            if (dialog == null) return;
            try
            {
                var targetTheme = Converters.ThemeHelper.GetActualTheme();
                bool isDark = targetTheme == ElementTheme.Dark;
                dialog.RequestedTheme = targetTheme;

                // 暗黑模式下：使用深邃半透明暗色画刷（#B3000000，约 70% 透明度纯黑），令背景优雅沉降、消除白雾滤镜；
                // 浅色模式下：使用轻量半透明暗色画刷（#59000000，约 35% 透明度纯黑）。
                var smokeColor = isDark ? Windows.UI.Color.FromArgb(179, 0, 0, 0) : Windows.UI.Color.FromArgb(89, 0, 0, 0);
                var smokeBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(smokeColor);

                // 1. 设置 dialog 本身资源作为静态层备援（全覆盖所有可能被 WinUI 3 引用的遮罩画刷键名）
                dialog.Resources["ContentDialogSmokeFill"] = smokeBrush;
                dialog.Resources["SmokeFillColorDefaultBrush"] = smokeBrush;
                dialog.Resources["SmokeFillColorDefault"] = smokeColor;
                dialog.Resources["SystemControlPageBackgroundBaseMediumBrush"] = smokeBrush;
                dialog.Resources["ContentDialogDimmingThemeBrush"] = smokeBrush;
                dialog.Resources["SystemControlPageBackgroundMediumAltMediumBrush"] = smokeBrush;

                // 2. 深入 dialog 自身模板视觉树查找并覆写 SmokeLayerBackground
                ApplySmokeToVisualTree(dialog, smokeBrush);

                // 3. 深入当前 XamlRoot 下所有激活的 Popup 查找并同步赋权深色主题与覆写遮罩
                if (dialog.XamlRoot != null)
                {
                    try
                    {
                        var popups = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(dialog.XamlRoot);
                        if (popups != null)
                        {
                            foreach (var popup in popups)
                            {
                                if (popup != null)
                                {
                                    popup.RequestedTheme = targetTheme;
                                    ApplySmokeToVisualTree(popup, smokeBrush);
                                    if (popup.Child != null)
                                    {
                                        if (popup.Child is FrameworkElement childFe)
                                        {
                                            childFe.RequestedTheme = targetTheme;
                                        }
                                        ApplySmokeToVisualTree(popup.Child, smokeBrush);
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DialogHelper.ApplySmokeLayer");
            }
        }

        private static void ApplySmokeToVisualTree(DependencyObject parent, Microsoft.UI.Xaml.Media.Brush smokeBrush)
        {
            if (parent == null) return;
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is FrameworkElement fe)
                {
                    if (fe.Name == "SmokeLayerBackground")
                    {
                        if (fe is Microsoft.UI.Xaml.Shapes.Shape shape)
                        {
                            shape.Fill = smokeBrush;
                            shape.Opacity = 1.0;
                        }
                        else if (fe is Border border)
                        {
                            border.Background = smokeBrush;
                        }
                        else if (fe is Panel panel)
                        {
                            panel.Background = smokeBrush;
                        }
                    }
                    else if (fe.Name == "LayoutRoot" && fe is Panel layoutPanel)
                    {
                        // 确保 LayoutRoot 没有多余的发白背景干扰
                        if (layoutPanel.Background != null && layoutPanel.Background != smokeBrush)
                        {
                            layoutPanel.Background = null;
                        }
                    }
                }
                ApplySmokeToVisualTree(child, smokeBrush);
            }
        }
    }
}
