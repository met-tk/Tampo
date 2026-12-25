using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using NihongoVocab.Models;
using NihongoVocab.Services;

namespace NihongoVocab.ViewModels
{
    public partial class StudyViewModel : ObservableObject
    {
        private readonly DatabaseService _databaseService;
        private readonly HashSet<int> _submitting = new();
        private readonly Action? _onReviewCommitted;
        private int _loadVersion;

        [ObservableProperty]
        private bool _hasReadError;

        [ObservableProperty]
        private bool _hasWriteError;

        [ObservableProperty]
        private bool _isLibraryEmpty;

        [ObservableProperty]
        private bool _hasNoDueWords;

        public bool IsSubmitting => _submitting.Count > 0;

        [ObservableProperty]
        private int _completedCount = 0;

        [ObservableProperty]
        private int _lapsedCount = 0;

        [ObservableProperty]
        private bool _isSessionFinished = false;

        [ObservableProperty]
        private WordList? _selectedList;

        private readonly WordList _allDueWordsOption = new WordList
        {
            Id = -1,
            Name = LocalizationService.Instance.GetString("AllDueWordsOption", "全部到期词汇")
        };

        public ObservableCollection<WordList> AvailableLists { get; } = new();
        public ObservableCollection<StudyCardItem> Cards { get; } = new();

        public string AllDueWordsPlaceholder => LocalizationService.Instance.GetString("AllDueWordsPlaceholder", "全部到期词汇");

        private bool _isUpdatingLists = false;

        partial void OnSelectedListChanged(WordList? value)
        {
            if (_isUpdatingLists) return;
            _ = LoadSessionAsync(value?.Id);
        }

        public StudyViewModel(DatabaseService databaseService, Action? onReviewCommitted = null)
        {
            _databaseService = databaseService;
            _onReviewCommitted = onReviewCommitted;
            _selectedList = _allDueWordsOption;
            AvailableLists.Add(_allDueWordsOption);
        }

        public void RefreshLanguage()
        {
            _allDueWordsOption.Name = LocalizationService.Instance.GetString("AllDueWordsOption", "全部到期词汇");
            OnPropertyChanged(string.Empty);
        }

        public Task SyncSessionQueueAsync() => LoadSessionAsync(SelectedList?.Id);

        public async Task LoadSessionAsync(int? listId = null)
        {
            int version = ++_loadVersion;
            int? scope = listId ?? SelectedList?.Id;
            if (scope == -1) scope = null;
            try
            {
                var session = await _databaseService.GetStudySessionAsync(scope, fallbackToAll: true);
                if (version != _loadVersion) return;

                _isUpdatingLists = true;
                try
                {
                    var options = new[] { _allDueWordsOption }.Concat(session.Lists).ToList();
                    if (!AvailableLists.Select(l => (l.Id, l.Name)).SequenceEqual(options.Select(l => (l.Id, l.Name))))
                    {
                        AvailableLists.Clear();
                        foreach (var list in options) AvailableLists.Add(list);
                    }
                    SelectedList = AvailableLists.FirstOrDefault(l => l.Id == scope) ?? _allDueWordsOption;
                }
                finally
                {
                    _isUpdatingLists = false;
                }

                var due = session.Queue.ToDictionary(w => w.Id);
                for (int i = Cards.Count - 1; i >= 0; i--)
                {
                    var card = Cards[i];
                    if (!due.Remove(card.Word.Id, out var fresh))
                        Cards.RemoveAt(i);
                    else if (card.Word.Text != fresh.Text || card.Word.WordListId != fresh.WordListId ||
                             card.Word.StateUpdatedAt != fresh.StateUpdatedAt || card.Word.MetaUpdatedAt != fresh.MetaUpdatedAt ||
                             card.Word.Reps != fresh.Reps)
                        Cards[i] = new StudyCardItem(fresh);
                }
                foreach (var word in session.Queue)
                    if (due.ContainsKey(word.Id)) Cards.Add(new StudyCardItem(word));

                CompletedCount = session.Remembered;
                LapsedCount = session.Forgotten;
                HasReadError = false;
                IsLibraryEmpty = session.Empty;
                IsSessionFinished = Cards.Count == 0 && CompletedCount + LapsedCount > 0;
                HasNoDueWords = Cards.Count == 0 && !IsLibraryEmpty && !IsSessionFinished;
                if (Cards.Count == 0) HasWriteError = false;
            }
            catch (Exception ex)
            {
                if (version != _loadVersion) return;
                HasReadError = true;
                IsSessionFinished = IsLibraryEmpty = HasNoDueWords = false;
                CrashLogger.LogException(ex, "StudyViewModel.LoadSessionAsync");
            }
        }

        /// <summary>
        /// 处理卡片左键点击（记得逻辑分支）
        /// </summary>
        public async Task OnCardLeftClickAsync(StudyCardItem card)
        {
            if (HasReadError || _submitting.Contains(card.Word.Id) || !Cards.Contains(card)) return;
            try
            {
                if (card.State == CardInteractionState.PendingRemember)
                {
                    // 第二次左键：确认记得！
                    await CommitAsync(card, 3);
                }
                else if (card.State == CardInteractionState.PendingForget)
                {
                    // 反向按键：重置过渡态
                    card.ResetState();
                }
                else
                {
                    // 第一次左键：进入待确认记得状态，并重置其他卡片的过渡态
                    ResetOtherPending(card);
                    card.State = CardInteractionState.PendingRemember;
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "StudyViewModel.OnCardLeftClickAsync");
            }
        }

        /// <summary>
        /// 处理卡片右键点击（遗忘重学逻辑分支）
        /// </summary>
        public async Task OnCardRightClickAsync(StudyCardItem card)
        {
            if (HasReadError || _submitting.Contains(card.Word.Id) || !Cards.Contains(card)) return;
            try
            {
                if (card.State == CardInteractionState.PendingForget)
                {
                    // 第二次右键：确认遗忘并重学！
                    await CommitAsync(card, 1);
                }
                else if (card.State == CardInteractionState.PendingRemember)
                {
                    // 反向按键：重置过渡态
                    card.ResetState();
                }
                else
                {
                    // 第一次右键：进入待确认遗忘状态，并重置其他卡片
                    ResetOtherPending(card);
                    card.State = CardInteractionState.PendingForget;
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "StudyViewModel.OnCardRightClickAsync");
            }
        }

        private async Task CommitAsync(StudyCardItem card, int rating)
        {
            int id = card.Word.Id;
            if (!_submitting.Add(id)) return;
            bool saved;
            try
            {
                int? scope = SelectedList?.Id == -1 ? null : SelectedList?.Id;
                saved = await _databaseService.ReviewDueWordAsync(id, rating, DateTime.Now, scope);
                HasWriteError = false;
            }
            catch (Exception ex)
            {
                card.ResetState();
                HasWriteError = true;
                CrashLogger.LogException(ex, "StudyViewModel.CommitAsync");
                return;
            }
            finally
            {
                _submitting.Remove(id);
            }
            // 包括其他设备已经打过卡或已移出范围的情况，一律以持久化结果为准。
            await SyncSessionQueueAsync();
            if (saved) _onReviewCommitted?.Invoke();
        }

        public void ResetOtherPending(StudyCardItem? activeCard = null)
        {
            foreach (var item in Cards)
            {
                if (item != activeCard && item.State != CardInteractionState.Normal)
                {
                    item.ResetState();
                }
            }
        }
    }
}
