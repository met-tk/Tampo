using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using NihongoVocab.Converters;
using NihongoVocab.Services;
using NihongoVocab.ViewModels;

namespace NihongoVocab.Views
{
    public sealed partial class ActivityCalendarPage : Page
    {
        public ActivityCalendarViewModel ViewModel { get; }
        private readonly DataRefreshGate _dataRefreshGate = new(
            () => DatabaseService.DataRevision, getPeriod: () => FsrsEngine.GetLogicalToday().Ticks);

        public ActivityCalendarPage()
        {
            ViewModel = App.GetService<ActivityCalendarViewModel>();
            this.InitializeComponent();
            this.DataContext = ViewModel;
            this.NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
            RestorePreferences();

            RootLayoutGrid.PointerPressed += Page_PointerPressed;
            MenuSelectYearViewItem.Click += MenuSelectYearView_Click;
            MenuSelectMonthViewItem.Click += MenuSelectMonthView_Click;
            PrevPeriodButton.Click += Prev_Click;
            TodayButton.Click += Today_Click;
            NextPeriodButton.Click += Next_Click;
            YearRepeater.PointerPressed += YearRepeater_PointerPressed;
            BackToYearViewButton.Click += BackToYearView_Click;

            this.Loaded += (s, e) =>
            {
                LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
                LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
                UpdateLocalizedStrings();
                ViewModel.RefreshThemeBrushes();
            };
            this.Unloaded += (s, e) =>
            {
                LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            };
            this.ActualThemeChanged += (s, e) =>
            {
                ViewModel.RefreshThemeBrushes();
            };
            UpdateLocalizedStrings();
        }

        private void OnLanguageChanged(object? sender, EventArgs e)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateLocalizedStrings();
                UpdateViewModeUI();
            });
        }

        private void UpdateLocalizedStrings()
        {
            var loc = LocalizationService.Instance;

            UpdateTodayButtonText();

            if (PrevPeriodButton != null) ToolTipService.SetToolTip(PrevPeriodButton, loc.GetString("ActivityCalendar_TooltipPrevPeriod", "切换至上一周期"));
            if (NextPeriodButton != null) ToolTipService.SetToolTip(NextPeriodButton, loc.GetString("ActivityCalendar_TooltipNextPeriod", "切换至下一周期"));

            if (ViewModeDropDownButton != null) ViewModeDropDownButton.Content = loc.GetString("ActivityCalendar_ViewModeButton", "年份缩放");
            if (MenuSelectYearViewItem != null) MenuSelectYearViewItem.Text = loc.GetString("ActivityCalendar_MenuYearView", "年度概览 (12个月平铺)");
            if (MenuSelectMonthViewItem != null) MenuSelectMonthViewItem.Text = loc.GetString("ActivityCalendar_MenuMonthView", "单月特写 (高精日历格)");

            if (TotalWordsLabelTextBlock != null) TotalWordsLabelTextBlock.Text = loc.GetString("ActivityCalendar_TotalWordsLabel", "记录总词量");
            if (TotalImportDaysLabelTextBlock != null) TotalImportDaysLabelTextBlock.Text = loc.GetString("ActivityCalendar_TotalImportDaysLabel", "导入活跃天数");
            if (TotalStudyDaysLabelTextBlock != null) TotalStudyDaysLabelTextBlock.Text = loc.GetString("ActivityCalendar_TotalStudyDaysLabel", "复习打卡天数");

            if (BackToYearViewTextBlock != null) BackToYearViewTextBlock.Text = loc.GetString("ActivityCalendar_BackToYearView", "返回年视图");

            if (MonthWeekCol0 != null) MonthWeekCol0.Text = loc.GetString("WeekSun", "周日");
            if (MonthWeekCol1 != null) MonthWeekCol1.Text = loc.GetString("WeekMon", "周一");
            if (MonthWeekCol2 != null) MonthWeekCol2.Text = loc.GetString("WeekTue", "周二");
            if (MonthWeekCol3 != null) MonthWeekCol3.Text = loc.GetString("WeekWed", "周三");
            if (MonthWeekCol4 != null) MonthWeekCol4.Text = loc.GetString("WeekThu", "周四");
            if (MonthWeekCol5 != null) MonthWeekCol5.Text = loc.GetString("WeekFri", "周五");
            if (MonthWeekCol6 != null) MonthWeekCol6.Text = loc.GetString("WeekSat", "周六");
        }

        private void RestorePreferences()
        {
            try
            {
                var pref = UserPreferenceService.Instance;
                string savedMode = pref.Get("Calendar_ViewMode", "Year");
                if (ViewModel != null && (savedMode == "Year" || savedMode == "Month"))
                {
                    ViewModel.SetViewMode(savedMode);
                }
                UpdateViewModeUI();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "ActivityCalendarPage.RestorePreferences");
            }
        }

        private void OnDatabaseDataChanged()
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (ReferenceEquals(Frame?.Content, this))
                    await RefreshDataIfNeededAsync();
            });
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            DatabaseService.DataChanged -= OnDatabaseDataChanged;
            DatabaseService.DataChanged += OnDatabaseDataChanged;

            try
            {
                await RefreshDataIfNeededAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "ActivityCalendarPage.OnNavigatedTo");
            }
        }

        private Task RefreshDataIfNeededAsync() => _dataRefreshGate.RefreshIfNeededAsync(async () =>
        {
            await ViewModel.LoadDataAsync();
            UpdateViewModeUI();
        });

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            DatabaseService.DataChanged -= OnDatabaseDataChanged;
        }

        private void Prev_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.NavigatePrevious();
        }

        private void Next_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.NavigateNext();
        }

        private void Today_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.NavigateToday();
        }

        private void MenuSelectYearView_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SetViewMode("Year");
            UserPreferenceService.Instance.Set("Calendar_ViewMode", "Year");
            UpdateViewModeUI();
        }

        private void MenuSelectMonthView_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SetViewMode("Month");
            UserPreferenceService.Instance.Set("Calendar_ViewMode", "Month");
            UpdateViewModeUI();
        }

        private void MonthHeader_Click(object sender, RoutedEventArgs e)
        {
            var ym = (sender as FrameworkElement)?.Tag as YearMonthItem 
                     ?? (sender as FrameworkElement)?.DataContext as YearMonthItem;
            if (ym != null)
            {
                ViewModel.DrillDownToMonth(ym.Month);
                UserPreferenceService.Instance.Set("Calendar_ViewMode", "Month");
                UpdateViewModeUI();
            }
        }

        private void YearRepeater_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(sender as UIElement).Properties;
            if (!props.IsLeftButtonPressed) return;

            var ym = (e.OriginalSource as FrameworkElement)?.DataContext as YearMonthItem 
                     ?? (e.OriginalSource as FrameworkElement)?.Tag as YearMonthItem;
            if (ym != null)
            {
                ViewModel.DrillDownToMonth(ym.Month);
                UserPreferenceService.Instance.Set("Calendar_ViewMode", "Month");
                UpdateViewModeUI();
            }
        }

        private void BackToYearView_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SetViewMode("Year");
            UserPreferenceService.Instance.Set("Calendar_ViewMode", "Year");
            UpdateViewModeUI();
        }

        private void UpdateViewModeUI()
        {
            if (ViewModel.CurrentViewMode == "Year")
            {
                YearScrollViewer.Visibility = Visibility.Visible;
                MonthDetailViewBorder.Visibility = Visibility.Collapsed;
            }
            else
            {
                YearScrollViewer.Visibility = Visibility.Collapsed;
                MonthDetailViewBorder.Visibility = Visibility.Visible;
            }
            UpdateTodayButtonText();
        }

        private void UpdateTodayButtonText()
        {
            if (TodayButton == null) return;
            var loc = LocalizationService.Instance;
            if (ViewModel?.CurrentViewMode == "Year")
            {
                TodayButton.Content = loc.GetString("ActivityCalendar_ButtonThisYear", "今年");
                ToolTipService.SetToolTip(TodayButton, loc.GetString("ActivityCalendar_TooltipThisYear", "返回今年"));
            }
            else
            {
                TodayButton.Content = loc.GetString("ActivityCalendar_ButtonThisMonth", "本月");
                ToolTipService.SetToolTip(TodayButton, loc.GetString("ActivityCalendar_TooltipThisMonth", "返回本月"));
            }
        }

        private void Page_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var properties = e.GetCurrentPoint(this).Properties;
            if (properties.IsXButton1Pressed) // 鼠标退回键 (Back / XButton1)
            {
                e.Handled = true;
                if (ViewModel.CurrentViewMode == "Month")
                {
                    ViewModel.SetViewMode("Year");
                    UserPreferenceService.Instance.Set("Calendar_ViewMode", "Year");
                    UpdateViewModeUI();
                }
            }
            else if (properties.IsXButton2Pressed) // 鼠标前进键 (Forward / XButton2)
            {
                e.Handled = true;
                if (ViewModel.CurrentViewMode == "Year")
                {
                    ViewModel.SetViewMode("Month");
                    UserPreferenceService.Instance.Set("Calendar_ViewMode", "Month");
                    UpdateViewModeUI();
                }
            }
        }

        private async void MonthDetailDay_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(sender as UIElement).Properties;
            // 严格仅响应鼠标左键点击，彻底屏蔽右键、中键、前进后退侧键的误触发
            if (!props.IsLeftButtonPressed)
            {
                return;
            }
            e.Handled = true;

            var dayItem = (e.OriginalSource as FrameworkElement)?.DataContext as MonthCalendarDayItem
                          ?? (sender as FrameworkElement)?.DataContext as MonthCalendarDayItem;
            if (dayItem != null)
            {
                try
                {
                    var loc = LocalizationService.Instance;
                    var detail = await ViewModel.GetDayDetailAsync(dayItem.Date);

                    bool isDark = Converters.ThemeHelper.IsCurrentDarkTheme();
                    var currentTheme = (App.MainWindowInstance?.Content as FrameworkElement)?.ActualTheme ?? (isDark ? ElementTheme.Dark : ElementTheme.Light);

                    var rootPanel = new Grid { MinWidth = 460, MaxWidth = 520, RowSpacing = 16, RequestedTheme = currentTheme };
                    rootPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    rootPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    rootPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

                    var cardBg = isDark ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 43, 43, 43))
                                        : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
                    var cardSecondaryBg = isDark ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 50, 50, 50))
                                                 : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 245, 245));
                    var layerBg = isDark ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 38, 38, 38))
                                         : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 248, 248, 248));
                    var strokeBrush = isDark ? new SolidColorBrush(Windows.UI.Color.FromArgb(32, 255, 255, 255))
                                             : new SolidColorBrush(Windows.UI.Color.FromArgb(22, 0, 0, 0));

                    // 预先声明弹窗变量，以便在列表项点击回调中安全引用以实现暂隐与恢复
                    ContentDialog dialog = null!;

                    // 1. 顶部日期与汇总胶囊卡片
                    var headerCard = new Border
                    {
                        Background = cardBg,
                        BorderBrush = strokeBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(16, 12, 16, 12)
                    };
                    var headerGrid = new Grid();
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var dateStack = new StackPanel { Spacing = 2 };
                    dateStack.Children.Add(new TextBlock
                    {
                        Text = $"{dayItem.Date:yyyy-MM-dd}",
                        FontSize = 16,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    });
                    dateStack.Children.Add(new TextBlock
                    {
                        Text = loc.GetString("TipWordClickDetailAndMiddleCopy", "提示：点击单词可查看记忆曲线与复习详情，中键复制"),
                        FontSize = 11,
                        Opacity = 0.6
                    });
                    Grid.SetColumn(dateStack, 0);
                    headerGrid.Children.Add(dateStack);

                    var badgeStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                    // 复习统计
                    var reviewBadge = new Border
                    {
                        Background = cardSecondaryBg,
                        BorderBrush = strokeBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(8, 4, 8, 4)
                    };
                    reviewBadge.Child = new TextBlock
                    {
                        Text = string.Format(loc.GetString("DetailReviewCountFormat", "复习 {0} 词"), detail.ReviewCount),
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.Medium
                    };
                    badgeStack.Children.Add(reviewBadge);

                    // 入库统计
                    var importBadge = new Border
                    {
                        Background = cardSecondaryBg,
                        BorderBrush = strokeBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(8, 4, 8, 4)
                    };
                    importBadge.Child = new TextBlock
                    {
                        Text = string.Format(loc.GetString("DetailImportCountFormat", "收录 {0} 词"), detail.ImportedCount),
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.Medium
                    };
                    badgeStack.Children.Add(importBadge);

                    Grid.SetColumn(badgeStack, 1);
                    headerGrid.Children.Add(badgeStack);
                    headerCard.Child = headerGrid;
                    Grid.SetRow(headerCard, 0);
                    rootPanel.Children.Add(headerCard);

                    // 2. 双 Pivot 选项卡（复习打卡列表 / 当日收录新词）
                    var pivot = new Pivot { Margin = new Thickness(0, -8, 0, 0), RequestedTheme = currentTheme };

                    // 页面 A: 复习打卡
                    var reviewPivotItem = new PivotItem
                    {
                        Header = $"{loc.GetString("DetailTabReview", "复习打卡")} ({detail.ReviewCount})"
                    };
                    if (detail.ReviewedItems.Count > 0)
                    {
                        var reviewScroll = new ScrollViewer { MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                        var reviewStack = new StackPanel { Spacing = 3 };
                        foreach (var rev in detail.ReviewedItems)
                        {
                            var g = new Grid
                            {
                                Padding = new Thickness(10, 8, 10, 8),
                                Margin = new Thickness(0, 1, 0, 1),
                                CornerRadius = new CornerRadius(4),
                                Background = layerBg,
                                BorderBrush = strokeBrush,
                                BorderThickness = new Thickness(1)
                            };
                            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                            var t = new TextBlock { Text = rev.WordText, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
                            Grid.SetColumn(t, 0); g.Children.Add(t);

                            var rb = new Border
                            {
                                CornerRadius = new CornerRadius(4),
                                Padding = new Thickness(6, 2, 6, 2),
                                Margin = new Thickness(8, 0, 8, 0),
                                VerticalAlignment = VerticalAlignment.Center,
                                Background = cardSecondaryBg,
                                BorderBrush = strokeBrush,
                                BorderThickness = new Thickness(1)
                            };
                            rb.Child = new TextBlock { Text = rev.RatingText, FontSize = 11 };
                            Grid.SetColumn(rb, 1); g.Children.Add(rb);

                            var tm = new TextBlock { Text = rev.ReviewTimeText, FontSize = 11, Opacity = 0.5, VerticalAlignment = VerticalAlignment.Center };
                            Grid.SetColumn(tm, 2); g.Children.Add(tm);

                            // 左键点击查看记忆曲线与复习详情，中键点击复制
                            g.PointerPressed += async (s, args) =>
                            {
                                var pt = args.GetCurrentPoint(s as UIElement);
                                if (pt.Properties.IsLeftButtonPressed)
                                {
                                    args.Handled = true;
                                    try
                                    {
                                        var db = App.GetService<DatabaseService>();
                                        var targetWord = await db.GetWordByIdAsync(rev.WordId);
                                        if (targetWord != null)
                                        {
                                            await WordDetailDialogHelper.ShowWordDetailDialogAsync(this.XamlRoot, targetWord, dialog);
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        CrashLogger.LogException(ex, "ActivityCalendarPage.ReviewItem_Clicked");
                                    }
                                }
                                else if (pt.Properties.IsMiddleButtonPressed)
                                {
                                    args.Handled = true;
                                    if (MiddleClickLookupService.TryOpen(rev.WordText)) return;
                                    ClipboardHelper.CopyText(rev.WordText);
                                }
                            };
                            reviewStack.Children.Add(g);
                        }
                        reviewScroll.Content = reviewStack;
                        reviewPivotItem.Content = reviewScroll;
                    }
                    else
                    {
                        reviewPivotItem.Content = new TextBlock
                        {
                            Text = loc.GetString("DetailNoReviewLogs", "当天无打卡复习记录"),
                            FontSize = 12,
                            Opacity = 0.5,
                            Margin = new Thickness(8, 20, 8, 20),
                            HorizontalAlignment = HorizontalAlignment.Center
                        };
                    }
                    pivot.Items.Add(reviewPivotItem);

                    // 页面 B: 收录新词
                    var importPivotItem = new PivotItem
                    {
                        Header = $"{loc.GetString("DetailTabImport", "收录新词")} ({detail.ImportedCount})"
                    };
                    if (detail.ImportedWords.Count > 0)
                    {
                        var importScroll = new ScrollViewer { MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                        var importStack = new StackPanel { Spacing = 3 };
                        foreach (var w in detail.ImportedWords)
                        {
                            var g = new Grid
                            {
                                Padding = new Thickness(10, 8, 10, 8),
                                Margin = new Thickness(0, 1, 0, 1),
                                CornerRadius = new CornerRadius(4),
                                Background = layerBg,
                                BorderBrush = strokeBrush,
                                BorderThickness = new Thickness(1)
                            };
                            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                            var t = new TextBlock { Text = w.Text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
                            Grid.SetColumn(t, 0); g.Children.Add(t);

                            var lb = new Border
                            {
                                CornerRadius = new CornerRadius(4),
                                Padding = new Thickness(6, 2, 6, 2),
                                VerticalAlignment = VerticalAlignment.Center,
                                Background = cardSecondaryBg,
                                BorderBrush = strokeBrush,
                                BorderThickness = new Thickness(1)
                            };
                            lb.Child = new TextBlock { Text = w.LearningStateText, FontSize = 11 };
                            Grid.SetColumn(lb, 1); g.Children.Add(lb);

                            // 左键点击查看记忆曲线与复习详情，中键点击复制
                            g.PointerPressed += async (s, args) =>
                            {
                                var pt = args.GetCurrentPoint(s as UIElement);
                                if (pt.Properties.IsLeftButtonPressed)
                                {
                                    args.Handled = true;
                                    try
                                    {
                                        await WordDetailDialogHelper.ShowWordDetailDialogAsync(this.XamlRoot, w, dialog);
                                    }
                                    catch (Exception ex)
                                    {
                                        CrashLogger.LogException(ex, "ActivityCalendarPage.ImportItem_Clicked");
                                    }
                                }
                                else if (pt.Properties.IsMiddleButtonPressed)
                                {
                                    args.Handled = true;
                                    if (MiddleClickLookupService.TryOpen(w.Text)) return;
                                    ClipboardHelper.CopyText(w.Text);
                                }
                            };
                            importStack.Children.Add(g);
                        }
                        importScroll.Content = importStack;
                        importPivotItem.Content = importScroll;
                    }
                    else
                    {
                        importPivotItem.Content = new TextBlock
                        {
                            Text = loc.GetString("DetailNoImportWords", "当天无新词收录入库"),
                            FontSize = 12,
                            Opacity = 0.5,
                            Margin = new Thickness(8, 20, 8, 20),
                            HorizontalAlignment = HorizontalAlignment.Center
                        };
                    }
                    pivot.Items.Add(importPivotItem);

                    Grid.SetRow(pivot, 1);
                    rootPanel.Children.Add(pivot);

                    dialog = new ContentDialog
                    {
                        Title = loc.GetString("DialogTitleDayDetail", "打卡详情"),
                        Content = rootPanel,
                        CloseButtonText = loc.GetString("ButtonClose", "关闭"),
                        XamlRoot = this.XamlRoot,
                        RequestedTheme = currentTheme
                    };

                    MainWindow.RegisterActiveDialog(dialog);
                    await dialog.ShowAsync();
                    MainWindow.UnregisterActiveDialog(dialog);
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "ActivityCalendarPage.MonthDetailDay_PointerPressed");
                }
            }
        }
    }
}
