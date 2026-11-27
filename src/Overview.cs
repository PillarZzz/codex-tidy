using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace CodexTidy
{
    internal sealed partial class Desk
    {
        private readonly long[] totals = new long[6];
        private readonly int[] groupCounts = new int[6];
        private long total, cleanBytes;
        private int fileCount, cleanCount, reviewCount, chatCount, archiveCount, coldCount, pinnedCount;
        private bool byFolder;
        private List<Entry> largest = new List<Entry>();
        private List<KeyValuePair<string, long>> largestFolders = new List<KeyValuePair<string, long>>();
        private void Recount()
        {
            projectGroups = null;
            Array.Clear(totals, 0, totals.Length);
            Array.Clear(groupCounts, 0, groupCounts.Length);
            total = cleanBytes = 0;
            fileCount = cleanCount = reviewCount = chatCount = archiveCount = coldCount = pinnedCount = 0;
            var folders = new Dictionary<string, long>(Paths.Comparer);
            foreach (var e in Data.Files)
            {
                totals[(int)e.Kind] += e.Size;
                int count = e.IsFoldedDirectory ? e.FoldedFileCount : 1;
                groupCounts[(int)e.Kind] += count;
                fileCount += count;
                total += e.Size;
                string folder = e.TopFolder;
                long n;
                folders.TryGetValue(folder, out n);
                folders[folder] = n + e.Size;
                if (!e.Starred && e.Advice == Advice.Clean)
                {
                    cleanCount++;
                    cleanBytes += e.Size;
                }

                if (!e.Starred && e.Advice == Advice.Review)
                    reviewCount++;
                if (e.Kind == Kind.Session)
                {
                    chatCount++;
                    if (e.Archived)
                        archiveCount++;
                    if (e.Pinned)
                        pinnedCount++;
                    if (Labels.Days(e.Activity) >= Store.Settings.ColdDays)
                        coldCount++;
                }
            }

            largest = Data.Files.OrderByDescending(e => e.Size).Take(5).ToList();
            largestFolders = folders.OrderByDescending(p => p.Value).Take(5).ToList();
        }

        private FrameworkElement Overview()
        {
            var stack = new StackPanel
            {
                Margin = new Thickness(26, 20, 26, 16)
            };
            var heading = UI.Columns(0, 1);
            UI.Put(heading, Heading("空间概览", ScanCaption()));
            if (Stored.Count > 0)
                UI.Put(heading, VaultReminder(), 1);
            stack.Children.Add(heading);
            if (scanToken != null)
                stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3, Margin = new Thickness(0, 0, 0, 12) });
            var top = UI.Columns(1.78, -15, 1);
            UI.Put(top, StorageCard());
            UI.Put(top, AdviceCard(), 2);
            stack.Children.Add(top);
            var bottom = UI.Columns(1.78, -15, 1);
            bottom.Margin = new Thickness(0, 16, 0, 0);
            UI.Put(bottom, LargeCard());
            UI.Put(bottom, ChatCard(), 2);
            stack.Children.Add(bottom);
            var info = UI.Columns(0, 1, 0);
            info.Margin = new Thickness(1, 12, 1, 0);
            UI.Put(info, UI.Icon("info", 14, UI.Muted));
            UI.Put(info, UI.Caption("按文件逻辑大小统计，暂存箱单独计算。", 11, UI.Muted), 1);
            UI.Put(info, UI.Button(Window, "扫描详情  ›", () => Go(Scope), "Quiet"), 2);
            stack.Children.Add(info);
            return UI.Scroll(stack);
        }

        private TextBlock BigSize(long bytes, double size)
        {
            string[] parts = Labels.Size(bytes).Split(' ');
            var t = UI.Text("", size, UI.Ink, true);
            t.Inlines.Add(new Run(Data.Finished == default(DateTime) ? "—" : parts[0]));
            if (Data.Finished != default(DateTime))
                t.Inlines.Add(new Run(" " + parts[1]) { FontSize = size * .45, FontWeight = FontWeights.Medium });
            return t;
        }

        private FrameworkElement StorageCard()
        {
            var sp = new StackPanel();
            var title = UI.Inline(UI.Icon("disk", 18, UI.Accent), UI.Caption("Codex 文件总量", 15));
            sp.Children.Add(title);
            var big = BigSize(total, 43);
            big.Margin = new Thickness(0, 7, 0, 0);
            sp.Children.Add(big);
            sp.Children.Add(UI.Text("共 " + Labels.Count(fileCount) + " 个文件", 12, UI.Muted));
            var chart = new Grid
            {
                Height = 14,
                Margin = new Thickness(0, 16, 0, 14),
                ClipToBounds = true
            };
            var present = Enumerable.Range(0, 6).Where(i => totals[i] > 0).ToArray();
            if (present.Length == 0)
                chart.Children.Add(new Border { CornerRadius = new CornerRadius(6) }.Surface("BgCardElevated"));
            for (int j = 0; j < present.Length; j++)
            {
                int i = present[j];
                chart.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)totals[i] / total, GridUnitType.Star) });
                var b = UI.Button(Window, Labels.Groups[i], () => Drill(Files, Labels.Groups[i]), "Quiet");
                b.Padding = new Thickness(0);
                b.BorderThickness = new Thickness(0);
                b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                b.HorizontalAlignment = HorizontalAlignment.Stretch;
                b.VerticalContentAlignment = VerticalAlignment.Stretch;
                b.Height = 14;
                b.Content = new Border
                {
                    Height = 14,
                    CornerRadius = new CornerRadius(j == 0 ? 6 : 0, j == present.Length - 1 ? 6 : 0, j == present.Length - 1 ? 6 : 0, j == 0 ? 6 : 0)
                }.Surface(Labels.Colors[i]);
                b.ToolTip = Labels.Groups[i] + " · " + Labels.Size(totals[i]) + " · " + (100.0 * totals[i] / total).ToString("0.#") + "%";
                UI.Put(chart, b, j);
            }

            sp.Children.Add(chart);
            var legend = UI.Columns(1, -20, 1);
            for (int r = 0; r < 3; r++)
                legend.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int k = 0; k < 6; k++)
            {
                int i = k;
                var line = UI.Columns(0, 1, 0);
                UI.Put(line, new Border { Height = 8, Width = 8, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center }.Surface(Labels.Colors[i]));
                UI.Put(line, UI.Caption(Labels.Groups[i], 12), 1);
                UI.Put(line, UI.Text(Labels.Size(totals[i]), 12, UI.Muted), 2);
                var row = UI.Row(Window, line, Labels.Groups[i], () => Drill(Files, Labels.Groups[i]));
                row.Padding = new Thickness(1, 4, 1, 4);
                row.ToolTip = Labels.Count(groupCounts[i]) + " 个文件";
                UI.Put(legend, row, (i % 2) * 2, i / 2);
            }

            sp.Children.Add(legend);
            return UI.Card(sp);
        }

        private FrameworkElement VaultReminder()
        {
            var line = UI.Columns(1, 0, 0);
            string size = Labels.Size(Stored.Sum(i => i.Meta.Size));
            UI.Put(line, UI.Wrap("暂存箱另有 " + size + " 待释放（" + Labels.Count(Stored.Count) + " 项仍占磁盘）", 14, "StatusReviewInk"));
            UI.Put(line, UI.Button(Window, "查看暂存箱", () => Go(BinPage), "Quiet"), 1);
            var empty = UI.Button(Window, "清空暂存箱…", EmptyVault, "Danger");
            empty.Margin = new Thickness(8, 0, 0, 0);
            empty.IsEnabled = !Busy;
            UI.Put(line, empty, 2);
            var card = UI.Card(line, 10, "StatusReviewBg");
            card.Margin = new Thickness(16, 0, 0, 14);
            card.VerticalAlignment = VerticalAlignment.Center;
            card.HorizontalAlignment = HorizontalAlignment.Right;
            return card;
        }

        private FrameworkElement AdviceCard()
        {
            var g = UI.Rows(false, false, true, false, false);
            UI.Put(g, UI.Inline(UI.Tile("advice", "BgSelected", UI.Accent, 31), UI.Caption("整理建议", 15)));
            var big = BigSize(cleanBytes, 36);
            big.Margin = new Thickness(0, 9, 0, 0);
            UI.Put(g, big, 0, 1);
            UI.Put(g, UI.Wrap(cleanCount + " 项可清理 · " + reviewCount + " 项建议复核", 12), 0, 2);
            if (cleanCount > 0)
            {
                var cleanAll = UI.Button(Window, "一键清理安全缓存（" + Labels.Size(cleanBytes) + "）",
                    () => CleanFiles(Data.Files.Where(e => !e.Starred && e.DirectCleanable && e.Advice == Advice.Clean).ToList()), "Primary");
                cleanAll.IsEnabled = !Busy;
                cleanAll.Margin = new Thickness(0, 8, 0, 4);
                UI.Put(g, cleanAll, 0, 3);
            }
            var link = UI.Button(Window, "查看全部建议与复核项 ›", () => Go(AdvicePage), "Quiet");
            link.HorizontalAlignment = HorizontalAlignment.Left;
            UI.Put(g, link, 0, 4);
            return UI.Card(g, 20, "BgAccentSubtle");
        }

        private FrameworkElement LargeCard()
        {
            var sp = new StackPanel();
            var head = UI.Columns(1, 0);
            UI.Put(head, UI.Text("占用排行", 17, UI.Ink, true));
            var seg = UI.Inline();
            foreach (bool folders in new[]
            {
                false,
                true
            }

            )
            {
                bool selected = folders == byFolder;
                var b = UI.Button(Window, folders ? "目录" : "文件", () =>
                {
                    byFolder = folders;
                    Render();
                }, "Quiet");
                b.FontSize = 11;
                b.Padding = new Thickness(10, 3, 10, 3);
                if (selected)
                {
                    b.SetResourceReference(Control.BackgroundProperty, "BgCard");
                    b.SetResourceReference(Control.BorderBrushProperty, UI.Line);
                }

                seg.Children.Add(b);
            }

            UI.Put(head, new Border { Child = seg, CornerRadius = new CornerRadius(7), Padding = new Thickness(2) }.Surface("BgCardElevated"), 1);
            sp.Children.Add(head);
            var rows = new StackPanel
            {
                Margin = new Thickness(0, 9, 0, 0)
            };
            if (byFolder)
            {
                foreach (var pair in largestFolders)
                {
                    var p = pair;
                    var source = Sources.FirstOrDefault(s => Paths.Comparer.Equals(s.Path, p.Key));
                    rows.Children.Add(RankRow(source == null ? Path.GetFileName(p.Key) : source.Name, p.Key, p.Value, "files", "BgAccentSubtle", () => Drill(Files, "全部", p.Key)));
                }
            }
            else
                foreach (var entry in largest)
                {
                    var e = entry;
                    rows.Children.Add(RankRow(e.Display, e.Source.Name + "  /  " + e.Relative, e.Size, UI.KindIcon(e.Kind), "BgCardElevated", delegate
                    {
                        Go(e.Kind == Kind.Session ? Chats : Files, reveal: e);
                        SetInspector(true);
                    }));
                }

            if (largest.Count == 0)
                rows.Children.Add(Empty("files", "还没有文件统计", scanToken != null ? "正在读取本机目录…" : "可在扫描范围中查看数据来源。"));
            sp.Children.Add(rows);
            return UI.Card(sp);
        }

        private FrameworkElement RankRow(string title, string sub, long size, string icon, string bg, Action open)
        {
            var g = UI.Columns(0, 1, 0, 0);
            UI.Put(g, UI.Tile(icon, bg, UI.Accent, 30));
            var labels = new StackPanel
            {
                Margin = new Thickness(9, 0, 9, 0)
            };
            labels.Children.Add(UI.Text(title, 13, UI.Ink, true));
            labels.Children.Add(UI.Text(sub, 10.5, UI.Muted));
            UI.Put(g, labels, 1);
            UI.Put(g, UI.Text(Labels.Size(size), 12, UI.Ink, true), 2);
            var arrow = UI.Icon("chevron", 12, "InkMuted");
            arrow.Margin = new Thickness(7, 0, 0, 0);
            UI.Put(g, arrow, 3);
            return UI.Row(Window, g, title, open);
        }

        private FrameworkElement ChatCard()
        {
            var sp = new StackPanel();
            sp.Children.Add(UI.Text("会话概况", 17, UI.Ink, true));
            var counts = UI.Columns(1, 1);
            counts.Margin = new Thickness(0, 13, 0, 3);
            UI.Put(counts, ChatNumber("普通会话", chatCount - archiveCount));
            UI.Put(counts, ChatNumber("已归档", archiveCount), 1);
            sp.Children.Add(counts);
            sp.Children.Add(UI.Rule());
            sp.Children.Add(ChatLine("clock", Store.Settings.ColdDays + " 天未活动", coldCount, "长期未活动"));
            sp.Children.Add(ChatLine("keep", "已在 Codex 置顶", pinnedCount, "已置顶"));
            var more = UI.Button(Window, "浏览会话资料库  ›", () => Go(Chats), "Quiet");
            more.HorizontalAlignment = HorizontalAlignment.Left;
            more.Margin = new Thickness(-4, 10, 0, 0);
            sp.Children.Add(more);
            return UI.Card(sp);
        }

        private FrameworkElement ChatNumber(string name, int count)
        {
            var sp = new StackPanel();
            sp.Children.Add(UI.Text(Labels.Count(count), 25, UI.Ink, true));
            sp.Children.Add(UI.Text(name, 12, UI.Muted));
            return UI.Row(Window, sp, name, () => Drill(Chats, name));
        }

        private FrameworkElement ChatLine(string icon, string label, int n, string f)
        {
            var g = UI.Columns(0, 1, 0);
            UI.Put(g, UI.Icon(icon, 16, UI.Muted));
            UI.Put(g, UI.Caption(label, 12), 1);
            UI.Put(g, UI.Text(Labels.Count(n), 12, UI.Accent, true), 2);
            return UI.Row(Window, g, label, () => Drill(Chats, f));
        }

        private FrameworkElement Empty(string icon, string title, string hint)
        {
            var sp = new StackPanel
            {
                Margin = new Thickness(15, 17, 15, 17),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var tile = UI.Tile(icon, "BgAccentSubtle", UI.Accent, 36);
            tile.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(tile);
            var t = UI.Text(title, 14, UI.Ink, true);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.Margin = new Thickness(0, 9, 0, 3);
            sp.Children.Add(t);
            var h = UI.Wrap(hint, 12);
            h.TextAlignment = TextAlignment.Center;
            sp.Children.Add(h);
            return sp;
        }

        private FrameworkElement ScopePage()
        {
            var sp = new StackPanel
            {
                Margin = new Thickness(26, 20, 26, 18)
            };
            sp.Children.Add(Heading(Scope, "选择需要统计的本机目录，并设置多久未活动的会话值得复核。"));
            var roots = new StackPanel();
            var rootHead = UI.Columns(1, 0);
            UI.Put(rootHead, UI.Text("数据来源", 17, UI.Ink, true));
            roots.Children.Add(rootHead);
            var rescan = UI.Inline(UI.Text("扫描范围已保存 · ", 12, UI.Accent), UI.Button(Window, "立即重新扫描", StartScan, "Quiet"));
            var hint = UI.Card(rescan, 7, "BgFeedback");
            hint.Visibility = scopeChanged ? Visibility.Visible : Visibility.Collapsed;
            hint.Margin = new Thickness(0, 0, 0, 10);
            hint.IsEnabled = !Busy;
            sp.Children.Add(hint);
            var rows = new StackPanel();
            roots.Children.Add(rows);
            foreach (var root in Sources)
                AddScopeRow(rows, hint, root);
            var add = UI.Button(Window, "添加任务目录…", () =>
            {
                using (var pick = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = "选择保存 Codex 任务文件的目录",
                    ShowNewFolderButton = false
                }

                )
                {
                    if (pick.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                        return;
                    try
                    {
                        string path = Paths.Full(pick.SelectedPath);
                        Paths.CheckChain(path);
                        if (Paths.Comparer.Equals(path, Path.GetPathRoot(path)) || Paths.Comparer.Equals(path, Environment.GetEnvironmentVariable("USERPROFILE")))
                        {
                            Notify("请选择具体的任务文件夹。");
                            return;
                        }

                        if (Sources.Any(r => Paths.Comparer.Equals(r.Path, path) || Paths.Within(path, r.Path) || Paths.Within(r.Path, path)))
                        {
                            Notify("这个目录与已有扫描范围重叠。");
                            return;
                        }

                        var source = new Source("任务目录 · " + Path.GetFileName(path), path, Origin.Projects);
                        if (SaveScope(source, true, true, hint))
                        {
                            Sources.Add(source);
                            AddScopeRow(rows, hint, source);
                        }
                    }
                    catch (Exception ex)
                    {
                        Notify("无法添加这个目录。" + ex.Message);
                    }
                }
            }, "Quiet");
            add.IsEnabled = !Busy;
            UI.Put(rootHead, add, 1);
            roots.Children.Add(UI.Rule());
            var settings = UI.Columns(1, 0);
            UI.Put(settings, UI.Text("长期未活动的判断天数", 13));
            var days = new ComboBox
            {
                Width = 96,
                ItemsSource = new[]
                {
                    30,
                    60,
                    90,
                    180,
                    365,
                    Store.Settings.ColdDays
                }.Distinct().OrderBy(n => n),
                SelectedItem = Store.Settings.ColdDays,
                IsEnabled = !Busy
            };
            UI.Put(settings, days, 1);
            roots.Children.Add(settings);
            AutomationProperties.SetName(days, "长期未活动的判断天数");
            days.SelectionChanged += delegate
            {
                int previous = Store.Settings.ColdDays;
                if (days.SelectedItem == null || (int)days.SelectedItem == previous)
                    return;
                Store.Settings.ColdDays = (int)days.SelectedItem;
                try { Store.Save(); }
                catch (Exception ex)
                {
                    Store.Settings.ColdDays = previous;
                    days.SelectedItem = previous;
                    Notify("判断天数未保存。" + ex.Message);
                    return;
                }
                foreach (var e in Data.Files)
                    Policy.UpdateColdAdvice(e, Store.Settings.ColdDays);
                Recount();
                UpdateShell();
            };
            var appearance = UI.Columns(1, 0);
            appearance.Margin = new Thickness(0, 10, 0, 0);
            UI.Put(appearance, UI.Text("界面主题"));
            themeChoice = Select(Theme.Names, Theme.Names[Array.IndexOf(Theme.Modes, Store.Settings.Theme)], "界面主题",
                name => SetTheme(Theme.Modes[Array.IndexOf(Theme.Names, name)]));
            themeChoice.Width = 110;
            themeChoice.IsEnabled = !operating;
            UI.Put(appearance, themeChoice, 1);
            roots.Children.Add(appearance);
            sp.Children.Add(UI.Card(roots));
            var notes = new StackPanel();
            notes.Children.Add(UI.Text("扫描详情", 17, UI.Ink, true));
            var txt = UI.Wrap(ScanCaption() + "。跳过 " + Labels.Count(Data.SkippedLinks) + " 个链接或挂载点，" + Labels.Count(Data.Unreadable) + " 项无法读取。");
            txt.Margin = new Thickness(0, 9, 0, 0);
            notes.Children.Add(txt);
            foreach (string notice in Data.Notices)
            {
                var n = UI.Wrap(notice, 12);
                n.Margin = new Thickness(0, 5, 0, 0);
                notes.Children.Add(n);
            }

            var card = UI.Card(notes);
            card.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(card);
            return UI.Scroll(sp);
        }

        // A null membership keeps the source in place and only changes its enabled state.
        private bool SaveScope(Source root, bool enabled, bool? membership, Border hint)
        {
            var prefs = Store.Settings;
            var disabled = prefs.Disabled;
            var extras = prefs.ExtraProjects;
            prefs.Disabled = disabled.Where(p => !Paths.Comparer.Equals(p, root.Path)).ToList();
            if (!enabled && membership != false)
                prefs.Disabled.Add(root.Path);
            if (membership.HasValue)
            {
                prefs.ExtraProjects = extras.Where(p => !Paths.Comparer.Equals(p, root.Path)).ToList();
                if (membership.Value)
                    prefs.ExtraProjects.Add(root.Path);
            }
            try { Store.Save(); }
            catch (Exception ex)
            {
                prefs.Disabled = disabled;
                prefs.ExtraProjects = extras;
                Notify("扫描范围未保存。" + ex.Message);
                return false;
            }
            root.Enabled = enabled;
            scopeChanged = true;
            hint.Visibility = Visibility.Visible;
            return true;
        }

        private void AddScopeRow(StackPanel rows, Border hint, Source root)
        {
            var line = UI.Columns(1, 0);
            line.Margin = new Thickness(0, 10, 0, 0);
            var c = new CheckBox
            {
                IsChecked = root.Enabled,
                VerticalContentAlignment = VerticalAlignment.Center,
                IsEnabled = !Busy
            };
            var labels = new StackPanel
            {
                Margin = new Thickness(6, 0, 0, 0)
            };
            labels.Children.Add(UI.Text(root.Name, 13, UI.Ink, true));
            labels.Children.Add(UI.Wrap(root.Path, 12));
            c.Content = labels;
            RoutedEventHandler change = delegate
            {
                bool enabled = c.IsChecked == true;
                if (enabled != root.Enabled && !SaveScope(root, enabled, null, hint))
                    c.IsChecked = root.Enabled;
            };
            c.Checked += change;
            c.Unchecked += change;
            UI.Put(line, c);
            if (Store.Settings.ExtraProjects.Contains(root.Path, Paths.Comparer))
            {
                var remove = UI.Button(Window, "移出范围", () =>
                {
                    if (!SaveScope(root, false, false, hint))
                        return;
                    Sources.Remove(root);
                    rows.Children.Remove(line);
                }, "Quiet");
                remove.IsEnabled = !Busy;
                UI.Put(line, remove, 1);
            }

            rows.Children.Add(line);
        }
    }
}
