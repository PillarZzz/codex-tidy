using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.IO;
using System.Windows.Controls.Primitives;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodexTidy
{
    internal sealed class BrowserRow : INotifyPropertyChanged
    {
        public Entry File;
        public StoredItem Stored;
        public string Sub { get; set; }

        public string Name
        {
            get
            {
                return File != null ? File.Display : Stored.Display;
            }
        }

        public string Key
        {
            get
            {
                return File != null ? File.Path : Stored.Folder;
            }
        }

        public string Group
        {
            get
            {
                return File == null ? "暂存文件" : Labels.Group(File.Kind);
            }
        }

        public string Status
        {
            get
            {
                return File == null ? "可还原" : File.Status;
            }
        }

        public string Size
        {
            get
            {
                return Labels.Size(File == null ? Stored.Meta.Size : File.Size);
            }
        }

        public string Date
        {
            get
            {
                return Labels.When(File == null ? new DateTime(Stored.Meta.StoredTicks, DateTimeKind.Utc) : File.Kind == Kind.Session ? File.Activity : File.Modified).Substring(0, 10);
            }
        }

        public Func<string, bool> IsSelected;
        public Action<string, bool> Choose;
        public bool Selected
        {
            get
            {
                return IsSelected(Key);
            }

            set
            {
                if (value != Selected)
                {
                    Choose(Key, value);
                    Changed();
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        public void Changed()
        {
            var h = PropertyChanged;
            if (h != null)
                h(this, new PropertyChangedEventArgs(String.Empty));
        }
    }

    internal sealed partial class Desk
    {
        private const int PageSize = 60;
        private string filter = "全部", folderFilter, sort = "占用从大到小";
        private int pageNumber, requestVersion, totalMatches;
        private readonly HashSet<string> selection = new HashSet<string>(Paths.Comparer);
        private List<Entry> matching = new List<Entry>();
        private List<StoredItem> matchingBin = new List<StoredItem>();
        private List<BrowserRow> visible = new List<BrowserRow>();
        private DataGrid table;
        private TextBlock resultText, selectedText;
        private Button previous, next, hold, move, allPage, archiveSelection, clean;
        private TextBlock binCaption;
        private string VaultCaption()
        {
            return Labels.Count(Stored.Count) + " 项 · " + Labels.Size(Stored.Sum(r => r.Meta.Size)) + "。还原会放回原位置，彻底清除后才释放空间。";
        }
        private Border emptyPanel;
        private FrameworkElement TablePage(Entry reveal)
        {
            bool bin = View == BinPage;
            var page = UI.Rows(false, false, true, false);
            page.Margin = new Thickness(26, 20, 26, 14);
            string caption = bin ? VaultCaption() : View == Chats ? "按标题、项目路径或会话 ID 搜索，查看最近活动与归档状态。" : View == AdvicePage ? "先看清每项建议的原因，再选择要保留或移入暂存箱的文件。" : "按名称或路径搜索，打开详情可查看占用、位置和整理建议。";
            binCaption = bin ? UI.Wrap(caption, 12) : null;
            UI.Put(page, Heading(View, caption, binCaption));
            UI.Put(page, FilterBar(bin), 0, 1);
            table = new DataGrid
            {
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                CanUserReorderColumns = false,
                CanUserResizeRows = false,
                CanUserSortColumns = true,
                IsReadOnly = true,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                RowHeight = 49,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                BorderThickness = new Thickness(0),
                SelectionMode = DataGridSelectionMode.Single,
                SelectionUnit = DataGridSelectionUnit.FullRow,
                RowHeaderWidth = 0,
                EnableRowVirtualization = true
            };
            table.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "GridLine");
            AutomationProperties.SetName(table, View + "列表");
            pageCheck = new CheckBox { ToolTip = "选择或取消本页全部项目" };
            AutomationProperties.SetName(pageCheck, "全选本页");
            pageCheck.Click += delegate { SelectPage(); };
            table.Columns.Add(new DataGridTemplateColumn { Header = pageCheck, Width = 39, CanUserSort = false,
                CellTemplate = (DataTemplate)Window.FindResource("CheckCell") });
            Column("名称", "NameCell", -1);
            if (View == Files || View == AdvicePage)
                Column("类别", "GroupCell", 102);
            Column("状态", "StatusCell", 83);
            Column("占用", "SizeCell", 80);
            Column(bin ? "暂存时间" : "最近活动", "DateCell", 99);
            table.Sorting += delegate(object sender, DataGridSortingEventArgs args)
            {
                args.Handled = true;
                if (Busy)
                    return;
                var options = HeaderSorts(args.Column.SortMemberPath);
                sorting.SelectedItem = sort == options[0] ? options[1] : options[0];
            };
            table.PreviewMouseDown += RowMouseDown;
            table.LoadingRow += delegate(object sender, DataGridRowEventArgs args)
            {
                var container = args.Row;
                var menu = new ContextMenu();
                menu.Resources.MergedDictionaries.Add(Window.Resources);
                menu.Opened += delegate
                {
                    menu.Items.Clear();
                    var row = container.Item as BrowserRow;
                    if (row != null)
                        RowCommands(row, (label, act, reason) =>
                        {
                            var item = new MenuItem { Header = label, IsEnabled = reason == null && !Busy,
                                ToolTip = reason };
                            ToolTipService.SetShowOnDisabled(item, true);
                            item.Click += delegate { act(); };
                            menu.Items.Add(item);
                        });
                };
                container.ContextMenu = menu;
            };
            table.SelectionChanged += delegate
            {
                preferChecked = false;
                explicitRow = false;
                QueueInspector();
            };
            table.MouseDoubleClick += delegate (object sender, MouseButtonEventArgs e)
            {
                var el = e.OriginalSource as DependencyObject;
                if (el != null && ItemsControl.ContainerFromElement(table, el) is DataGridRow)
                    OpenCurrent();
            };
            table.PreviewKeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    if (visible.Count > 0 && visible.All(r => r.Selected))
                        SelectMatches();
                    else
                        SelectPage();
                    e.Handled = true;
                }
                if (e.Key == Key.Enter)
                {
                    OpenCurrent();
                    e.Handled = true;
                }

                if (e.Key == Key.Space && table.SelectedItem is BrowserRow && !(e.OriginalSource is CheckBox))
                {
                    var r = (BrowserRow)table.SelectedItem;
                    r.Selected = !r.Selected;
                    e.Handled = true;
                }
            };
            var layer = new Grid();
            layer.Children.Add(table);
            emptyPanel = new Border
            {
                Margin = new Thickness(0, 35, 0, 0),
                Visibility = Visibility.Collapsed
            };
            emptyPanel.Surface("BgCard");
            layer.Children.Add(emptyPanel);
            var list = UI.Rows(false, true);
            selectionBanner = new WrapPanel();
            UI.Put(list, selectionBanner);
            UI.Put(list, layer, 0, 1);
            var browser = UI.Columns(0, 1);
            projectList = new StackPanel();
            projectPane = UI.Card(UI.Scroll(projectList), 8);
            projectPane.Width = 184;
            projectPane.Margin = new Thickness(0, 0, 6, 0);
            projectPane.Visibility = View == Chats && showProjects ? Visibility.Visible : Visibility.Collapsed;
            UI.Put(browser, projectPane);
            UI.Put(browser, InspectorLayout(UI.Card(list, 4)), 1);
            UI.Put(page, browser, 0, 2);
            var foot = UI.Rows(false, false);
            foot.Margin = new Thickness(0, 9, 0, 0);
            var counts = UI.Columns(0, 1, 0, 0);
            allPage = UI.Button(Window, "选择本页", SelectPage, "Quiet");
            UI.Put(counts, allPage);
            resultText = UI.Text("正在筛选…", 12, UI.Muted);
            resultText.Margin = new Thickness(9, 0, 0, 0);
            UI.Put(counts, resultText, 1);
            previous = UI.Button(Window, "上一页", () =>
            {
                pageNumber--;
                ShowPage();
            }, "Quiet");
            next = UI.Button(Window, "下一页", () =>
            {
                pageNumber++;
                ShowPage();
            }, "Quiet");
            UI.Put(counts, previous, 2);
            UI.Put(counts, next, 3);
            UI.Put(foot, counts);
            var actions = UI.Columns(1, 0, 0, 0, 0);
            AutomationProperties.SetAutomationId(actions, "BatchActions");
            actions.Margin = new Thickness(0, 5, 0, 0);
            selectedText = UI.Text("勾选文件可批量整理", 12, UI.Muted);
            UI.Put(actions, selectedText);
            hold = UI.Button(Window, bin ? "还原到原处" : "标记保留", () =>
            {
                if (View == BinPage)
                    BinAction(false);
                else
                    ToggleKeep(SelectedFiles());
            });
            move = UI.Button(Window, bin ? "彻底清除…" : "移入暂存箱…", () =>
            {
                if (View == BinPage)
                    BinAction(true);
                else
                    MoveFiles(SelectedFiles());
            }, bin ? null : "Primary");
            archiveSelection = UI.Button(Window, "归档会话…", () => ArchiveFiles(SelectedFiles()));
            archiveSelection.Visibility = View == Chats ? Visibility.Visible : Visibility.Collapsed;
            archiveSelection.Margin = new Thickness(0, 0, 8, 0);
            UI.Put(actions, archiveSelection, 1);
            if (bin)
                move.SetResourceReference(Control.ForegroundProperty, "DangerInk");
            move.Margin = new Thickness(8, 0, 0, 0);
            UI.Put(actions, hold, 2);
            UI.Put(actions, move, 4);
            clean = UI.Button(Window, bin ? "清空暂存箱…" : "直接清理…", () =>
            {
                if (View == BinPage)
                    EmptyVault();
                else
                    CleanFiles(SelectedFiles());
            });
            clean.SetResourceReference(Control.ForegroundProperty, "DangerInk");
            clean.Margin = new Thickness(8, 0, 0, 0);
            clean.Visibility = View == Chats ? Visibility.Collapsed : Visibility.Visible;
            UI.Put(actions, clean, 3);
            UI.Put(foot, actions, 0, 1);
            UI.Put(page, foot, 0, 3);
            BeginQuery(false, reveal);
            return page;
        }

        private void Column(string name, string template, double width)
        {
            table.Columns.Add(new DataGridTemplateColumn { Header = name, SortMemberPath = name, CanUserSort = true, CellTemplate = (DataTemplate)Window.FindResource(template), MinWidth = width < 0 ? 130 : width, Width = width < 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width) });
        }

        private ComboBox Select(string[] choices, string selected, string name, Action<string> change)
        {
            var box = new ComboBox
            {
                ItemsSource = choices,
                SelectedItem = selected
            };
            AutomationProperties.SetName(box, name);
            box.SelectionChanged += delegate
            {
                if (box.SelectedItem != null)
                    change((string)box.SelectedItem);
            };
            return box;
        }

        private void OpenCurrent()
        {
            if (table.SelectedItem == null)
                return;
            explicitRow = true;
            preferChecked = false;
            SetInspector(true);
        }

        private void ApplyQuery()
        {
            if (View == Scope || View == Home)
                return;
            pageNumber = 0;
            selection.Clear();
            BeginQuery();
        }

        private void RefreshTableInPlace()
        {
            if (View == Home || View == Scope)
            {
                Render();
                return;
            }
            UpdateShell();
            if (View == BinPage)
                binCaption.Text = VaultCaption();
            BeginQuery(true);
        }

        private async void BeginQuery(bool preservePosition = false, Entry reveal = null)
        {
            int version = Interlocked.Increment(ref requestVersion);
            string view = View, f = filter, ordering = sort, folder = folderFilter, project = projectFilter;
            string[] names = FilterNames(view);
            var groups = projectGroups;
            selectionBanner.Visibility = Visibility.Collapsed;
            if (view == Chats)
                projectInfo.IsEnabled = false;
            foreach (var col in table.Columns.Skip(1))
            {
                string key = col.SortMemberPath;
                var options = HeaderSorts(key);
                col.Header = key + (ordering == options[0] ? " ▲" : ordering == options[1] ? " ▼" : "");
            }
            var terms = SearchBox.Text.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            int cold = Store.Settings.ColdDays;
            var files = Data.Files.Count > 2000 ? Data.Files.ToList() : Data.Files;
            var bin = Stored;
            InvalidateInspector();
            table.IsEnabled = false;
            hold.IsEnabled = move.IsEnabled = previous.IsEnabled = next.IsEnabled = allPage.IsEnabled = archiveSelection.IsEnabled = clean.IsEnabled = false;
            resultText.Text = "正在筛选…";
            selectedText.Text = "";
            if (view == BinPage)
            {
                var q = bin.Where(r => terms.All(t => r.Original.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 || r.Display.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0));
                matchingBin = OrderRows(q, ordering, r => r.Display, r => "", r => "", r => r.Meta.Size, r => r.Meta.StoredTicks, r => r.Folder);
            }
            else
            {
                var counts = names.ToDictionary(name => name, name => 0);
                var children = new Dictionary<string, long>(Paths.Comparer);
                Func<List<Entry>> query = () =>
                {
                    if (view == Chats && groups == null)
                        groups = ProjectGroup.Collect(files);
                    var found = new List<Entry>();
                    foreach (var e in files)
                    {
                        if ((view == Chats && e.Kind != Kind.Session) || (folder != null && !e.InFolder(folder)) ||
                            (project != null && !Paths.Comparer.Equals(ProjectGroup.Key(e.Project), project)) || !terms.All(e.Matches))
                            continue;
                        foreach (string name in names)
                        {
                            if (!MatchesChip(view, e, name, cold))
                                continue;
                            counts[name]++;
                            if (name != f)
                                continue;
                            found.Add(e);
                            string child = folder == null ? null : e.ChildFolder(folder);
                            if (child != null)
                            {
                                long size;
                                children.TryGetValue(child, out size);
                                children[child] = size + e.Size;
                            }
                        }
                    }
                    return OrderRows(found, ordering, e => e.Display, e => Labels.Group(e.Kind), e => e.Status,
                        e => e.Size, e => (e.Kind == Kind.Session ? e.Activity : e.Modified).Ticks, e => e.Path);
                };
                var result = files.Count > 2000 ? await Task.Run(query) : query();
                if (version != requestVersion || View != view)
                    return;
                matching = result;
                UpdateFilters(counts, children);
                if (view == Chats)
                {
                    projectGroups = groups;
                    UpdateProjects();
                }
                if (reveal != null)
                    pageNumber = Math.Max(0, result.IndexOf(reveal)) / PageSize;
            }

            if (preservePosition && selection.Count != 0)
                selection.IntersectWith(view == BinPage ? matchingBin.Select(r => r.Folder) : matching.Select(e => e.Path));
            ShowPage(preservePosition);
            if (reveal != null)
            {
                var row = visible.FirstOrDefault(r => r.File == reveal);
                if (row != null)
                {
                    table.SelectedItem = row;
                    table.ScrollIntoView(row);
                }
            }
        }

        private static bool MatchesChip(string view, Entry e, string f, int cold)
        {
            switch (f)
            {
                case "全部":
                    return view != AdvicePage || (!e.Starred && e.Advice != Advice.Keep);
                case "已标记保留":
                    return e.Starred;
                case "可直接清理":
                    return e.DirectCleanable && !e.Starred;
                case "可暂存":
                    return !e.Starred && (e.Movable || (!e.Archived && CodexClient.Eligible(e)));
                case "普通会话":
                    return !e.Archived;
                case "已归档":
                    return e.Archived;
                case "长期未活动":
                    return Labels.Days(e.Activity) >= cold;
                case "已置顶":
                    return e.Pinned;
                case "建议清理":
                    return !e.Starred && e.Advice == Advice.Clean;
                case "建议复核":
                    return !e.Starred && e.Advice == Advice.Review;
                case "建议保留":
                    return !e.Starred && e.Advice == Advice.Keep;
                default:
                    return f == Labels.Group(e.Kind);
            }
        }

        private void ShowPage(bool preservePosition = false)
        {
            if (!preservePosition)
                selectionAnchor = null;
            bool bin = View == BinPage;
            totalMatches = bin ? matchingBin.Count : matching.Count;
            pageNumber = Math.Max(0, Math.Min(pageNumber, (Math.Max(1, totalMatches) - 1) / PageSize));
            var rows = new List<BrowserRow>();
            if (bin)
                foreach (var item in matchingBin.Skip(pageNumber * PageSize).Take(PageSize))
                    rows.Add(new BrowserRow { Stored = item, Sub = item.Original });
            else
                foreach (var e in matching.Skip(pageNumber * PageSize).Take(PageSize))
                    rows.Add(new BrowserRow { File = e, Sub = View == AdvicePage ? e.Reason : View == Chats ? (e.Archived ? "已归档" : "普通会话") + "  ·  " + (String.IsNullOrWhiteSpace(e.Project) ? e.SessionId ?? e.Relative : e.Project) : e.Relative });
            var scroll = preservePosition && table.Template != null ? table.Template.FindName("DG_ScrollViewer", table) as ScrollViewer : null;
            double vertical = scroll == null ? 0 : scroll.VerticalOffset;
            double horizontal = scroll == null ? 0 : scroll.HorizontalOffset;
            var current = table.SelectedItem as BrowserRow;
            foreach (var row in rows)
            {
                row.IsSelected = selection.Contains;
                row.Choose = (key, on) =>
                {
                    selectionAnchor = key;
                    if (on)
                        selection.Add(key);
                    else
                        selection.Remove(key);
                    preferChecked = true;
                    explicitRow = false;
                    UpdateActions();
                };
            }

            if (preservePosition && rows.Select(r => r.File).SequenceEqual(visible.Select(r => r.File)) &&
                rows.Select(r => r.Stored).SequenceEqual(visible.Select(r => r.Stored)))
            {
                foreach (var row in visible)
                    row.Changed();
            }
            else
            {
                visible = rows;
                table.ItemsSource = rows;
                if (preservePosition)
                {
                    if (current != null)
                        table.SelectedItem = rows.FirstOrDefault(r => Paths.Comparer.Equals(r.Key, current.Key));
                    if (scroll != null)
                    {
                        table.UpdateLayout();
                        scroll.ScrollToVerticalOffset(vertical);
                        scroll.ScrollToHorizontalOffset(horizontal);
                    }
                }
                else if (rows.Count > 0)
                    table.ScrollIntoView(rows[0]);
            }
            table.IsEnabled = true;
            emptyPanel.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (rows.Count == 0)
            {
                bool filtered = SearchBox.Text.Length > 0 || filter != "全部" || folderFilter != null || projectFilter != null;
                emptyPanel.Child = Empty(bin ? "vault" : "search", filtered ? "没有匹配的结果" : bin ? "暂存箱是空的" : "这里暂时没有项目", filtered ? "试试更短的关键词，或切换筛选条件。" : bin ? "移入暂存箱的文件可以在这里还原。" : "扫描完成后，符合条件的项目会出现在这里。");
            }

            resultText.Text = Labels.Count(totalMatches) + " 项" + (totalMatches == 0 ? "" : "   ·   第 " + (pageNumber + 1) + " / " + ((totalMatches + PageSize - 1) / PageSize) + " 页");
            previous.IsEnabled = pageNumber > 0;
            next.IsEnabled = (pageNumber + 1) * PageSize < totalMatches;
            UpdateActions();
        }

        private string selectionAnchor;
        private CheckBox pageCheck;
        private WrapPanel selectionBanner;

        private void RowMouseDown(object sender, MouseButtonEventArgs args)
        {
            if (args.ChangedButton != MouseButton.Left)
                return;
            var el = args.OriginalSource as DependencyObject;
            var container = el == null ? null : ItemsControl.ContainerFromElement(table, el) as DataGridRow;
            var row = container == null ? null : container.Item as BrowserRow;
            if (row == null)
                return;
            var cell = el;
            while (cell is Visual && !(cell is DataGridCell))
                cell = VisualTreeHelper.GetParent(cell);
            bool check = cell is DataGridCell && ((DataGridCell)cell).Column == table.Columns[0];
            bool range = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (check || range)
            {
                table.Focus();
                table.SelectedItem = row;
                CheckRange(row, range);
                args.Handled = true;
            }
            else
                selectionAnchor = row.Key;
        }

        internal void CheckRange(BrowserRow row, bool range)
        {
            int anchor = range ? visible.FindIndex(r => Paths.Comparer.Equals(r.Key, selectionAnchor)) : -1;
            int index = visible.IndexOf(row);
            if (index < 0)
                return;
            bool on = !row.Selected;
            if (anchor < 0)
            {
                selectionAnchor = row.Key;
                anchor = index;
            }
            for (int i = Math.Min(index, anchor); i <= Math.Max(index, anchor); i++)
            {
                if (on)
                    selection.Add(visible[i].Key);
                else
                    selection.Remove(visible[i].Key);
            }
            SelectionChanged();
        }

        private void SelectionChanged()
        {
            preferChecked = true;
            explicitRow = false;
            foreach (var row in visible)
                row.Changed();
            UpdateActions();
        }

        private void SelectPage()
        {
            bool clear = visible.All(r => r.Selected);
            foreach (var r in visible)
            {
                if (clear)
                    selection.Remove(r.Key);
                else
                    selection.Add(r.Key);
            }
            SelectionChanged();
        }

        private void SelectMatches()
        {
            selection.UnionWith(View == BinPage ? matchingBin.Select(i => i.Folder) : matching.Select(e => e.Path));
            SelectionChanged();
        }

        private void UpdateBanner()
        {
            bool full = visible.Count > 0 && visible.All(r => r.Selected);
            pageCheck.IsChecked = full ? true : visible.Any(r => r.Selected) ? (bool?)null : false;
            pageCheck.IsEnabled = allPage.IsEnabled;
            selectionBanner.Children.Clear();
            selectionBanner.Visibility = full && totalMatches > visible.Count ? Visibility.Visible : Visibility.Collapsed;
            if (selectionBanner.Visibility != Visibility.Visible)
                return;
            bool all = selection.Count == totalMatches;
            selectionBanner.Children.Add(UI.Text(all ? "已勾选全部 " + totalMatches + " 项匹配结果" : "已勾选本页 " + visible.Count + " 项", 12));
            if (!all)
                selectionBanner.Children.Add(UI.Button(Window, "全选全部 " + totalMatches + " 项匹配结果", SelectMatches, "Quiet"));
            selectionBanner.Children.Add(UI.Button(Window, "取消选择", () => { selection.Clear(); SelectionChanged(); }, "Quiet"));
        }

        private List<Entry> SelectedFiles()
        {
            return matching.Where(e => selection.Contains(e.Path)).ToList();
        }

        private void UpdateActions()
        {
            QueueInspector();
            bool bin = View == BinPage;
            sorting.IsEnabled = !Busy;
            if (View == Chats)
                projectInfo.IsEnabled = !Busy;
            var files = bin || selection.Count == 0 ? new List<Entry>() : SelectedFiles();
            int n = selection.Count;
            long weight = bin ? Stored.Where(r => selection.Contains(r.Folder)).Sum(r => r.Meta.Size) : files.Sum(e => e.Size);
            selectedText.Text = n == 0 ? "勾选项目可批量整理" : "已选 " + Labels.Count(n) + " 项 · " + Labels.Size(weight);
            hold.Content = bin ? "还原到原处" : n > 0 && files.All(e => e.Starred) ? "取消保留" : "标记保留";
            hold.IsEnabled = n > 0 && !Busy;
            if (bin)
            {
                SetAvailability(hold, n > 0 ? null : "请先勾选要还原的暂存项。");
                SetAvailability(move, n > 0 ? null : "请先勾选要清除的暂存项。");
                SetAvailability(clean, Stored.Count > 0 ? null : "暂存箱中没有可清除的项目。");
            }
            else
            {
                archiveSelection.Visibility = View == Chats || files.Any(e => e.Kind == Kind.Session) ? Visibility.Visible : Visibility.Collapsed;
                ConfigureBatchButtons(new BatchSelection(files), clean, move, archiveSelection);
            }
            allPage.IsEnabled = visible.Count > 0 && !Busy;
            allPage.Content = visible.Count > 0 && visible.All(r => r.Selected) ? "取消选择本页" : "选择本页";
            UpdateBanner();
        }
    }
}
