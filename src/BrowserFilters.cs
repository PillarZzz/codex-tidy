using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace CodexTidy
{
    internal sealed partial class Desk
    {
        private WrapPanel chips, breadcrumbs, childrenBar, projectInfo;
        private ComboBox sorting;
        private bool showProjects = true;
        private string projectFilter;
        private List<ProjectGroup> projectGroups;
        private StackPanel projectList;
        private Border projectPane;

        private static string[] FilterNames(string view)
        {
            if (view == Chats)
                return new[] { "全部", "普通会话", "已归档", "长期未活动", "已置顶", "已标记保留" };
            if (view == AdvicePage)
                return new[] { "全部", "建议清理", "建议复核", "建议保留", "已标记保留" };
            return new[] { "全部" }.Concat(Labels.Groups).Concat(new[] { "可直接清理", "可暂存", "已标记保留" }).ToArray();
        }

        private static string[] HeaderSorts(string name)
        {
            switch (name)
            {
                case "占用": return new[] { "占用从小到大", "占用从大到小" };
                case "名称": return new[] { "名称顺序", "名称逆序" };
                case "类别": return new[] { "类别顺序", "类别逆序" };
                case "状态": return new[] { "状态顺序", "状态逆序" };
                default: return new[] { "最久未动优先", "最近活动优先" };
            }
        }

        private static List<T> OrderRows<T>(IEnumerable<T> items, string option, Func<T, string> name,
            Func<T, string> group, Func<T, string> status, Func<T, long> size, Func<T, long> time, Func<T, string> path)
        {
            var text = StringComparer.CurrentCultureIgnoreCase;
            IOrderedEnumerable<T> ordered;
            switch (option)
            {
                case "占用从小到大": ordered = items.OrderBy(size); break;
                case "最久未动优先": ordered = items.OrderBy(time); break;
                case "最近活动优先": ordered = items.OrderByDescending(time); break;
                case "名称顺序": ordered = items.OrderBy(name, text); break;
                case "名称逆序": ordered = items.OrderByDescending(name, text); break;
                case "类别顺序": ordered = items.OrderBy(group, text); break;
                case "类别逆序": ordered = items.OrderByDescending(group, text); break;
                case "状态顺序": ordered = items.OrderBy(status, text); break;
                case "状态逆序": ordered = items.OrderByDescending(status, text); break;
                default: ordered = items.OrderByDescending(size); break;
            }
            return ordered.ThenBy(path, Paths.Comparer).ToList();
        }

        private FrameworkElement FilterBar(bool bin)
        {
            var bar = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            var tools = UI.Columns(1, 0, 0);
            chips = new WrapPanel();
            UI.Put(tools, chips);
            sorting = Select(Preferences.SortOptions, sort, "排序", value =>
            {
                sort = Store.Settings.Sort = value;
                try { Store.Save(); }
                catch (Exception ex) { Notify("无法保存排序设置。" + ex.Message); }
                selectionAnchor = null;
                pageNumber = 0;
                BeginQuery(true);
            });
            sorting.MinWidth = 130;
            sorting.VerticalAlignment = VerticalAlignment.Top;
            UI.Put(tools, sorting, 1);
            inspectorToggle = UI.Button(Window, "详情栏", () => SetInspector(!Store.Settings.ShowInspector));
            inspectorToggle.Margin = new Thickness(8, 0, 0, 0);
            inspectorToggle.VerticalAlignment = VerticalAlignment.Top;
            UI.Put(tools, inspectorToggle, 2);
            bar.Children.Add(tools);
            if (bin)
                return bar;
            foreach (string name in FilterNames(View))
            {
                var button = UI.Button(Window, name, () => { filter = name; ApplyQuery(); }, "Chip");
                button.Tag = name;
                chips.Children.Add(button);
            }
            breadcrumbs = new WrapPanel();
            childrenBar = new WrapPanel();
            projectInfo = new WrapPanel();
            bar.Children.Add(breadcrumbs);
            bar.Children.Add(childrenBar);
            bar.Children.Add(projectInfo);
            return bar;
        }

        private void UpdateFilters(Dictionary<string, int> counts, Dictionary<string, long> children)
        {
            foreach (Button button in chips.Children)
            {
                string name = (string)button.Tag;
                button.Content = name + " " + Labels.Count(counts[name]);
                AutomationProperties.SetName(button, (string)button.Content);
                button.SetResourceReference(Control.BackgroundProperty, filter == name ? "BgSelected" : "BgCard");
                button.FontWeight = filter == name ? FontWeights.SemiBold : FontWeights.Normal;
            }
            breadcrumbs.Children.Clear();
            childrenBar.Children.Clear();
            if (folderFilter == null)
                return;
            var source = Sources.Where(s => Paths.Comparer.Equals(s.Path, folderFilter) || Paths.Within(folderFilter, s.Path))
                .OrderByDescending(s => s.Path.Length).FirstOrDefault();
            var segments = new Stack<string>();
            for (string dir = folderFilter; dir != null; dir = Path.GetDirectoryName(dir))
            {
                segments.Push(dir);
                if (source == null || Paths.Comparer.Equals(dir, source.Path))
                    break;
            }
            foreach (string segment in segments)
            {
                string label = source != null && Paths.Comparer.Equals(source.Path, segment) ? source.Name : Path.GetFileName(segment);
                if (breadcrumbs.Children.Count > 0)
                    breadcrumbs.Children.Add(UI.Text(" / ", 12, UI.Muted));
                var button = UI.Button(Window, label, () => SetFolder(segment), "Quiet");
                button.ToolTip = segment;
                breadcrumbs.Children.Add(button);
            }
            breadcrumbs.Children.Add(UI.Button(Window, "× 清除目录筛选", () => SetFolder(null), "Quiet"));
            foreach (var child in children.OrderByDescending(p => p.Value).ThenBy(p => p.Key, Paths.Comparer).Take(8))
            {
                string dir = child.Key;
                var button = UI.Button(Window, Path.GetFileName(dir) + " · " + Labels.Size(child.Value), () => SetFolder(dir), "Chip");
                button.ToolTip = dir;
                childrenBar.Children.Add(button);
            }
        }

        private void SetFolder(string dir)
        {
            folderFilter = dir;
            ApplyQuery();
        }

        private void SetProject(string key)
        {
            projectFilter = key;
            ApplyQuery();
        }

        private void UpdateProjects()
        {
            projectInfo.Children.Clear();
            var toggle = UI.Button(Window, "按项目分组", () =>
            {
                showProjects = !showProjects;
                projectPane.Visibility = showProjects ? Visibility.Visible : Visibility.Collapsed;
                UpdateProjects();
            }, "Chip");
            toggle.SetResourceReference(Control.BackgroundProperty, showProjects ? "BgSelected" : "BgCard");
            projectInfo.Children.Add(toggle);
            projectList.Children.Clear();
            projectList.Children.Add(UI.Button(Window, "全部项目", () => SetProject(null), "Quiet"));
            foreach (var group in projectGroups)
            {
                var labels = new StackPanel();
                labels.Children.Add(UI.Text(group.DisplayName, 13, UI.Ink, true));
                labels.Children.Add(UI.Text(group.SessionCount + " 个会话 · " + Labels.Size(group.TotalSize), 11, UI.Muted));
                if (group.DirectoryMissing)
                    labels.Children.Add(UI.Text("目录已移除", 11, "StatusReviewInk"));
                var row = UI.Row(Window, labels, group.DisplayName, () => SetProject(group.ProjectPath));
                row.ToolTip = group.ProjectPath;
                projectList.Children.Add(row);
                if (!Paths.Comparer.Equals(group.ProjectPath, projectFilter))
                    continue;
                row.SetResourceReference(Control.BackgroundProperty, "BgSelected");
                projectInfo.Children.Add(UI.Text(group.DisplayName + " · " + group.SessionCount + " 个会话  ", 13));
                var archive = UI.Button(Window, "归档此项目空闲会话", () =>
                {
                    var items = Data.Files.Where(e => e.Kind == Kind.Session && !e.Archived &&
                        Paths.Comparer.Equals(ProjectGroup.Key(e.Project), group.ProjectPath)).ToList();
                    ArchiveFiles(items);
                }, "Quiet");
                SetAvailability(archive, group.ArchivableCount == 0 ? "此项目没有可归档的普通会话。" : null);
                projectInfo.Children.Add(archive);
                var terminal = UI.Button(Window, "在终端打开目录", () => OpenInTerminal(group.ProjectPath), "Quiet");
                SetAvailability(terminal, TerminalReason(group.ProjectPath));
                projectInfo.Children.Add(terminal);
                projectInfo.Children.Add(UI.Button(Window, "× 清除项目筛选", () => SetProject(null), "Quiet"));
            }
            if (projectFilter != null && !projectGroups.Any(g => Paths.Comparer.Equals(g.ProjectPath, projectFilter)))
                projectInfo.Children.Add(UI.Button(Window, "× 清除项目筛选", () => SetProject(null), "Quiet"));
        }
    }
}
