using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Web.Script.Serialization;

namespace CodexTidy
{
    internal static class Checks
    {
        private const string ArchivedId = "a1111111-1111-4111-8111-111111111111";
        private const string ActiveId = "b2222222-2222-4222-8222-222222222222";
        private static int assertions;
        private static void Require(bool test, string what)
        {
            if (!test)
                throw new Exception(what);
            assertions++;
        }

        private static void Refuses(Action f, string what)
        {
            try
            {
                f();
            }
            catch (IOException)
            {
                assertions++;
                return;
            }
            catch (InvalidDataException)
            {
                assertions++;
                return;
            }

            throw new Exception("Should have refused: " + what);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLink(string newFile, string existingFile, IntPtr security);
        private static string FileAt(string root, string name, string text, int days = 120)
        {
            string p = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            File.WriteAllText(p, text, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-days));
            return p;
        }

        private static ScanResult Scan(List<Source> roots, Store store)
        {
            return Scanner.Run(roots, store, null, CancellationToken.None);
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                return RunChecks(args);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Test setup or cleanup failed with {0} (0x{1:X8}). {2}", e.GetType().Name, e.HResult, e.Message);
                return 1;
            }
        }

        private static int RunChecks(string[] args)
        {
            Program.ConfigurePaths();
            string token = Guid.NewGuid().ToString("N"), baseDir = Path.GetFullPath(Path.GetTempPath()), temp = Path.Combine(baseDir, "codex-tidy-check-" + token);
            Directory.CreateDirectory(temp);
            string summary;
            try
            {
                if (args.Length > 0 && args[0] == "--scan")
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var store = new Store(Path.Combine(temp, "settings"));
                    var sources = Discovery.Sources(store);
                    var result = Scan(sources, store);
                    Console.WriteLine("sources={0} files={1} bytes={2} sessions={3} archived={4} named={5} withProject={6} pinned={7} clean={8} review={9} links={10} unreadable={11} notices={12} seconds={13:F1} cleanBytes={14}", result.VisitedSources, result.Files.Count, result.Files.Sum(e => e.Size), result.Files.Count(e => e.Kind == Kind.Session), result.Files.Count(e => e.Archived), result.Files.Count(e => e.Kind == Kind.Session && !e.Display.StartsWith("会话 · ")), result.Files.Count(e => !String.IsNullOrWhiteSpace(e.Project)), result.Files.Count(e => e.Pinned), result.Files.Count(e => e.Advice == Advice.Clean), result.Files.Count(e => e.Advice == Advice.Review), result.SkippedLinks, result.Unreadable, result.Notices.Count, watch.Elapsed.TotalSeconds, result.Files.Where(e => e.Advice == Advice.Clean).Sum(e => e.Size));
                    foreach (string notice in result.Notices)
                        Console.WriteLine(notice);
                    return 0;
                }

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
                if (args.Length == 2 && (args[0] == "--preview" || args[0] == "--preview-dark"))
                {
                    Preview(temp, args[1], args[0] == "--preview-dark");
                    return 0;
                }

                if (args.Length == 1 && args[0] == "--codex-integration")
                {
                    string exe = CodexClient.Locate();
                    if (exe == null)
                        throw new InvalidOperationException("These optional checks need a local codex.exe.");
                    // Action buttons locate the CLI again after the test redirects LOCALAPPDATA.
                    Environment.SetEnvironmentVariable("PATH", Path.GetDirectoryName(exe) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
                    ArchiveRoundTrip(exe, Path.Combine(temp, "plain"), false);
                    ArchiveRoundTrip(exe, Path.Combine(temp, "compressed"), true);
                    summary = "Passed {0} local Codex integration assertions.";
                }
                else
                {
                    Exercise(temp);
                    summary = "Passed {0} assertions.";
                }
                GC.KeepAlive(app);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("After " + assertions + " checks: " + e);
                return 1;
            }
            finally
            {
                string resolved = Path.GetFullPath(temp);
                if (Paths.Comparer.Equals(Path.GetDirectoryName(resolved), baseDir.TrimEnd('\\')) && Path.GetFileName(resolved) == "codex-tidy-check-" + token)
                {
                    // Windows can briefly retain SQLite file handles after the CLI exits.
                    for (int attempt = 0; ; attempt++)
                    {
                        try { Directory.Delete(resolved, true); break; }
                        catch (IOException ex)
                        {
                            int code = ex.HResult & 0xffff;
                            if (attempt == 10 || (code != 32 && code != 33 && code != 145))
                                throw;
                            Thread.Sleep(100);
                        }
                    }
                }
            }

            Console.WriteLine(summary, assertions);
            return 0;
        }

        private static void Exercise(string temp)
        {
            string profile = Path.Combine(temp, "redirect-test");
            string classic = Path.Combine(profile, "Documents", "Codex");
            string redirected = Path.Combine(temp, "redirected-documents");
            Directory.CreateDirectory(classic);
            Require(Discovery.Workspaces(redirected, profile).Single().Path == classic, "discover old workspace when Windows Documents was redirected");
            Directory.CreateDirectory(Path.Combine(redirected, "Codex"));
            Require(Discovery.Workspaces(redirected, profile).Count() == 2, "scan both workspaces when both exist");
            Require(Discovery.Workspaces(Path.Combine(profile, "Documents"), profile).Count() == 1, "deduplicate identical workspaces");
            var root = new Source("Codex 数据", Path.Combine(temp, "codex"), Origin.Home);
            var project = new Source("任务工作区", Path.Combine(temp, "projects"), Origin.Projects);
            var store = new Store(Path.Combine(temp, "settings"));
            var roots = new List<Source>
            {
                root,
                project
            };
            string old = FileAt(root.Path, "cache/old.json", "restore this");
            string fresh = FileAt(root.Path, "cache/fresh.json", "fresh", 0);
            string secret = FileAt(root.Path, "cache/.env.backup", "demo");
            string db = FileAt(root.Path, "cache/data.sqlite-wal", "synthetic");
            string runtime = FileAt(root.Path, "plugins/cache/plugin/v1/tool.js", "plugin");
            string image = FileAt(project.Path, "exports/prototype.png", "synthetic");
            string code = FileAt(project.Path, "widget/source.cs", "source");
            string hot = FileAt(root.Path, "sessions/rollout-" + ActiveId + ".jsonl", "{}");
            string archived = FileAt(root.Path, "archived_sessions/rollout-" + ArchivedId + ".jsonl.zst", "fixture");
            FileAt(root.Path, "session_index.jsonl", "{\"id\":\"" + ArchivedId + "\",\"thread_name\":\"归档草图\"}\nnot-json\n" + "{\"id\":\"" + ActiveId + "\",\"thread_name\":\"日历布局\"}\n");
            WriteArchiveIndex(root.Path);
            string hard = FileAt(root.Path, "cache/shared.json", "linked");
            Require(CreateHardLink(Path.Combine(root.Path, "cache", "other.json"), hard, IntPtr.Zero), "hard link fixture");
            var result = Scan(roots, store);
            var vault = new Vault(store);
            Func<string, Entry> item = p => result.Files.Single(e => Paths.Comparer.Equals(e.Path, p.Replace('/', '\\')));
            Require(result.Files.Count == 13, "scan includes physical directory entries");
            Require(item(old).Advice == Advice.Clean && item(old).Identity != null, "old cache eligible");
            Require(!item(fresh).Movable && !item(secret).Movable && !item(db).Movable, "recent cache and sensitive files protected");
            Require(item(runtime).Kind == Kind.Runtime && !item(runtime).Movable, "installed plugin cache protected");
            Require(!item(hard).Movable, "shared hard link protected");
            Require(item(image).Advice == Advice.Review && !item(code).Movable, "deliverables differentiated from source files");
            Require(item(archived).Archived && item(archived).Display == "归档草图" && item(archived).Movable, "compressed archive uses index");
            Require(item(hot).Display == "日历布局" && !item(hot).Movable, "ordinary session protected");
            Require(item(hot).Matches("日历") && item(old).Matches("OLD.JSON"), "search across title and path");
            var sessions = new Sessions(root.Path, new List<string>());
            store.Kept.Add(item(old).Path);
            store.Save();
            Require(new Store(store.DirectoryPath).Kept.Contains(item(old).Path), "persistent retention");
            Refuses(() => vault.Move(item(old), null), "retained file");
            store.Kept.Clear();
            store.Save();
            using (var opened = new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read))
                Refuses(() => vault.Move(item(old), null), "open file");
            vault.Move(item(old), null);
            var saved = vault.List(roots, new List<string>()).Single();
            Require(!File.Exists(old) && saved.Meta.Size == 12, "move to vault");
            Require(Scan(roots, store).Files.Count == 12, "bin excluded from totals");
            Require(new Vault(new Store(store.DirectoryPath)).List(new Source[0], new List<string>()).Count == 1, "vault survives restart and disabled sources");
            File.WriteAllText(old, "a new original");
            Refuses(() => vault.Finish(saved, false), "restore collision");
            Require(File.ReadAllText(old) == "a new original", "restore preserves conflicting file");
            File.Delete(old);
            vault.Finish(saved, false);
            Require(File.Exists(old), "original path after restore: " + saved.Original + "; found " + String.Join(",", Directory.GetFiles(Path.GetDirectoryName(old)).Select(Path.GetFileName)));
            Require(File.ReadAllText(old) == "restore this", "original content restored");
            vault.Move(item(archived), sessions);
            saved = vault.List(roots, new List<string>()).Single();
            vault.Finish(saved, false);
            Require(File.Exists(archived), "compressed session restored to original path");
            FileAt(root.Path, "thread-writer-locks/" + ArchivedId + ".lock", "");
            Refuses(() => vault.Move(item(archived), sessions), "session with writer marker");
            Require(!Scan(roots, store).Files.Single(e => e.SessionId == ArchivedId).Movable, "writer marker protects newly scanned archive");
            File.Delete(Path.Combine(root.Path, "thread-writer-locks", ArchivedId + ".lock"));
            var stale = item(image);
            File.AppendAllText(image, "changed");
            Refuses(() => vault.Move(stale, null), "changed since scan");
            vault.Move(item(old), null);
            saved = vault.List(roots, new List<string>()).Single();
            string manifest = Path.Combine(saved.Folder, "item.json"), content = File.ReadAllText(manifest);
            var corrupt = Json.Read<Manifest>(manifest);
            corrupt.Relative = "..\\escaped.txt";
            File.Delete(manifest);
            Json.WriteNew(manifest, corrupt);
            Refuses(() => vault.Finish(saved, false), "invalid restore path");
            File.WriteAllText(manifest, content);
            vault.Finish(saved, true);
            Require(vault.List(roots, new List<string>()).Count == 0 && !File.Exists(old), "purge only the selected stored file");
            var cancelled = new CancellationToken(true);
            bool stopped = false;
            try
            {
                Scanner.Run(roots, store, null, cancelled);
            }
            catch (OperationCanceledException)
            {
                stopped = true;
            }

            Require(stopped, "scan cancellation");
            var desk = new Desk(store, roots);
            desk.LoadSnapshot(result, new List<StoredItem>());
            var element = (FrameworkElement)desk.Window.Content;
            element.Measure(new Size(1190, 790));
            element.Arrange(new Rect(0, 0, 1190, 790));
            element.UpdateLayout();
            Require(desk.Part<TextBlock>("Breadcrumb").Text == "空间概览", "overview renders");
            foreach (string view in new[]
            {
                "文件浏览",
                "会话资料库",
                "整理建议",
                "暂存箱",
                "扫描范围",
                "空间概览"
            }

            )
            {
                var button = desk.Part<StackPanel>("Navigation").Children.OfType<Button>().First(b => System.Windows.Automation.AutomationProperties.GetName(b) == view);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                element.UpdateLayout();
                Require(desk.Part<TextBlock>("Breadcrumb").Text == view, view + " navigates");
            }

            desk.Part<TextBox>("Search").Text = "日历";
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(260)
            };
            timer.Tick += delegate
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
            element.UpdateLayout();
            var grid = Descendants<DataGrid>(element).Single();
            Require(desk.Part<TextBlock>("Breadcrumb").Text == "文件浏览" && grid.Items.Count == 1, "global search navigates and filters");
            Require(((BrowserRow)grid.Items[0]).Name == "日历布局", "matched title displayed");
            var controls = Descendants<Button>(element).ToList();
            controls.Single(b => Object.Equals(b.Content, "选择本页")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(((BrowserRow)grid.Items[0]).Selected, "page selection updates checkboxes");
            var keep = controls.Single(b => Object.Equals(b.Content, "标记保留"));
            Require(keep.IsEnabled, "selection enables retention");
            keep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(new Store(store.DirectoryPath).Kept.Contains(item(hot).Path), "retention via visible UI action persists");
            // Replacing an old file with a same-length, same-mtime file must still be rejected.
            string probe = FileAt(root.Path, "tmp/identity.tmp", "1234");
            var check = Scan(roots, store).Files.Single(e => Paths.Comparer.Equals(e.Path, Paths.Full(probe)));
            File.Move(probe, probe + ".old");
            File.WriteAllText(probe, "5678");
            File.SetLastWriteTimeUtc(probe, check.Modified);
            Refuses(() => vault.Move(check, null), "replacement with identical size and timestamp");
            FileAt(root.Path, "session_index.jsonl", "{\"id\":\"" + ArchivedId + "\",\"updated_at\":\"2021-02-03T12:00:00Z\"}\n");
            File.SetLastWriteTimeUtc(archived, DateTime.UtcNow);
            var recentFile = Scan(roots, store).Files.Single(e => e.SessionId == ArchivedId);
            Require(recentFile.IndexedActivity && recentFile.Activity.Year == 2021 && recentFile.Movable, "compression time does not mask an old conversation, a just-archived file can be staged");
            SqliteMetadata(temp);
            PhaseOnePolicy(temp);
            PreviewReaders(temp);
            InspectorNavigation(temp);
            IncrementalActions(temp);
            PhaseThreeBrowser(temp);
            ProjectBrowser(temp);
            PhaseFour(temp);
            WindowPreferences(temp);
            desk.Window.Close();
        }

        private static string Event(string type, string text)
        {
            return new JavaScriptSerializer().Serialize(new { type = "event_msg", payload = new { type = type, message = text } });
        }

        private static void PreviewReaders(string temp)
        {
            string dir = Path.Combine(temp, "readers");
            var source = new Source("预览", dir, Origin.Projects);
            string response = "{\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[" +
                "{\"type\":\"output_text\",\"text\":\"第一段\"},{\"type\":\"output_text\",\"text\":\"第二段\"}]}}";
            string small = FileAt(dir, "small.jsonl", String.Join("\n", new[] {
                "{\"type\":\"session_meta\",\"payload\":{\"cwd\":\"D:/work\",\"model\":\"fixture\"}}",
                Event("user_message", "<environment_context>\nprivate wrapper\n</environment_context>"),
                "{broken", Event("user_message", "问题"), response,
                response.Replace("assistant", "system"), Event("agent_message", new string('长', 601)) }));
            SessionPreviewData preview;
            using (var writer = new FileStream(small, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                preview = SessionPreview.ReadLocal(small);
            Require(!preview.OmittedMiddle && preview.Cwd == "D:/work" && preview.Model == "fixture" && preview.Turns.Count == 3,
                "small rollout tolerates damaged lines and filters wrappers and system roles while open for writing");
            Require(preview.Turns[0].Role == "user" && preview.Turns[0].Text == "问题" &&
                preview.Turns[1].Role == "assistant" && preview.Turns[1].Text == "第一段\n第二段" && preview.Turns[2].Text.Length == 600,
                "both event encodings, multipart text and message limit");
            string large = FileAt(dir, "large.jsonl", Event("user_message", "head1") + "\n" + Event("agent_message", "head2") + "\n" +
                Event("user_message", "discard head") + "\n" + new string('中', 220000) + "\n{broken\n" +
                String.Join("\n", Enumerable.Range(0, 6).Select(i => Event("user_message", "tail" + i))));
            preview = SessionPreview.ReadLocal(large);
            Require(new FileInfo(large).Length > 512 * 1024 && preview.OmittedMiddle && preview.HeadCount == 2 &&
                preview.Turns.Select(t => t.Text).SequenceEqual(new[] { "head1", "head2", "tail2", "tail3", "tail4", "tail5" }),
                "large rollout reads two head and four tail messages across a long damaged UTF-8 line");

            string log = FileAt(dir, "z.log", "FIRST\n" + String.Concat(Enumerable.Repeat("一行日志内容\n", 8000)) + "LATEST\n");
            var file = new PreviewFile(new Entry { Path = log, Source = source });
            string tail = file.ReadText(true), head = file.ReadText(false);
            Require(new FileInfo(log).Length > 32768 && tail.Length <= 8192 && tail.StartsWith("一行") &&
                tail.EndsWith("LATEST\n") && !tail.Contains("FIRST") && !tail.Contains("\uFFFD"), "bounded UTF-8 tail at a line boundary");
            Require(head.Length == 8192 && head.StartsWith("FIRST\n") && !head.Contains("LATEST"), "switch to beginning");
            foreach (string name in new[] { ".env", "auth.json", ".aws/notes.txt", "state.sqlite", "index.db", "data.ldb", "write.lock" })
            {
                var entry = new Entry { Path = FileAt(dir, name, "secret"), Source = source };
                Require(Policy.IsSensitive(entry.Path), "policy rejects " + name);
                Refuses(() => new PreviewFile(entry).ReadText(true), "no body for " + name);
            }
            string picture = Path.Combine(dir, "tiny.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[8], 8)));
            using (var output = File.Create(picture))
                encoder.Save(output);
            var image = new PreviewFile(new Entry { Path = picture, Source = source }).ReadImage();
            File.Delete(picture);
            Require(image.IsFrozen && image.PixelWidth == 2 && image.PixelHeight == 1, "image is decoded and usable after stream closure");

            var home = new Source("home", Path.Combine(temp, "preview-vault"), Origin.Home);
            FileAt(home.Path, "log/stored.log", "saved log text");
            var store = new Store(Path.Combine(temp, "preview-vault-settings"));
            var vault = new Vault(store);
            var item = vault.Move(Scan(new List<Source> { home }, store).Files.Single(), null);
            Require(new PreviewFile(item).ReadText(true) == "saved log text", "preview verified stored content using original extension");
            item.Meta.Relative = "auth.json";
            Refuses(() => new PreviewFile(item).ReadText(true), "stored payload with a sensitive original name");
            string alias = Path.Combine(dir, "alias.txt");
            Require(CreateHardLink(alias, Path.Combine(dir, "auth.json"), IntPtr.Zero), "preview hardlink fixture");
            Refuses(() => new PreviewFile(new Entry { Path = alias, Source = source }).ReadText(false), "no body through hardlink alias");
        }

        private static Border Inspector(Desk desk)
        {
            return Descendants<Border>(Layout(desk)).Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == "详情与预览栏");
        }

        private static void AwaitView(Func<bool> ready, string description)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            timer.Tick += delegate { if (ready() || watch.Elapsed.TotalSeconds >= 5) frame.Continue = false; };
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            Require(ready(), description);
        }

        private static bool Shows(DependencyObject root, string text)
        {
            return Descendants<TextBlock>(root).Any(t => t.Text == text) || Descendants<TextBox>(root).Any(t => t.Text == text);
        }
        private static void InspectorNavigation(string temp)
        {
            var source = new Source("home", Path.Combine(temp, "inspect"), Origin.Home);
            var roots = new List<Source> { source };
            var store = new Store(Path.Combine(temp, "inspect-settings"));
            store.Settings.Sort = "名称顺序";
            FileAt(source.Path, "log/z.log", "FIRST\n" + new string('a', 40000) + "\nLATEST");
            FileAt(source.Path, "sessions/rollout-" + ActiveId + ".jsonl", Event("user_message", "preview question") + "\n" +
                Event("agent_message", "preview answer"));
            var snapshot = Scan(roots, store);
            var journal = snapshot.Files.Single(e => e.Kind == Kind.Log);
            var chat = snapshot.Files.Single(e => e.Kind == Kind.Session);
            // Force asynchronous filtering and a ranked item beyond page one under name sorting.
            for (int i = 0; i < 2001; i++)
            {
                string name = "a" + i + ".dat";
                snapshot.Files.Add(new Entry { Kind = Kind.State, Advice = Advice.Keep, Source = source, Name = name, Relative = name, Path = Path.Combine(source.Path, name) });
            }
            var desk = new Desk(store, roots);
            desk.LoadSnapshot(snapshot, new List<StoredItem>());
            Navigate(desk, "会话资料库");
            var grid = Descendants<DataGrid>(Layout(desk)).Single();
            AwaitView(() => grid.IsEnabled && Shows(Inspector(desk), "详情与预览"), "empty inspector prompts for a selection");
            grid.SelectedIndex = 0;
            AwaitView(() => Shows(Inspector(desk), "preview answer") && Shows(Inspector(desk), chat.Reason) &&
                Shows(Inspector(desk), chat.Display), "row selection renders session title, reason and message inline");
            Click(Layout(desk), "详情栏");
            Require(Inspector(desk).Visibility == Visibility.Collapsed && !new Store(store.DirectoryPath).Settings.ShowInspector,
                "collapse immediately persists the preference");
            Click(Layout(desk), "详情栏");
            Require(Inspector(desk).Visibility == Visibility.Visible && new Store(store.DirectoryPath).Settings.ShowInspector,
                "expand immediately persists the preference");
            foreach (var target in new[] { journal, chat })
            {
                Click(Layout(desk), "详情栏");
                Navigate(desk, "空间概览");
                var rank = Descendants<Button>(Layout(desk)).Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == target.Display);
                rank.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                grid = Descendants<DataGrid>(Layout(desk)).Single();
                AwaitView(() => grid.SelectedItem != null && ((BrowserRow)grid.SelectedItem).File == target &&
                    Shows(Inspector(desk), target.Display) && Shows(Inspector(desk), target.Reason),
                    "rank opens matching page, scrolls to the item and renders details for " + target.Name);
                Require(Inspector(desk).Visibility == Visibility.Visible && new Store(store.DirectoryPath).Settings.ShowInspector &&
                    desk.View == (target == journal ? "文件浏览" : "会话资料库"), "rank expands the appropriate browser");
                if (target == chat)
                {
                    AwaitView(() => Shows(Inspector(desk), "preview answer"), "ranked session conversation");
                    continue;
                }
                AwaitView(() => Descendants<TextBox>(Inspector(desk)).Any(b => b.Text.EndsWith("LATEST")),
                    "ranked log displays the latest text");
                Click(Inspector(desk), "文件开头");
                AwaitView(() => Descendants<TextBox>(Inspector(desk)).Any(b => b.Text.StartsWith("FIRST\n")), "inline head toggle");
                var selected = (BrowserRow)grid.SelectedItem;
                selected.Selected = true;
                grid.Items.Cast<BrowserRow>().First(r => r != selected).Selected = true;
                AwaitView(() => Shows(Inspector(desk), "已勾选 2 项") && Shows(Inspector(desk), "总占用") &&
                    Shows(Inspector(desk), "可直接清理"), "checked rows render batch summary");
            }
            desk.Window.Close();
        }
        private static void PhaseOnePolicy(string temp)
        {
            string prefs = Path.Combine(temp, "phase-one-settings");
            FileAt(prefs, "settings.json", "{\"ColdDays\":30,\"Keep\":[\"saved\"]}");
            var store = new Store(prefs);
            var settings = store.Settings;
            Require(settings.Theme == "System" && settings.ShowInspector && settings.Sort == Preferences.SortOptions[0] &&
                settings.WindowWidth == 1190 && settings.WindowHeight == 830 && !settings.WindowMaximized &&
                store.Kept.Contains("saved") && settings.ColdDays == 30, "legacy settings retain values and receive defaults");
            FileAt(prefs, "settings.json", "{\"ShowInspector\":null,\"WindowHeight\":null,\"WindowMaximized\":null}");
            var missing = new Store(prefs).Settings;
            Require(missing.ShowInspector && missing.WindowHeight == 830 && !missing.WindowMaximized, "explicit null display settings use defaults");
            settings.Theme = "unexpected";
            settings.Sort = null;
            settings.WindowWidth = -1;
            settings.WindowHeight = 99999;
            settings.ShowInspector = false;
            settings.WindowMaximized = true;
            store.Save();
            settings = new Store(prefs).Settings;
            Require(settings.Theme == "System" && settings.Sort == Preferences.SortOptions[0] && settings.WindowWidth == 1190 &&
                settings.WindowHeight == 830 && !settings.ShowInspector && settings.WindowMaximized, "invalid preferences fall back individually");

            var home = new Source("home", Path.Combine(temp, "phase-one-home"), Origin.Home);
            var project = new Source("project", Path.Combine(temp, "phase-one-project"), Origin.Projects);
            var desktop = new Source("desktop", Path.Combine(temp, "phase-one-desktop"), Origin.Desktop);
            var roots = new List<Source> { home, project, desktop };
            FileAt(home.Path, "sessions/rollout-" + ActiveId + ".jsonl", "{}", 3);
            FileAt(home.Path, "archived_sessions/rollout-" + ArchivedId + ".jsonl.zst", "{}", 0);
            FileAt(home.Path, "log/old.log", "log");
            FileAt(home.Path, "worktrees/one/.git/objects/one", "git");
            FileAt(home.Path, "plugins/pkg/node_modules/plain.js", "plain");
            FileAt(project.Path, "app/node_modules/pkg/a.js", "123");
            string latest = FileAt(project.Path, "app/node_modules/pkg/b.js", "45678", 2);
            FileAt(desktop.Path, "Profile/GPUCache/data_1", "disk", 0);
            FileAt(desktop.Path, "Profile/GPUCache/writer.lock", "");
            FileAt(desktop.Path, "Profile/GPUCache/auth.json", "{}");
            var originalProbe = Policy.IsCodexDesktopRunning;
            try
            {
                bool running = false;
                Policy.IsCodexDesktopRunning = () => running;
                var rows = Scan(roots, store).Files;
                var recent = rows.Single(e => e.SessionId == ActiveId);
                Require(CodexClient.Eligible(recent) && recent.Advice == Advice.Keep && !recent.Movable, "three-day-old idle candidate can be archived manually");
                FileAt(home.Path, "thread-writer-locks/" + ActiveId + ".lock", "");
                Require(!CodexClient.Eligible(recent), "writer lock disables manual archive after scan");
                Require(!rows.Single(e => e.SessionId == ArchivedId).Movable, "physical archive alone cannot authorize staging");
                WriteArchiveIndex(home.Path);
                var archive = Scan(roots, store).Files.Single(e => e.SessionId == ArchivedId);
                var vault = new Vault(store);
                Require(archive.Movable && archive.Advice == Advice.Keep, "fresh archived session may be staged without a review recommendation");
                var saved = vault.Move(archive, new Sessions(home.Path, new List<string>()));
                Require(!File.Exists(archive.Path) && saved.Original == archive.Path, "move returns the verified just-archived item");
                Require(rows.Single(e => e.Name == "old.log").DirectCleanable, "old logs are directly cleanable");
                var folded = rows.Single(e => e.Source == project);
                Require(folded.IsFoldedDirectory && folded.FoldedFileCount == 2 && folded.Size == 8 &&
                    folded.Modified == File.GetLastWriteTimeUtc(latest) && folded.Kind == Kind.Runtime && folded.Advice == Advice.Keep &&
                    !folded.Movable && !folded.DirectCleanable && folded.Identity == null, "dependency subtree becomes one protected row with exact totals");
                Require(rows.Single(e => e.Name == ".git").FoldedFileCount == 1 && !rows.Single(e => e.Name == "plain.js").IsFoldedDirectory,
                    "home folding is scoped to worktrees");
                var cache = rows.Single(e => e.Name == "data_1");
                Require(cache.RelativeFolder == @"Profile\GPUCache" && cache.ChildFolder(cache.TopFolder) == Path.GetDirectoryName(cache.Path) &&
                    cache.InFolder(cache.TopFolder) && !cache.InFolder(cache.TopFolder + "2"), "folder helpers respect component boundaries");
                Require(cache.Kind == Kind.Cache && cache.Advice == Advice.Clean && cache.DirectCleanable && cache.Movable && cache.Identity != null,
                    "desktop cache is cleanable while desktop is closed");
                Require(rows.Where(e => e.Source == desktop && e != cache).All(e => !e.Movable && !e.DirectCleanable), "desktop locks and credentials protected");
                running = true;
                var blocked = Scan(roots, store).Files.Single(e => e.Name == "data_1");
                Require(!blocked.DirectCleanable && !blocked.Movable && blocked.Reason.Contains("正在运行"), "running desktop protects caches");
                Refuses(() => vault.DeleteDirect(cache), "desktop restarted after scan");
                Refuses(() => vault.Move(cache, null), "staging also checks desktop restart");
                running = false;
                store.Kept.Add(cache.Path);
                Refuses(() => vault.DeleteDirect(cache), "retained cache");
                store.Kept.Remove(cache.Path);
                using (var open = File.OpenRead(cache.Path))
                    Refuses(() => vault.DeleteDirect(cache), "locked cache");
                File.Move(cache.Path, cache.Path + ".other");
                File.WriteAllText(cache.Path, "fake");
                File.SetLastWriteTimeUtc(cache.Path, cache.Modified);
                Refuses(() => vault.DeleteDirect(cache), "same-size same-time replacement");
                Require(File.ReadAllText(cache.Path) == "fake", "replacement survives refused direct deletion");
                cache = Scan(roots, store).Files.Single(e => e.Name == "data_1");
                string link = cache.Path + ".link";
                Require(CreateHardLink(link, cache.Path, IntPtr.Zero), "create link after scan");
                Refuses(() => vault.DeleteDirect(cache), "direct delete refuses new hard link");
                File.Delete(link);
                vault.DeleteDirect(cache);
                Require(!File.Exists(cache.Path) && !Directory.Exists(Path.Combine(desktop.Path, Paths.Bin)), "direct cleanup bypasses vault");
            }
            finally { Policy.IsCodexDesktopRunning = originalProbe; }
        }

        private static void Navigate(Desk desk, string view)
        {
            var button = desk.Part<StackPanel>("Navigation").Children.OfType<Button>()
                .Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == view);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(desk);
        }

        private static FrameworkElement Layout(Desk desk)
        {
            var el = (FrameworkElement)desk.Window.Content;
            el.Measure(new Size(1190, 790));
            el.Arrange(new Rect(0, 0, 1190, 790));
            el.UpdateLayout();
            return el;
        }

        private static void Click(DependencyObject root, string label)
        {
            var actions = Descendants<Grid>(root).FirstOrDefault(g => System.Windows.Automation.AutomationProperties.GetAutomationId(g) == "BatchActions");
            var button = (actions == null ? null : Descendants<Button>(actions).FirstOrDefault(b => Object.Equals(b.Content, label))) ??
                Descendants<Button>(root).Single(b => Object.Equals(b.Content, label));
            Require(button.IsEnabled, label + " enabled");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        // Drive the normal WPF action, including its confirmation and async UI continuation.
        private static void BatchClick(Desk desk, string action, string confirm, string expectedMessage = null)
        {
            var dispatcher = desk.Window.Dispatcher;
            var frame = new DispatcherFrame();
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            string failure = null;
            bool confirmed = false, clicked = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += delegate
            {
                var modal = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.IsVisible && w != desk.Window);
                if (modal != null)
                {
                    if (timeout.Elapsed.TotalSeconds > 30 || modal.Title.StartsWith("处理结果") || confirm == null || confirmed)
                    {
                        failure = String.Join(" ", Descendants<TextBlock>(modal).Select(t => t.Text));
                        modal.Close();
                    }
                    else
                    {
                        if (expectedMessage != null && !Descendants<TextBlock>(modal).Any(t => t.Text.Contains(expectedMessage)))
                        {
                            failure = "Missing confirmation text: " + expectedMessage;
                            modal.Close();
                            return;
                        }
                        var buttons = Descendants<Button>(modal).ToList();
                        var accept = buttons.Single(b => Object.Equals(b.Content, confirm));
                        var cancel = buttons.Single(b => Object.Equals(b.Content, "取消"));
                        bool purge = confirm.StartsWith("永久");
                        if (modal.Background != desk.Window.FindResource("BgWindow") || modal.Foreground != desk.Window.FindResource("InkPrimary"))
                        {
                            failure = "Confirmation lost the current theme";
                            modal.Close();
                            return;
                        }
                        if (cancel.IsDefault != purge || accept.IsDefault == purge)
                        {
                            failure = "Unsafe confirmation default: " + confirm;
                            modal.Close();
                            return;
                        }
                        confirmed = true;
                        Click(modal, confirm);
                    }
                }
                else if ((clicked && desk.Part<Button>("ScanButton").IsEnabled) || timeout.Elapsed.TotalSeconds > 30)
                    frame.Continue = false;
            };
            dispatcher.BeginInvoke(new Action(() =>
            {
                Click(Layout(desk), action);
                clicked = true;
            }));
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            Require(timeout.Elapsed.TotalSeconds <= 30 && failure == null && (confirm == null || confirmed),
                action + " batch completed: " + failure);
            Layout(desk);
        }

        private static void IncrementalActions(string temp)
        {
            var home = new Source("home", Path.Combine(temp, "incremental"), Origin.Home);
            var roots = new List<Source> { home };
            var store = new Store(Path.Combine(temp, "incremental-settings"));
            for (int i = 0; i < 100; i++)
                FileAt(home.Path, "cache/entry-" + i + ".json", "cache");
            var snapshot = Scan(roots, store);
            var desk = new Desk(store, roots);
            desk.LoadSnapshot(snapshot, new List<StoredItem>());
            string unseen = Paths.Full(FileAt(home.Path, "cache/unscanned.json", "outside snapshot"));
            Navigate(desk, "文件浏览");
            Click(Layout(desk), "下一页");
            var grid = Descendants<DataGrid>(Layout(desk)).Single();
            var scroll = Descendants<ScrollViewer>(grid).First();
            scroll.ScrollToVerticalOffset(10);
            Layout(desk);
            double offset = scroll.VerticalOffset;
            var currentRow = grid.Items[12];
            desk.Part<Button>("ThemeButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(desk);
            Require(grid == Descendants<DataGrid>(Layout(desk)).Single() && grid.IsAncestorOf(scroll) &&
                scroll.VerticalOffset == offset && grid.Items[12] == currentRow,
                "theme switch preserves page, row objects and actual scroll offset");
            var first = (BrowserRow)grid.Items[12];
            first.Selected = true;
            Click(Layout(desk), "标记保留");
            Require(offset > 0 && scroll.VerticalOffset == offset && grid.Items.Count == 40 && grid.Items[12] == first &&
                first.Status == "已标记保留", "keep updates existing rows on page two at the same scroll offset");
            Click(Layout(desk), "取消保留");
            BatchClick(desk, "直接清理…", "永久清理");
            Require(grid.Items.Count == 39 && scroll.VerticalOffset == offset && !File.Exists(first.Key) &&
                desk.Data.Files.Count == 99 && desk.Stored.Count == 0, "direct cleanup updates the current page and preserves scroll");
            var second = (BrowserRow)grid.Items[12];
            var third = (BrowserRow)grid.Items[13];
            second.Selected = true;
            third.Selected = true;
            BatchClick(desk, "移入暂存箱…", "确认暂存");
            Require(grid.Items.Count == 37 && desk.Data.Files.Count == 97 && desk.Stored.Count == 2 &&
                scroll.VerticalOffset == offset, "staged files leave the page and enter the in-memory vault");
            Navigate(desk, "暂存箱");
            var bin = Descendants<DataGrid>(Layout(desk)).Single();
            var restored = (BrowserRow)bin.Items[0];
            restored.Selected = true;
            BatchClick(desk, "还原到原处", null);
            var entry = desk.Data.Files.Single(e => e.Path == restored.Stored.Original);
            Require(File.Exists(entry.Path) && entry.DirectCleanable && entry.Identity == restored.Stored.Meta.Identity &&
                desk.Data.Files.Count == 98 && bin.Items.Count == 1 && desk.Stored.Count == 1, "restore reclassifies the single original");
            BatchClick(desk, "清空暂存箱…", "永久清除");
            Require(desk.Stored.Count == 0 && bin.Items.Count == 0 && new Vault(store).List(roots, new List<string>()).Count == 0,
                "empty vault purges remaining physical and in-memory records");
            Require(Object.ReferenceEquals(desk.Data, snapshot) && !snapshot.Files.Any(e => e.Path == unseen) &&
                desk.Part<TextBlock>("SideStatus").Text.Contains("98 "), "incremental counts agree without discovering an unrelated new file");
        }

        private static Button NamedButton(Desk desk, string name)
        {
            return Descendants<Button>(Layout(desk)).Single(b => String.Equals(System.Windows.Automation.AutomationProperties.GetName(b), name, StringComparison.OrdinalIgnoreCase));
        }

        private static void ClickHeader(Desk desk, string name)
        {
            var header = Descendants<System.Windows.Controls.Primitives.DataGridColumnHeader>(Layout(desk))
                .Single(h => h.Column != null && h.Column.SortMemberPath == name);
            // Invoke the same protected virtual entry point as a WPF header click.
            header.GetType().GetMethod("OnClick", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).Invoke(header, null);
            Layout(desk);
        }

        private static void PhaseThreeBrowser(string temp)
        {
            var source = new Source("测试数据", Path.Combine(temp, "p3-browser"), Origin.Home);
            var roots = new List<Source> { source };
            var store = new Store(Path.Combine(temp, "p3-browser-prefs"));
            for (int i = 0; i < 75; i++)
                FileAt(source.Path, "cache/" + (i < 70 ? "2026/batch-" : "2025/batch-") + i.ToString("D2") + ".cache",
                    new string('x', 75 - i));
            string secret = Paths.Full(FileAt(source.Path, "cache/2026/.env", "protected-content"));
            var desk = new Desk(store, roots);
            desk.LoadSnapshot(Scan(roots, store), new List<StoredItem>());
            Navigate(desk, "文件浏览");
            Click(Layout(desk), "可直接清理 75");
            var table = Descendants<DataGrid>(Layout(desk)).Single();
            var check = (CheckBox)table.Columns[0].Header;
            check.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Require(table.Items.Count == 60 && table.Items.Cast<BrowserRow>().All(r => r.Selected) &&
                Shows(Layout(desk), "已勾选本页 60 项"), "header selects just the first page and shows match banner");
            Click(Layout(desk), "全选全部 75 项匹配结果");
            Require(Shows(Layout(desk), "已勾选全部 75 项匹配结果"), "all 75 matching keys checked");
            Click(Layout(desk), "下一页");
            Require(table.Items.Count == 15 && table.Items.Cast<BrowserRow>().All(r => r.Selected),
                "all matching rows are checked on page two");
            Click(Layout(desk), "取消选择");
            Click(Layout(desk), "上一页");
            Require(table.Items.Cast<BrowserRow>().All(r => !r.Selected) && check.IsChecked == false, "banner clears both pages");

            var rows = table.Items.Cast<BrowserRow>().ToList();
            var firstRow = (DataGridRow)table.ItemContainerGenerator.ContainerFromIndex(0);
            var rowCheck = Descendants<CheckBox>(firstRow).Single();
            rowCheck.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent });
            Require(rows[0].Selected && rows.Count(r => r.Selected) == 1, "a single click on an inactive row checkbox checks it");
            desk.CheckRange(rows[5], true);
            Require(rows.Take(6).All(r => r.Selected) && rows.Count(r => r.Selected) == 6, "shift checks the range from the clicked anchor");
            desk.CheckRange(rows[5], true);
            Require(rows.All(r => !r.Selected), "shift on a checked endpoint clears the same range");
            var menu = firstRow.ContextMenu;
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            Require(menu.Items.OfType<MenuItem>().Any(m => Object.Equals(m.Header, "仅看所在目录")) &&
                menu.Items.OfType<MenuItem>().Any(m => Object.Equals(m.Header, "直接清理…") && m.IsEnabled), "file row menu targets the clicked row");

            ClickHeader(desk, "占用");
            Require(((BrowserRow)table.Items[0]).File.Size == 1 && store.Settings.Sort == "占用从小到大", "size header sorts numerically ascending");
            ClickHeader(desk, "占用");
            Require(((BrowserRow)table.Items[0]).File.Size == 75 && store.Settings.Sort == "占用从大到小", "size header switches to descending");
            ClickHeader(desk, "名称");
            Require(((BrowserRow)table.Items[0]).Name == "batch-00.cache", "name header sorts ascending");
            ClickHeader(desk, "名称");
            Require(((BrowserRow)table.Items[0]).Name == "batch-74.cache" && new Store(store.DirectoryPath).Settings.Sort == "名称逆序" &&
                (string)Descendants<ComboBox>(Layout(desk)).Single().SelectedItem == "名称逆序", "name header reverses and syncs saved selector");
            var sorting = Descendants<ComboBox>(Layout(desk)).Single();
            sorting.SelectedItem = "占用从大到小";
            Require(table.Columns.Any(c => Object.Equals(c.Header, "占用 ▼")) && ((BrowserRow)table.Items[0]).File.Size == 75,
                "legacy selector updates header direction and data");

            Navigate(desk, "空间概览");
            Click(Layout(desk), "目录");
            NamedButton(desk, "cache").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            table = Descendants<DataGrid>(Layout(desk)).Single();
            Require(NamedButton(desk, "全部 76") != null && NamedButton(desk, "测试数据") != null, "rank opens folder at source breadcrumb");
            var child = Descendants<Button>(Layout(desk)).Single(b => (b.Content as string ?? "").StartsWith("2026 · "));
            child.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(NamedButton(desk, "全部 71") != null && NamedButton(desk, "可直接清理 70") != null, "direct child drilldown updates facet counts");
            desk.Part<TextBox>("Search").Text = "batch-0";
            AwaitView(() => table.Items.Count == 10 && NamedButton(desk, "全部 10") != null, "folder and search scope every chip count");
            Click(Layout(desk), "可直接清理 10");
            Require(table.Items.Count == 10 && table.Items.Cast<BrowserRow>().All(r => r.Key.Contains(@"cache\2026\")), "chip count equals filtered row count");
            desk.Part<TextBox>("Search").Clear();
            AwaitView(() => table.Items.Count == 60, "clear search within child");
            Click(Layout(desk), "cache");
            Require(NamedButton(desk, "可直接清理 75") != null, "parent breadcrumb restores both years");
            Click(Layout(desk), "× 清除目录筛选");
            Click(Layout(desk), "全部 76");
            sorting = Descendants<ComboBox>(Layout(desk)).Single();
            sorting.SelectedItem = "名称顺序";
            var protectedRow = table.Items.Cast<BrowserRow>().Single(r => r.Key == secret);
            var cache = table.Items.Cast<BrowserRow>().First(r => r.File.DirectCleanable);
            protectedRow.Selected = true;
            cache.Selected = true;
            AwaitView(() => Descendants<Button>(Inspector(desk)).Any(b => Object.Equals(b.Content, "直接清理 (1/2)…") && b.IsEnabled) &&
                Descendants<Button>(Inspector(desk)).Any(b => Object.Equals(b.Content, "移入暂存箱 (1/2)…") && b.IsEnabled),
                "inspector offers actionable subsets for mixed selections");
            BatchClick(desk, "直接清理 (1/2)…", "永久清理", "自动跳过 1 项");
            Require(!File.Exists(cache.Key) && File.ReadAllText(secret) == "protected-content" && desk.Stored.Count == 0,
                "mixed direct clean touches only the eligible cache");
            cache = table.Items.Cast<BrowserRow>().First(r => r.File.DirectCleanable);
            cache.Selected = true;
            BatchClick(desk, "移入暂存箱 (1/2)…", "确认暂存", "自动跳过 1 项");
            Require(!File.Exists(cache.Key) && desk.Stored.Single().Original == cache.Key && File.ReadAllText(secret) == "protected-content",
                "mixed stage touches only the eligible cache");
            var bar = Descendants<Grid>(Layout(desk)).Single(g => System.Windows.Automation.AutomationProperties.GetAutomationId(g) == "BatchActions");
            var disabled = Descendants<Button>(bar).Single(b => Object.Equals(b.Content, "直接清理…"));
            Require(!disabled.IsEnabled && ToolTipService.GetShowOnDisabled(disabled) && disabled.ToolTip.ToString().Contains("受保护"),
                "zero eligible items explains disabled action");
            desk.Window.Close();
        }

        private static void ProjectBrowser(string temp)
        {
            var source = new Source("测试会话", Path.Combine(temp, "p3-chats"), Origin.Home);
            var roots = new List<Source> { source };
            var store = new Store(Path.Combine(temp, "p3-chat-prefs"));
            string present = Path.Combine(temp, "present"), removed = Path.Combine(temp, "removed");
            Directory.CreateDirectory(present);
            Directory.CreateDirectory(removed);
            Directory.Delete(removed);
            for (int i = 0; i < 4; i++)
                FileAt(source.Path, "sessions/rollout-" + Guid.NewGuid().ToString() + ".jsonl", new string('x', i + 1));
            var data = Scan(roots, store);
            var chats = data.Files.OrderBy(e => e.Size).ToList();
            chats[0].Project = present;
            chats[1].Project = present.ToUpperInvariant().Replace('\\', '/') + "/";
            chats[1].Pinned = true;
            chats[2].Project = removed;
            chats[3].Project = null;
            var groups = ProjectGroup.Collect(chats);
            var group = groups.Single(g => Paths.Comparer.Equals(g.ProjectPath, present));
            Require(groups.Count == 3 && group.TotalSize == 3 && group.SessionCount == 2 && group.ArchivableCount == 1 &&
                !group.DirectoryMissing && groups.Single(g => g.ProjectPath == removed).DirectoryMissing &&
                groups.Single(g => g.ProjectPath == "").DisplayName == "未关联项目目录", "project grouping, totals, orphan and unassociated sessions");
            Require(CodexClient.ResumeCommand(chats[0]) == "codex resume " + chats[0].SessionId, "CLI resume command");
            var desk = new Desk(store, roots);
            desk.LoadSnapshot(data, new List<StoredItem>());
            Navigate(desk, "会话资料库");
            var table = Descendants<DataGrid>(Layout(desk)).Single();
            Require(Shows(Layout(desk), "目录已移除") && NamedButton(desk, "按项目分组") != null, "project list initially visible and labels removed directories");
            NamedButton(desk, "present").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(table.Items.Count == 2 && NamedButton(desk, "全部 2") != null && NamedButton(desk, "已置顶 1") != null &&
                NamedButton(desk, "归档此项目空闲会话").IsEnabled && NamedButton(desk, "在终端打开目录").IsEnabled, "project filter and scoped counts and actions");
            Click(Layout(desk), "已置顶 1");
            Require(table.Items.Count == 1 && ((BrowserRow)table.Items[0]).File.Pinned, "project chip count matches pinned session");
            Click(Layout(desk), "全部 2");
            NamedButton(desk, "removed").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var terminal = NamedButton(desk, "在终端打开目录");
            Require(table.Items.Count == 1 && !terminal.IsEnabled && ToolTipService.GetShowOnDisabled(terminal) &&
                terminal.ToolTip.ToString().Contains("已移除"), "removed project filter works and explains disabled terminal");
            NamedButton(desk, "未关联项目目录").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(table.Items.Count == 1 && ((BrowserRow)table.Items[0]).File == chats[3], "empty project is selectable separately from all projects");
            Click(Layout(desk), "× 清除项目筛选");
            Require(table.Items.Count == 4, "clearing project restores all sessions");
            desk.Window.Close();
        }

        private static void PhaseFour(string temp)
        {
            var root = new Source("测试数据", Path.Combine(temp, "phase-four"), Origin.Home);
            var work = new Source("测试项目", Path.Combine(temp, "phase-four-project"), Origin.Projects);
            var roots = new List<Source> { root, work };
            var store = new Store(Path.Combine(temp, "phase-four-settings"));
            store.Settings.ExtraProjects.Add(work.Path);
            store.Settings.Theme = "System";
            FileAt(root.Path, "sessions/rollout-" + ActiveId + ".jsonl", "{}", 45);
            FileAt(root.Path, "sessions/rollout-" + ArchivedId + ".jsonl", "{}", 3);
            string safe = Paths.Full(FileAt(root.Path, "cache/safe.cache", "123"));
            string held = Paths.Full(FileAt(root.Path, "cache/held.cache", "1234"));
            FileAt(root.Path, "cache/staged.cache", "12345");
            FileAt(root.Path, "config.toml", "protected");
            FileAt(work.Path, "draft.png", "sample", 45);
            store.Kept.Add(held);
            var snapshot = Scan(roots, store);
            var staged = snapshot.Files.Single(e => e.Name == "staged.cache");
            var saved = new Vault(store).Move(staged, null);
            snapshot.Files.Remove(staged);
            var desk = new Desk(store, roots);
            desk.LoadSnapshot(snapshot, new List<StoredItem> { saved });
            var button = desk.Part<Button>("ThemeButton");
            string light = null;
            foreach (string mode in new[] { "Light", "Dark", "System" })
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                string background = desk.Window.Background.ToString();
                if (mode == "Light")
                    light = background;
                Require(new Store(store.DirectoryPath).Settings.Theme == mode &&
                    (mode == "Dark" ? background != light : mode == "Light" || (background != light) == Theme.SystemDark()),
                    "theme persists and resolves actual window brush for " + mode);
                foreach (string view in new[] { "空间概览", "文件浏览", "会话资料库", "整理建议", "暂存箱", "扫描范围" })
                {
                    Navigate(desk, view);
                    desk.Window.UpdateLayout();
                    var body = (FrameworkElement)desk.Part<ContentControl>("PageBody").Content;
                    Require(body.ActualHeight > 0 && ((Grid)desk.Window.Content).Background == desk.Window.Background &&
                        desk.Window.FindResource("InkPrimary") != desk.Window.Background, mode + " layout and resources on " + view);
                }
            }

            var choice = Descendants<ComboBox>(Layout(desk)).Single(c => c.Items.Contains("深色"));
            choice.SelectedItem = "深色";
            Require(new Store(store.DirectoryPath).Settings.Theme == "Dark" && button.ToolTip.ToString().Contains("深色"), "scope theme updates toolbar and disk");
            var days = Descendants<ComboBox>(Layout(desk)).Single(c => c.Items.Contains(30));
            days.SelectedItem = 30;
            var toggle = Descendants<CheckBox>(Layout(desk)).First();
            toggle.IsChecked = false;
            Navigate(desk, "空间概览");
            var prefs = new Store(store.DirectoryPath).Settings;
            Require(prefs.ColdDays == 30 && prefs.Disabled.Contains(root.Path) && !root.Enabled, "scope preferences persist on change");
            Require(Object.ReferenceEquals(snapshot, desk.Data) && snapshot.Files.Count(e => e.Advice == Advice.Review) == 2 &&
                Shows(Layout(desk), "30 天未活动"), "threshold reclassifies existing session and deliverable");
            var coldLine = NamedButton(desk, "30 天未活动");
            Require(Shows(coldLine, "1"), "home cold-session count updates without a scan");
            Require(Shows(NamedButton(desk, "暂存箱"), "5 B") && Shows(Layout(desk), "暂存箱另有 5 B 待释放（1 项仍占磁盘）") &&
                NamedButton(desk, "清空暂存箱…").IsEnabled && NamedButton(desk, "查看暂存箱").IsEnabled, "home reminder shows real vault occupancy and both actions");
            Require(NamedButton(desk, "一键清理安全缓存（3 B）").IsEnabled, "home cleanup offers only unstarred safe cache");
            Click(Layout(desk), "查看全部建议与复核项 ›");
            var grid = Descendants<DataGrid>(Layout(desk)).Single();
            Require(grid.Items.Count == 3 && grid.Items.Cast<BrowserRow>().All(r => !r.File.Starred && r.File.Advice != Advice.Keep) &&
                Shows(NamedButton(desk, "整理建议"), "3") && NamedButton(desk, "全部 3") != null, "advice All matches navigation badge and excludes kept items");
            var status = Descendants<TextBlock>(grid).First(t => t.Text == "建议清理");
            var badge = (Border)status.Parent;
            var menu = ((DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0)).ContextMenu;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); // Dark to System
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); // System to Light
            Layout(desk);
            var lightBadge = badge.Background.ToString();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(desk);
            Require(grid.IsAncestorOf(badge) && badge.Background.ToString() != lightBadge && badge.Background == desk.Window.FindResource("StatusCleanBg") &&
                status.Foreground == desk.Window.FindResource("StatusCleanInk") && menu.FindResource("BgCardElevated") == desk.Window.FindResource("BgCardElevated"),
                "existing row badge and detached menu follow the live palette");
            Click(Layout(desk), "建议保留 2");
            Require(grid.Items.Count == 2 && grid.Items.Cast<BrowserRow>().All(r => r.File.Advice == Advice.Keep), "explicit Keep facet");
            Click(Layout(desk), "已标记保留 1");
            Require(grid.Items.Count == 1 && ((BrowserRow)grid.Items[0]).File.Path == held, "explicit starred facet");

            Navigate(desk, "文件浏览");
            var search = desk.Part<TextBox>("Search");
            search.Text = ActiveId;
            Navigate(desk, "会话资料库");
            grid = Descendants<DataGrid>(Layout(desk)).Single();
            var clear = desk.Part<Button>("ClearSearch");
            Require(search.Text == ActiveId && grid.Items.Count == 1 && ((BrowserRow)grid.Items[0]).File.SessionId == ActiveId &&
                clear.Visibility == Visibility.Visible, "sidebar preserves keyword and filters session rows");
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AwaitView(() => grid.Items.Count == 2 && search.Text.Length == 0 && clear.Visibility == Visibility.Collapsed, "clear button removes query");
            Navigate(desk, "扫描范围");
            Require(NamedButton(desk, "立即重新扫描").Visibility == Visibility.Visible, "scope rescan hint survives navigation");
            days = Descendants<ComboBox>(Layout(desk)).Single(c => c.Items.Contains(90));
            days.SelectedItem = 90;
            Click(Layout(desk), "移出范围");
            Require(!new Store(store.DirectoryPath).Settings.ExtraProjects.Contains(work.Path) && !roots.Contains(work), "removing a project saves immediately");
            Navigate(desk, "空间概览");
            BatchClick(desk, "一键清理安全缓存（3 B）", "永久清理");
            Require(!File.Exists(safe) && File.Exists(held) && !NamedBadgeVisible(desk, "整理建议"), "home cleanup skips starred cache and hides empty todo badge");
            BatchClick(desk, "清空暂存箱…", "永久清除");
            Require(desk.Stored.Count == 0 && !NamedBadgeVisible(desk, "暂存箱") && !Shows(Layout(desk), "查看暂存箱"), "empty vault removes badge and reminder");
            desk.Window.Close();
        }

        private static void WindowPreferences(string temp)
        {
            var store = new Store(Path.Combine(temp, "window-prefs"));
            store.Settings.WindowWidth = store.Settings.WindowHeight = 32768;
            var desk = new Desk(store, new List<Source>());
            var area = SystemParameters.WorkArea;
            Require(desk.Window.Width <= area.Width && desk.Window.Height <= area.Height, "restore clamps oversized window to work area");
            desk.Window.ShowInTaskbar = false;
            desk.Window.ShowActivated = false;
            desk.Window.Width = Math.Min(970, area.Width);
            desk.Window.Height = Math.Min(680, area.Height);
            desk.Window.Show();
            var normal = desk.Window.RestoreBounds;
            desk.Window.WindowState = WindowState.Maximized;
            desk.Window.Close();
            var reopened = new Desk(new Store(store.DirectoryPath), new List<Source>());
            Require(reopened.Window.WindowState == WindowState.Maximized && Math.Abs(reopened.Window.Width - normal.Width) < 2 &&
                Math.Abs(reopened.Window.Height - normal.Height) < 2, "maximized window reopens with its normal restore size");
            reopened.Window.Close();
        }

        private static bool NamedBadgeVisible(Desk desk, string page)
        {
            var grid = (Grid)NamedButton(desk, page).Content;
            return grid.Children.OfType<Border>().Single().Visibility == Visibility.Visible;
        }

        private static IEnumerable<T> Descendants<T>(DependencyObject root)
            where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T)
                    yield return (T)child;
                foreach (var match in Descendants<T>(child))
                    yield return match;
            }
        }

        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr cb, IntPtr ctx, IntPtr error);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);
        private static void WriteArchiveIndex(string home)
        {
            IntPtr db;
            Require(sqlite3_open_v2(Encoding.UTF8.GetBytes(Path.Combine(home, "state_1.sqlite") + "\0"), out db, 6, IntPtr.Zero) == 0, "open archive index fixture");
            try
            {
                string sql = "CREATE TABLE threads(id TEXT, archived INTEGER, updated_at INTEGER); INSERT INTO threads VALUES('" + ArchivedId + "',1,strftime('%s','now'));";
                Require(sqlite3_exec(db, Encoding.UTF8.GetBytes(sql + "\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0, "index confirms physical archive");
            }
            finally { sqlite3_close(db); }
        }

        private static void SqliteMetadata(string temp)
        {
            string home = Path.Combine(temp, "sqlite-fixture");
            Directory.CreateDirectory(home);
            string path = Path.Combine(home, "state_12.sqlite");
            IntPtr db;
            Require(sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out db, 6, IntPtr.Zero) == 0, "create isolated SQLite fixture");
            try
            {
                string sql = "CREATE TABLE threads(id TEXT, title TEXT, cwd TEXT, archived INTEGER, is_pinned INTEGER);" + "INSERT INTO threads VALUES('" + ArchivedId + "','项目复盘','D:/sample',1,1);";
                Require(sqlite3_exec(db, Encoding.UTF8.GetBytes(sql + "\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0, "write test metadata");
            }
            finally
            {
                sqlite3_close(db);
            }

            FileAt(home, "archived_sessions/rollout-" + ArchivedId + ".jsonl.zst", "synthetic");
            var result = Scan(new List<Source> { new Source("fixture", home, Origin.Home) }, new Store(Path.Combine(temp, "dbprefs")));
            var e = result.Files.Single(row => row.Kind == Kind.Session);
            Require(e.Pinned && !e.Movable && e.Project == "D:/sample" && e.Display == "项目复盘", "SQLite schema fallback and pinned protection");
            Require(!File.Exists(path + "-shm") && !File.Exists(path + "-wal"), "reading checkpointed DB leaves no sidecars");
        }

        private static void ArchiveRoundTrip(string exe, string temp, bool compressed)
        {
            string home = Path.Combine(temp, "codex-home");
            var json = new JavaScriptSerializer();
            var stamp = "2024-01-15T09:30:00.000Z";
            var meta = new
            {
                timestamp = stamp,
                type = "session_meta",
                payload = new
                {
                    id = ActiveId,
                    timestamp = stamp,
                    cwd = temp,
                    originator = "codex_cli_rs",
                    cli_version = "0.1.0",
                    source = "cli",
                    model_provider = "openai",
                    base_instructions = new
                    {
                        text = "Synthetic fixture"
                    }
                }
            };
            var msg = new
            {
                timestamp = stamp,
                type = "event_msg",
                payload = new
                {
                    type = "user_message",
                    message = "Synthetic archive fixture",
                    images = new string[0],
                    local_images = new string[0]
                }
            };
            string original = FileAt(home, "sessions/2024/01/15/rollout-2024-01-15T09-30-00-" + ActiveId + ".jsonl", json.Serialize(meta) + "\n" + json.Serialize(msg) + "\n", 300);
            if (compressed)
            {
                File.Delete(original);
                original += ".zst";
                using (var fixture = typeof(Checks).Assembly.GetManifestResourceStream("CodexTidy.TestRollout.zst"))
                using (var file = File.Create(original))
                    fixture.CopyTo(file);
                File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddDays(-300));
                FileAt(home, "session_index.jsonl", json.Serialize(new { id = ActiveId, thread_name = "Synthetic archive fixture" }) + "\n");
            }

            var root = new Source("fixture", home, Origin.Home);
            var store = new Store(Path.Combine(temp, "prefs"));
            var roots = new List<Source>
            {
                root
            };
            // Isolate the child from the caller's Codex config, profile directories and databases.
            Environment.SetEnvironmentVariable("CODEX_SQLITE_HOME", home);
            Environment.SetEnvironmentVariable("USERPROFILE", temp);
            Environment.SetEnvironmentVariable("HOME", temp);
            Environment.SetEnvironmentVariable("APPDATA", Path.Combine(temp, "roaming"));
            Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(temp, "local"));
            var e = Scan(roots, store).Files.Single(row => row.Kind == Kind.Session);
            Require(CodexClient.Eligible(e) && e.Display == "Synthetic archive fixture", "old rollout is archivable");
            using (var client = new CodexClient(exe, home))
                client.ChangeArchive(e, store);
            var archive = Scan(roots, store).Files.Single(row => row.Kind == Kind.Session);
            if (compressed)
            {
                using (var client = new CodexClient(exe, home))
                {
                    var preview = client.ReadThreadTurns(archive);
                    Require(archive.Path.EndsWith(".jsonl.zst") && preview.Turns.Any(t =>
                        t.Role == "user" && t.Text == "Synthetic archive fixture"), "read actual compressed conversation via thread/read");
                }
            }
            Require(!File.Exists(original) && archive.Archived && archive.PhysicalArchive, "Codex archive updates its record");
            using (var client = new CodexClient(exe, home))
                client.ChangeArchive(archive, store);
            Require(File.Exists(original) && !Scan(roots, store).Files.Single(row => row.Kind == Kind.Session).Archived, "Codex unarchive restores its record");

            FileAt(home, "session_index.jsonl", json.Serialize(new { id = ActiveId, updated_at = DateTime.UtcNow.AddDays(-3).ToString("o") }) + "\n");
            var snapshot = Scan(roots, store);
            var recent = snapshot.Files.Single(row => row.Kind == Kind.Session);
            Require(Labels.Days(recent.Activity) < store.Settings.ColdDays && CodexClient.Eligible(recent), "recent indexed thread can be archived");
            var desk = new Desk(store, roots);
            desk.LoadSnapshot(snapshot, new List<StoredItem>());
            Navigate(desk, "会话资料库");
            var grid = Descendants<DataGrid>(Layout(desk)).Single();
            ((BrowserRow)grid.Items[0]).Selected = true;
            if (compressed)
                AwaitView(() => Shows(Inspector(desk), "Synthetic archive fixture") && Shows(Inspector(desk), "用户"),
                    "compressed conversation renders through pooled client inside the inspector");
            BatchClick(desk, "归档会话…", "确认归档");
            var moved = ((BrowserRow)grid.Items[0]).File;
            Require(moved != recent && moved.Archived && moved.PhysicalArchive && moved.Movable && File.Exists(moved.Path) &&
                !File.Exists(original) && moved.Identity != null, "archive refreshes the physical row in place");
            ((BrowserRow)grid.Items[0]).Selected = true;
            BatchClick(desk, "取消归档…", "确认取消归档");
            var back = ((BrowserRow)grid.Items[0]).File;
            Require(!back.Archived && back.Path == Paths.Full(original) && File.Exists(original), "unarchive refreshes the ordinary row");
            ((BrowserRow)grid.Items[0]).Selected = true;
            BatchClick(desk, "归档并暂存…", "确认归档并暂存");
            var saved = desk.Stored.Single();
            Require(grid.Items.Count == 0 && desk.Data == snapshot && !snapshot.Files.Any(row => row.Kind == Kind.Session) &&
                Paths.Within(saved.Original, Path.Combine(home, "archived_sessions")) && !File.Exists(saved.Original) &&
                saved.Original.EndsWith(compressed ? ".jsonl.zst" : ".jsonl", StringComparison.OrdinalIgnoreCase),
                "archive and stage uses the relocated rollout and its new identity");
            Navigate(desk, "暂存箱");
            ((BrowserRow)Descendants<DataGrid>(Layout(desk)).Single().Items[0]).Selected = true;
            BatchClick(desk, "还原到原处", null);
            var restored = snapshot.Files.Single(row => row.Kind == Kind.Session);
            Require(desk.Stored.Count == 0 && restored.Movable && File.Exists(saved.Original),
                "one-click archive and stage restores to the verified archive: " + restored.Reason + " / " + desk.Part<TextBlock>("Feedback").Text);
            if (!compressed)
            {
                // Exercise one confirmation for an archived rollout and an ordinary rollout.
                FileAt(home, "sessions/2024/01/15/rollout-2024-01-15T09-30-00-" + ArchivedId + ".jsonl",
                    json.Serialize(meta).Replace(ActiveId, ArchivedId) + "\n" + json.Serialize(msg) + "\n", 300);
                var mixed = Scan(roots, store);
                desk.LoadSnapshot(mixed, new List<StoredItem>());
                Navigate(desk, "会话资料库");
                grid = Descendants<DataGrid>(Layout(desk)).Single();
                Click(Layout(desk), "选择本页");
                Require(grid.Items.Count == 2 && grid.Items.Cast<BrowserRow>().Count(r => r.File.Archived) == 1,
                    "one archived and one ordinary session selected");
                BatchClick(desk, "归档并暂存…", "确认归档并暂存", "其中 1 个普通会话将先归档");
                Require(grid.Items.Count == 0 && desk.Stored.Count == 2 &&
                    desk.Stored.All(i => Paths.Within(i.Original, Path.Combine(home, "archived_sessions")) && !File.Exists(i.Original)),
                    "combined stage keeps both verified archive records in the vault");
            }
            desk.Window.Close();

        }

        private static void Preview(string temp, string destination, bool dark)
        {
            // All labels and sizes below are invented for the public README preview.
            var store = new Store(Path.Combine(temp, "prefs"));
            store.Settings.Theme = dark ? "Dark" : "Light";
            var home = new Source("Codex 数据", @"C:\Demo\.codex", Origin.Home);
            var work = new Source("任务工作区", @"D:\Studio\Codex", Origin.Projects);
            var data = new ScanResult
            {
                VisitedSources = 3,
                Finished = new DateTime(2026, 10, 18, 14, 32, 0, DateTimeKind.Local).ToUniversalTime()
            };
            var rnd = new Random(17);
            string[][] sample =
            {
                new[]
                {
                    "移动端日历交互梳理",
                    "数据看板的查询性能",
                    "图标组件的尺寸规范",
                    "年度报告排版"
                },
                new[]
                {
                    "品牌视觉提案.pptx",
                    "演示视频初剪.mp4",
                    "画板导出.png"
                },
                new[]
                {
                    "工具目录缓存.json",
                    "临时预览.tmp"
                },
                new[]
                {
                    "desktop.log",
                    "render.log"
                },
                new[]
                {
                    "desktop-runtime.dll",
                    "plugin-assets.pack"
                },
                new[]
                {
                    "thread_history_1.sqlite",
                    "state_5.sqlite"
                }
            };
            int[] counts =
            {
                272,
                670,
                195,
                47,
                438,
                35
            };
            for (int i = 0; i < 6; i++)
                for (int j = 0; j < counts[i]; j++)
                {
                    var k = (Kind)i;
                    var s = k == Kind.Work ? work : home;
                    string name = sample[i][j % sample[i].Length];
                    string rel = new[]
                    {
                        "sessions",
                        "设计交付",
                        "cache",
                        "log",
                        "plugins",
                        "sqlite"
                    }[i] + "\\" + j + "\\" + name;
                    long size = (long)(rnd.NextDouble() * new[]
                    {
                        21,
                        11,
                        6,
                        3,
                        7,
                        12
                    }[i] * 1048576);
                    var e = new Entry
                    {
                        Source = s,
                        Kind = k,
                        Relative = rel,
                        Path = Path.Combine(s.Path, rel),
                        Name = name,
                        Title = k == Kind.Session ? name : null,
                        Size = size,
                        Modified = DateTime.UtcNow.AddDays(-(j % 180)),
                        Activity = DateTime.UtcNow.AddDays(-(j % 180)),
                        Archived = k == Kind.Session && j % 4 == 0,
                        Pinned = k == Kind.Session && j % 39 == 0,
                        DirectCleanable = k == Kind.Cache || k == Kind.Log,
                        Advice = k == Kind.Cache || k == Kind.Log ? Advice.Clean : k == Kind.Work && j % 12 == 0 ? Advice.Review : Advice.Keep
                    };
                    if (j == 0)
                        e.Size = new long[]
                        {
                            398,
                            672,
                            80,
                            82,
                            290,
                            810
                        }[i] * 1024 * 1024;
                    data.Files.Add(e);
                }

            var desk = new Desk(store, new List<Source> { home, work });
            desk.LoadSnapshot(data, new List<StoredItem> {
                new StoredItem { Root = home.Path, Key = "demo", Meta = new Manifest { Relative = @"log\sample.log", Size = 799L * 1024 * 1024 } }
            });
            var el = (FrameworkElement)desk.Window.Content;
            el.Measure(new Size(1190, 792));
            el.Arrange(new Rect(0, 0, 1190, 792));
            el.UpdateLayout();
            var bmp = new RenderTargetBitmap(1190, 792, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(el);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            string file = Path.GetFullPath(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            using (var output = File.Create(file))
                enc.Save(output);
            desk.Window.Close();
            Console.WriteLine(file);
        }
    }
}
