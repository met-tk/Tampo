using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NihongoVocab.Models;

namespace NihongoVocab.Services
{
    /// <summary>
    /// 时间维度层级树构建器：供词库管理页与归档词单页共用，消除重复分组与本地化逻辑
    /// </summary>
    public static class DateHierarchyBuilder
    {
        public static List<DateHierarchyNode> Build(
            IEnumerable<Word> words,
            string selectedDimension,
            bool isFlatLevelMode,
            bool includeWeekSublevels = false,
            bool expandRootNodes = false)
        {
            var result = new List<DateHierarchyNode>();
            var wordList = words.ToList();
            if (wordList.Count == 0) return result;

            var calendar = CultureInfo.CurrentCulture.Calendar;
            var loc = LocalizationService.Instance;

            if (isFlatLevelMode)
            {
                BuildFlatNodes(result, wordList, selectedDimension, calendar, loc);
                return result;
            }

            var yearGroups = wordList.GroupBy(w => w.CreatedAt.Year).OrderByDescending(g => g.Key);
            foreach (var yg in yearGroups)
            {
                var yearNode = new DateHierarchyNode
                {
                    Title = string.Format(loc.GetString("DateTreeNodeYearFormat", "{0} 年 ({1} 词)"), yg.Key, yg.Count())
                };
                yearNode.WordIds.AddRange(yg.Select(w => w.Id));

                if (selectedDimension == "Quarter")
                {
                    var quarterGroups = yg.GroupBy(w => (w.CreatedAt.Month - 1) / 3 + 1).OrderByDescending(g => g.Key);
                    foreach (var qg in quarterGroups)
                    {
                        var quarterNode = new DateHierarchyNode
                        {
                            Title = string.Format(loc.GetString("DateTreeNodeQuarterSubFormat", "第 {0} 季度 ({1} 词)"), qg.Key, qg.Count()),
                            Parent = yearNode
                        };
                        quarterNode.WordIds.AddRange(qg.Select(w => w.Id));

                        var monthGroups = qg.GroupBy(w => w.CreatedAt.Month).OrderByDescending(g => g.Key);
                        foreach (var mg in monthGroups)
                        {
                            var monthNode = new DateHierarchyNode
                            {
                                Title = string.Format(loc.GetString("DateTreeNodeMonthSubFormat", "{0} 月 ({1} 词)"), mg.Key, mg.Count()),
                                Parent = quarterNode
                            };
                            monthNode.WordIds.AddRange(mg.Select(w => w.Id));
                            quarterNode.Children.Add(monthNode);
                        }

                        yearNode.Children.Add(quarterNode);
                    }
                }
                else if (selectedDimension == "Week")
                {
                    var weekGroups = yg
                        .GroupBy(w => calendar.GetWeekOfYear(w.CreatedAt, CalendarWeekRule.FirstDay, DayOfWeek.Monday))
                        .OrderByDescending(g => g.Key);

                    foreach (var wg in weekGroups)
                    {
                        var weekNode = new DateHierarchyNode
                        {
                            Title = string.Format(loc.GetString("DateTreeNodeWeekSubFormat", "第 {0} 周 ({1} 词)"), wg.Key, wg.Count()),
                            Parent = yearNode
                        };
                        weekNode.WordIds.AddRange(wg.Select(w => w.Id));

                        if (includeWeekSublevels)
                        {
                            AddDayChildren(weekNode, wg, loc);
                        }

                        yearNode.Children.Add(weekNode);
                    }
                }
                else if (selectedDimension == "Day")
                {
                    AddDayChildren(yearNode, yg, loc);
                }
                else if (selectedDimension != "Year") // Month (default)
                {
                    var monthGroups = yg.GroupBy(w => w.CreatedAt.Month).OrderByDescending(g => g.Key);
                    foreach (var mg in monthGroups)
                    {
                        var monthNode = new DateHierarchyNode
                        {
                            Title = string.Format(loc.GetString("DateTreeNodeMonthSubFormat", "{0} 月 ({1} 词)"), mg.Key, mg.Count()),
                            Parent = yearNode
                        };
                        monthNode.WordIds.AddRange(mg.Select(w => w.Id));

                        if (includeWeekSublevels)
                        {
                            var weekGroups = mg
                                .GroupBy(w => calendar.GetWeekOfYear(w.CreatedAt, CalendarWeekRule.FirstDay, DayOfWeek.Monday))
                                .OrderByDescending(g => g.Key);

                            foreach (var wg in weekGroups)
                            {
                                var weekNode = new DateHierarchyNode
                                {
                                    Title = string.Format(loc.GetString("DateTreeNodeWeekSubFormat", "第 {0} 周 ({1} 词)"), wg.Key, wg.Count()),
                                    Parent = monthNode
                                };
                                weekNode.WordIds.AddRange(wg.Select(w => w.Id));
                                AddDayChildren(weekNode, wg, loc);
                                monthNode.Children.Add(weekNode);
                            }
                        }
                        else
                        {
                            AddDayChildren(monthNode, mg, loc);
                        }

                        yearNode.Children.Add(monthNode);
                    }
                }

                if (expandRootNodes)
                {
                    yearNode.IsExpanded = true;
                }

                result.Add(yearNode);
            }

            return result;
        }

        private static void AddDayChildren(DateHierarchyNode parent, IEnumerable<Word> words, LocalizationService loc)
        {
            var dayGroups = words.GroupBy(w => w.CreatedAt.Date).OrderByDescending(g => g.Key);
            foreach (var dg in dayGroups)
            {
                var dayNode = new DateHierarchyNode
                {
                    Title = string.Format(loc.GetString("DateTreeNodeDayFormat", "{0:yyyy-MM-dd} ({1} 词)"), dg.Key, dg.Count()),
                    Parent = parent
                };
                dayNode.WordIds.AddRange(dg.Select(w => w.Id));
                parent.Children.Add(dayNode);
            }
        }

        private static void BuildFlatNodes(
            List<DateHierarchyNode> target,
            List<Word> wordList,
            string selectedDimension,
            Calendar calendar,
            LocalizationService loc)
        {
            if (selectedDimension == "Year")
            {
                foreach (var g in wordList.GroupBy(w => w.CreatedAt.Year).OrderByDescending(g => g.Key))
                {
                    var node = new DateHierarchyNode
                    {
                        Title = string.Format(loc.GetString("DateTreeNodeYearFormat", "{0} 年 ({1} 词)"), g.Key, g.Count())
                    };
                    node.WordIds.AddRange(g.Select(w => w.Id));
                    target.Add(node);
                }
            }
            else if (selectedDimension == "Quarter")
            {
                foreach (var g in wordList
                    .GroupBy(w => new { Year = w.CreatedAt.Year, Quarter = (w.CreatedAt.Month - 1) / 3 + 1 })
                    .OrderByDescending(g => g.Key.Year).ThenByDescending(g => g.Key.Quarter))
                {
                    var node = new DateHierarchyNode
                    {
                        Title = string.Format(loc.GetString("DateTreeNodeQuarterFormat", "{0} 年第 {1} 季度 ({2} 词)"), g.Key.Year, g.Key.Quarter, g.Count())
                    };
                    node.WordIds.AddRange(g.Select(w => w.Id));
                    target.Add(node);
                }
            }
            else if (selectedDimension == "Month")
            {
                foreach (var g in wordList
                    .GroupBy(w => new { Year = w.CreatedAt.Year, Month = w.CreatedAt.Month })
                    .OrderByDescending(g => g.Key.Year).ThenByDescending(g => g.Key.Month))
                {
                    var node = new DateHierarchyNode
                    {
                        Title = string.Format(loc.GetString("DateTreeNodeMonthFormat", "{0} 年 {1:D2} 月 ({2} 词)"), g.Key.Year, g.Key.Month, g.Count())
                    };
                    node.WordIds.AddRange(g.Select(w => w.Id));
                    target.Add(node);
                }
            }
            else if (selectedDimension == "Week")
            {
                foreach (var g in wordList
                    .GroupBy(w => new { Year = w.CreatedAt.Year, Week = calendar.GetWeekOfYear(w.CreatedAt, CalendarWeekRule.FirstDay, DayOfWeek.Monday) })
                    .OrderByDescending(g => g.Key.Year).ThenByDescending(g => g.Key.Week))
                {
                    var node = new DateHierarchyNode
                    {
                        Title = string.Format(loc.GetString("DateTreeNodeWeekFormat", "{0} 年第 {1} 周 ({2} 词)"), g.Key.Year, g.Key.Week, g.Count())
                    };
                    node.WordIds.AddRange(g.Select(w => w.Id));
                    target.Add(node);
                }
            }
            else if (selectedDimension == "Day")
            {
                foreach (var g in wordList.GroupBy(w => w.CreatedAt.Date).OrderByDescending(g => g.Key))
                {
                    var node = new DateHierarchyNode
                    {
                        Title = string.Format(loc.GetString("DateTreeNodeDayFormat", "{0:yyyy-MM-dd} ({1} 词)"), g.Key, g.Count())
                    };
                    node.WordIds.AddRange(g.Select(w => w.Id));
                    target.Add(node);
                }
            }
        }
    }
}
