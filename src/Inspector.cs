using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CodexTidy
{
    // A stored payload has a neutral on-disk name. Always apply policy to its original name too.
    internal sealed class PreviewFile
    {
        private readonly string path, original, root, identity;
        private readonly long? size;
        private readonly DateTime? modified;

        public PreviewFile(Entry entry)
        {
            path = original = entry.Path;
            root = entry.Source.Path;
            identity = entry.Identity;
        }

        public PreviewFile(StoredItem item)
        {
            original = item.Original;
            path = Path.Combine(item.Folder, "content");
            root = item.Root;
            identity = item.Meta.Identity;
            size = item.Meta.Size;
            modified = new DateTime(item.Meta.ModifiedTicks, DateTimeKind.Utc);
        }

        public string Extension { get { return Path.GetExtension(original).ToLowerInvariant(); } }
        public bool Protected { get { return Policy.IsSensitive(original) || Policy.IsSensitive(path); } }
        public bool Text { get { return new[] { ".log", ".txt", ".json", ".ps1", ".sh" }.Contains(Extension); } }
        public bool Picture { get { return new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif" }.Contains(Extension); } }

        public FileStream Open()
        {
            if (Protected)
                throw new IOException("受保护的凭据、配置或数据库，不提供内容预览。");
            return NativeFile.OpenPreview(path, root, identity, size, modified);
        }

        public string ReadText(bool tail)
        {
            if (Protected || !Text)
                throw new IOException("此文件不提供文本预览。");
            using (var input = Open())
            {
                const int limit = 8192;
                long offset = tail ? Math.Max(0, input.Length - 24576) : 0;
                input.Position = offset;
                byte[] bytes = SessionPreview.ReadBytes(input, tail ? 24576 : limit * 4);
                int start = 0;
                if (offset > 0)
                    while (start < bytes.Length && (bytes[start] & 0xc0) == 0x80)
                        start++;
                string text = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
                if (offset == 0)
                    text = text.TrimStart('\uFEFF');
                if (!tail)
                {
                    if (text.Length <= limit)
                        return text;
                    return text.Substring(0, Char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit);
                }
                int cut = Math.Max(0, text.Length - limit);
                if (cut > 0 || offset > 0)
                {
                    if (cut < text.Length && Char.IsLowSurrogate(text[cut]))
                        cut++;
                    if (cut == 0 || text[cut - 1] != '\n')
                    {
                        int end = text.IndexOf('\n', cut);
                        if (end >= 0 && end + 1 < text.Length)
                            cut = end + 1;
                    }
                }
                return text.Substring(cut);
            }
        }

        public BitmapImage ReadImage()
        {
            using (var input = Open())
            {
                if (!Picture || input.Length > 16 * 1024 * 1024)
                    throw new IOException("图片超过 16 MiB 或格式不支持。");
                var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                int width = decoder.Frames[0].PixelWidth, height = decoder.Frames[0].PixelHeight;
                input.Position = 0;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                if (width >= height)
                    image.DecodePixelWidth = Math.Min(540, width);
                else
                    image.DecodePixelHeight = Math.Min(540, height);
                image.StreamSource = input;
                image.EndInit();
                image.Freeze();
                return image;
            }
        }
    }

    internal sealed partial class Desk
    {
        private readonly DispatcherTimer inspectorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        private readonly CodexClientPool previewClients = new CodexClientPool();
        private CancellationTokenSource previewReading;
        private int previewVersion;
        private bool preferChecked, explicitRow;
        private Border inspector;
        private Button inspectorToggle;
        private GridSplitter splitter;
        private ColumnDefinition sideColumn, dividerColumn;
        private double inspectorWidth = 370;

        private Grid InspectorLayout(Border list)
        {
            var grid = UI.Columns(1, -6, -inspectorWidth);
            UI.Put(grid, list);
            sideColumn = grid.ColumnDefinitions[2];
            sideColumn.MaxWidth = 540;
            dividerColumn = grid.ColumnDefinitions[1];
            splitter = new GridSplitter
            {
                Width = 6, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0, 0, 1, 0),
                ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext
            };
            splitter.SetResourceReference(Control.BorderBrushProperty, UI.Line);
            splitter.DragCompleted += delegate { inspectorWidth = sideColumn.ActualWidth; };
            AutomationProperties.SetName(splitter, "调整详情栏宽度");
            UI.Put(grid, splitter, 1);
            inspector = UI.Card(null, 12);
            AutomationProperties.SetName(inspector, "详情与预览栏");
            UI.Put(grid, inspector, 2);
            ApplyInspectorVisibility();
            return grid;
        }

        private void SetInspector(bool show)
        {
            if (Store.Settings.ShowInspector != show)
            {
                Store.Settings.ShowInspector = show;
                try { Store.Save(); }
                catch (Exception ex) { Notify("详情栏设置未能保存。" + ex.Message); }
            }
            ApplyInspectorVisibility();
            QueueInspector();
        }

        private void ApplyInspectorVisibility()
        {
            bool show = Store.Settings.ShowInspector;
            sideColumn.MinWidth = show ? 290 : 0;
            sideColumn.Width = new GridLength(show ? inspectorWidth : 0);
            dividerColumn.Width = new GridLength(show ? 6 : 0);
            inspector.Visibility = splitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            inspectorToggle.ToolTip = (show ? "收起" : "展开") + "详情栏 (Alt+P)";
            inspectorToggle.SetResourceReference(Control.BackgroundProperty, show ? "BgSelected" : "BgCard");
        }

        private void InvalidateInspector()
        {
            inspectorTimer.Stop();
            ++previewVersion;
            if (previewReading != null)
            {
                previewReading.Cancel();
                previewReading = null;
            }
            if (inspector != null && inspector.Child != null)
                inspector.Child.IsEnabled = false;
        }

        private void QueueInspector()
        {
            InvalidateInspector();
            if (inspector != null && Store.Settings.ShowInspector && table.IsEnabled)
                inspectorTimer.Start();
        }

        private void RefreshInspector()
        {
            if (inspector == null || !Store.Settings.ShowInspector)
                return;
            var body = new StackPanel();
            var bar = new WrapPanel();
            var pane = UI.Rows(true, false);
            UI.Put(pane, UI.Scroll(body));
            UI.Put(pane, bar, 0, 1);
            inspector.Child = pane;
            if (selection.Count > 1 && !explicitRow)
            {
                Summary(body, bar);
                return;
            }

            var row = table.SelectedItem as BrowserRow;
            if (selection.Count == 1 && (row == null || preferChecked))
            {
                if (View == BinPage)
                {
                    var checkedItem = matchingBin.FirstOrDefault(r => selection.Contains(r.Folder));
                    row = checkedItem == null ? null : new BrowserRow { Stored = checkedItem };
                }
                else
                {
                    var checkedFile = matching.FirstOrDefault(f => selection.Contains(f.Path));
                    row = checkedFile == null ? null : new BrowserRow { File = checkedFile };
                }
            }
            if (row == null)
            {
                inspector.Child = Empty("info", "详情与预览", "选中一行查看内容，或勾选多项一起整理。");
                return;
            }

            var e = row.File;
            var item = row.Stored;
            var title = UI.Wrap(row.Name, 18, UI.Ink);
            title.FontWeight = FontWeights.SemiBold;
            body.Children.Add(title);
            var badges = new WrapPanel { Margin = new Thickness(0, 6, 0, 8) };
            badges.Children.Add(Badge(row.Group, "BgCardElevated"));
            badges.Children.Add(Badge(row.Status, e != null && !e.Starred && e.Advice == Advice.Review ? "StatusReviewBg" : "BgAccentSubtle"));
            body.Children.Add(badges);
            body.Children.Add(UI.Card(UI.Wrap(e != null ? e.Reason : "已移入暂存箱。还原会放回原位置，彻底清除后释放空间。", 12), 9, "BgAccentSubtle"));
            var preview = new StackPanel { Margin = new Thickness(0, 10, 0, 8) };
            body.Children.Add(preview);
            AddPreview(preview, row);
            Field(body, "占用", row.Size);
            if (e != null)
            {
                Field(body, "修改时间", Labels.When(e.Modified));
                if (e.Kind == Kind.Session)
                {
                    Field(body, "会话状态", (e.Archived ? "已归档" : "普通会话") + (e.Pinned ? " · 已置顶" : ""));
                    Field(body, "最近活动", Labels.When(e.Activity));
                    Field(body, "会话 ID", e.SessionId);
                    Field(body, "项目路径", e.Project);
                }
                Field(body, "完整路径", e.Path);

            }
            else
            {
                Field(body, "原位置", item.Original);
                Field(body, "暂存时间", Labels.When(new DateTime(item.Meta.StoredTicks, DateTimeKind.Utc)));
            }
            RowCommands(row, (label, act, reason) => SetAvailability(ActionButton(bar, label, act), reason));
        }

        private static Border Badge(string text, string color)
        {
            return new Border { Child = UI.Text(text, 11), CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 5, 0), Padding = new Thickness(6, 2, 6, 2) }.Surface(color);
        }

        private void Summary(StackPanel body, WrapPanel bar)
        {
            body.Children.Add(UI.Text("已勾选 " + Labels.Count(selection.Count) + " 项", 18, UI.Ink, true));
            if (View == BinPage)
            {
                var items = matchingBin.Where(i => selection.Contains(i.Folder)).ToList();
                Field(body, "总占用", Labels.Size(items.Sum(i => i.Meta.Size)));
                Field(body, "暂存文件", items.Count + " 项可还原或彻底清除");
                BinButtons(bar, items);
                return;
            }
            var files = SelectedFiles();
            Field(body, "总占用", Labels.Size(files.Sum(e => e.Size)));
            foreach (var group in files.GroupBy(e => e.Kind))
                Field(body, Labels.Group(group.Key), group.Count() + " 项");
            body.Children.Add(UI.Rule());
            var batch = new BatchSelection(files);
            Field(body, "可直接清理", batch.Cleanable.Count + " 项");
            Field(body, "可暂存", batch.Stageable.Count + " 项");
            Field(body, "可变更归档", (batch.Archivable.Count + batch.Unarchivable.Count) + " 项");
            Field(body, "已标记保留", files.Count(e => e.Starred) + " 项");
            var cleanButton = ActionButton(bar, "直接清理…", () => CleanFiles(files));
            var stageButton = ActionButton(bar, "移入暂存箱…", () => MoveFiles(files));
            var archiveButton = ActionButton(bar, "归档会话…", () => ArchiveFiles(files));
            ConfigureBatchButtons(batch, cleanButton, stageButton, archiveButton);
            cleanButton.Visibility = View == Chats ? Visibility.Collapsed : Visibility.Visible;
            archiveButton.Visibility = files.Any(e => e.Kind == Kind.Session) ? Visibility.Visible : Visibility.Collapsed;
            ActionButton(bar, files.All(e => e.Starred) ? "取消保留" : "标记保留", () => ToggleKeep(files));
        }

        private Button ActionButton(WrapPanel bar, string label, Action act)
        {
            var b = UI.Button(Window, label, act);
            b.Padding = new Thickness(8, 4, 8, 4);
            b.Margin = new Thickness(0, 5, 4, 0);
            b.IsEnabled = !Busy;
            bar.Children.Add(b);
            return b;
        }

        private void BinButtons(WrapPanel bar, List<StoredItem> items)
        {
            ActionButton(bar, "还原到原处", () => FinishItems(items, false));
            ActionButton(bar, "彻底清除…", () => FinishItems(items, true));
        }

        private static string TerminalReason(string dir)
        {
            if (String.IsNullOrWhiteSpace(dir))
                return "此会话未关联项目目录。";
            return Directory.Exists(dir) ? null : "项目目录已移除或无法访问。";
        }

        private void SetAvailability(Button button, string reason)
        {
            button.IsEnabled = reason == null && !Busy;
            button.ToolTip = Busy ? "请等待当前操作完成。" : reason;
            ToolTipService.SetShowOnDisabled(button, true);
        }

        private void ConfigureBatchButtons(BatchSelection batch, Button cleanButton, Button stageButton, Button archiveButton)
        {
            int total = batch.Files.Count;
            ConfigureAction(cleanButton, "直接清理", batch.Cleanable.Count, total, "所选项目均受保护、已保留或不支持直接清理。");
            ConfigureAction(stageButton, batch.StageLabel, batch.Stageable.Count, total, "所选项目均受保护、已保留或不支持暂存。");
            ConfigureAction(archiveButton, batch.Undo ? "取消归档" : "归档会话", batch.ArchiveTargets.Count, total,
                "需要可变更归档状态的会话，已置顶、正在写入或已保留的会话会跳过。");
        }

        private void ConfigureAction(Button button, string label, int count, int total, string reason)
        {
            button.Content = label + (count > 0 && count < total ? " (" + count + "/" + total + ")" : "") + "…";
            AutomationProperties.SetName(button, (string)button.Content);
            SetAvailability(button, total == 0 ? "请先勾选项目。" : count == 0 ? reason : null);
        }

        private void RowCommands(BrowserRow row, Action<string, Action, string> add)
        {
            var e = row.File;
            if (e == null)
            {
                var items = new List<StoredItem> { row.Stored };
                add("还原到原处", () => FinishItems(items, false), null);
                add("彻底清除…", () => FinishItems(items, true), null);
                add("复制原路径", () => CopyText(row.Stored.Original, "原路径"), null);
                return;
            }
            var files = new List<Entry> { e };
            if (e.Kind == Kind.Session)
            {
                string noId = String.IsNullOrEmpty(e.SessionId) ? "此会话缺少会话 ID。" : null;
                add("复制恢复命令", () => CopyText(CodexClient.ResumeCommand(e), "恢复命令"), noId);
                add("复制会话 ID", () => CopyText(e.SessionId, "会话 ID"), noId);
                add("在终端打开项目目录", () => OpenInTerminal(e.Project), TerminalReason(e.Project));
                add("定位记录文件", () => Reveal(e.Path), null);
                bool eligible = CodexClient.Eligible(e);
                string reason = "会话已保留、已置顶、正在写入或无法核实状态。";
                add(e.Archived ? "取消归档…" : "归档会话…", () => ArchiveFiles(files), eligible ? null : reason);
                add(e.Archived ? "移入暂存箱…" : "归档并暂存…", () => MoveFiles(files),
                    (e.Archived ? e.Movable && !e.Starred : eligible) ? null : reason);
            }
            else
            {
                add(e.IsFoldedDirectory ? "打开目录" : "定位文件", () => Reveal(e.Path, e.IsFoldedDirectory), null);
                add("复制完整路径", () => CopyText(e.Path, "完整路径"), null);
                add("仅看所在目录", () => Drill(Files, "全部", Path.GetDirectoryName(e.Path)), null);
                add("直接清理…", () => CleanFiles(files), e.DirectCleanable && !e.Starred ? null : "此项受保护、已保留或不支持直接清理。");
                add("移入暂存箱…", () => MoveFiles(files), e.Movable && !e.Starred ? null : "此项受保护、已保留或不支持暂存。");
            }
            add(e.Starred ? "取消保留" : "标记保留", () => ToggleKeep(files), null);
        }

        private void AddPreview(StackPanel panel, BrowserRow row)
        {
            var e = row.File;
            if (e != null && e.IsFoldedDirectory)
            {
                panel.Children.Add(UI.Wrap("聚合目录 · " + Labels.Count(e.FoldedFileCount) + " 个文件"));
                return;
            }
            var file = e != null ? new PreviewFile(e) : new PreviewFile(row.Stored);
            if (file.Protected)
            {
                panel.Children.Add(UI.Wrap("受保护的凭据、配置或数据库，不提供内容预览。"));
                return;
            }
            var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            if ((e != null && e.Kind == Kind.Session) || (row.Stored != null && Sessions.Id(row.Stored.Original) != null))
            {
                bool compressed = file.Extension == ".zst";
                if (compressed && e == null)
                {
                    panel.Children.Add(UI.Wrap("还原后可从会话资料库预览压缩记录。"));
                    return;
                }
                LoadPreview(host, compressed ? "正在读取压缩会话摘要…" : "正在读取会话…",
                    token =>
                    {
                        if (compressed)
                            return previewClients.Read(e, token);
                        using (var input = file.Open())
                            return SessionPreview.ReadLocal(input);
                    }, Conversation, compressed ? "暂时无法读取压缩记录，请确认已安装 Codex CLI 并已索引此会话。" : null);
            }
            else if (file.Text)
            {
                var tabs = UI.Inline();
                Button tail = null, head = null;
                Action<bool> show = latest =>
                {
                    tail.IsEnabled = !latest;
                    head.IsEnabled = latest;
                    LoadPreview(host, "正在读取文本…", token => file.ReadText(latest), text =>
                    {
                        var box = Selectable(text);
                        box.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI");
                        box.MaxHeight = 230;
                        box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                        if (latest)
                            box.Loaded += delegate { box.ScrollToEnd(); };
                        return box;
                    });
                };
                tail = UI.Button(Window, "最新尾部", () => show(true), "Quiet");
                head = UI.Button(Window, "文件开头", () => show(false), "Quiet");
                tabs.Children.Add(tail);
                tabs.Children.Add(head);
                panel.Children.Add(tabs);
                show(true);
            }
            else if (file.Picture && (e == null ? row.Stored.Meta.Size : e.Size) <= 16L * 1024 * 1024)
                LoadPreview(host, "正在读取图片…", token => file.ReadImage(),
                    img => new Image { Source = img, MaxHeight = 240, Stretch = Stretch.Uniform });
            else
            {
                panel.Children.Add(UI.Wrap(file.Picture ? "图片超过 16 MiB，仅显示文件信息。" : "此文件类型仅显示文件信息。", 12));
                return;
            }
            panel.Children.Add(host);
        }

        private async void LoadPreview<T>(ContentControl host, string loading, Func<CancellationToken, T> read,
            Func<T, FrameworkElement> render, string failure = null)
        {
            if (previewReading != null)
                previewReading.Cancel();
            int version = ++previewVersion;
            var current = new CancellationTokenSource();
            previewReading = current;
            host.Content = UI.Wrap(loading, 12);
            try
            {
                var data = await Task.Run(() => read(current.Token), current.Token);
                if (version == previewVersion)
                    host.Content = render(data);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (version == previewVersion)
                    host.Content = UI.Wrap(failure ?? ("暂时无法预览。" + ex.Message), 12);
            }
            finally
            {
                if (previewReading == current)
                    previewReading = null;
                current.Dispose();
            }
        }

        private static FrameworkElement Conversation(SessionPreviewData data)
        {
            var sp = new StackPanel();
            Field(sp, "会话模型", data.Model);
            Field(sp, "工作目录", data.Cwd);
            // Bound the number of visual elements even for a dense, small rollout.
            bool trim = !data.OmittedMiddle && data.Turns.Count > 8;
            for (int i = 0; i <= data.Turns.Count; i++)
            {
                if ((data.OmittedMiddle && i == data.HeadCount) || (trim && i == 2))
                    sp.Children.Add(UI.Wrap("… 中间省略若干轮对话 …", 12));
                if (i == data.Turns.Count || (trim && i >= 2 && i < data.Turns.Count - 4))
                    continue;
                var turn = data.Turns[i];
                bool user = turn.Role == "user";
                var bubble = new StackPanel();
                bubble.Children.Add(UI.Text(user ? "用户" : "Codex", 11, UI.Accent, true));
                bubble.Children.Add(Selectable(turn.Text));
                var card = UI.Card(bubble, 8, user ? "ChatUserBg" : "ChatBotBg");
                card.Margin = new Thickness(user ? 10 : 0, 3, user ? 0 : 10, 1);
                sp.Children.Add(card);
            }
            if (!String.IsNullOrEmpty(data.Note))
                sp.Children.Add(UI.Wrap(data.Note, 12));
            return sp;
        }
    }
}
