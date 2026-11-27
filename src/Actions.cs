using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexTidy
{
    internal sealed partial class Desk
    {
        private Window Dialog(string title, double width = 580)
        {
            var w = new Window
            {
                Title = title + " · 拾简",
                Width = Math.Min(width, SystemParameters.WorkArea.Width - 30),
                MaxHeight = Math.Max(460, SystemParameters.WorkArea.Height - 90),
                SizeToContent = SizeToContent.Height,
                FontFamily = Window.FontFamily,
                FontSize = 13,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Icon = Window.Icon
            };
            if (Window.IsVisible)
                w.Owner = Window;
            w.SourceInitialized += delegate { Theme.SetTitleBar(w, appliedDark == true); };
            w.Resources.MergedDictionaries.Add(Window.Resources);
            w.SetResourceReference(Window.BackgroundProperty, "BgWindow");
            w.SetResourceReference(Window.ForegroundProperty, UI.Ink);
            return w;
        }

        private static TextBox Selectable(string text)
        {
            return new TextBox
            {
                Text = text,
                IsReadOnly = true,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
        }

        private static void Field(StackPanel sp, string label, string value)
        {
            if (String.IsNullOrWhiteSpace(value))
                return;
            var g = UI.Columns(-85, 1);
            g.Margin = new Thickness(0, 4, 0, 4);
            UI.Put(g, UI.Text(label, 12, UI.Muted));
            UI.Put(g, Selectable(value), 1);
            sp.Children.Add(g);
        }

        private static StackPanel DialogBody(Window w, string title, string sub)
        {
            var sp = new StackPanel
            {
                Margin = new Thickness(23, 19, 23, 21)
            };
            var name = UI.Wrap(title, 20, UI.Ink);
            name.FontWeight = FontWeights.SemiBold;
            sp.Children.Add(name);
            var caption = UI.Wrap(sub, 12);
            caption.Margin = new Thickness(0, 6, 0, 12);
            sp.Children.Add(caption);
            w.Content = UI.Scroll(sp);
            return sp;
        }

        private Button ModalButton(Window w, string text, Action action, string style = null)
        {
            var b = UI.Button(w, text, action, style);
            b.Margin = new Thickness(6, 0, 0, 0);
            return b;
        }

        private void Reveal(string path, bool directory = false)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), (directory ? "" : "/select,") + "\"" + path + "\"") { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                Notify("无法定位文件。" + ex.Message);
            }
        }

        private void CopyText(string text, string label)
        {
            if (String.IsNullOrEmpty(text))
                return;
            try
            {
                Clipboard.SetText(text);
                Notify("已复制" + label + "。");
            }
            catch (ExternalException ex) { Notify("剪贴板正忙，复制失败。" + ex.Message); }
        }

        private void OpenInTerminal(string dir)
        {
            if (!Directory.Exists(dir))
            {
                Notify("项目目录已移除或无法访问。");
                return;
            }
            try
            {
                string wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "WindowsApps", "wt.exe");
                if (!File.Exists(wt))
                    wt = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                        .Select(p => p.Trim().Trim('"')).Where(p => p.Length > 0 && Path.IsPathRooted(p))
                        .Select(p => Path.Combine(p, "wt.exe")).FirstOrDefault(File.Exists);
                if (wt != null && dir.IndexOf(';') < 0)
                {
                    // A trailing backslash must not escape the closing argument quote.
                    string argument = dir.EndsWith("\\") ? dir + "\\" : dir;
                    try
                    {
                        using (Process.Start(new ProcessStartInfo(wt, "-d \"" + argument + "\"") { UseShellExecute = false })) { }
                        return;
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                }
                string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                using (Process.Start(new ProcessStartInfo(shell, "-NoExit") { WorkingDirectory = dir, UseShellExecute = true })) { }
            }
            catch (Exception ex) { Notify("无法打开终端。" + ex.Message); }
        }

        private void ToggleKeep(List<Entry> files)
        {
            if (Busy || files.Count == 0)
                return;
            bool keep = !files.All(e => e.Starred);
            var previous = files.Where(e => Store.Kept.Contains(e.Path)).ToList();
            try
            {
                foreach (var e in files)
                {
                    if (keep)
                        Store.Kept.Add(e.Path);
                    else
                        Store.Kept.Remove(e.Path);
                }

                Store.Save();
            }
            catch (Exception ex)
            {
                foreach (var e in files)
                    Store.Kept.Remove(e.Path);
                foreach (var e in previous)
                    Store.Kept.Add(e.Path);
                Notify("无法保存保留标记。" + ex.Message);
                return;
            }
            foreach (var e in files)
                e.Starred = keep;
            Recount();
            RefreshTableInPlace();
            Notify((keep ? "已标记保留 " : "已取消保留 ") + files.Count + " 项。");
        }

        private bool Confirm(string title, string message, IEnumerable<string> paths, string accept, bool purge)
        {
            var w = Dialog(title);
            var sp = DialogBody(w, title, message);
            var list = new ListBox
            {
                ItemsSource = paths,
                MaxHeight = 200,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
            sp.Children.Add(UI.Card(list, 8));
            bool yes = false;
            var bar = UI.Inline();
            bar.HorizontalAlignment = HorizontalAlignment.Right;
            bar.Margin = new Thickness(0, 16, 0, 0);
            var cancel = ModalButton(w, "取消", () => w.Close());
            cancel.IsCancel = true;
            cancel.IsDefault = purge;
            var ok = ModalButton(w, accept, () =>
            {
                yes = true;
                w.Close();
            }, "Primary");
            ok.IsDefault = !purge;
            if (purge)
                ok.Style = (Style)w.FindResource("Danger");
            w.ContentRendered += delegate { (purge ? cancel : ok).Focus(); };

            bar.Children.Add(cancel);
            bar.Children.Add(ok);
            sp.Children.Add(bar);
            w.ShowDialog();
            return yes;
        }

        private sealed class BatchSelection
        {
            public readonly List<Entry> Files, Cleanable, Stageable, Archivable, Unarchivable;
            public bool Undo { get { return Archivable.Count == 0 && Unarchivable.Count > 0; } }
            public List<Entry> ArchiveTargets { get { return Undo ? Unarchivable : Archivable; } }
            public string StageLabel { get { return Archivable.Count > 0 ? "归档并暂存" : "移入暂存箱"; } }

            public BatchSelection(List<Entry> files)
            {
                Files = files;
                Cleanable = files.Where(e => e.DirectCleanable && !e.Starred).ToList();
                var eligible = files.Where(CodexClient.Eligible).ToList();
                Archivable = eligible.Where(e => !e.Archived).ToList();
                Unarchivable = eligible.Where(e => e.Archived).ToList();
                Stageable = files.Where(e => e.Movable && !e.Starred).Union(Archivable).ToList();
            }

            public string SkipNote(int count)
            {
                int skipped = Files.Count - count;
                return skipped == 0 ? "" : " 自动跳过 " + skipped + " 项受保护、已保留或状态不适用的项目。";
            }
        }

        private void MoveFiles(List<Entry> selected)
        {
            var batch = new BatchSelection(selected);
            var files = batch.Stageable;
            if (Busy || files.Count == 0)
                return;
            bool archive = batch.Archivable.Count > 0;
            string action = batch.StageLabel;
            string msg = files.Count + " 项，共 " + Labels.Size(files.Sum(e => e.Size)) + "。文件会移到同盘暂存箱，可还原。";
            if (archive)
                msg += " 其中 " + batch.Archivable.Count + " 个普通会话将先归档。";
            if (files.Any(e => e.Kind == Kind.Session))
                msg += " 会话正文在还原前可能无法打开。";
            if (!Confirm(action + "？", msg + batch.SkipNote(files.Count), files.Select(e => e.Path),
                archive ? "确认归档并暂存" : "确认暂存", false))
                return;
            RunFileActions(files, action, true, new HashSet<Entry>(batch.Archivable));
        }

        private static Sessions SessionIndex(Entry e)
        {
            return e.Kind == Kind.Session ? new Sessions(e.Source.Path, new List<string>()) : null;
        }

        private void CleanFiles(List<Entry> selected)
        {
            var batch = new BatchSelection(selected);
            var files = batch.Cleanable;
            if (Busy || files.Count == 0)
                return;
            string message = files.Count + " 项，共 " + Labels.Size(files.Sum(e => e.Size)) + "。所选缓存和日志将被永久删除，无法从暂存箱还原。";
            if (!Confirm("直接清理所选文件？", message + batch.SkipNote(files.Count), files.Select(e => e.Path), "永久清理", true))
                return;
            RunBatch(files, "直接清理", e => e.Path, (e, changes) =>
            {
                vault.DeleteDirect(e);
                changes.Files[e.Path] = null;
            }, weight: e => e.Size);
        }

        private void EmptyVault()
        {
            FinishItems(Stored.ToList(), true);
        }

        private void BinAction(bool purge)
        {
            FinishItems(Stored.Where(r => selection.Contains(r.Folder)).ToList(), purge);
        }

        private void FinishItems(List<StoredItem> items, bool purge)
        {
            if (Busy || items.Count == 0)
                return;
            if (purge && !Confirm("彻底清除所选文件？", items.Count + " 项，共 " + Labels.Size(items.Sum(r => r.Meta.Size)) + "。清除将永久删除这些暂存副本，此操作无法撤销。", items.Select(r => r.Original), "永久清除", true))
                return;
            RunBatch(items, purge ? "彻底清除" : "还原", r => r.Original, (r, changes) =>
            {
                vault.Finish(r, purge);
                changes.RemoveStored.Add(r);
                if (!purge)
                {
                    try
                    {
                        var entry = Scanner.ReadRestored(r.Original, Sources, Store);
                        if (entry != null)
                            changes.Files[entry.Path] = entry;
                    }
                    catch (Exception ex)
                    {
                        throw new IOException("文件已还原，无法同步列表，请重新扫描。" + ex.Message, ex);
                    }
                }
            }, weight: r => r.Meta.Size);
        }

        private void ArchiveFiles(List<Entry> selected)
        {
            var batch = new BatchSelection(selected);
            var items = batch.ArchiveTargets;
            if (Busy || items.Count == 0)
                return;
            string action = batch.Undo ? "取消归档" : "归档";
            string message = batch.Undo ? "个会话将回到普通会话列表。" : "个会话将移到归档列表，历史记录仍可恢复。";
            if (Confirm(action + "这些会话？", items.Count + " " + message + batch.SkipNote(items.Count),
                items.Select(e => e.Display + "  ·  " + e.SessionId), "确认" + action, false))
                RunFileActions(items, action, false, new HashSet<Entry>(items));
        }

        private void RunFileActions(List<Entry> items, string action, bool stage, HashSet<Entry> changeArchive)
        {
            string exe = changeArchive.Count == 0 ? null : CodexClient.Locate();
            if (exe == null && changeArchive.Count == items.Count)
            {
                Notify("未找到 codex.exe。安装 Codex CLI 后即可在拾简内归档。");
                return;
            }
            var clients = new Dictionary<string, CodexClient>(Paths.Comparer);
            RunBatch(items, action, e => e.Path, (e, changes) =>
            {
                var target = e;
                if (changeArchive.Contains(e))
                {
                    CodexClient client;
                    if (!clients.TryGetValue(e.Source.Path, out client))
                        clients[e.Source.Path] = client = new CodexClient(exe, e.Source.Path);
                    target = client.ChangeArchive(e, Store);
                    changes.Files[e.Path] = null;
                    changes.Files[target.Path] = target;
                }
                if (stage)
                {
                    changes.AddStored.Add(vault.Move(target, SessionIndex(target)));
                    changes.Files[target.Path] = null;
                }
            }, () =>
            {
                foreach (var client in clients.Values)
                    client.Dispose();
            }, stage ? (Func<Entry, long>)(e => e.Size) : null);
        }

        private sealed class BatchChanges
        {
            public readonly Dictionary<string, Entry> Files = new Dictionary<string, Entry>(Paths.Comparer);
            public readonly HashSet<StoredItem> RemoveStored = new HashSet<StoredItem>();
            public readonly List<StoredItem> AddStored = new List<StoredItem>();

            public void Apply(Desk desk)
            {
                desk.Data.Files.RemoveAll(e => Files.ContainsKey(e.Path));
                desk.Data.Files.AddRange(Files.Values.Where(e => e != null));
                desk.Stored.RemoveAll(RemoveStored.Contains);
                desk.Stored.AddRange(AddStored);
            }
        }

        private async void RunBatch<T>(List<T> items, string action, Func<T, string> name, Action<T, BatchChanges> apply, Action finish = null, Func<T, long> weight = null)
        {
            operating = true;
            progressText = "正在" + action + "…";
            if (View == Home || View == Scope)
                Render();
            else
            {
                UpdateShell();
                UpdateActions();
            }
            var changes = new BatchChanges();
            int done = 0;
            long bytes = 0;
            var errors = new List<string>();
            string refreshError = null;
            try
            {
                var progress = new Progress<string>(s =>
                {
                    if (!operating)
                        return;
                    progressText = s;
                    Part<TextBlock>("SideStatus").Text = s;
                });
                IProgress<string> report = progress;
                await Task.Run(() =>
                {
                    var clock = Stopwatch.StartNew();
                    try
                    {
                        for (int i = 0; i < items.Count; i++)
                        {
                            var item = items[i];
                            try
                            {
                                apply(item, changes);
                                done++;
                                if (weight != null)
                                    bytes += weight(item);
                            }
                            catch (Exception ex)
                            {
                                errors.Add(name(item) + "  ·  " + ex.Message);
                            }

                            if (clock.ElapsedMilliseconds >= 150)
                            {
                                report.Report(action + " " + (i + 1) + " / " + items.Count);
                                clock.Restart();
                            }
                        }
                    }
                    finally
                    {
                        if (finish != null)
                            finish();
                    }
                });
            }
            catch (Exception ex)
            {
                refreshError = ex.Message;
            }
            operating = false;
            try
            {
                changes.Apply(this);
                Recount();
                RefreshTableInPlace();
            }
            catch (Exception ex)
            {
                refreshError = ex.Message;
                UpdateShell();
            }

            string message = "已" + action + " " + done + " 项" + (weight == null ? "" : "，合计 " + Labels.Size(bytes)) + "。" + (errors.Count > 0 ? errors.Count + " 项未完成。" : "");
            if (refreshError != null)
                message += " 刷新统计失败，请重新扫描。" + refreshError;
            Notify(message, changes.AddStored.Count > 0);
            if (errors.Count > 0)
            {
                var w = Dialog("处理结果");
                var sp = DialogBody(w, "部分项目已跳过", message);
                foreach (var error in errors.Take(100))
                {
                    var txt = UI.Wrap(error);
                    txt.Margin = new Thickness(0, 5, 0, 5);
                    sp.Children.Add(txt);
                }

                if (errors.Count > 100)
                    sp.Children.Add(UI.Text("另有 " + (errors.Count - 100) + " 项跳过。", 12, UI.Muted));
                w.ShowDialog();
            }
        }
    }
}
