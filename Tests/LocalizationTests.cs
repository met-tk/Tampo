using System;
using NihongoVocab.Models;
using NihongoVocab.Services;
using Xunit;

namespace NihongoVocab.Tests
{
    public class LocalizationTests
    {
        [Fact]
        public void Word_ReviewCountAndNextReview_Localization_Switching()
        {
            var loc = LocalizationService.Instance;
            var word = new Word { Reps = 3 };

            // 1. 中文环境测试
            loc.CurrentLanguage = "zh-CN";
            Assert.Equal("复习: 3 次", word.ReviewCountText);
            Assert.Equal("下次复习", word.NextReviewLabel);

            // 2. 日文环境测试
            loc.CurrentLanguage = "ja-JP";
            Assert.Equal("復習：3 回", word.ReviewCountText);
            Assert.Equal("次回復習：", word.NextReviewLabel);

            // 3. 英文环境测试
            loc.CurrentLanguage = "en-US";
            Assert.Equal("Reviews: 3 times", word.ReviewCountText);
            Assert.Equal("Next Review:", word.NextReviewLabel);

            // 恢复默认中文
            loc.CurrentLanguage = "zh-CN";
        }

        [Theory]
        [InlineData("zh-CN", "单词列表A", "词单：单词列表A")]
        [InlineData("ja-JP", "単語リストA", "単語リスト：単語リストA")]
        [InlineData("en-US", "List A", "Word List: List A")]
        public void CurrentViewTitle_FormatsCorrectly(string lang, string listName, string expected)
        {
            var loc = LocalizationService.Instance;
            loc.CurrentLanguage = lang;
            var actual = string.Format(loc.GetString("CurrentViewTitleListFormat"), listName);
            Assert.Equal(expected, actual);
            loc.CurrentLanguage = "zh-CN";
        }

        [Theory]
        [InlineData("zh-CN", 2026, 89, "2026 年 (89 词)")]
        [InlineData("ja-JP", 2026, 89, "2026 年 (89 語)")]
        [InlineData("en-US", 2026, 89, "2026 (89 words)")]
        public void DateTreeNodeYearFormat_FormatsCorrectly(string lang, int year, int count, string expected)
        {
            var loc = LocalizationService.Instance;
            loc.CurrentLanguage = lang;
            var actual = string.Format(loc.GetString("DateTreeNodeYearFormat"), year, count);
            Assert.Equal(expected, actual);
            loc.CurrentLanguage = "zh-CN";
        }

        [Theory]
        [InlineData("zh-CN", "编辑单词内容", "单词内容已更新为「猫」")]
        [InlineData("ja-JP", "単語の内容を編集", "単語の内容を「猫」に更新しました")]
        [InlineData("en-US", "Edit Word Text", "Word text updated to \"猫\"")]
        public void EditWordText_Localization_Switching(string lang, string expectedMenu, string expectedUpdatedMsg)
        {
            var loc = LocalizationService.Instance;
            loc.CurrentLanguage = lang;
            try
            {
                var menuText = loc.GetString("MenuEditWordText");
                var updatedMsg = string.Format(loc.GetString("MsgWordTextUpdatedFormat"), "猫");
                Assert.Equal(expectedMenu, menuText);
                Assert.Equal(expectedUpdatedMsg, updatedMsg);
            }
            finally
            {
                loc.CurrentLanguage = "zh-CN";
            }
        }

        [Fact]
        public void FormatKeys_HaveMatchingPlaceholders_AndZeroEmojis_AcrossLanguages()
        {
            string[] formatKeys =
            {
                "BackupFailedMsg", "CollectionWordCountFormat", "CurrentViewTitleListFormat",
                "CurrentViewTitleTimeFormat", "CustomWordListActiveTitleFormat", "DateTreeNodeMonthFormat",
                "DateTreeNodeMonthSubFormat", "DateTreeNodeQuarterFormat", "DateTreeNodeQuarterSubFormat",
                "DateTreeNodeWeekFormat", "DateTreeNodeWeekSubFormat", "DateTreeNodeYearFormat",
                "DetailImportCountFormat", "DetailReviewCountFormat", "DeviceActivePrefix",
                "DeviceBoundPrefix", "DialogMsgDeleteListCompletely", "DialogMsgDeletePresetFormat",
                "DialogMsgDeleteWordsFormat", "DialogMsgDissolveList", "DialogMsgEditWordFormat",
                "DialogMsgPackSelectionFormat", "DialogMsgPackSliceFormat", "DialogMsgSelectTargetListFormat",
                "DialogMsgWordListCreateFailedFormat", "DialogMsgWordListCreatedSuccessFormat",
                "DialogTitleStateWordsCountFormat", "DuplicateSamplesFormat", "ExportWordsCountSummaryFormat",
                "FilterArchivedFormat", "FilterLearningFormat", "FilterMasteredFormat",
                "FilterNewFormat", "FilterReviewFormat", "FilterUnarchivedFormat",
                "FsrsActiveCountFormat", "FsrsActiveTotalFormat", "ImportBadgeFormat",
                "ImportSummaryFormat", "IntervalDays", "IntervalHours",
                "IntervalMinutes", "IntervalMonths", "LanSyncStatsDetails",
                "MsgAddSingleWordDuplicateFormat", "MsgBatchDeleteWordsSuccessFormat",
                "MsgBatchUpdateStateSuccessFormat", "MsgCopiedLinesSuccessFormat",
                "MsgReimportWordsTodaySuccessFormat", "MsgWordListDeletedCompletely",
                "MsgWordListDisbanded", "MsgWordTextUpdatedFormat", "NextReviewMarkerFormat",
                "PairingServerEndpointFormat", "PullRequestFailedMsg", "RepsCountSuffixFormat",
                "RestoreConfirmContent", "RestoreExternalConfirmMsg", "RestoreFailedMsg",
                "RetentionRateFormat", "ReviewBadgeFormat", "ReviewCountFormat",
                "ReviewStatsFormat", "ReviewTimelineFormat", "SearchInWordCountFormat",
                "SelectedCountFormat", "SoundCustomDescFormat", "ValidationMatchOnlyExcludedFormat",
                "ValidationNoMatchRetainedFormat", "ValidationNormalLineMatchedFormat",
                "ValidationRetainedFormat", "ValidationSuccessFormat", "WordListOptionFormat",
                "WordsSuffixFormat", "WordsSummaryEtcFormat"
            };

            string[] languages = { "zh-CN", "ja-JP", "en-US" };
            var loc = LocalizationService.Instance;
            string originalLang = loc.CurrentLanguage;

            static int[] ExtractPlaceholders(string template)
            {
                string unescaped = template.Replace("{{", string.Empty).Replace("}}", string.Empty);
                var matches = System.Text.RegularExpressions.Regex.Matches(unescaped, @"\{(\d+)(?:[,:][^}]*)?\}");
                return System.Linq.Enumerable.OrderBy(
                    System.Linq.Enumerable.Distinct(
                        System.Linq.Enumerable.Select(matches, m => int.Parse(m.Groups[1].Value))),
                    i => i).ToArray();
            }

            static bool ContainsEmoji(string text)
            {
                foreach (char c in text)
                {
                    if (char.IsSurrogate(c) || c == '\uFE0F' || c == '\u2705' || c == '\u274C' || c == '\u26A0')
                    {
                        return true;
                    }
                }
                return false;
            }

            try
            {
                var baselinePlaceholders = new System.Collections.Generic.Dictionary<string, int[]>();

                foreach (string lang in languages)
                {
                    loc.CurrentLanguage = lang;
                    foreach (string key in formatKeys)
                    {
                        string val = loc.GetString(key);
                        Assert.False(string.IsNullOrEmpty(val), $"[{lang}] key '{key}' returned empty.");
                        Assert.False(ContainsEmoji(val), $"[{lang}] key '{key}' contains forbidden emoji: {val}");

                        int[] placeholders = ExtractPlaceholders(val);
                        if (!baselinePlaceholders.TryGetValue(key, out int[]? expected))
                        {
                            baselinePlaceholders[key] = placeholders;
                        }
                        else
                        {
                            Assert.Equal(expected, placeholders);
                        }
                    }

                    // 显式验证修复过的关键格式化消息不会抛出 FormatException
                    string confirmMsg = string.Format(loc.GetString("RestoreConfirmContent"), "backup.db", "2026-11-30 10:00:00");
                    Assert.Contains("backup.db", confirmMsg);
                    Assert.Contains("2026-11-30 10:00:00", confirmMsg);

                    string restoreErr = string.Format(loc.GetString("RestoreFailedMsg"), "IO error");
                    Assert.Contains("IO error", restoreErr);

                    string backupErr = string.Format(loc.GetString("BackupFailedMsg"), "Disk full");
                    Assert.Contains("Disk full", backupErr);
                }

                // 遍历所有内置词典字段检查零 Emoji
                var dictFields = typeof(LocalizationService)
                    .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
                               System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                foreach (var field in dictFields)
                {
                    if (field.GetValue(loc) is System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, string>> dict)
                    {
                        foreach (var kv in dict)
                        {
                            Assert.False(ContainsEmoji(kv.Value), $"Localization key '{kv.Key}' contains forbidden emoji: {kv.Value}");
                        }
                    }
                }
            }
            finally
            {
                loc.CurrentLanguage = originalLang;
            }
        }
    }
}
