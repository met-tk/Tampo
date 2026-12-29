using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using NihongoVocab.Services;
using Windows.Graphics;

namespace NihongoVocab.Views
{
    public sealed partial class YomitanLookupWindow : Window
    {
        private const string PlayIconSvg = "<svg viewBox=\"0 0 16 16\" width=\"15\" height=\"15\" fill=\"currentColor\" aria-hidden=\"true\"><path d=\"M8.5 2.5 4.8 5.5H2.5a.5.5 0 0 0-.5.5v4a.5.5 0 0 0 .5.5h2.3l3.7 3a.5.5 0 0 0 .8-.4V2.9a.5.5 0 0 0-.8-.4zm2.4 2.4a.6.6 0 0 0-.1.8 3.2 3.2 0 0 1 0 4.6.6.6 0 1 0 .9.8 4.4 4.4 0 0 0 0-6.2.6.6 0 0 0-.8 0zm2-2a.6.6 0 0 0-.1.8 6 6 0 0 1 0 8.6.6.6 0 1 0 .8.8 7.2 7.2 0 0 0 0-10.2.6.6 0 0 0-.7 0z\"/></svg>";
        private const string AddIconSvg = "<svg viewBox=\"0 0 16 16\" width=\"14\" height=\"14\" fill=\"currentColor\" aria-hidden=\"true\"><path d=\"M8 2.5a.65.65 0 0 1 .65.65v4.2h4.2a.65.65 0 1 1 0 1.3h-4.2v4.2a.65.65 0 1 1-1.3 0v-4.2h-4.2a.65.65 0 0 1 0-1.3h4.2v-4.2A.65.65 0 0 1 8 2.5z\"/></svg>";

        private readonly StandaloneDictionaryService _dictionaryService;
        private List<StandaloneDictionaryInfo> _dictionaries = new();
        private List<StandaloneAudioSourceSetting> _audioSources = new();
        private CancellationTokenSource? _lookupCts;
        private CancellationTokenSource? _autoPlayCts;
        private YomitanLookupResult? _currentResult;
        private (string DictCss, string Html)? _pendingRenderPayload;
        private bool _resultsWebViewInitialized;
        private bool _resultsWebViewReady;
        private bool _useFallbackPanel;
        private bool _isClosing;
        private bool _hasLoaded;
        private bool _isRefreshingDictionaryList;
        private bool _isUpdatingAudioUi;
        private bool _isLoadingConfig;

        public YomitanLookupWindow()
        {
            InitializeComponent();
            _dictionaryService = App.GetService<StandaloneDictionaryService>();
            string localizedTitle = LocalizationService.Instance.GetString("YomitanLookupTitle", "Yomitan 查词");
            Title = localizedTitle;
            AppTitleBarText.Text = localizedTitle;

            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            string savedTheme = UserPreferenceService.Instance.Get("App_Theme", "Default");
            if (Enum.TryParse<ElementTheme>(savedTheme, out var theme)) RootGrid.RequestedTheme = theme;
            UpdateTitleBarTheme(RootGrid.RequestedTheme);
            RootGrid.ActualThemeChanged += OnActualThemeChanged;
            RootGrid.SizeChanged += RootGrid_SizeChanged;

            RootGrid.Loaded += Window_Loaded;
            Activated += Window_Activated;
            Closed += Window_Closed;
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            AppWindow.Closing += AppWindow_Closing;
            SetWindowIcon();
            LoadConfigFields();
            RestoreWindowGeometry();
            UpdateTopmostUi();
            UpdateConfigPanelHeight();
            UpdateSearchBarWidth();
            UpdateConfigButtonVisual();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (_hasLoaded) return;
            _hasLoaded = true;
            UpdateConfigPanelHeight();
            UpdateSearchBarWidth();
            var webViewTask = InitializeResultsWebViewAsync();
            await InitializeDictionaryAsync(false);
            await webViewTask;
            QueryTextBox.Focus(FocusState.Programmatic);
        }

        private void Window_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (AppTitleBarText == null) return;
            AppTitleBarText.Opacity = args.WindowActivationState == WindowActivationState.Deactivated ? 0.38 : 0.62;
        }

        private void Window_Closed(object sender, WindowEventArgs args)
        {
            _isClosing = true;
            SafeCancel(ref _lookupCts);
            CancelAutoPlay();
            try
            {
                if (ResultsWebView.CoreWebView2 != null)
                {
                    ResultsWebView.CoreWebView2.WebMessageReceived -= ResultsWebView_WebMessageReceived;
                    ResultsWebView.CoreWebView2.NavigationStarting -= ResultsWebView_NavigationStarting;
                    ResultsWebView.CoreWebView2.NewWindowRequested -= ResultsWebView_NewWindowRequested;
                }
                ResultsWebView.NavigationCompleted -= ResultsWebView_NavigationCompleted;
                ResultsWebView.Close();
            }
            catch { }
            SaveWindowGeometry();
            AppWindow.Closing -= AppWindow_Closing;
            Activated -= Window_Activated;
            RootGrid.ActualThemeChanged -= OnActualThemeChanged;
            RootGrid.SizeChanged -= RootGrid_SizeChanged;
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            Closed -= Window_Closed;
            App.MainWindowInstance?.NotifyYomitanLookupClosed(this);
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args)
        {
            UpdateTitleBarTheme(RootGrid.ActualTheme);
            _ = SyncResultsWebViewThemeAsync();
        }

        private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateConfigPanelHeight();
            UpdateSearchBarWidth();
        }

        private void UpdateSearchBarWidth()
        {
            if (SearchBarBorder == null || RootGrid == null || RootGrid.ActualWidth <= 0) return;
            double available = Math.Max(140, RootGrid.ActualWidth - 20 - 124);
            double target = available <= 240 ? available : Math.Min(340, Math.Max(220, available * 0.62));
            SearchBarBorder.Width = Math.Floor(target);
        }

        private void UpdateConfigPanelHeight()
        {
            if (ConfigScrollViewer == null || RootGrid == null) return;
            double available = RootGrid.ActualHeight - 165;
            if (available > 0) ConfigScrollViewer.MaxHeight = Math.Max(200, available);
        }

        private void QueryTextBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not DependencyObject root) return;
            var deleteButton = FindDescendantByName(root, "DeleteButton");
            if (deleteButton is FrameworkElement fe) fe.Visibility = Visibility.Collapsed;
        }

        private static DependencyObject? FindDescendantByName(DependencyObject parent, string name)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is FrameworkElement fe && fe.Name == name) return fe;
                var nested = FindDescendantByName(child, name);
                if (nested != null) return nested;
            }
            return null;
        }

        private void QueryTextBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (SearchBarBorder == null) return;
            if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var brush) && brush is Brush accent)
                SearchBarBorder.BorderBrush = accent;
        }

        private void QueryTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (SearchBarBorder == null) return;
            if (Application.Current.Resources.TryGetValue("ControlStrokeColorDefaultBrush", out var brush) && brush is Brush stroke)
                SearchBarBorder.BorderBrush = stroke;
        }

        private void UpdateConfigButtonVisual()
        {
            if (ConfigPanel.Visibility == Visibility.Visible)
            {
                if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var brush) && brush is Brush accent)
                    ConfigButton.Background = accent;
                ConfigButton.Foreground = new SolidColorBrush(Colors.White);
            }
            else
            {
                ConfigButton.ClearValue(Control.BackgroundProperty);
                ConfigButton.ClearValue(Control.ForegroundProperty);
            }
        }

        private void OnLanguageChanged(object? sender, EventArgs e)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                string localizedTitle = LocalizationService.Instance.GetString("YomitanLookupTitle", "Yomitan 查词");
                Title = localizedTitle;
                AppTitleBarText.Text = localizedTitle;
            });
        }

        private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            SaveWindowGeometry();
        }

        private async Task InitializeResultsWebViewAsync()
        {
            if (_resultsWebViewInitialized || _isClosing) return;
            _resultsWebViewInitialized = true;
            try
            {
                await ResultsWebView.EnsureCoreWebView2Async();
                if (_isClosing || ResultsWebView.CoreWebView2 == null) return;

                var core = ResultsWebView.CoreWebView2;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;
                core.WebMessageReceived += ResultsWebView_WebMessageReceived;
                core.NavigationStarting += ResultsWebView_NavigationStarting;
                core.NewWindowRequested += ResultsWebView_NewWindowRequested;
                ResultsWebView.NavigationCompleted += ResultsWebView_NavigationCompleted;
                ResultsWebView.NavigateToString(BuildResultsShellHtml());
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.InitializeResultsWebView");
                _useFallbackPanel = true;
                ResultsWebView.Visibility = Visibility.Collapsed;
                FallbackScrollViewer.Visibility = Visibility.Visible;
                if (_currentResult != null) RenderFallbackResult(_currentResult, null);
                else RenderFallbackEmptyState("输入内容开始查词");
            }
        }

        private void ResultsWebView_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (_isClosing) return;
            if (!args.IsSuccess)
            {
                _useFallbackPanel = true;
                ResultsWebView.Visibility = Visibility.Collapsed;
                FallbackScrollViewer.Visibility = Visibility.Visible;
                if (_currentResult != null) RenderFallbackResult(_currentResult, null);
                else RenderFallbackEmptyState("输入内容开始查词");
                return;
            }
            _resultsWebViewReady = true;
            _ = SyncResultsWebViewThemeAsync();
            _ = FlushPendingRenderAsync();
        }

        private void ResultsWebView_WebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (_isClosing) return;
            try
            {
                using var doc = JsonDocument.Parse(args.WebMessageAsJson);
                if (!doc.RootElement.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                    return;
                string type = typeProp.GetString() ?? string.Empty;
                switch (type)
                {
                    case "play":
                        if (TryGetDefinitionFromMessage(doc.RootElement, out var playDef))
                            _ = PlayAudioAsync(playDef);
                        break;
                    case "add":
                        if (TryGetDefinitionFromMessage(doc.RootElement, out var addDef))
                            _ = AddDefinitionAsync(addDef);
                        break;
                    case "lookup":
                        if (doc.RootElement.TryGetProperty("query", out var queryProp) && queryProp.ValueKind == JsonValueKind.String)
                        {
                            string query = queryProp.GetString()?.Trim() ?? string.Empty;
                            if (query.Length > 0)
                            {
                                DispatcherQueue.TryEnqueue(() =>
                                {
                                    QueryTextBox.Text = query;
                                    QueryTextBox.SelectAll();
                                });
                            }
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.WebMessageReceived");
            }
        }

        private bool TryGetDefinitionFromMessage(JsonElement root, out YomitanDefinition definition)
        {
            definition = null!;
            if (_currentResult == null) return false;
            if (!root.TryGetProperty("index", out var indexProp) || !indexProp.TryGetInt32(out int index)) return false;
            if (index < 0 || index >= _currentResult.Definitions.Count) return false;
            definition = _currentResult.Definitions[index];
            return true;
        }

        private void ResultsWebView_NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            string uri = args.Uri ?? string.Empty;
            if (uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase)
                || (!_resultsWebViewReady && uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                args.Cancel = true;
                TryOpenExternalUrl(uri);
                return;
            }
            if (uri.StartsWith("about:blank?", StringComparison.OrdinalIgnoreCase)
                || uri.Contains("?query=", StringComparison.OrdinalIgnoreCase))
            {
                args.Cancel = true;
                string extracted = ExtractQueryFromInternalLink(uri);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        QueryTextBox.Text = extracted;
                        QueryTextBox.SelectAll();
                    });
                }
                return;
            }
            args.Cancel = true;
        }

        private void ResultsWebView_NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            args.Handled = true;
            TryOpenExternalUrl(args.Uri);
        }

        private static string ExtractQueryFromInternalLink(string rawUri)
        {
            int qIndex = rawUri.IndexOf('?');
            if (qIndex < 0 || qIndex + 1 >= rawUri.Length) return string.Empty;
            string queryString = rawUri[(qIndex + 1)..];
            foreach (string part in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eqIndex = part.IndexOf('=');
                if (eqIndex > 0)
                {
                    string key = part[..eqIndex];
                    if (key.Equals("query", StringComparison.OrdinalIgnoreCase) || key.Equals("q", StringComparison.OrdinalIgnoreCase))
                        return Uri.UnescapeDataString(part[(eqIndex + 1)..].Replace('+', ' ')).Trim();
                }
            }
            return Uri.UnescapeDataString(queryString.Replace('+', ' ')).Trim();
        }

        private async Task SyncResultsWebViewThemeAsync()
        {
            if (_isClosing || !_resultsWebViewReady || _useFallbackPanel || ResultsWebView.CoreWebView2 == null) return;
            try
            {
                bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
                await ResultsWebView.CoreWebView2.ExecuteScriptAsync($"window.__tampoSetTheme({(dark ? "true" : "false")});");
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.SyncResultsWebViewTheme");
            }
        }

        private async Task UpdateResultsWebViewAsync(string dictCss, string html)
        {
            _pendingRenderPayload = (dictCss, html);
            await FlushPendingRenderAsync();
        }

        private async Task FlushPendingRenderAsync()
        {
            if (_isClosing || !_resultsWebViewReady || _useFallbackPanel || ResultsWebView.CoreWebView2 == null) return;
            try
            {
                var payload = _pendingRenderPayload ?? (string.Empty, BuildEmptyStateHtml("输入内容开始查词"));
                string json = JsonSerializer.Serialize(new { dictCss = payload.Item1, html = payload.Item2 });
                await ResultsWebView.CoreWebView2.ExecuteScriptAsync($"window.__tampoRender({json});");
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.FlushPendingRender");
            }
        }

        private string BuildResultsShellHtml()
        {
            bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
            string initialTheme = dark ? "dark" : "light";
            return $$"""
<!doctype html>
<html data-theme="{{initialTheme}}">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; media-src data:; style-src 'unsafe-inline'; script-src 'unsafe-inline';">
<meta name="viewport" content="width=device-width, initial-scale=1">
<style id="tampo-base-css">
:root {
    --text: #111111;
    --muted: #666666;
    --border: #e4e4e4;
    --dict-bg: #aa66cc;
    --freq-bg: #5cb85c;
    --freq-value-bg: #ffffff;
    --pos-bg: #565656;
    --tag-bg: #8a8a91;
    --pitch-bg: #6640be;
    --link: #0067c0;
    --table-head: rgba(0, 0, 0, 0.05);
    --table-border: rgba(0, 0, 0, 0.14);
    --hover-bg: rgba(0, 0, 0, 0.06);
    --scrollbar-thumb: rgba(0, 0, 0, 0.24);
    --scrollbar-thumb-hover: rgba(0, 0, 0, 0.38);
}
:root[data-theme="dark"] {
    --text: #ececec;
    --muted: #a6a6a6;
    --border: #333333;
    --dict-bg: #9057ad;
    --freq-bg: #489148;
    --freq-value-bg: #222222;
    --pos-bg: #565656;
    --tag-bg: #69696e;
    --pitch-bg: #6640be;
    --link: #4ea1ff;
    --table-head: rgba(255, 255, 255, 0.08);
    --table-border: rgba(255, 255, 255, 0.16);
    --hover-bg: rgba(255, 255, 255, 0.10);
    --scrollbar-thumb: rgba(255, 255, 255, 0.24);
    --scrollbar-thumb-hover: rgba(255, 255, 255, 0.40);
}
*, *::before, *::after { box-sizing: border-box; }
html, body {
    margin: 0;
    padding: 0;
    width: 100%;
    max-width: 100%;
    background: transparent;
    color: var(--text);
    font-family: 'Segoe UI', 'Yu Gothic UI', 'Hiragino Sans', 'Meiryo', sans-serif;
    font-size: 14px;
    line-height: 1.5;
    overflow-x: hidden;
    overflow-y: auto;
    overflow-wrap: anywhere;
}
::-webkit-scrollbar { width: 8px; height: 8px; }
::-webkit-scrollbar-track { background: transparent; }
::-webkit-scrollbar-thumb { background: var(--scrollbar-thumb); border-radius: 4px; }
::-webkit-scrollbar-thumb:hover { background: var(--scrollbar-thumb-hover); }
a { color: var(--link); }
.empty-state {
    padding: 56px 12px;
    text-align: center;
    color: var(--muted);
    font-size: 14px;
    white-space: pre-line;
}
.entry {
    padding: 8px 6px 10px 6px;
    position: relative;
}
.entry + .entry {
    border-top: 1px solid var(--border);
}
.entry-header::after {
    content: '';
    display: block;
    clear: both;
}
.entry-actions {
    float: right;
    display: flex;
    flex-direction: row;
    align-items: center;
    gap: 2px;
    margin-left: 6px;
}
.action-btn {
    width: 26px;
    height: 26px;
    padding: 0;
    border: 0;
    border-radius: 5px;
    background: transparent;
    color: var(--muted);
    cursor: pointer;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    transition: background-color 0.12s ease, color 0.12s ease;
}
.action-btn:hover {
    background: var(--hover-bg);
    color: var(--text);
}
.headword {
    font-size: 26px;
    line-height: 1.25;
    font-weight: 400;
    word-break: break-word;
}
.headword ruby rt {
    font-size: 0.48em;
    color: var(--text);
    opacity: 0.82;
}
.tag-row {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    margin: 4px 0 6px 0;
}
.tag-freq {
    display: inline-flex;
    align-items: stretch;
    font-size: 11px;
    line-height: 1.2;
    border-radius: 3px;
    overflow: hidden;
    border: 1px solid var(--freq-bg);
}
.tag-freq-label {
    background: var(--freq-bg);
    color: #ffffff;
    font-weight: 700;
    padding: 2px 5px;
}
.tag-freq-value {
    background: var(--freq-value-bg);
    color: var(--text);
    font-weight: 500;
    padding: 2px 6px;
}
.tag-dictionary {
    display: inline-block;
    background: var(--dict-bg);
    color: #ffffff;
    font-size: 11px;
    font-weight: 700;
    line-height: 1.2;
    padding: 2px 6px;
    border-radius: 3px;
    vertical-align: middle;
}
.tag-meta {
    display: inline-block;
    color: #ffffff;
    font-size: 10px;
    font-weight: 600;
    line-height: 1.2;
    padding: 2px 5px;
    border-radius: 3px;
    vertical-align: middle;
}
.tag-pos { background: var(--pos-bg); }
.tag-pitch { background: var(--pitch-bg); }
.tag-default { background: var(--tag-bg); }
.definition-list {
    margin: 2px 0 0 0;
    padding: 0 0 0 1.4em;
    list-style-type: decimal;
}
.definition-list[data-count='0'],
.definition-list[data-count='1'] {
    padding-left: 0;
    list-style-type: none;
}
.definition-item {
    margin-bottom: 6px;
}
.definition-item:last-child {
    margin-bottom: 0;
}
.definition-item::marker {
    color: var(--muted);
    font-size: 13px;
}
.definition-header {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px;
    margin-bottom: 2px;
}
.gloss-body {
    font-size: 14px;
    line-height: 1.5;
    word-break: break-word;
    overflow-wrap: anywhere;
}
.structured-content {
    width: 100%;
}
.gloss-plain-item + .gloss-plain-item,
.gloss-plain-item + .structured-content,
.structured-content + .structured-content,
.structured-content + .gloss-plain-item {
    margin-top: 4px;
}
.gloss-image-wrapper {
    display: inline-block;
    max-width: 100%;
    vertical-align: top;
    margin: 2px 0;
}
.gloss-image,
.gloss-image-em {
    display: inline-block;
    max-width: 100%;
    max-height: 420px;
    object-fit: contain;
    border: 0;
}
.gloss-image-description {
    display: block;
    font-size: 12px;
    color: var(--muted);
    margin-top: 2px;
    white-space: pre-line;
}
.gloss-sc-table-container {
    width: 100%;
    overflow-x: auto;
    margin: 4px 0;
}
.gloss-sc-table {
    border-collapse: collapse;
    max-width: 100%;
}
.gloss-sc-th,
.gloss-sc-td {
    border: 1px solid var(--table-border);
    padding: 3px 6px;
    vertical-align: top;
}
.gloss-sc-th,
.gloss-sc-thead,
.gloss-sc-tfoot {
    background: var(--table-head);
    font-weight: 600;
}
.gloss-sc-ol,
.gloss-sc-ul {
    margin: 3px 0;
    padding-left: 1.35em;
}
pre, code {
    white-space: pre-wrap;
    overflow-wrap: anywhere;
}
video, canvas, svg {
    max-width: 100%;
}
:root[data-theme="dark"] img[data-appearance="monochrome"] {
    filter: brightness(0) invert(0.92);
}
</style>
<style id="tampo-dict-css"></style>
</head>
<body>
<main id="tampo-root"><div class="empty-state">输入内容开始查词</div></main>
<script>
(function() {
    var root = document.getElementById('tampo-root');
    var dictStyle = document.getElementById('tampo-dict-css');
    window.__tampoSetTheme = function(dark) {
        document.documentElement.setAttribute('data-theme', dark ? 'dark' : 'light');
    };
    window.__tampoRender = function(payload) {
        if (!payload) return;
        dictStyle.textContent = payload.dictCss || '';
        root.innerHTML = payload.html || '';
        window.scrollTo(0, 0);
    };
    document.addEventListener('click', function(e) {
        var btn = e.target && e.target.closest ? e.target.closest('button[data-action]') : null;
        if (btn && window.chrome && window.chrome.webview) {
            e.preventDefault();
            var idx = parseInt(btn.getAttribute('data-index') || '-1', 10);
            window.chrome.webview.postMessage({ type: btn.getAttribute('data-action'), index: idx });
            return;
        }
        var link = e.target && e.target.closest ? e.target.closest('a[href]') : null;
        if (link) {
            var href = link.getAttribute('href') || '';
            if (href.charAt(0) === '?' && window.chrome && window.chrome.webview) {
                e.preventDefault();
                var raw = href.slice(1);
                var query = raw;
                if (raw.indexOf('=') >= 0) {
                    var params = new URLSearchParams(raw);
                    query = params.get('query') || params.get('q') || raw;
                }
                if (query) {
                    window.chrome.webview.postMessage({ type: 'lookup', query: query });
                }
            }
        }
    });
})();
</script>
</body>
</html>
""";
        }

        private void QueryTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ClearQueryButton.Visibility = string.IsNullOrWhiteSpace(QueryTextBox.Text) ? Visibility.Collapsed : Visibility.Visible;
            ScheduleLookup(QueryTextBox.Text);
        }

        public void SetQuery(string query)
        {
            if (_isClosing || string.IsNullOrWhiteSpace(query)) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                QueryTextBox.Text = query.Trim();
                QueryTextBox.SelectAll();
                QueryTextBox.Focus(FocusState.Programmatic);
            });
        }

        private void QueryTextBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                ScheduleLookup(QueryTextBox.Text, immediate: true);
                e.Handled = true;
            }
        }

        private static void SafeCancel(ref CancellationTokenSource? slot, CancellationTokenSource? replacement = null)
        {
            var prev = Interlocked.Exchange(ref slot, replacement);
            if (prev == null) return;
            try
            {
                prev.Cancel();
            }
            catch (ObjectDisposedException) { }
        }

        private void ScheduleLookup(string query, bool allowAutoPlay = true, bool immediate = false)
        {
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            SafeCancel(ref _lookupCts, cts);
            CancelAutoPlay();
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!immediate) await Task.Delay(220, token);
                    if (!token.IsCancellationRequested) await LookupNowAsync(query, token, allowAutoPlay);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { CrashLogger.LogException(ex, "YomitanLookupWindow.ScheduleLookup"); }
                finally
                {
                    Interlocked.CompareExchange(ref _lookupCts, null, cts);
                    cts.Dispose();
                }
            });
        }

        private void CancelAutoPlay()
        {
            SafeCancel(ref _autoPlayCts);
        }

        private void TriggerAutoPlayAudio(YomitanDefinition definition)
        {
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            SafeCancel(ref _autoPlayCts, cts);
            _ = Task.Run(async () =>
            {
                try
                {
                    string path = await _dictionaryService.SaveAudioAsync(definition, token);
                    if (_isClosing || token.IsCancellationRequested) return;
                    SoundService.Instance.PlayFile(path);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "YomitanLookupWindow.TriggerAutoPlayAudio");
                }
                finally
                {
                    Interlocked.CompareExchange(ref _autoPlayCts, null, cts);
                    cts.Dispose();
                }
            });
        }

        private async Task LookupNowAsync(string query, CancellationToken cancellationToken = default, bool allowAutoPlay = true)
        {
            query = query?.Trim() ?? string.Empty;
            if (query.Length == 0)
            {
                _currentResult = null;
                App.RunOnUIThread(ClearResults);
                return;
            }

            App.RunOnUIThread(() => StatusText.Text = "正在查询");

            YomitanLookupResult result;
            try
            {
                result = await _dictionaryService.LookupAsync(query, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.LookupNowAsync");
                result = new YomitanLookupResult { Query = query, Error = "本地词典查询失败" };
            }
            if (_isClosing || cancellationToken.IsCancellationRequested) return;
            string? tokenization = null;
            if (result.IsSuccess && result.Definitions.Count == 0 && query.Length is > 1 and <= 256)
            {
                try
                {
                    var tokens = await _dictionaryService.TokenizeAsync(query, cancellationToken);
                    if (tokens.Any(t => t.IsKnown && t.Text.Length > 1))
                        tokenization = string.Join(" · ", tokens.Select(x => x.Text));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
            App.RunOnUIThread(() =>
            {
                if (!_isClosing && !cancellationToken.IsCancellationRequested && QueryTextBox.Text.Trim() == query)
                    RenderResult(result, tokenization, allowAutoPlay);
            });
        }

        private void RenderResult(YomitanLookupResult result, string? tokenization = null, bool allowAutoPlay = true)
        {
            if (_isClosing) return;
            _currentResult = result;

            if (!result.IsSuccess)
            {
                StatusText.Text = result.Error ?? "查询失败";
                PlayFirstButton.IsEnabled = false;
                AddWordButton.IsEnabled = false;
                if (_useFallbackPanel) RenderFallbackEmptyState(result.Error ?? "查询失败");
                else _ = UpdateResultsWebViewAsync(string.Empty, BuildEmptyStateHtml(result.Error ?? "查询失败"));
                return;
            }

            if (result.Definitions.Count == 0)
            {
                StatusText.Text = "没有找到词条";
                PlayFirstButton.IsEnabled = false;
                AddWordButton.IsEnabled = false;
                string emptyMsg = string.IsNullOrWhiteSpace(tokenization)
                    ? "没有找到词条"
                    : $"没有找到整句词条\n{tokenization}";
                if (_useFallbackPanel) RenderFallbackEmptyState(emptyMsg);
                else _ = UpdateResultsWebViewAsync(string.Empty, BuildEmptyStateHtml(emptyMsg));
                return;
            }

            var first = result.Definitions[0];
            string summary = $"找到 {result.Definitions.Count} 个释义";
            StatusText.Text = result.MatchedText != first.Expression && result.MatchedText != first.Reading
                ? $"{result.MatchedText} → {first.Expression} · {summary}"
                : result.MatchedText != result.Query ? $"「{result.MatchedText}」 · {summary}" : summary;
            PlayFirstButton.IsEnabled = true;
            AddWordButton.IsEnabled = !string.IsNullOrWhiteSpace(result.Definitions[0].Expression);

            if (_useFallbackPanel)
            {
                RenderFallbackResult(result, tokenization);
            }
            else
            {
                var (dictCss, html) = BuildResultsHtml(result, tokenization);
                _ = UpdateResultsWebViewAsync(dictCss, html);
            }

            if (allowAutoPlay && _dictionaryService.AutoPlayAudio)
            {
                TriggerAutoPlayAudio(result.Definitions[0]);
            }
        }

        private (string DictCss, string Html) BuildResultsHtml(YomitanLookupResult result, string? tokenization)
        {
            int limit = Math.Max(12, _dictionaryService.MaxEntries);
            var sliced = result.Definitions.Take(limit).ToList();

            var groups = new List<EntryGroup>();
            var groupLookup = new Dictionary<(string Expression, string Reading, bool IsKanji), EntryGroup>();
            var dictCssMap = new Dictionary<string, string>(StringComparer.Ordinal);

            for (int i = 0; i < sliced.Count; i++)
            {
                var def = sliced[i];
                var key = (def.Expression ?? string.Empty, def.Reading ?? string.Empty, def.IsKanji);
                if (!groupLookup.TryGetValue(key, out var group))
                {
                    group = new EntryGroup(key.Item1, key.Item2, i);
                    groupLookup[key] = group;
                    groups.Add(group);
                }
                group.Definitions.Add((i, def));

                if (!string.IsNullOrWhiteSpace(def.Dictionary)
                    && !string.IsNullOrWhiteSpace(def.GlossaryCss)
                    && !dictCssMap.ContainsKey(def.Dictionary))
                {
                    dictCssMap[def.Dictionary] = SanitizeDictionaryCss(def.GlossaryCss);
                }
            }

            var cssBuilder = new StringBuilder();
            foreach (var (dictTitle, safeCss) in dictCssMap)
            {
                if (string.IsNullOrWhiteSpace(safeCss)) continue;
                string escapedTitle = EscapeCssAttributeValue(dictTitle);
                cssBuilder.Append("[data-dictionary=\"").Append(escapedTitle).Append("\"] {\n")
                    .Append(safeCss).Append("\n}\n");
            }

            var htmlBuilder = new StringBuilder();
            foreach (var group in groups)
            {
                htmlBuilder.Append("<div class=\"entry\">");
                htmlBuilder.Append("<div class=\"entry-header\">");
                htmlBuilder.Append("<div class=\"entry-actions\">");
                htmlBuilder.Append("<button type=\"button\" class=\"action-btn\" data-action=\"play\" data-index=\"")
                    .Append(group.PrimaryIndex)
                    .Append("\" title=\"播放发音\" aria-label=\"播放发音\">")
                    .Append(PlayIconSvg)
                    .Append("</button>");
                htmlBuilder.Append("<button type=\"button\" class=\"action-btn\" data-action=\"add\" data-index=\"")
                    .Append(group.PrimaryIndex)
                    .Append("\" title=\"加入 Tampo 生词库\" aria-label=\"加入 Tampo 生词库\">")
                    .Append(AddIconSvg)
                    .Append("</button>");
                htmlBuilder.Append("</div>");
                htmlBuilder.Append("<div class=\"headword\">")
                    .Append(BuildHeadwordHtml(group.Expression, group.Reading))
                    .Append("</div>");
                htmlBuilder.Append("</div>");

                var freqSeen = new HashSet<string>(StringComparer.Ordinal);
                var freqItems = new List<YomitanFrequencyItem>();
                var pitchSeen = new HashSet<string>(StringComparer.Ordinal);
                var pitches = new List<string>();
                foreach (var (_, def) in group.Definitions)
                {
                    foreach (var fi in def.FrequencyItems)
                    {
                        if (string.IsNullOrWhiteSpace(fi.DisplayValue)) continue;
                        string fk = fi.Dictionary + "\0" + fi.DisplayValue;
                        if (freqSeen.Add(fk)) freqItems.Add(fi);
                    }
                    if (!string.IsNullOrWhiteSpace(def.Pitch) && pitchSeen.Add(def.Pitch))
                        pitches.Add(def.Pitch);
                }

                if (freqItems.Count > 0 || pitches.Count > 0)
                {
                    htmlBuilder.Append("<div class=\"tag-row\">");
                    foreach (var fi in freqItems)
                    {
                        htmlBuilder.Append("<span class=\"tag-freq\"><span class=\"tag-freq-label\">")
                            .Append(WebUtility.HtmlEncode(fi.Dictionary))
                            .Append(":</span><span class=\"tag-freq-value\">")
                            .Append(WebUtility.HtmlEncode(fi.DisplayValue))
                            .Append("</span></span>");
                    }
                    foreach (string pitch in pitches)
                    {
                        htmlBuilder.Append("<span class=\"tag-meta tag-pitch\">")
                            .Append(WebUtility.HtmlEncode(pitch))
                            .Append("</span>");
                    }
                    htmlBuilder.Append("</div>");
                }

                htmlBuilder.Append("<ol class=\"definition-list\" data-count=\"").Append(group.Definitions.Count).Append("\">");
                foreach (var (_, def) in group.Definitions)
                {
                    string dictName = string.IsNullOrWhiteSpace(def.Dictionary) ? "词典" : def.Dictionary;
                    htmlBuilder.Append("<li class=\"definition-item\" data-dictionary=\"")
                        .Append(WebUtility.HtmlEncode(dictName))
                        .Append("\">");
                    htmlBuilder.Append("<div class=\"definition-header\">");
                    htmlBuilder.Append("<span class=\"tag-dictionary\">")
                        .Append(WebUtility.HtmlEncode(dictName))
                        .Append("</span>");
                    if (def.IsKanji)
                    {
                        htmlBuilder.Append("<span class=\"tag-meta tag-pos\">汉字</span>");
                    }
                    htmlBuilder.Append("</div>");

                    bool useStructured = _dictionaryService.RenderStructuredContent
                        && !string.IsNullOrWhiteSpace(def.GlossaryHtml)
                        && def.GlossaryHtml.Contains('<');
                    htmlBuilder.Append("<div class=\"gloss-body\">");
                    if (useStructured)
                    {
                        htmlBuilder.Append(SanitizeGlossaryHtml(def.GlossaryHtml));
                    }
                    else
                    {
                        string plain = string.IsNullOrWhiteSpace(def.GlossaryText) ? "暂无释义文本" : def.GlossaryText;
                        htmlBuilder.Append("<div class=\"gloss-plain-item\">")
                            .Append(WebUtility.HtmlEncode(plain).Replace("\r\n", "<br/>").Replace("\n", "<br/>"))
                            .Append("</div>");
                    }
                    htmlBuilder.Append("</div>");
                    htmlBuilder.Append("</li>");
                }
                htmlBuilder.Append("</ol>");
                htmlBuilder.Append("</div>");
            }

            return (cssBuilder.ToString(), htmlBuilder.ToString());
        }

        private static string BuildEmptyStateHtml(string message)
            => $"<div class=\"empty-state\">{WebUtility.HtmlEncode(message)}</div>";

        private static string BuildHeadwordHtml(string expression, string reading)
        {
            if (string.IsNullOrWhiteSpace(expression)) return string.Empty;
            if (string.IsNullOrWhiteSpace(reading) || string.Equals(expression, reading, StringComparison.Ordinal))
                return WebUtility.HtmlEncode(expression);

            int prefix = 0;
            int minLen = Math.Min(expression.Length, reading.Length);
            while (prefix < minLen && expression[prefix] == reading[prefix]) prefix++;

            int suffix = 0;
            int maxSuffix = minLen - prefix;
            while (suffix < maxSuffix && expression[^(suffix + 1)] == reading[^(suffix + 1)]) suffix++;

            string head = expression[..prefix];
            string midExpr = expression.Substring(prefix, expression.Length - prefix - suffix);
            string midRead = reading.Substring(prefix, reading.Length - prefix - suffix);
            string tail = suffix > 0 ? expression[^suffix..] : string.Empty;

            if (midExpr.Length == 0 || midRead.Length == 0)
                return $"<ruby>{WebUtility.HtmlEncode(expression)}<rt>{WebUtility.HtmlEncode(reading)}</rt></ruby>";

            return $"{WebUtility.HtmlEncode(head)}<ruby>{WebUtility.HtmlEncode(midExpr)}<rt>{WebUtility.HtmlEncode(midRead)}</rt></ruby>{WebUtility.HtmlEncode(tail)}";
        }

        private static string SanitizeGlossaryHtml(string glossaryHtml)
        {
            string safe = Regex.Replace(
                glossaryHtml,
                @"<script\b[^>]*>.*?</script>|<iframe\b[^>]*>.*?</iframe>",
                string.Empty,
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            safe = Regex.Replace(safe, @"\son\w+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", string.Empty, RegexOptions.IgnoreCase);
            safe = Regex.Replace(safe, @"\b(href|src)\s*=\s*([""'])\s*(?:javascript|vbscript):[^""']*\2", "$1=$2#$2", RegexOptions.IgnoreCase);
            return safe;
        }

        private static string SanitizeDictionaryCss(string glossaryCss)
        {
            if (string.IsNullOrWhiteSpace(glossaryCss)) return string.Empty;
            string safeCss = Regex.Replace(glossaryCss, @"/\*[\s\S]*?\*/", string.Empty);
            safeCss = safeCss.Replace("\\", string.Empty);
            string prev;
            do
            {
                prev = safeCss;
                safeCss = Regex.Replace(safeCss, @"</?style\b[^>]*>|<script\b[^>]*>.*?</script>", string.Empty, RegexOptions.IgnoreCase | RegexOptions.Singleline);
                safeCss = Regex.Replace(safeCss, @"@import\b[^;]*;?|expression\s*\(|javascript:|vbscript:|url\s*\([^)]*\)", string.Empty, RegexOptions.IgnoreCase);
            }
            while (!string.Equals(prev, safeCss, StringComparison.Ordinal));

            var balanced = new StringBuilder(safeCss.Length);
            int depth = 0;
            foreach (char ch in safeCss)
            {
                if (ch == '{')
                {
                    depth++;
                    balanced.Append(ch);
                }
                else if (ch == '}')
                {
                    if (depth > 0)
                    {
                        depth--;
                        balanced.Append(ch);
                    }
                }
                else
                {
                    balanced.Append(ch);
                }
            }
            while (depth > 0)
            {
                balanced.Append('}');
                depth--;
            }
            return balanced.ToString().Trim();
        }

        private static string EscapeCssAttributeValue(string value)
            => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", string.Empty).Replace("\n", string.Empty);

        private sealed class EntryGroup
        {
            public EntryGroup(string expression, string reading, int primaryIndex)
            {
                Expression = expression;
                Reading = reading;
                PrimaryIndex = primaryIndex;
            }

            public string Expression { get; }
            public string Reading { get; }
            public int PrimaryIndex { get; }
            public List<(int Index, YomitanDefinition Definition)> Definitions { get; } = new();
        }

        private void RenderFallbackEmptyState(string message)
        {
            FallbackResultsPanel.Children.Clear();
            FallbackResultsPanel.Children.Add(new TextBlock
            {
                Text = message,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 56, 0, 0),
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap
            });
        }

        private void RenderFallbackResult(YomitanLookupResult result, string? tokenization)
        {
            FallbackResultsPanel.Children.Clear();
            if (result.Definitions.Count == 0)
            {
                RenderFallbackEmptyState(string.IsNullOrWhiteSpace(tokenization) ? "没有找到词条" : $"没有找到整句词条\n{tokenization}");
                return;
            }
            foreach (var definition in result.Definitions.Take(Math.Max(12, _dictionaryService.MaxEntries)))
            {
                var panel = new StackPanel
                {
                    Spacing = 4,
                    Padding = new Thickness(6, 8, 6, 10)
                };
                var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                heading.Children.Add(new TextBlock { Text = definition.Expression, FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                if (!string.IsNullOrWhiteSpace(definition.Reading) && definition.Reading != definition.Expression)
                    heading.Children.Add(new TextBlock { Text = definition.Reading, FontSize = 14, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
                panel.Children.Add(heading);
                if (!string.IsNullOrWhiteSpace(definition.Dictionary))
                    panel.Children.Add(new TextBlock { Text = definition.Dictionary, FontSize = 11, Opacity = 0.65 });
                panel.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(definition.GlossaryText) ? "暂无释义文本" : definition.GlossaryText,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 14
                });
                FallbackResultsPanel.Children.Add(panel);
            }
        }

        private static void TryOpenExternalUrl(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            if (uri.Scheme is not ("http" or "https")) return;
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.OpenExternalUrl");
            }
        }

        private static Button CreateIconButton(string glyph, string name)
        {
            var button = new Button
            {
                Width = 36,
                Height = 32,
                Padding = new Thickness(0),
                Content = new FontIcon { Glyph = glyph, FontSize = 14 }
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            return button;
        }

        private async Task AddDefinitionAsync(YomitanDefinition definition)
        {
            if (_isClosing || string.IsNullOrWhiteSpace(definition.Expression)) return;
            try
            {
                var database = App.GetService<DatabaseService>();
                var result = await database.AddWordsWithResultAsync(new[] { definition.Expression });
                if (_isClosing) return;
                StatusText.Text = result.InsertedCount > 0 ? "已加入 Tampo 生词库" : "这个词已经在 Tampo 生词库中";
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.AddDefinitionAsync");
                if (!_isClosing) StatusText.Text = "加入生词库失败";
            }
        }

        private async Task PlayAudioAsync(YomitanDefinition definition)
        {
            if (_isClosing) return;
            try
            {
                string path = await _dictionaryService.SaveAudioAsync(definition);
                if (_isClosing) return;
                SoundService.Instance.PlayFile(path);
                StatusText.Text = "正在播放发音";
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.PlayAudioAsync");
                if (!_isClosing) StatusText.Text = ex is InvalidOperationException ? ex.Message : "当前词条没有可用发音";
            }
        }

        private async void PlayFirstButton_Click(object sender, RoutedEventArgs e)
        {
            var definition = _currentResult?.Definitions.FirstOrDefault();
            if (definition != null) await PlayAudioAsync(definition);
        }

        private async void AddWordButton_Click(object sender, RoutedEventArgs e)
        {
            var definition = _currentResult?.Definitions.FirstOrDefault();
            if (definition != null) await AddDefinitionAsync(definition);
        }

        private void ClearQueryButton_Click(object sender, RoutedEventArgs e)
        {
            QueryTextBox.Text = string.Empty;
            QueryTextBox.Focus(FocusState.Programmatic);
        }

        private void ConfigButton_Click(object sender, RoutedEventArgs e)
        {
            ConfigPanel.Visibility = ConfigPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            UpdateConfigPanelHeight();
            UpdateConfigButtonVisual();
        }

        private void OpenDictionaryDirectoryButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = _dictionaryService.DictionaryDirectory;
                Directory.CreateDirectory(dir);
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add(dir);
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.OpenDictionaryDirectory");
                StatusText.Text = "无法打开词典数据目录";
            }
        }

        private void OptionCheckBox_Click(object sender, RoutedEventArgs e)
        {
            _dictionaryService.EnableInflection = InflectionCheckBox.IsChecked == true;
            _dictionaryService.RenderStructuredContent = StructuredContentCheckBox.IsChecked == true;
            if (!string.IsNullOrWhiteSpace(QueryTextBox.Text)) ScheduleLookup(QueryTextBox.Text, allowAutoPlay: false);
        }

        private void AutoPlayAudioToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isLoadingConfig) return;
            _dictionaryService.AutoPlayAudio = AutoPlayAudioToggle.IsOn;
        }

        private async void ImportDictionaryButton_Click(object sender, RoutedEventArgs e) => await ImportDictionaryAsync();

        private async void ImportChromeSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            await ImportChromeSettingsAsync();
        }

        private async Task ImportChromeSettingsAsync()
        {
            try
            {
                StatusText.Text = "正在读取 Chrome 中的 Yomitan 配置";
                var result = await YomitanChromeSettingsImporter.ScanAsync();
                if (!result.SettingsFound)
                {
                    StatusText.Text = result.Message;
                    return;
                }

                int imported = 0;
                if (result.AudioSources.Count > 0)
                {
                    var mappedAudioSources = result.AudioSources
                        .Select(MapAudioSource)
                        .Where(x => x != null)
                        .Cast<StandaloneAudioSourceSetting>()
                        .ToList();
                    if (mappedAudioSources.Count > 0)
                    {
                        foreach (var fallback in _dictionaryService.GetAudioSources().Where(x => x.Id is "jpod101" or "windows"))
                        {
                            string fallbackType = StandaloneDictionaryService.NormalizeAudioSourceType(fallback.Type);
                            bool exists = mappedAudioSources.Any(x =>
                                x.Id.Equals(fallback.Id, StringComparison.OrdinalIgnoreCase)
                                || StandaloneDictionaryService.NormalizeAudioSourceType(x.Type).Equals(fallbackType, StringComparison.OrdinalIgnoreCase));
                            if (!exists) mappedAudioSources.Add(fallback);
                        }
                        _dictionaryService.SetAudioSources(mappedAudioSources);
                        imported += mappedAudioSources.Count;
                    }
                }
                if (TryGetInteger(result, new[] { "maxEntries", "maxResults" }, out var maxEntries))
                {
                    _dictionaryService.MaxEntries = Math.Clamp(maxEntries, 4, 64);
                    imported++;
                }
                if (TryGetBoolean(result, new[] { "enableInflection" }, out var enableInflection))
                {
                    _dictionaryService.EnableInflection = enableInflection;
                    imported++;
                }
                if (TryGetBoolean(result, new[] { "renderStructuredContent", "enableStructuredContent" }, out var renderStructuredContent))
                {
                    _dictionaryService.RenderStructuredContent = renderStructuredContent;
                    imported++;
                }
                if (TryGetBoolean(result, new[] { "autoPlay", "autoPlayAudio" }, out var autoPlay))
                {
                    _dictionaryService.AutoPlayAudio = autoPlay;
                    imported++;
                }

                int matchedDictionaries = await ApplyChromeDictionarySettingsAsync(result.Dictionaries);
                if (result.Dictionaries.Count > 0) imported += matchedDictionaries;
                if (result.Dictionaries.Count > 0)
                {
                    UserPreferenceService.Instance.Set(
                        "Yomitan_ChromeDictionaryCatalog",
                        string.Join(" · ", result.Dictionaries.Select(x => x.Name).Where(x => !string.IsNullOrWhiteSpace(x))));
                }

                LoadConfigFields();
                await InitializeDictionaryAsync(false);
                string dictionaryStatus = result.Dictionaries.Count == 0
                    ? string.Empty
                    : matchedDictionaries == result.Dictionaries.Count
                        ? $"已同步 {matchedDictionaries} 本词典顺序"
                        : $"Chrome 中检测到 {result.Dictionaries.Count} 本词典，当前软件已匹配 {matchedDictionaries} 本，未匹配词典仍需导入 ZIP";
                StatusText.Text = imported == 0
                    ? $"{result.Message} 未发现可映射到软件的配置项"
                    : $"已从 Chrome 导入 {imported} 项设置。{dictionaryStatus}";
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "已取消读取 Chrome 配置";
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.ImportChromeSettingsAsync");
                StatusText.Text = "读取 Chrome 配置失败";
            }
        }

        private static StandaloneAudioSourceSetting? MapAudioSource(YomitanChromeAudioSourceSetting source)
        {
            string rawType = source.Type?.Trim().ToLowerInvariant() ?? string.Empty;
            if (rawType.Length == 0) return null;

            string normalized = StandaloneDictionaryService.NormalizeAudioSourceType(rawType);
            string url = source.Url?.Trim() ?? string.Empty;
            string voice = source.Voice?.Trim() ?? string.Empty;

            if (normalized is "custom" or "custom-json")
            {
                if (string.IsNullOrWhiteSpace(url)) return null;
                string probe = Regex.Replace(url, @"\{(term|expression|reading|text|language)\}", "test", RegexOptions.IgnoreCase);
                if (!Uri.TryCreate(probe, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    return null;
            }

            string id = normalized switch
            {
                "jpod101" => "jpod101",
                "text-to-speech-reading" when string.IsNullOrWhiteSpace(voice) => "windows",
                _ => "chrome-" + Math.Abs((long)HashCode.Combine(normalized, url, voice))
            };

            string name = normalized switch
            {
                "jpod101" => "JapanesePod101",
                "language-pod-101" => "LanguagePod101",
                "jisho" => "Jisho.org",
                "lingua-libre" => "Lingua Libre",
                "wiktionary" => "Wiktionary",
                "text-to-speech" => "Windows 语音 (词条)",
                "text-to-speech-reading" => "Windows 语音 (读音)",
                "custom-json" => "Chrome 自定义 JSON 发音源",
                _ => "Chrome 自定义发音源"
            };

            return new StandaloneAudioSourceSetting
            {
                Id = id,
                Name = name,
                Type = normalized,
                UrlTemplate = url,
                Voice = voice,
                Enabled = true
            };
        }

        private async Task<int> ApplyChromeDictionarySettingsAsync(IReadOnlyList<YomitanChromeDictionarySetting> settings)
        {
            if (settings.Count == 0) return 0;
            var local = (await _dictionaryService.GetAllDictionariesAsync()).ToList();
            int matched = 0;
            for (int i = 0; i < settings.Count; i++)
            {
                var setting = settings[i];
                var dictionary = local.FirstOrDefault(x => x.Title.Equals(setting.Name, StringComparison.OrdinalIgnoreCase)
                    || x.Title.Contains(setting.Name, StringComparison.OrdinalIgnoreCase)
                    || setting.Name.Contains(x.Title, StringComparison.OrdinalIgnoreCase));
                if (dictionary == null) continue;
                await _dictionaryService.SetDictionaryEnabledAsync(dictionary.Id, setting.Enabled);
                await _dictionaryService.SetDictionaryPriorityAsync(dictionary.Id, i);
                matched++;
            }
            return matched;
        }

        private static bool TryGetInteger(YomitanChromeSettingsImportResult result, IEnumerable<string> keys, out int value)
        {
            foreach (var key in keys)
            {
                if (result.TryGetInteger(key, out value)) return true;
            }
            value = 0;
            return false;
        }

        private static bool TryGetBoolean(YomitanChromeSettingsImportResult result, IEnumerable<string> keys, out bool value)
        {
            foreach (var key in keys)
            {
                if (result.TryGetBoolean(key, out value)) return true;
            }
            value = false;
            return false;
        }

        private async Task InitializeDictionaryAsync(bool showStatus)
        {
            if (_isClosing || _isRefreshingDictionaryList) return;
            _isRefreshingDictionaryList = true;
            try
            {
                if (showStatus) StatusText.Text = "正在准备本地词典";
                await _dictionaryService.InitializeAsync();
                _dictionaries = (await _dictionaryService.GetAllDictionariesAsync()).ToList();
                DictionaryItemsControl.ItemsSource = null;
                DictionaryItemsControl.ItemsSource = _dictionaries;
                RefreshAudioSourcesUi(_dictionaryService.GetAudioSources());
                UpdateDictionarySummary(_dictionaries);
                if (showStatus)
                {
                    StatusText.Text = _dictionaries.Any(x => x.Enabled) ? "本地词典已准备就绪" : "请选择词典文件导入";
                }
                else if (string.IsNullOrWhiteSpace(QueryTextBox.Text) && string.IsNullOrWhiteSpace(StatusText.Text))
                {
                    int enabledCount = _dictionaries.Count(x => x.Enabled);
                    StatusText.Text = enabledCount == 0 ? "尚未导入词典" : $"已加载 {enabledCount} 本本地词典";
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.InitializeDictionaryAsync");
                StatusText.Text = "本地词典初始化失败";
            }
            finally
            {
                _isRefreshingDictionaryList = false;
            }
        }

        private void UpdateDictionarySummary(IReadOnlyList<StandaloneDictionaryInfo>? dictionaries = null)
        {
            var allDictionaries = dictionaries ?? _dictionaries;
            var enabledDictionaries = allDictionaries.Where(x => x.Enabled).ToList();
            string chromeCatalog = UserPreferenceService.Instance.Get("Yomitan_ChromeDictionaryCatalog", string.Empty);
            DictionarySummaryText.Text = allDictionaries.Count == 0
                ? (string.IsNullOrWhiteSpace(chromeCatalog) ? "尚未导入词典" : $"Chrome 配置记录了 {chromeCatalog}")
                : $"已导入 {allDictionaries.Count} 本词典，启用 {enabledDictionaries.Count} 本 · {string.Join(" · ", enabledDictionaries.Select(x => x.Title).Take(4))}";
        }

        private void SaveConfigButton_Click(object sender, RoutedEventArgs e)
        {
            if (!double.IsNaN(MaxEntriesBox.Value))
                _dictionaryService.MaxEntries = (int)Math.Round(Math.Clamp(MaxEntriesBox.Value, 4, 64));
            _dictionaryService.EnableInflection = InflectionCheckBox.IsChecked == true;
            _dictionaryService.RenderStructuredContent = StructuredContentCheckBox.IsChecked == true;
            _dictionaryService.AutoPlayAudio = AutoPlayAudioToggle.IsOn;
            _dictionaryService.SetAudioSources(_audioSources);
            StatusText.Text = "本地查词配置已保存";
            _ = InitializeDictionaryAsync(false);
            if (!string.IsNullOrWhiteSpace(QueryTextBox.Text)) ScheduleLookup(QueryTextBox.Text, allowAutoPlay: false, immediate: true);
        }

        private void LoadConfigFields()
        {
            _isLoadingConfig = true;
            try
            {
                DictionaryDirectoryTextBox.Text = _dictionaryService.DictionaryDirectory;
                MaxEntriesBox.Value = _dictionaryService.MaxEntries;
                AutoPlayAudioToggle.IsOn = _dictionaryService.AutoPlayAudio;
                InflectionCheckBox.IsChecked = _dictionaryService.EnableInflection;
                StructuredContentCheckBox.IsChecked = _dictionaryService.RenderStructuredContent;
                RefreshAudioSourcesUi(_dictionaryService.GetAudioSources());
            }
            finally
            {
                _isLoadingConfig = false;
            }
        }

        private void RefreshAudioSourcesUi(IEnumerable<StandaloneAudioSourceSetting> sources)
        {
            _isUpdatingAudioUi = true;
            try
            {
                _audioSources = sources.Select((x, index) => new StandaloneAudioSourceSetting
                {
                    Id = x.Id,
                    Name = x.Name,
                    Type = StandaloneDictionaryService.NormalizeAudioSourceType(x.Type),
                    UrlTemplate = x.UrlTemplate,
                    Voice = x.Voice,
                    Enabled = x.Enabled,
                    Order = index
                }).ToList();

                AudioSourcesItemsControl.ItemsSource = null;
                AudioSourcesItemsControl.ItemsSource = _audioSources;

                var enabledSources = _audioSources.Where(x => x.Enabled).ToList();
                AudioSourceComboBox.Items.Clear();
                if (enabledSources.Count == 0)
                {
                    AudioSourceComboBox.IsEnabled = false;
                    AudioSourceComboBox.Items.Add(new ComboBoxItem { Content = "未启用任何发音源", Tag = string.Empty });
                    AudioSourceComboBox.SelectedIndex = 0;
                }
                else
                {
                    AudioSourceComboBox.IsEnabled = true;
                    foreach (var source in enabledSources)
                    {
                        AudioSourceComboBox.Items.Add(new ComboBoxItem
                        {
                            Content = $"{source.Name} ({source.DisplayType})",
                            Tag = source.Id
                        });
                    }
                    AudioSourceComboBox.SelectedIndex = 0;
                }
            }
            finally
            {
                _isUpdatingAudioUi = false;
            }
        }

        private void AudioSourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingAudioUi) return;
            if (AudioSourceComboBox.SelectedItem is not ComboBoxItem item || item.Tag is not string selectedId || string.IsNullOrWhiteSpace(selectedId))
                return;

            int index = _audioSources.FindIndex(x => x.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase));
            if (index <= 0) return;

            var selected = _audioSources[index];
            _audioSources.RemoveAt(index);
            _audioSources.Insert(0, selected);
            _dictionaryService.SetAudioSources(_audioSources);
            RefreshAudioSourcesUi(_audioSources);
            StatusText.Text = $"已将首选发音源设为 {selected.Name}";
        }

        private async void DictionaryEnabled_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isRefreshingDictionaryList) return;
            if (sender is ToggleSwitch toggle && toggle.Tag is StandaloneDictionaryInfo dictionary)
            {
                if (dictionary.Enabled == toggle.IsOn) return;
                dictionary.Enabled = toggle.IsOn;
                await _dictionaryService.SetDictionaryEnabledAsync(dictionary.Id, toggle.IsOn);
                UpdateDictionarySummary();
            }
        }

        private async void DictionaryMoveUp_Click(object sender, RoutedEventArgs e) => await MoveDictionaryAsync(sender, -1);
        private async void DictionaryMoveDown_Click(object sender, RoutedEventArgs e) => await MoveDictionaryAsync(sender, 1);

        private async Task MoveDictionaryAsync(object sender, int delta)
        {
            if (sender is not Button button || button.Tag is not StandaloneDictionaryInfo dictionary) return;
            int index = _dictionaries.FindIndex(x => x.Id == dictionary.Id);
            int target = index + delta;
            if (index < 0 || target < 0 || target >= _dictionaries.Count) return;
            (_dictionaries[index], _dictionaries[target]) = (_dictionaries[target], _dictionaries[index]);
            for (int i = 0; i < _dictionaries.Count; i++)
                await _dictionaryService.SetDictionaryPriorityAsync(_dictionaries[i].Id, i);
            await InitializeDictionaryAsync(false);
        }

        private async void DictionaryRemove_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is StandaloneDictionaryInfo dictionary)
            {
                await _dictionaryService.RemoveDictionaryAsync(dictionary.Id);
                await InitializeDictionaryAsync(false);
                StatusText.Text = $"已移除词典 {dictionary.Title}";
            }
        }

        private void AudioSourceEnabled_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingAudioUi) return;
            if (sender is ToggleSwitch toggle && toggle.Tag is StandaloneAudioSourceSetting source)
            {
                if (source.Enabled == toggle.IsOn) return;
                var target = _audioSources.FirstOrDefault(x => x.Id == source.Id);
                if (target == null) return;
                target.Enabled = toggle.IsOn;
                _dictionaryService.SetAudioSources(_audioSources);
                RefreshAudioSourcesUi(_audioSources);
            }
        }

        private void AudioSourceMoveUp_Click(object sender, RoutedEventArgs e) => MoveAudioSource(sender, -1);
        private void AudioSourceMoveDown_Click(object sender, RoutedEventArgs e) => MoveAudioSource(sender, 1);

        private void MoveAudioSource(object sender, int delta)
        {
            if (sender is not Button button || button.Tag is not StandaloneAudioSourceSetting source) return;
            int index = _audioSources.FindIndex(x => x.Id == source.Id);
            int target = index + delta;
            if (index < 0 || target < 0 || target >= _audioSources.Count) return;
            (_audioSources[index], _audioSources[target]) = (_audioSources[target], _audioSources[index]);
            _dictionaryService.SetAudioSources(_audioSources);
            RefreshAudioSourcesUi(_audioSources);
        }

        private void AudioSourceRemove_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not StandaloneAudioSourceSetting source) return;
            if (_audioSources.Count <= 1)
            {
                StatusText.Text = "至少保留一个发音源";
                return;
            }
            _audioSources = _audioSources.Where(x => x.Id != source.Id).ToList();
            _dictionaryService.SetAudioSources(_audioSources);
            RefreshAudioSourcesUi(_audioSources);
            StatusText.Text = $"已移除发音源 {source.Name}";
        }

        private async void AddAudioSourceButton_Click(object sender, RoutedEventArgs e)
            => await ShowAudioSourceEditorDialogAsync(null);

        private async void AudioSourceEdit_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is StandaloneAudioSourceSetting source)
                await ShowAudioSourceEditorDialogAsync(source);
        }

        private async Task ShowAudioSourceEditorDialogAsync(StandaloneAudioSourceSetting? existing)
        {
            bool isEdit = existing != null;
            var typeOptions = StandaloneDictionaryService.GetSupportedAudioSourceTypes();
            string initialType = isEdit
                ? StandaloneDictionaryService.NormalizeAudioSourceType(existing!.Type)
                : "custom";

            var typeCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var opt in typeOptions)
            {
                typeCombo.Items.Add(new ComboBoxItem { Content = opt.DisplayName, Tag = opt.Type });
            }
            typeCombo.SelectedIndex = Math.Max(0, typeOptions.ToList().FindIndex(x => x.Type == initialType));

            var nameBox = new TextBox
            {
                Text = isEdit ? existing!.Name : string.Empty,
                PlaceholderText = "例如：自定义日语音频"
            };
            bool nameManuallyEdited = isEdit && !string.IsNullOrWhiteSpace(existing!.Name);
            nameBox.TextChanged += (s, e) =>
            {
                if (!string.IsNullOrWhiteSpace(nameBox.Text)) nameManuallyEdited = true;
            };

            var urlBox = new TextBox
            {
                Text = isEdit ? existing!.UrlTemplate : string.Empty,
                PlaceholderText = "https://example.com/audio?term={term}&reading={reading}",
                TextWrapping = TextWrapping.Wrap
            };
            var urlHint = new TextBlock
            {
                FontSize = 12,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap
            };
            var urlPanel = new StackPanel
            {
                Spacing = 6,
                Children = { new TextBlock { Text = "音频 URL 模板" }, urlBox, urlHint }
            };

            var voiceCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            voiceCombo.Items.Add(new ComboBoxItem { Content = "自动选择日语语音", Tag = string.Empty });
            var voices = StandaloneDictionaryService.GetAvailableSpeechVoices(forceRefresh: true);
            string initialVoice = isEdit ? existing!.Voice : string.Empty;
            int selectedVoiceIndex = 0;
            for (int i = 0; i < voices.Count; i++)
            {
                var voice = voices[i];
                voiceCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{voice.DisplayName} ({voice.Language})",
                    Tag = voice.Id
                });
                if (!string.IsNullOrWhiteSpace(initialVoice)
                    && (voice.Id.Equals(initialVoice, StringComparison.OrdinalIgnoreCase)
                        || voice.DisplayName.Equals(initialVoice, StringComparison.OrdinalIgnoreCase)))
                {
                    selectedVoiceIndex = i + 1;
                }
            }
            voiceCombo.SelectedIndex = selectedVoiceIndex;
            var voicePanel = new StackPanel
            {
                Spacing = 6,
                Children = { new TextBlock { Text = "本机语音" }, voiceCombo }
            };

            var previewStatus = new TextBlock
            {
                Text = string.Empty,
                FontSize = 12,
                Opacity = 0.68,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            var previewButton = CreateIconButton("\uE767", "试听发音源");
            previewButton.Width = 36;
            previewButton.Height = 32;
            var previewRow = new Grid { ColumnSpacing = 8 };
            previewRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            previewRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(previewButton, 0);
            Grid.SetColumn(previewStatus, 1);
            previewRow.Children.Add(previewButton);
            previewRow.Children.Add(previewStatus);

            var errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 220, 68, 55)),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };

            StandaloneAudioSourceTypeOption GetSelectedTypeOption()
            {
                string tag = (typeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "custom";
                return typeOptions.FirstOrDefault(x => x.Type == tag) ?? typeOptions[0];
            }

            void UpdateDynamicFields(bool updateDefaultName)
            {
                var opt = GetSelectedTypeOption();
                urlPanel.Visibility = opt.NeedsUrl ? Visibility.Visible : Visibility.Collapsed;
                voicePanel.Visibility = opt.NeedsVoice ? Visibility.Visible : Visibility.Collapsed;
                urlHint.Text = opt.Type == "custom-json"
                    ? "返回需符合 Yomitan custom audioSources JSON 格式；支持 {term}、{reading}、{expression}、{text}、{language} 占位符。"
                    : "支持 {term}、{reading}、{expression}、{text}、{language} 占位符。";
                if (updateDefaultName && !nameManuallyEdited)
                {
                    nameBox.Text = opt.DefaultName;
                    nameManuallyEdited = false;
                }
                errorText.Visibility = Visibility.Collapsed;
            }

            typeCombo.SelectionChanged += (s, e) => UpdateDynamicFields(updateDefaultName: true);
            UpdateDynamicFields(updateDefaultName: !isEdit);

            bool ValidateUrlTemplate(StandaloneAudioSourceTypeOption opt, out string message)
            {
                message = string.Empty;
                if (!opt.NeedsUrl) return true;
                string raw = urlBox.Text?.Trim() ?? string.Empty;
                if (raw.Length == 0)
                {
                    message = "请填写音频 URL 模板。";
                    return false;
                }
                string probe = Regex.Replace(raw, @"\{(term|expression|reading|text|language)\}", "test", RegexOptions.IgnoreCase);
                if (!Uri.TryCreate(probe, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                {
                    message = "URL 模板必须以 http:// 或 https:// 开头且格式有效。";
                    return false;
                }
                return true;
            }

            previewButton.Click += async (s, e) =>
            {
                var opt = GetSelectedTypeOption();
                if (!ValidateUrlTemplate(opt, out string validationError))
                {
                    previewStatus.Text = validationError;
                    return;
                }

                var firstDef = _currentResult?.Definitions.FirstOrDefault();
                string sampleExpr = !string.IsNullOrWhiteSpace(firstDef?.Expression)
                    ? firstDef!.Expression
                    : (!string.IsNullOrWhiteSpace(QueryTextBox.Text) ? QueryTextBox.Text.Trim() : "食べる");
                string sampleReading = !string.IsNullOrWhiteSpace(firstDef?.Reading)
                    ? firstDef!.Reading
                    : (sampleExpr == "食べる" ? "たべる" : sampleExpr);

                var tempSource = new StandaloneAudioSourceSetting
                {
                    Id = isEdit ? existing!.Id : "preview-temp",
                    Name = string.IsNullOrWhiteSpace(nameBox.Text) ? opt.DefaultName : nameBox.Text.Trim(),
                    Type = opt.Type,
                    UrlTemplate = opt.NeedsUrl ? (urlBox.Text?.Trim() ?? string.Empty) : string.Empty,
                    Voice = opt.NeedsVoice ? ((voiceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty) : string.Empty,
                    Enabled = true
                };

                previewButton.IsEnabled = false;
                previewStatus.Text = $"正在试听「{sampleExpr}」...";
                try
                {
                    string path = await _dictionaryService.PreviewAudioSourceAsync(tempSource, sampleExpr, sampleReading);
                    SoundService.Instance.PlayFile(path);
                    previewStatus.Text = $"已播放「{sampleExpr}」";
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "YomitanLookupWindow.PreviewAudioSource");
                    previewStatus.Text = ex is InvalidOperationException ? ex.Message : "试听失败";
                }
                finally
                {
                    previewButton.IsEnabled = true;
                }
            };

            double dialogMaxWidth = Math.Max(240d, Math.Floor(RootGrid.ActualWidth - 24d));
            double hPad = dialogMaxWidth < 380d ? 32d : 48d;
            double contentWidth = Math.Max(180d, dialogMaxWidth - hPad);
            double maxContentHeight = Math.Max(180d, Math.Floor(RootGrid.ActualHeight - 160d));

            typeCombo.MaxWidth = contentWidth;
            nameBox.MaxWidth = contentWidth;
            urlBox.MaxWidth = contentWidth;
            voiceCombo.MaxWidth = contentWidth;

            var formPanel = new StackPanel
            {
                Spacing = 10,
                Width = contentWidth,
                Children =
                {
                    new TextBlock { Text = "类型" }, typeCombo,
                    new TextBlock { Text = "名称" }, nameBox,
                    urlPanel,
                    voicePanel,
                    previewRow,
                    errorText
                }
            };

            var dialog = new ContentDialog
            {
                Title = isEdit ? "编辑发音源" : "添加发音源",
                Content = new ScrollViewer
                {
                    Content = formPanel,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    MaxHeight = maxContentHeight
                },
                PrimaryButtonText = "\uE74E",
                CloseButtonText = "\uE711",
                PrimaryButtonStyle = CreateDialogIconButtonStyle(),
                CloseButtonStyle = CreateDialogIconButtonStyle(),
                XamlRoot = Content.XamlRoot,
                RequestedTheme = RootGrid.ActualTheme
            };

            DialogHelper.ApplyTheme(dialog, Content.XamlRoot);
            dialog.RequestedTheme = RootGrid.ActualTheme;
            DialogHelper.ApplyResponsiveSizing(dialog, Content.XamlRoot);

            dialog.PrimaryButtonClick += (s, args) =>
            {
                var opt = GetSelectedTypeOption();
                if (!ValidateUrlTemplate(opt, out string validationError))
                {
                    errorText.Text = validationError;
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }
                errorText.Visibility = Visibility.Collapsed;
            };

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;

            var selectedOpt = GetSelectedTypeOption();
            string finalName = string.IsNullOrWhiteSpace(nameBox.Text) ? selectedOpt.DefaultName : nameBox.Text.Trim();
            string finalUrl = selectedOpt.NeedsUrl ? (urlBox.Text?.Trim() ?? string.Empty) : string.Empty;
            string finalVoice = selectedOpt.NeedsVoice ? ((voiceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty) : string.Empty;

            if (isEdit)
            {
                var target = _audioSources.FirstOrDefault(x => x.Id == existing!.Id);
                if (target != null)
                {
                    target.Name = finalName;
                    target.Type = selectedOpt.Type;
                    target.UrlTemplate = finalUrl;
                    target.Voice = finalVoice;
                }
                StatusText.Text = $"已更新发音源 {finalName}";
            }
            else
            {
                _audioSources.Add(new StandaloneAudioSourceSetting
                {
                    Id = "custom-" + Guid.NewGuid().ToString("N"),
                    Name = finalName,
                    Type = selectedOpt.Type,
                    UrlTemplate = finalUrl,
                    Voice = finalVoice,
                    Enabled = true,
                    Order = _audioSources.Count
                });
                StatusText.Text = $"已添加发音源 {finalName}";
            }

            _dictionaryService.SetAudioSources(_audioSources);
            RefreshAudioSourcesUi(_audioSources);
        }

        private static Style CreateDialogIconButtonStyle()
        {
            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.FontFamilyProperty, new FontFamily("Segoe Fluent Icons")));
            style.Setters.Add(new Setter(Control.FontSizeProperty, 18d));
            style.Setters.Add(new Setter(Control.MinWidthProperty, 48d));
            style.Setters.Add(new Setter(Control.WidthProperty, 48d));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
            style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            return style;
        }

        private void TopmostButton_Click(object sender, RoutedEventArgs e)
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsAlwaysOnTop = !presenter.IsAlwaysOnTop;
            UpdateTopmostUi();
        }

        private void UpdateTopmostUi()
        {
            bool isTopmost = AppWindow.Presenter is OverlappedPresenter presenter && presenter.IsAlwaysOnTop;
            TopmostIcon.Glyph = isTopmost ? "\uE77A" : "\uE840";
            ToolTipService.SetToolTip(TopmostButton, isTopmost ? "取消置顶" : "窗口置顶");
        }

        private async Task ImportDictionaryAsync()
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.FileTypeFilter.Add(".zip");
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                var files = await picker.PickMultipleFilesAsync();
                if (files == null || files.Count == 0) return;
                StatusText.Text = $"正在导入 {files.Count} 本词典";
                var imported = new List<string>();
                foreach (var file in files)
                {
                    imported.Add(await _dictionaryService.ImportAsync(file.Path));
                }
                StatusText.Text = $"已导入 {imported.Count} 本词典";
                await InitializeDictionaryAsync(false);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.ImportDictionaryAsync");
                StatusText.Text = ex is InvalidDataException ? ex.Message : "词典导入失败";
            }
        }

        private void ClearResults()
        {
            CancelAutoPlay();
            int enabledCount = _dictionaries.Count(x => x.Enabled);
            StatusText.Text = enabledCount == 0 ? "尚未导入词典" : $"已加载 {enabledCount} 本本地词典";
            PlayFirstButton.IsEnabled = false;
            AddWordButton.IsEnabled = false;
            if (_useFallbackPanel) RenderFallbackEmptyState("输入内容开始查词");
            else _ = UpdateResultsWebViewAsync(string.Empty, BuildEmptyStateHtml("输入内容开始查词"));
        }

        private void RestoreWindowGeometry()
        {
            int width = UserPreferenceService.Instance.GetInt("Yomitan_Window_Width", 520);
            int height = UserPreferenceService.Instance.GetInt("Yomitan_Window_Height", 760);
            int x = UserPreferenceService.Instance.GetInt("Yomitan_Window_X", -1);
            int y = UserPreferenceService.Instance.GetInt("Yomitan_Window_Y", -1);
            var display = DisplayArea.Primary?.WorkArea ?? new RectInt32(0, 0, 1920, 1080);
            width = Math.Clamp(width, 320, display.Width);
            height = Math.Clamp(height, 360, display.Height);
            if (x < display.X - width + 100 || x > display.X + display.Width - 100 || y < display.Y || y > display.Y + display.Height - 80)
            {
                x = display.X + display.Width - width - 40;
                y = display.Y + (display.Height - height) / 2;
            }
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = UserPreferenceService.Instance.GetBool("Yomitan_Window_Topmost", false);
            }
        }

        private void SaveWindowGeometry()
        {
            try
            {
                if (AppWindow.Presenter is not OverlappedPresenter presenter || presenter.State != OverlappedPresenterState.Restored) return;
                var pos = AppWindow.Position;
                var size = AppWindow.Size;
                UserPreferenceService.Instance.SetInt("Yomitan_Window_X", pos.X);
                UserPreferenceService.Instance.SetInt("Yomitan_Window_Y", pos.Y);
                UserPreferenceService.Instance.SetInt("Yomitan_Window_Width", size.Width);
                UserPreferenceService.Instance.SetInt("Yomitan_Window_Height", size.Height);
                UserPreferenceService.Instance.SetBool("Yomitan_Window_Topmost", presenter.IsAlwaysOnTop);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.SaveWindowGeometry");
            }
        }

        private void UpdateTitleBarTheme(ElementTheme theme)
        {
            try
            {
                if (!AppWindowTitleBar.IsCustomizationSupported()) return;
                var titleBar = AppWindow.TitleBar;
                titleBar.ExtendsContentIntoTitleBar = true;
                bool dark = theme == ElementTheme.Dark || (theme == ElementTheme.Default && RootGrid.ActualTheme == ElementTheme.Dark);
                var fallbackBg = dark ? ColorHelper.FromArgb(255, 32, 32, 32) : ColorHelper.FromArgb(255, 243, 243, 243);
                titleBar.BackgroundColor = fallbackBg;
                titleBar.InactiveBackgroundColor = fallbackBg;
                titleBar.ForegroundColor = dark ? Colors.White : ColorHelper.FromArgb(255, 28, 28, 28);
                titleBar.InactiveForegroundColor = dark ? ColorHelper.FromArgb(255, 138, 138, 138) : ColorHelper.FromArgb(255, 148, 148, 148);
                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                if (dark)
                {
                    titleBar.ButtonForegroundColor = Colors.White;
                    titleBar.ButtonHoverForegroundColor = Colors.White;
                    titleBar.ButtonPressedForegroundColor = Colors.White;
                    titleBar.ButtonInactiveForegroundColor = ColorHelper.FromArgb(255, 138, 138, 138);
                    titleBar.ButtonHoverBackgroundColor = ColorHelper.FromArgb(24, 255, 255, 255);
                    titleBar.ButtonPressedBackgroundColor = ColorHelper.FromArgb(42, 255, 255, 255);
                }
                else
                {
                    var lightFg = ColorHelper.FromArgb(255, 28, 28, 28);
                    titleBar.ButtonForegroundColor = lightFg;
                    titleBar.ButtonHoverForegroundColor = lightFg;
                    titleBar.ButtonPressedForegroundColor = lightFg;
                    titleBar.ButtonInactiveForegroundColor = ColorHelper.FromArgb(255, 148, 148, 148);
                    titleBar.ButtonHoverBackgroundColor = ColorHelper.FromArgb(16, 0, 0, 0);
                    titleBar.ButtonPressedBackgroundColor = ColorHelper.FromArgb(28, 0, 0, 0);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.UpdateTitleBarTheme");
            }
        }

        private void SetWindowIcon()
        {
            try
            {
                string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
                if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "YomitanLookupWindow.SetWindowIcon");
            }
        }
    }
}
