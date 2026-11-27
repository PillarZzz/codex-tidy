using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace CodexTidy
{
    internal static class Discovery
    {
        internal static IEnumerable<Source> Workspaces(string documents, string profile)
        {
            string classic = Path.Combine(profile, "Documents", "Codex");
            string known = String.IsNullOrWhiteSpace(documents) ? classic : Path.Combine(documents, "Codex");
            bool same = Paths.Comparer.Equals(known, classic);
            bool hasKnown = Directory.Exists(known);
            bool hasClassic = Directory.Exists(classic);
            if (same || hasKnown || !hasClassic)
                yield return new Source("任务工作区", known, Origin.Projects);
            if (!same && hasClassic)
                yield return new Source(hasKnown ? "任务工作区 · 用户目录" : "任务工作区", classic, Origin.Projects);
        }

        public static List<Source> Sources(Store store)
        {
            string user = Environment.GetEnvironmentVariable("USERPROFILE");
            if (String.IsNullOrWhiteSpace(user))
                user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var candidates = new List<Source>
            {
                new Source("Codex 数据", String.IsNullOrWhiteSpace(home) ? Path.Combine(user, ".codex") : Environment.ExpandEnvironmentVariables(home), Origin.Home),
                new Source("桌面端数据", Path.Combine(roaming, "Codex"), Origin.Desktop),
                new Source("桌面端日志", Path.Combine(local, "Codex", "Logs"), Origin.DesktopLogs),
                new Source("Codex 本地组件", Path.Combine(local, "OpenAI", "Codex"), Origin.Installed)
            };
            candidates.InsertRange(1, Workspaces(docs, user));
            string packages = Path.Combine(local, "Packages");
            try
            {
                if (Directory.Exists(packages))
                    foreach (string pkg in Directory.GetDirectories(packages, "OpenAI.Codex_*"))
                    {
                        candidates.Add(new Source("桌面端数据", Path.Combine(pkg, "LocalCache", "Roaming", "Codex"), Origin.Desktop));
                        candidates.Add(new Source("桌面端日志", Path.Combine(pkg, "LocalCache", "Local", "Codex", "Logs"), Origin.DesktopLogs));
                    }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            foreach (string extra in store.Settings.ExtraProjects)
                candidates.Add(new Source("任务目录 · " + Path.GetFileName(extra), extra, Origin.Projects));
            var result = new List<Source>();
            var seen = new HashSet<string>(Paths.Comparer);
            foreach (var r in candidates)
            {
                if ((r.Type == Origin.Desktop || r.Type == Origin.DesktopLogs || r.Type == Origin.Installed) && !Directory.Exists(r.Path))
                    continue;
                if (Paths.Comparer.Equals(r.Path, Path.GetPathRoot(r.Path)) || Paths.Comparer.Equals(r.Path, user))
                    continue;
                if (store.Settings.ExtraProjects.Contains(r.Path, Paths.Comparer) && result.Any(prior => Paths.Within(r.Path, prior.Path) || Paths.Within(prior.Path, r.Path)))
                    continue;
                string key = r.Path;
                try
                {
                    using (var dir = new NativeFile(r.Path, false))
                        key = dir.Id;
                }
                catch (IOException)
                {
                }

                if (!seen.Add(key))
                    continue;
                r.Enabled = !store.Settings.Disabled.Contains(r.Path, Paths.Comparer);
                result.Add(r);
            }

            return result;
        }
    }

    internal static class Scanner
    {
        public static ScanResult Run(IList<Source> sources, Store store, IProgress<string> progress, CancellationToken cancel)
        {
            var result = new ScanResult();
            var boundaries = new HashSet<string>(sources.Select(r => r.Path), Paths.Comparer);
            var clock = Stopwatch.StartNew();
            foreach (Source root in sources.Where(s => s.Enabled))
            {
                cancel.ThrowIfCancellationRequested();
                if (progress != null)
                    progress.Report(root.Name + " · 读取目录");
                try
                {
                    Paths.CheckChain(root.Path);
                }
                catch (Exception ex)
                {
                    result.Notices.Add(root.Name + "：" + ex.Message);
                    continue;
                }

                if (!Directory.Exists(root.Path))
                {
                    result.Notices.Add(root.Name + "：目录不存在");
                    continue;
                }

                var sessions = root.Type == Origin.Home ? new Sessions(root.Path, result.Notices) : null;
                result.VisitedSources++;
                bool desktopRunning = root.Type == Origin.Desktop && Policy.IsCodexDesktopRunning();
                Walk(new DirectoryInfo(root.Path), boundaries, result, cancel, dir =>
                {
                    if (!ShouldFold(root, dir))
                        return true;
                    var aggregate = MeasureFoldedDirectory(root, dir, boundaries, store, result, cancel);
                    if (aggregate.FoldedFileCount > 0)
                        result.Files.Add(aggregate);
                    return false;
                }, file =>
                {
                    result.Files.Add(ReadFile(root, file, store, sessions, desktopRunning));
                    if (clock.ElapsedMilliseconds >= 200 && progress != null)
                    {
                        progress.Report(root.Name + " · " + Labels.Count(result.Files.Count) + " 项");
                        clock.Restart();
                    }
                });
            }

            result.Finished = DateTime.UtcNow;
            return result;
        }

        private static void Walk(DirectoryInfo start, HashSet<string> boundaries, ScanResult result, CancellationToken cancel,
            Func<DirectoryInfo, bool> descend, Action<FileInfo> visit)
        {
            var stack = new Stack<DirectoryInfo>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                var folder = stack.Pop();
                try
                {
                    if ((File.GetAttributes(folder.FullName) & FileAttributes.ReparsePoint) != 0)
                    {
                        result.SkippedLinks++;
                        continue;
                    }
                    foreach (var info in folder.EnumerateFileSystemInfos())
                    {
                        cancel.ThrowIfCancellationRequested();
                        try
                        {
                            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                result.SkippedLinks++;
                                continue;
                            }
                            var dir = info as DirectoryInfo;
                            if (dir == null)
                                visit((FileInfo)info);
                            else if (!Paths.Comparer.Equals(dir.Name, Paths.Bin) && !boundaries.Contains(dir.FullName) &&
                                (descend == null || descend(dir)))
                                stack.Push(dir);
                        }
                        catch (IOException) { result.Unreadable++; }
                        catch (UnauthorizedAccessException) { result.Unreadable++; }
                    }
                }
                catch (IOException) { result.Unreadable++; }
                catch (UnauthorizedAccessException) { result.Unreadable++; }
            }
        }

        private static bool ShouldFold(Source root, DirectoryInfo dir)
        {
            return Policy.FoldedDirs.Contains(dir.Name) && (root.Type == Origin.Projects ||
                (root.Type == Origin.Home && Paths.Within(dir.FullName, Path.Combine(root.Path, "worktrees"))));
        }

        internal static Entry ReadRestored(string path, IList<Source> sources, Store store)
        {
            var root = sources.Where(s => Paths.Within(path, s.Path)).OrderByDescending(s => s.Path.Length).FirstOrDefault();
            if (root == null || !root.Enabled)
                return null;
            Paths.CheckChain(path);
            using (new DirectoryLease(Path.GetDirectoryName(path), root.Path))
            {
                DirectoryInfo folded = null;
                for (var dir = new FileInfo(path).Directory; !Paths.Comparer.Equals(dir.FullName, root.Path); dir = dir.Parent)
                    if (ShouldFold(root, dir))
                        folded = dir;
                if (folded != null)
                {
                    var counts = new ScanResult();
                    var boundaries = new HashSet<string>(sources.Select(s => s.Path), Paths.Comparer);
                    var entry = MeasureFoldedDirectory(root, folded, boundaries, store, counts, CancellationToken.None);
                    if (counts.Unreadable > 0)
                        throw new IOException("文件已还原，依赖目录统计不完整，请重新扫描。");
                    return entry;
                }
                var sessions = root.Type == Origin.Home ? new Sessions(root.Path, new List<string>()) : null;
                return ReadFile(root, new FileInfo(path), store, sessions, root.Type == Origin.Desktop && Policy.IsCodexDesktopRunning());
            }
        }

        private static Entry MeasureFoldedDirectory(Source root, DirectoryInfo dir, HashSet<string> boundaries,
            Store store, ScanResult result, CancellationToken cancel)
        {
            var e = new Entry
            {
                Source = root, Path = dir.FullName, Name = dir.Name, Relative = dir.FullName.Substring(root.Path.Length + 1),
                Created = dir.CreationTimeUtc, Kind = Kind.Runtime, Advice = Advice.Keep, IsFoldedDirectory = true,
                Starred = store.Kept.Contains(dir.FullName)
            };
            Walk(dir, boundaries, result, cancel, null, file =>
            {
                long length = file.Length;
                DateTime modified = file.LastWriteTimeUtc;
                e.Size += length;
                e.FoldedFileCount++;
                if (modified > e.Modified)
                    e.Modified = modified;
            });
            e.Activity = e.Modified;
            e.Reason = "项目依赖或版本库聚合目录（共 " + Labels.Count(e.FoldedFileCount) + " 个文件），保持结构完整。";
            return e;
        }

        internal static Entry ReadFile(Source root, FileInfo file, Store store, Sessions sessions, bool desktopRunning)
        {
            var e = new Entry
            {
                Source = root, Path = file.FullName, Name = file.Name, Relative = file.FullName.Substring(root.Path.Length + 1),
                Size = file.Length, Modified = file.LastWriteTimeUtc, Created = file.CreationTimeUtc, Activity = file.LastWriteTimeUtc,
                Starred = store.Kept.Contains(file.FullName)
            };
            Policy.Classify(e, sessions, store.Settings.ColdDays, desktopRunning);
            if (e.Movable || (e.Kind == Kind.Session && !e.Pinned && e.SessionId != null && !sessions.ArchiveStateUnavailable &&
                (!e.PhysicalArchive || sessions.Find(e.SessionId).Archived == true)))
            {
                try
                {
                    using (var live = new NativeFile(e.Path, false))
                    {
                        live.Verify(live.Id, e.Size, e.Modified);
                        e.Identity = live.Id;
                    }
                }
                catch (IOException)
                {
                    Policy.Protect(e, "无法核对文件身份，文件可能正在变化或具有多个硬链接。");
                }
            }
            return e;
        }
    }

    internal static class Policy
    {
        private static readonly HashSet<string> Outputs = new HashSet<string>(".png .jpg .jpeg .webp .gif .bmp .mp4 .mov .webm .wav .mp3 .pdf .docx .pptx .xlsx .svg .drawio".Split(' '));
        internal static readonly HashSet<string> FoldedDirs = new HashSet<string>(".git node_modules .pnpm-store .venv venv __pycache__ .next target".Split(' '), Paths.Comparer);
        private static readonly HashSet<string> Runtime = new HashSet<string>("plugins skills marketplaces packages vendor_imports .sandbox-bin .sandbox browser computer-use node_repl worktrees".Split(' '));
        private static readonly HashSet<string> DesktopCaches = new HashSet<string>(new[] { "cache", "code cache", "gpucache", "dawngraphitecache", "dawnwebgpucache", "shadercache", "grshadercache" });
        internal static Func<bool> IsCodexDesktopRunning = DesktopRunning;

        private static bool DesktopRunning()
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName("Codex"); }
            catch (Win32Exception) { return false; }
            catch (InvalidOperationException) { return false; }
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        var module = process.MainModule;
                        if (module == null)
                            continue;
                        string path = module.FileName;
                        // The CLI helper also uses codex.exe under bin or app\resources.
                        if (path.IndexOf(@"\OpenAI\Codex\", StringComparison.OrdinalIgnoreCase) < 0 &&
                            path.IndexOf(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (path.IndexOf(@"\bin\", StringComparison.OrdinalIgnoreCase) < 0 &&
                            path.IndexOf(@"\resources\", StringComparison.OrdinalIgnoreCase) < 0 && !process.HasExited)
                            return true;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
                return false;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        public static void Protect(Entry e, string why)
        {
            e.Advice = Advice.Keep;
            e.Movable = e.DirectCleanable = e.UsesColdThreshold = false;
            e.Reason = why;
        }

        public static bool IsSensitive(string path)
        {
            string[] parts = path.ToLowerInvariant().Split('\\', '/');
            string name = parts[parts.Length - 1], ext = Path.GetExtension(name);
            return name.Contains(".sqlite") || ext == ".db" || ext == ".ldb" || ext == ".lock" || name == "lock" ||
                name.StartsWith(".env") || name.StartsWith("auth.") || name.StartsWith("config.toml") || name.StartsWith("cap_sid") || name.StartsWith("id_rsa") || name.StartsWith("id_ed25519") || name.Contains("credential") || name.Contains("cookie") || name.Contains("token") || name.EndsWith(".key") || name.EndsWith(".pem") || name.EndsWith(".pfx") || name.EndsWith(".p12") || parts.Any(p => p == ".ssh" || p == ".aws" || p == ".sandbox-secrets" || p == ".gnupg");
        }

        public static void Classify(Entry e, Sessions sessions, int cold, bool desktopRunning)
        {
            string[] parts = e.Relative.ToLowerInvariant().Split('\\', '/');
            string top = parts[0], name = parts[parts.Length - 1], ext = Path.GetExtension(name);
            bool home = e.Source.Type == Origin.Home, docs = e.Source.Type == Origin.Projects;
            bool desktop = e.Source.Type == Origin.Desktop;
            bool record = home && (top == "sessions" || top == "archived_sessions") && (name.EndsWith(".jsonl") || name.EndsWith(".jsonl.zst"));
            int age = Labels.Days(e.Modified);
            e.Kind = Kind.State;
            bool sensitive = IsSensitive(e.Path);
            if (record && !sensitive)
            {
                e.Kind = Kind.Session;
                e.PhysicalArchive = top == "archived_sessions";
                sessions.Describe(e);
                if (e.Pinned)
                    Protect(e, "已在 Codex 置顶，保留会话记录。");
                else if (sessions.ArchiveStateUnavailable || e.Archived != e.PhysicalArchive ||
                    (e.PhysicalArchive && sessions.Find(e.SessionId).Archived != true))
                    Protect(e, "尚未核实此会话的归档状态，保留原位。");
                else if (WriterMarker(e))
                    Protect(e, "会话有写入锁，保留原位。");
                else
                {
                    e.Movable = e.PhysicalArchive;
                    e.UsesColdThreshold = true;
                    UpdateColdAdvice(e, cold);
                }

                return;
            }

            bool dependency = parts.Any(FoldedDirs.Contains);
            bool cache = (home && (top == "cache" || top == "tmp" || top == ".tmp" || top == "shell_snapshots" || (parts.Length == 1 && name.Contains(".tmp-")))) || (desktop && parts.Take(parts.Length - 1).Any(DesktopCaches.Contains));
            bool logs = e.Source.Type == Origin.DesktopLogs || (home && (top == "log" || (parts.Length == 1 && ext == ".log"))) || (desktop && (top == "logs" || top == "crashpad"));
            bool work = docs || (home && (top == "generated_images" || top == "visualizations" || top == "attachments" || top == "artifacts"));
            if (e.Source.Type == Origin.Installed || (home && (Runtime.Contains(top) || top.StartsWith(".sandbox-bin.backup"))) || (docs && dependency))
                e.Kind = Kind.Runtime;
            else if (cache)
                e.Kind = Kind.Cache;
            else if (logs)
                e.Kind = Kind.Log;
            else if (work)
                e.Kind = Kind.Work;
            if (sensitive)
            {
                Protect(e, "可能包含凭据、数据库或运行状态，只计入占用。");
                return;
            }

            bool backup = home && (top == "backups" || top == "skill-backups" || top.StartsWith(".sandbox-bin.backup"));
            if (backup)
            {
                Protect(e, "历史备份可能是唯一的恢复副本，建议按整个目录复核。");
                return;
            }

            if (dependency || e.Kind == Kind.Runtime)
            {
                Protect(e, "项目依赖、版本记录或已安装组件需要保持完整。");
                return;
            }

            if (e.Kind == Kind.Cache || e.Kind == Kind.Log)
            {
                if (desktop && cache)
                {
                    if (desktopRunning)
                        Protect(e, "Codex 桌面端正在运行，关闭桌面端后可清理此缓存。");
                    else
                    {
                        e.Advice = Advice.Clean;
                        e.Movable = e.DirectCleanable = true;
                        e.Reason = "桌面端运行缓存，关闭应用时清理可安全重建。";
                    }
                    return;
                }
                bool disposable = logs ? ext == ".log" || ext == ".gz" || ext == ".dmp" || name.Contains(".log.") : (home && top == "cache" && (ext == ".json" || ext == ".cache")) || ext == ".tmp" || ext == ".temp" || (parts.Length == 1 && name.Contains(".tmp-")) || (home && top == "shell_snapshots" && (ext == ".sh" || ext == ".ps1"));
                if (age >= 14 && disposable)
                {
                    e.Advice = Advice.Clean;
                    e.Movable = e.DirectCleanable = true;
                    e.Reason = "已 " + age + " 天未修改，属于" + (logs ? "运行日志或崩溃记录，清理会移除这段诊断历史。" : "可重建的缓存或临时文件。");
                }
                else
                    Protect(e, age < 14 ? "最近 14 天写入过，可能仍在使用。" : "此目录可能包含成组使用的文件，保留其结构。");
                return;
            }

            if (work && Outputs.Contains(ext))
            {
                e.Movable = age >= 1;
                e.UsesColdThreshold = true;
                UpdateColdAdvice(e, cold);
                return;
            }

            Protect(e, work ? "可能是项目源码、笔记或交付资料，建议保留。" : "Codex 的配置、内部状态或未识别文件，保留原位。");
        }

        // Only entries that passed classification participate; failed identity checks clear the flag.
        internal static void UpdateColdAdvice(Entry e, int cold)
        {
            if (!e.UsesColdThreshold)
                return;
            if (e.Kind == Kind.Session)
            {
                int age = Labels.Days(e.Activity);
                e.Advice = age >= cold ? Advice.Review : Advice.Keep;
                e.Reason = e.PhysicalArchive ? "已归档，距上次活动 " + age + " 天。暂存后历史正文会暂时离开 Codex。" :
                    e.Advice == Advice.Review ? "长期未活动，可在会话详情中归档。归档后可再复核记录文件。" : "普通会话保留在原位，方便继续对话。";
            }
            else
            {
                int age = Labels.Days(e.Modified);
                e.Advice = age >= cold || (e.Size >= 100L * 1024 * 1024 && age >= 7) ? Advice.Review : Advice.Keep;
                e.Reason = e.Advice == Advice.Review ? "这是任务产物。核对是否已交付或另有副本，再决定是否暂存。" :
                    "可能是需要交付的原件，建议保留。" + (e.Movable ? "" : "最近 24 小时内写入过。");
            }
        }

        public static bool WriterMarker(Entry e)
        {
            return e.SessionId != null && File.Exists(Path.Combine(e.Source.Path, "thread-writer-locks", e.SessionId + ".lock"));
        }
    }
}
