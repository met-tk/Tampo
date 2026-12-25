using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NihongoVocab.Models;
using NihongoVocab.Services;

namespace NihongoVocab.ViewModels
{
    public partial class AllWordsViewModel : ObservableObject
    {
        private readonly DatabaseService _databaseService;

        [ObservableProperty]
        private string _searchText = string.Empty;

        [ObservableProperty]
        private string _selectedStateFilter = "All";

        [ObservableProperty]
        private string _selectedDimension = "Month";

        [ObservableProperty]
        private bool _isFlatLevelMode = false;

        [ObservableProperty]
        private DateHierarchyNode? _selectedNode;

        [ObservableProperty]
        private bool _isTimeSliceActive;

        [ObservableProperty]
        private string _selectedNodeTitle = LocalizationService.Instance.GetString("AllTimePanoramicOverview", "全部时间（全量总览）");

        [ObservableProperty]
        private int _sliceTotalCount;

        [ObservableProperty]
        private int _sliceNewCount;

        [ObservableProperty]
        private int _sliceLearningCount;

        [ObservableProperty]
        private int _sliceReviewingCount;

        [ObservableProperty]
        private int _sliceMasteredCount;

        [ObservableProperty]
        private int _totalCount;

        [ObservableProperty]
        private int _newCount;

        [ObservableProperty]
        private int _learningCount;

        [ObservableProperty]
        private int _reviewingCount;

        [ObservableProperty]
        private int _masteredCount;

        [ObservableProperty]
        private int _unarchivedCount;

        [ObservableProperty]
        private int _archivedCount;

        [ObservableProperty]
        private WordList? _selectedWordList;

        [ObservableProperty]
        private string _bottomPanelMode = "TimeSlice";

        [ObservableProperty]
        private string _statusMessage = string.Empty;

        public ObservableCollection<Word> AllWords { get; } = new();
        public ObservableCollection<Word> DisplayWords { get; } = new();
        public ObservableCollection<DateHierarchyNode> DateTreeNodes { get; } = new();
        public ObservableCollection<WordList> WordLists { get; } = new();
        public event Action? TreeRebuilt;

        private readonly System.Threading.SemaphoreSlim _loadLock = new(1, 1);

        public string PageTitle => LocalizationService.Instance.GetString("NavAllWords", "词库");
        public string RefreshButtonText => LocalizationService.Instance.GetString("ButtonRefreshData", "刷新数据");
        public string TimeSliceTitle => LocalizationService.Instance.GetString("TimeSliceTitle", "时间节点切片");
        public string TimeSliceTip => LocalizationService.Instance.GetString("TimeSliceTip", "点击时间节点可筛选该区间导入的词汇");
        public string DimensionYearText => LocalizationService.Instance.GetString("DimensionYear", "按年分类");
        public string DimensionQuarterText => LocalizationService.Instance.GetString("DimensionQuarter", "按季分类");
        public string DimensionMonthText => LocalizationService.Instance.GetString("DimensionMonth", "按月分类");
        public string DimensionWeekText => LocalizationService.Instance.GetString("DimensionWeek", "按周分类");
        public string DimensionDayText => LocalizationService.Instance.GetString("DimensionDay", "按日分类");
        public string FlatLevelModeText => LocalizationService.Instance.GetString("FlatLevelMode", "仅显示当前层级（单层扁平模式）");
        public string TimeSliceSelectedLabel => LocalizationService.Instance.GetString("TimeSliceSelectedLabel", "时间切片筛选状态");
        public string SliceNewText => LocalizationService.Instance.GetString("SliceNew", "未学");
        public string SliceLearningText => LocalizationService.Instance.GetString("SliceLearning", "学习");
        public string SliceReviewingText => LocalizationService.Instance.GetString("SliceReviewing", "复习");
        public string SliceMasteredText => LocalizationService.Instance.GetString("SliceMastered", "掌握");
        public string ButtonPackSliceToListText => LocalizationService.Instance.GetString("ButtonPackSliceToList", "打包此切片为新词单");
        public string ButtonClearSliceText => LocalizationService.Instance.GetString("ButtonClearSlice", "清除时间切片，查看全部");
        public string FilterAllText => LocalizationService.Instance.GetString("FilterAll", "全部");
        public string FilterNewText => string.Format(LocalizationService.Instance.GetString("FilterNewFormat", "未学习 ({0})"), NewCount);
        public string FilterLearningText => string.Format(LocalizationService.Instance.GetString("FilterLearningFormat", "学习中 ({0})"), LearningCount);
        public string FilterReviewText => string.Format(LocalizationService.Instance.GetString("FilterReviewFormat", "复习中 ({0})"), ReviewingCount);
        public string FilterMasteredText => string.Format(LocalizationService.Instance.GetString("FilterMasteredFormat", "已掌握 ({0})"), MasteredCount);
        public string FilterUnarchivedText => string.Format(LocalizationService.Instance.GetString("FilterUnarchivedFormat", "未归档 ({0})"), UnarchivedCount);
        public string FilterArchivedText => string.Format(LocalizationService.Instance.GetString("FilterArchivedFormat", "已归档 ({0})"), ArchivedCount);
        public string CustomListsTitle => LocalizationService.Instance.GetString("CustomListsTitle", "自定义专属词单");
        public string CustomListsSubTitle => LocalizationService.Instance.GetString("CustomListsSubTitle", "选择词单可查看与管理词单词汇");
        public string TabTimeSliceText => LocalizationService.Instance.GetString("TabTimeSliceText", "时间切片");
        public string TabCustomListsText => LocalizationService.Instance.GetString("TabCustomListsText", "专属词单");
        public string SearchWordsPlaceholder => LocalizationService.Instance.GetString("SearchWordsPlaceholder", "输入单词查找...");
        public string SelectAllResultsText => LocalizationService.Instance.GetString("SelectAllResults", "全选当前结果");
        public string RightClickActionHint => LocalizationService.Instance.GetString("RightClickActionHint", "多选单词后右键已选词弹出操作菜单");
        public string ButtonCreateCustomListText => LocalizationService.Instance.GetString("ButtonCreateCustomList", "新建自选词单");
        public string NextReviewLabel => LocalizationService.Instance.GetString("NextReviewLabel", "下次复习");

        partial void OnNewCountChanged(int value) => OnPropertyChanged(nameof(FilterNewText));
        partial void OnLearningCountChanged(int value) => OnPropertyChanged(nameof(FilterLearningText));
        partial void OnReviewingCountChanged(int value) => OnPropertyChanged(nameof(FilterReviewText));
        partial void OnMasteredCountChanged(int value) => OnPropertyChanged(nameof(FilterMasteredText));
        partial void OnUnarchivedCountChanged(int value) => OnPropertyChanged(nameof(FilterUnarchivedText));
        partial void OnArchivedCountChanged(int value) => OnPropertyChanged(nameof(FilterArchivedText));

        public AllWordsViewModel(DatabaseService databaseService)
        {
            _databaseService = databaseService;

            LocalizationService.Instance.LanguageChanged += (s, e) =>
            {
                if (SelectedNode == null)
                {
                    SelectedNodeTitle = LocalizationService.Instance.GetString("AllTimePanoramicOverview", "全部时间（全量总览）");
                }
                BuildDateTree();
                FilterWords();
                OnPropertyChanged(string.Empty);
            };

        }


        public async Task LoadDataAsync()
        {
            await _loadLock.WaitAsync();
            try
            {
                var words = await _databaseService.GetAllWordsAsync();
                AllWords.Clear();
                int newCnt = 0, learnCnt = 0, revCnt = 0, mastCnt = 0, unarchCnt = 0, archCnt = 0;
                foreach (var w in words)
                {
                    AllWords.Add(w);
                    switch ((WordLearningState)w.State)
                    {
                        case WordLearningState.New: newCnt++; break;
                        case WordLearningState.Learning: learnCnt++; break;
                        case WordLearningState.Review: revCnt++; break;
                        case WordLearningState.Mastered: mastCnt++; break;
                    }
                    if (w.IsInList) archCnt++;
                    else unarchCnt++;
                }

                TotalCount = words.Count;
                NewCount = newCnt;
                LearningCount = learnCnt;
                ReviewingCount = revCnt;
                MasteredCount = mastCnt;
                UnarchivedCount = unarchCnt;
                ArchivedCount = archCnt;

                var lists = await _databaseService.GetAllWordListsAsync();
                WordLists.Clear();
                foreach (var l in lists)
                {
                    WordLists.Add(l);
                }
                if (SelectedWordList != null)
                {
                    SelectedWordList = WordLists.FirstOrDefault(l => l.Id == SelectedWordList.Id);
                }

                var prefFlat = await _databaseService.GetPreferenceAsync("AllWords_IsFlatLevelMode", "false");
                if (bool.TryParse(prefFlat, out var isFlat) && isFlat != IsFlatLevelMode)
                {
                    IsFlatLevelMode = isFlat;
                }
                else
                {
                    BuildDateTree();
                }
                UpdateSliceStatistics();
                FilterWords();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "AllWordsViewModel.LoadDataAsync");
            }
            finally
            {
                _loadLock.Release();
            }
        }

        partial void OnSearchTextChanged(string value) => FilterWords();
        partial void OnSelectedStateFilterChanged(string value) => FilterWords();
        partial void OnSelectedDimensionChanged(string value) => BuildDateTree();
        partial void OnIsFlatLevelModeChanged(bool value)
        {
            _ = _databaseService.SetPreferenceAsync("AllWords_IsFlatLevelMode", value.ToString());
            BuildDateTree();
        }

        public void SelectNode(DateHierarchyNode? node)
        {
            SelectedNode = node;
            IsTimeSliceActive = node != null;
            if (node != null)
            {
                SelectedWordList = null;
            }
            SelectedNodeTitle = node != null ? node.Title : LocalizationService.Instance.GetString("AllTimePanoramicOverview", "全部时间（全量总览）");
            UpdateSliceStatistics();
            FilterWords();
        }

        public void SelectWordList(WordList? list)
        {
            SelectedWordList = list;
            if (list != null)
            {
                SelectedNode = null;
                IsTimeSliceActive = false;
                SelectedNodeTitle = string.Format(LocalizationService.Instance.GetString("CustomWordListActiveTitleFormat", "专属词单：{0}"), list.Name);
            }
            else
            {
                SelectedNodeTitle = LocalizationService.Instance.GetString("AllTimePanoramicOverview", "全部时间（全量总览）");
            }
            UpdateSliceStatistics();
            FilterWords();
        }

        public async Task RenameWordListAsync(WordList list, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName)) return;
            await _databaseService.RenameWordListAsync(list.Id, newName);
            StatusMessage = $"词单已重命名为「{newName.Trim()}」";
            await LoadDataAsync();
        }

        public async Task MergeWordListsAsync(WordList source, WordList target)
        {
            await _databaseService.MergeWordListsAsync(source.Id, target.Id);
            StatusMessage = $"已将词单「{source.Name}」合并入「{target.Name}」";
            await LoadDataAsync();
        }

        public async Task DeleteWordListAsync(WordList list)
        {
            if (SelectedWordList?.Id == list.Id)
            {
                SelectedWordList = null;
            }
            await _databaseService.DeleteWordListAsync(list.Id);
            StatusMessage = string.Format(LocalizationService.Instance.GetString("MsgWordListDisbanded", "已解散词单「{0}」，单词已恢复为未归档状态。"), list.Name);
            await LoadDataAsync();
        }

        public async Task ExportWordListToWebAsync(WordList list)
        {
            try
            {
                var words = await _databaseService.GetWordsByListIdAsync(list.Id);
                var webExport = App.GetService<WebExportService>();
                await webExport.OpenInBrowserAsync(words);
                StatusMessage = "网页词库已成功导出并在系统默认浏览器中打开！";
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "AllWordsViewModel.ExportWordListToWebAsync");
                StatusMessage = $"导出失败：{ex.Message}";
            }
        }

        private void UpdateSliceStatistics()
        {
            if (SelectedWordList != null)
            {
                var listWords = AllWords.Where(w => w.WordListId == SelectedWordList.Id).ToList();
                SliceTotalCount = listWords.Count;
                SliceNewCount = listWords.Count(w => w.State == (int)WordLearningState.New);
                SliceLearningCount = listWords.Count(w => w.State == (int)WordLearningState.Learning);
                SliceReviewingCount = listWords.Count(w => w.State == (int)WordLearningState.Review);
                SliceMasteredCount = listWords.Count(w => w.State == (int)WordLearningState.Mastered);
            }
            else if (SelectedNode != null)
            {
                var targetIds = new HashSet<int>(SelectedNode.GetAllContainedWordIds());
                var sliceWords = AllWords.Where(w => targetIds.Contains(w.Id)).ToList();
                SliceTotalCount = sliceWords.Count;
                SliceNewCount = sliceWords.Count(w => w.State == (int)WordLearningState.New);
                SliceLearningCount = sliceWords.Count(w => w.State == (int)WordLearningState.Learning);
                SliceReviewingCount = sliceWords.Count(w => w.State == (int)WordLearningState.Review);
                SliceMasteredCount = sliceWords.Count(w => w.State == (int)WordLearningState.Mastered);
            }
            else
            {
                SliceTotalCount = TotalCount;
                SliceNewCount = NewCount;
                SliceLearningCount = LearningCount;
                SliceReviewingCount = ReviewingCount;
                SliceMasteredCount = MasteredCount;
            }
        }

        public void FilterWords()
        {
            DisplayWords.Clear();
            var query = AllWords.AsEnumerable();

            // 1. 状态与归档分类过滤
            if (SelectedStateFilter == "Unarchived")
            {
                query = query.Where(w => !w.IsInList);
            }
            else if (SelectedStateFilter == "Archived")
            {
                query = query.Where(w => w.IsInList);
            }
            else if (SelectedStateFilter != "All" && Enum.TryParse<WordLearningState>(SelectedStateFilter, out var state))
            {
                query = query.Where(w => w.State == (int)state);
            }

            // 2. 专属词单过滤
            if (SelectedWordList != null)
            {
                query = query.Where(w => w.WordListId == SelectedWordList.Id);
            }
            // 3. 时间节点切片过滤（仅在未选择专属词单时）
            else if (SelectedNode != null)
            {
                var targetIds = new HashSet<int>(SelectedNode.GetAllContainedWordIds());
                query = query.Where(w => targetIds.Contains(w.Id));
            }

            // 4. 搜索词过滤（Zero-Definition纯单词哲学）
            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                query = query.Where(w => w.Text.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
            }

            foreach (var w in query)
            {
                DisplayWords.Add(w);
            }
        }

        public void BuildDateTree()
        {
            DateTreeNodes.Clear();
            var nodes = DateHierarchyBuilder.Build(
                AllWords,
                SelectedDimension,
                IsFlatLevelMode,
                includeWeekSublevels: false,
                expandRootNodes: true);
            foreach (var node in nodes)
            {
                DateTreeNodes.Add(node);
            }
            TreeRebuilt?.Invoke();
        }

        public void ExpandAll()
        {
            foreach (var node in DateTreeNodes)
            {
                node.SetExpandedRecursive(true);
            }
        }

        public void CollapseAll()
        {
            foreach (var node in DateTreeNodes)
            {
                node.SetExpandedRecursive(false);
            }
        }

        public async Task BatchUpdateStateAsync(IEnumerable<Word> words, WordLearningState newState)
        {
            var list = words.ToList();
            if (list.Count == 0) return;

            var loc = LocalizationService.Instance;
            await _databaseService.UpdateWordsStateAsync(list.Select(w => w.Id), newState);
            StatusMessage = string.Format(loc.GetString("MsgBatchUpdateStateSuccessFormat", "已将 {0} 个单词状态变更为 {1}"), list.Count, newState);
            await LoadDataAsync();
        }

        public async Task UpdateWordTextAsync(Word word, string newText)
        {
            if (string.IsNullOrWhiteSpace(newText)) return;
            var trimmed = newText.Trim();
            if (trimmed == word.Text) return;

            var loc = LocalizationService.Instance;
            if (!await _databaseService.RenameWordAsync(word.Id, trimmed))
            {
                StatusMessage = string.Format(loc.GetString("MsgAddSingleWordDuplicateFormat", "单词「{0}」已在词库中，无需重复添加"), trimmed);
                return;
            }
            word.Text = trimmed;
            StatusMessage = string.Format(loc.GetString("MsgWordTextUpdatedFormat", "单词内容已更新为「{0}」"), trimmed);
        }

        public async Task DeleteWordsAsync(IEnumerable<Word> words)
        {
            var list = words.ToList();
            if (list.Count == 0) return;

            var loc = LocalizationService.Instance;
            await _databaseService.DeleteWordsAsync(list.Select(w => w.Id));
            StatusMessage = string.Format(loc.GetString("MsgBatchDeleteWordsSuccessFormat", "已成功删除 {0} 个单词"), list.Count);
            await LoadDataAsync();
        }

        public async Task ReimportWordsTodayAsync(IEnumerable<Word> words)
        {
            var list = words.ToList();
            if (list.Count == 0) return;

            var loc = LocalizationService.Instance;
            await _databaseService.ReimportWordsTodayAsync(list.Select(w => w.Id));
            StatusMessage = string.Format(loc.GetString("MsgReimportWordsTodaySuccessFormat", "已将 {0} 个单词重置并在今天重新导入"), list.Count);
            SelectedNode = null;
            await LoadDataAsync();
        }

        public async Task<WordList?> CreateWordListFromWordsAsync(string name, IEnumerable<int> wordIds)
        {
            var ids = wordIds.ToList();
            if (ids.Count == 0) return null;

            var loc = LocalizationService.Instance;
            string defaultPrefix = loc.GetString("DefaultCustomListNamePrefix", "自选词单_");
            string listName = string.IsNullOrWhiteSpace(name)
                ? $"{defaultPrefix}{DateTime.Now:MMdd_HHmmss}"
                : name.Trim();

            var list = await _databaseService.CreateWordListAsync(listName, ids);
            StatusMessage = string.Format(loc.GetString("DialogMsgWordListCreatedSuccessFormat", "已成功创建词单「{0}」，共包含 {1} 个单词。"), list.Name, ids.Count);
            await LoadDataAsync();
            return list;
        }

        public async Task<WordList?> PackCurrentSliceToListAsync(string? customName = null)
        {
            if (SelectedNode == null) return null;
            var ids = SelectedNode.GetAllContainedWordIds().ToList();
            if (ids.Count == 0) return null;

            var loc = LocalizationService.Instance;
            string defaultPrefix = loc.GetString("DefaultSliceListNamePrefix", "切片词单_");
            string listName = string.IsNullOrWhiteSpace(customName)
                ? $"{defaultPrefix}{DateTime.Now:MMdd_HHmmss}"
                : customName.Trim();

            return await CreateWordListFromWordsAsync(listName, ids);
        }
    }
}
