import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../models/word_models.dart';
import '../services/db_service.dart';
import '../services/event_service.dart';

import '../services/tts_service.dart';
import '../widgets/tts_auto_toggle_action.dart';

class StudyPage extends StatefulWidget {
  const StudyPage({super.key});

  @override
  State<StudyPage> createState() => StudyPageState();
}

class StudyPageState extends State<StudyPage> {
  final DatabaseService _db = DatabaseService.instance;
  final ScrollController _scrollController = ScrollController();
  StreamSubscription? _eventSub;
  int _loadToken = 0;

  List<Word> _dueWords = [];
  List<WordList> _wordLists = [];
  bool _isLoading = true;
  bool _isSubmitting = false;
  bool _loadFailed = false;

  int? _selectedListId;

  // 本地暂存的打卡状态：wordId -> rating (3:记得, 1:忘记, 4:掌握)
  // 未曾点击过的单词不在该 Map 中
  final Map<int, int> _pendingRatings = {};

  @override
  void initState() {
    super.initState();
    _loadData();
    _eventSub = DataEventService.instance.onDataChanged.listen((_) {
      if (mounted) {
        _loadData(silent: true);
      }
    });
  }

  @override
  void dispose() {
    _eventSub?.cancel();
    _scrollController.dispose();
    super.dispose();
  }

  Future<void> _loadData({bool silent = false}) async {
    if (_isSubmitting) return;
    final int token = ++_loadToken;
    if (!silent && mounted) {
      setState(() => _isLoading = true);
    }
    try {
      final session = await _db.getStudySession(listId: _selectedListId);
      final lists = session.lists;
      int? targetListId = _selectedListId;
      if (targetListId != null && !lists.any((l) => l.id == targetListId)) {
        targetListId = null;
      }
      final queue = session.queue;

      if (mounted && token == _loadToken) {
        setState(() {
          _selectedListId = targetListId;
          _loadFailed = false;
          _wordLists = lists;
          _dueWords = queue;
          _isLoading = false;
          // 清理已不在当前待学习队列中的暂存
          final currentIds = queue.map((w) => w.id).toSet();
          _pendingRatings.removeWhere((id, _) => !currentIds.contains(id));
        });
      }
    } catch (_) {
      if (mounted && token == _loadToken) setState(() => _loadFailed = true);
    } finally {
      if (mounted && token == _loadToken && _isLoading) {
        setState(() => _isLoading = false);
      }
    }
  }

  /// 点击单词卡任意区域：切换标记状态（未标记 -> 标记为记得；已标记 -> 取消标记移除暂存）
  /// 无论未标记还是已标记：均统一触发轻触震动反馈与自动发音
  void _onCardTap(Word word, int index, bool isMarked) {
    if (_isSubmitting) return;
    HapticFeedback.lightImpact();

    if (TtsService.instance.isAutoEnabled) {
      TtsService.instance.speak(word.text);
    }

    if (!isMarked) {
      setState(() {
        _pendingRatings[word.id] = 3; // 默认为记得
      });

      // 仅当点击非首个单词时，自动平滑往下滚动一个卡片高度
      if (index > 0 && _scrollController.hasClients) {
        const cardHeight = 98.0;
        final maxScroll = _scrollController.position.maxScrollExtent;
        final target = (_scrollController.offset + cardHeight).clamp(
          0.0,
          maxScroll,
        );
        _scrollController.animateTo(
          target,
          duration: const Duration(milliseconds: 260),
          curve: Curves.easeOutCubic,
        );
      }
    } else {
      setState(() {
        _pendingRatings.remove(word.id);
      });
    }
  }

  /// 批量结算提交
  Future<void> _handleSubmit() async {
    if (_pendingRatings.isEmpty || _isSubmitting || _loadFailed) return;
    final batch = Map<int, int>.unmodifiable(_pendingRatings);
    ++_loadToken;
    setState(() => _isSubmitting = true);
    try {
      final count = await _db.commitStudyBatch(batch, listId: _selectedListId);
      _pendingRatings.removeWhere((id, rating) => batch[id] == rating);
      DataEventService.instance.notify('review_submitted');
      if (mounted) {
        ScaffoldMessenger.of(context).showSnackBar(
          SnackBar(
            content: Text('已提交 $count 个单词'),
            duration: const Duration(seconds: 2),
          ),
        );
      }
    } catch (e) {
      if (mounted) {
        ScaffoldMessenger.of(context).showSnackBar(
          SnackBar(
            content: Text(e is StateError ? '待学队列已变化，请核对后重试' : '提交失败，已保留暂存评分'),
          ),
        );
      }
    } finally {
      if (mounted) {
        setState(() => _isSubmitting = false);
        await _loadData(silent: true);
      }
    }
  }

  /// 长按仅复制单词
  void _copyWord(Word word) => copyWordWithSnackBar(context, word.text);

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final totalDue = _dueWords.length;
    final pendingCount = _pendingRatings.length;

    return Scaffold(
      appBar: AppBar(
        title: const Text('学习'),
        actions: [
          // 自动发音切换按钮
          const TtsAutoToggleAction(),
          // 当有待提交项时显示【取消】与【提交 (X)】按钮
          if (pendingCount > 0) ...[
            IconButton(
              tooltip: '取消暂存',
              icon: const Icon(Icons.close),
              onPressed: _isSubmitting
                  ? null
                  : () => setState(_pendingRatings.clear),
            ),
            IconButton.filled(
              tooltip: '提交 $pendingCount 个单词',
              icon: _isSubmitting
                  ? const SizedBox.square(
                      dimension: 16,
                      child: CircularProgressIndicator(strokeWidth: 2),
                    )
                  : const Icon(Icons.check),
              onPressed: _isSubmitting || _loadFailed ? null : _handleSubmit,
            ),
            const SizedBox(width: 8),
          ],
        ],
      ),
      body: Column(
        children: [
          // 顶部状态指标卡与词单选择
          Padding(
            padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 8),
            child: Container(
              padding: const EdgeInsets.all(14),
              decoration: BoxDecoration(
                color: theme.cardTheme.color,
                borderRadius: BorderRadius.circular(12),
                border: Border.all(color: theme.colorScheme.outline),
              ),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Row(
                    children: [
                      Expanded(
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            Row(
                              crossAxisAlignment: CrossAxisAlignment.baseline,
                              textBaseline: TextBaseline.alphabetic,
                              children: [
                                Text(
                                  '$totalDue',
                                  style: const TextStyle(
                                    fontSize: 24,
                                    fontWeight: FontWeight.bold,
                                  ),
                                ),
                                const SizedBox(width: 6),
                                Text(
                                  '词待复习',
                                  style: TextStyle(
                                    fontSize: 12,
                                    color: theme.hintColor,
                                  ),
                                ),
                              ],
                            ),
                            const SizedBox(height: 2),
                            Text(
                              pendingCount > 0 ? '已暂存 $pendingCount 词' : '',
                              style: TextStyle(
                                fontSize: 11,
                                color: pendingCount > 0
                                    ? theme.colorScheme.primary
                                    : theme.hintColor,
                                fontWeight: pendingCount > 0
                                    ? FontWeight.w600
                                    : FontWeight.normal,
                              ),
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                            ),
                          ],
                        ),
                      ),
                      const SizedBox(width: 8),
                      // 词单切换下拉菜单
                      ConstrainedBox(
                        constraints: const BoxConstraints(maxWidth: 130),
                        child: DropdownButtonHideUnderline(
                          child: DropdownButton<int?>(
                            isExpanded: true,
                            isDense: true,
                            value: _selectedListId,
                            hint: const Text(
                              '全部到期词汇',
                              style: TextStyle(fontSize: 12),
                              overflow: TextOverflow.ellipsis,
                            ),
                            style: TextStyle(
                              fontSize: 12,
                              color: theme.colorScheme.onSurface,
                            ),
                            items: [
                              const DropdownMenuItem<int?>(
                                value: null,
                                child: Text(
                                  '全部到期词汇',
                                  overflow: TextOverflow.ellipsis,
                                ),
                              ),
                              ..._wordLists.map(
                                (l) => DropdownMenuItem<int?>(
                                  value: l.id,
                                  child: Text(
                                    '${l.name} (${l.wordCount})',
                                    overflow: TextOverflow.ellipsis,
                                  ),
                                ),
                              ),
                            ],
                            onChanged: _isSubmitting || pendingCount > 0
                                ? null
                                : (val) {
                                    if (_isSubmitting ||
                                        _pendingRatings.isNotEmpty) {
                                      return;
                                    }
                                    setState(() => _selectedListId = val);
                                    _loadData();
                                  },
                          ),
                        ),
                      ),
                    ],
                  ),
                ],
              ),
            ),
          ),

          const SizedBox(height: 2),

          // 核心列表卡片流
          Expanded(
            child: _isLoading
                ? const Center(child: CircularProgressIndicator(strokeWidth: 2))
                : _loadFailed
                ? Center(
                    child: IconButton(
                      tooltip: '读取失败，重新加载',
                      icon: const Icon(Icons.refresh),
                      onPressed: () => _loadData(),
                    ),
                  )
                : _dueWords.isEmpty
                ? Center(
                    child: Column(
                      mainAxisAlignment: MainAxisAlignment.center,
                      children: [
                        Icon(
                          Icons.check_circle_outline,
                          size: 52,
                          color: theme.hintColor,
                        ),
                        const SizedBox(height: 12),
                        const Text(
                          '太棒了！当前无待复习单词',
                          style: TextStyle(
                            fontSize: 14,
                            fontWeight: FontWeight.bold,
                          ),
                        ),
                        const SizedBox(height: 4),
                        Text(
                          '可以导入新生词或稍后再来巩固',
                          style: TextStyle(
                            color: theme.hintColor,
                            fontSize: 12,
                          ),
                        ),
                      ],
                    ),
                  )
                : ListView.separated(
                    controller: _scrollController,
                    padding: const EdgeInsets.symmetric(
                      horizontal: 16,
                      vertical: 8,
                    ),
                    itemCount: _dueWords.length,
                    separatorBuilder: (context, index) =>
                        const SizedBox(height: 8),
                    itemBuilder: (context, index) {
                      final word = _dueWords[index];
                      final currentRating = _pendingRatings[word.id];
                      return _buildStudyWordCard(
                        word,
                        currentRating,
                        theme,
                        index,
                      );
                    },
                  ),
          ),
        ],
      ),
    );
  }

  Widget _buildStudyWordCard(
    Word word,
    int? pendingRating,
    ThemeData theme,
    int index,
  ) {
    final bool isMarked = pendingRating != null;

    return InkWell(
      borderRadius: BorderRadius.circular(10),
      // 切换标记状态（未标记 -> 标记为记得；已标记 -> 取消标记移除），并统一触发发音与触觉反馈
      onTap: _isSubmitting ? null : () => _onCardTap(word, index, isMarked),
      onLongPress: () => _copyWord(word),
      child: AnimatedContainer(
        duration: const Duration(milliseconds: 200),
        padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 14),
        decoration: BoxDecoration(
          color: theme.cardTheme.color,
          borderRadius: BorderRadius.circular(10),
          border: Border.all(
            color: isMarked
                ? theme.colorScheme.primary.withValues(alpha: 0.8)
                : theme.colorScheme.outline,
            width: isMarked ? 1.5 : 1.0,
          ),
        ),
        child: Row(
          children: [
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(
                    word.text,
                    style: const TextStyle(
                      fontSize: 18,
                      fontWeight: FontWeight.bold,
                      letterSpacing: -0.3,
                    ),
                  ),
                  const SizedBox(height: 6),
                  Wrap(
                    crossAxisAlignment: WrapCrossAlignment.center,
                    spacing: 8,
                    runSpacing: 4,
                    children: [
                      Container(
                        padding: const EdgeInsets.symmetric(
                          horizontal: 6,
                          vertical: 2,
                        ),
                        decoration: BoxDecoration(
                          borderRadius: BorderRadius.circular(4),
                          border: Border.all(color: theme.colorScheme.outline),
                        ),
                        child: Text(
                          word.learningState.displayName,
                          style: TextStyle(
                            fontSize: 10,
                            color: theme.colorScheme.onSurface,
                          ),
                        ),
                      ),
                      Text(
                        '已学 ${word.reps} 次',
                        style: TextStyle(fontSize: 11, color: theme.hintColor),
                      ),
                      if (word.wordListName != null &&
                          word.wordListName!.isNotEmpty)
                        Text(
                          word.wordListName!,
                          style: TextStyle(
                            fontSize: 11,
                            color: theme.hintColor,
                          ),
                        ),
                    ],
                  ),
                ],
              ),
            ),
            const SizedBox(width: 8),

            // 右侧标记组件：
            // 未曾点击时：完全不显示任何勾勾或评级状态
            // 标记之后：显示绿色的勾勾（或其他选定状态），并支持在其上方弹出 3 选菜单（掌握、忘记、记得）
            if (isMarked)
              _buildRatingActionMenu(word, pendingRating, theme)
            else
              const SizedBox(width: 0, height: 0),
          ],
        ),
      ),
    );
  }

  Widget _buildRatingActionMenu(Word word, int currentRating, ThemeData theme) {
    const ratings = <int, (IconData, String)>{
      4: (Icons.verified_outlined, '掌握'),
      1: (Icons.cancel_outlined, '忘记'),
      3: (Icons.check_circle_outline, '记得'),
    };
    return PopupMenuButton<int>(
      enabled: !_isSubmitting,
      tooltip: '更改评分，当前${ratings[currentRating]!.$2}',
      icon: Icon(ratings[currentRating]!.$1),
      onSelected: (rating) {
        if (_isSubmitting || !_pendingRatings.containsKey(word.id)) return;
        setState(() => _pendingRatings[word.id] = rating);
        HapticFeedback.selectionClick();
      },
      itemBuilder: (context) => [
        for (final rating in ratings.entries)
          PopupMenuItem<int>(
            value: rating.key,
            child: Tooltip(
              message: rating.value.$2,
              child: Center(
                child: Icon(
                  rating.value.$1,
                  color: rating.key == currentRating
                      ? theme.colorScheme.primary
                      : theme.hintColor,
                ),
              ),
            ),
          ),
      ],
    );
  }
}
