using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexTidy
{
    // The local Codex app server owns thread lifecycle and its index updates.
    internal sealed class CodexClient : IDisposable
    {
        private static readonly object StartLock = new object();
        private static readonly UTF8Encoding WireEncoding = new UTF8Encoding(false);
        private readonly Process child;
        private readonly StreamWriter input;
        private readonly CancellationTokenRegistration shutdown;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer
        {
            MaxJsonLength = 16 * 1024 * 1024
        };
        private int sequence;
        public static string Locate()
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in path.Split(Path.PathSeparator))
            {
                string baseDir = dir.Trim().Trim('"');
                if (String.IsNullOrWhiteSpace(baseDir) || !Path.IsPathRooted(baseDir))
                    continue;
                string exe = Path.Combine(baseDir, "codex.exe");
                if (File.Exists(exe))
                    return exe;
            }

            foreach (string dir in path.Split(Path.PathSeparator))
            {
                string baseDir = dir.Trim().Trim('"');
                if (String.IsNullOrWhiteSpace(baseDir) || !Path.IsPathRooted(baseDir) || !File.Exists(Path.Combine(baseDir, "codex.cmd")))
                    continue;
                foreach (string arch in new[]
                {
                    "x64",
                    "arm64"
                }

                )
                {
                    string target = arch == "x64" ? "x86_64-pc-windows-msvc" : "aarch64-pc-windows-msvc";
                    string vendor = Path.Combine(baseDir, "node_modules", "@openai", "codex", "node_modules", "@openai", "codex-win32-" + arch, "vendor", target);
                    string exe = Path.Combine(vendor, "bin", "codex.exe");
                    if (File.Exists(exe))
                        return exe;
                }
            }

            string install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
            try
            {
                if (Directory.Exists(install))
                    return Directory.EnumerateDirectories(install).Select(d => Path.Combine(d, "codex.exe")).Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return null;
        }

        public CodexClient(string exe, string home, CancellationToken closing = default(CancellationToken))
        {
            if (String.IsNullOrEmpty(exe))
                throw new IOException("未找到 codex.exe。安装 Codex CLI 后即可在拾简内归档。");
            var start = new ProcessStartInfo(exe, "app-server --listen stdio:// -c analytics.enabled=false")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = Environment.SystemDirectory
            };
            start.EnvironmentVariables["CODEX_HOME"] = home;
            child = StartServer(start);
            try
            {
                shutdown = closing.Register(delegate
                {
                    try { if (!child.HasExited) child.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                });
                input = new StreamWriter(child.StandardInput.BaseStream, WireEncoding)
                {
                    NewLine = "\n",
                    AutoFlush = true
                };
                child.ErrorDataReceived += delegate
                {
                };
                child.BeginErrorReadLine();
                Call("initialize", new { clientInfo = new { name = "codex_tidy", title = "Codex Tidy", version = "1.0" } });
                input.WriteLine("{\"method\":\"initialized\"}");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static Process StartServer(ProcessStartInfo start)
        {
            // Framework auto-flushes its own stdin writer during Start, before BaseStream is available.
            lock (StartLock)
            {
                Encoding previous = Console.InputEncoding;
                if (previous.GetPreamble().Length == 0)
                    return Process.Start(start);

                try { Console.InputEncoding = WireEncoding; }
                catch (IOException) { }
                try
                {
                    return Process.Start(start);
                }
                finally
                {
                    try { Console.InputEncoding = previous; }
                    catch (IOException) { }
                }
            }
        }

        private Dictionary<string, object> Call(string method, object parameters)
        {
            if (child.HasExited)
                throw new IOException("本地 Codex 服务已退出，请重新扫描。");
            int id = ++sequence;
            input.WriteLine(json.Serialize(new { id = id, method = method, @params = parameters }));
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < 15000)
            {
                var read = child.StandardOutput.ReadLineAsync();
                if (!read.Wait((int)Math.Max(1, 15000 - elapsed.ElapsedMilliseconds)))
                    break;
                if (read.Result == null)
                    throw new IOException("Codex 服务已关闭。");
                var message = json.Deserialize<Dictionary<string, object>>(read.Result);
                object value;
                if (message == null || !message.TryGetValue("id", out value) || Convert.ToString(value) != id.ToString())
                    continue;
                if (message.TryGetValue("error", out value))
                {
                    var error = value as Dictionary<string, object>;
                    string info = error != null && error.ContainsKey("message") ? Convert.ToString(error["message"]) : "此版本不支持该操作";
                    throw new IOException("Codex：" + info);
                }

                if (message.TryGetValue("result", out value) && value is Dictionary<string, object>)
                    return (Dictionary<string, object>)value;
                throw new InvalidDataException("Codex 返回的结果格式无法识别。");
            }

            if (!child.HasExited)
                child.Kill();
            throw new IOException("Codex 未在 15 秒内确认结果，请重新扫描以确认文件状态。");
        }

        internal static string ResumeCommand(Entry e)
        {
            return "codex resume " + e.SessionId;
        }

        internal static bool Eligible(Entry e)
        {
            return e.Kind == Kind.Session && e.SessionId != null && e.Identity != null && !e.Pinned && !e.Starred && e.Archived == e.PhysicalArchive && !Policy.WriterMarker(e);
        }

        private static string Canonical(string path)
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                path = @"\\" + path.Substring(8);
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                path = path.Substring(4);
            return Paths.Full(path);
        }

        public Entry ChangeArchive(Entry e, Store store)
        {
            if (!Eligible(e) || store.Kept.Contains(e.Path))
                throw new IOException("该会话已保留、仍在写入或状态已变化。");
            var index = new Sessions(e.Source.Path, new List<string>());
            var s = index.Find(e.SessionId);
            if (index.ArchiveStateUnavailable || s.Pinned || (s.Archived.HasValue && s.Archived.Value != e.Archived))
                throw new IOException("会话状态已变化，请重新核对。");
            var thread = ReadThread(e.SessionId);
            var status = thread.ContainsKey("status") ? thread["status"] as Dictionary<string, object> : null;
            string state = status != null && status.ContainsKey("type") ? status["type"] as string : null;
            if (state != "idle" && state != "notLoaded")
                throw new IOException("会话正在使用或状态尚未确定。");
            if (!Paths.Comparer.Equals(RecordPath(thread), e.Path))
                throw new IOException("Codex 返回的文件位置已变化。");
            Paths.CheckChain(e.Path);
            using (var file = new NativeFile(e.Path, false))
                file.Verify(e.Identity, e.Size, e.Modified);
            if (Policy.WriterMarker(e))
                throw new IOException("会话正在写入。");
            Call(e.Archived ? "thread/unarchive" : "thread/archive", new { threadId = e.SessionId });
            try
            {
                return ReadRelocated(e, store);
            }
            catch (Exception ex)
            {
                throw new IOException("Codex 已确认操作，无法同步记录位置，请重新扫描。" + ex.Message, ex);
            }
        }

        private Entry ReadRelocated(Entry e, Store store)
        {
            // Codex may rename, compress or replace the rollout. Only trust its new path and identity.
            string path = RecordPath(ReadThread(e.SessionId));
            string folder = Path.Combine(e.Source.Path, e.Archived ? "sessions" : "archived_sessions");
            if (!Paths.Within(path, folder) || !Paths.Comparer.Equals(Sessions.Id(Path.GetFileName(path)), e.SessionId))
                throw new IOException("无法确认归档操作后的记录位置，请重新扫描。");
            Paths.CheckChain(path);
            using (new DirectoryLease(Path.GetDirectoryName(path), e.Source.Path))
            {
                var current = new Sessions(e.Source.Path, new List<string>());
                var updated = Scanner.ReadFile(e.Source, new FileInfo(path), store, current, false);
                if (current.ArchiveStateUnavailable || updated.Archived == e.Archived || updated.Identity == null)
                    throw new IOException("会话记录已变更，索引尚未同步，请重新扫描。");
                return updated;
            }
        }

        private Dictionary<string, object> ReadThread(string id, bool includeTurns = false)
        {
            var response = Call("thread/read", new { threadId = id, includeTurns = includeTurns });
            object obj;
            var thread = response.TryGetValue("thread", out obj) ? obj as Dictionary<string, object> : null;
            if (thread == null || !thread.ContainsKey("id") || !Paths.Comparer.Equals(thread["id"] as string, id))
                throw new IOException("Codex 未确认会话 ID。");
            return thread;
        }

        internal SessionPreviewData ReadThreadTurns(Entry e)
        {
            if (Policy.IsSensitive(e.Path) || String.IsNullOrEmpty(e.SessionId) ||
                !Paths.Comparer.Equals(RecordPath(ReadThread(e.SessionId)), e.Path))
                throw new IOException("无法核对压缩会话的索引位置。");
            var thread = ReadThread(e.SessionId, true);
            if (!Paths.Comparer.Equals(RecordPath(thread), e.Path))
                throw new IOException("会话位置已变化，请重新扫描。");
            var data = new SessionPreviewData { Cwd = SessionPreview.Value(thread, "cwd") as string };
            var turns = SessionPreview.Objects(thread, "turns").ToList();
            data.OmittedMiddle = turns.Count > 5;
            for (int i = 0; i < turns.Count; i++)
            {
                if (i >= 2 && i < turns.Count - 3)
                    continue;
                foreach (var item in SessionPreview.Objects(turns[i], "items"))
                {
                    string type = SessionPreview.Value(item, "type") as string;
                    if (type == "agentMessage")
                        SessionPreview.Add(data.Turns, "assistant", SessionPreview.Value(item, "text") as string);
                    else if (type == "userMessage")
                    {
                        var parts = SessionPreview.Objects(item, "content").Where(c => Object.Equals(SessionPreview.Value(c, "type"), "text"));
                        SessionPreview.Add(data.Turns, "user", String.Join("\n", parts.Select(c => SessionPreview.Value(c, "text") as string)));
                    }
                }
                if (i < 2)
                    data.HeadCount = data.Turns.Count;
            }
            if (data.Turns.Count == 0)
                data.Note = "当前记录中没有可预览的对话。";
            return data;
        }

        private static string RecordPath(Dictionary<string, object> thread)
        {
            string path = thread.ContainsKey("path") ? thread["path"] as string : null;
            if (String.IsNullOrWhiteSpace(path))
                throw new IOException("Codex 未确认记录路径。");
            path = Canonical(path);
            if (!File.Exists(path) && File.Exists(path + ".zst"))
                path += ".zst";
            return path;
        }

        public void Dispose()
        {
            try
            {
                try
                {
                    if (input != null)
                        input.Dispose();
                }
                catch (IOException)
                {
                    // The server may already have closed its end of the pipe.
                }
                if (!child.HasExited)
                {
                    if (!child.WaitForExit(1200))
                    {
                        child.Kill();
                        child.WaitForExit(1200);
                    }
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (IOException)
            {
            }
            finally
            {
                shutdown.Dispose();
                child.Dispose();
            }
        }
    }

    // A window issues one preview at a time. Serialize stdio requests and retire idle processes.
    internal sealed class CodexClientPool : IDisposable
    {
        private sealed class Connection
        {
            public CodexClient Client;
            public DateTime Used;
        }

        private sealed class Cached
        {
            public Entry File;
            public SessionPreviewData Data;
        }

        private readonly SemaphoreSlim gate = new SemaphoreSlim(1);
        private readonly CancellationTokenSource closing = new CancellationTokenSource();
        private readonly Dictionary<string, Connection> clients = new Dictionary<string, Connection>(Paths.Comparer);
        private readonly LinkedList<Cached> recent = new LinkedList<Cached>();
        private readonly Timer idle;
        private int disposed;

        public CodexClientPool()
        {
            idle = new Timer(Reap, null, Timeout.Infinite, Timeout.Infinite);
        }

        public SessionPreviewData Read(Entry e, CancellationToken cancel)
        {
            gate.Wait(cancel);
            try
            {
                if (disposed != 0)
                    throw new ObjectDisposedException("CodexClientPool");
                // Recheck the physical file even on cache hits.
                using (NativeFile.OpenPreview(e.Path, e.Source.Path, e.Identity, e.Size, e.Modified)) { }
                for (var node = recent.First; node != null; node = node.Next)
                {
                    var prior = node.Value.File;
                    if (Paths.Comparer.Equals(prior.Path, e.Path) && Paths.Comparer.Equals(prior.Source.Path, e.Source.Path) &&
                        prior.SessionId == e.SessionId && prior.Identity == e.Identity && prior.Modified == e.Modified && prior.Size == e.Size)
                    {
                        recent.Remove(node);
                        recent.AddFirst(node);
                        return node.Value.Data;
                    }
                }
                Connection connection;
                if (!clients.TryGetValue(e.Source.Path, out connection))
                {
                    string exe = CodexClient.Locate();
                    if (exe == null)
                        throw new IOException("安装 Codex CLI 后可在此直接预览压缩记录正文。");
                    connection = new Connection { Client = new CodexClient(exe, e.Source.Path, closing.Token) };
                    clients.Add(e.Source.Path, connection);
                }
                SessionPreviewData data;
                try { data = connection.Client.ReadThreadTurns(e); }
                catch
                {
                    clients.Remove(e.Source.Path);
                    connection.Client.Dispose();
                    throw;
                }
                connection.Used = DateTime.UtcNow;
                recent.AddFirst(new Cached { File = e, Data = data });
                if (recent.Count > 64)
                    recent.RemoveLast();
                ScheduleReap();
                return data;
            }
            finally { gate.Release(); }
        }

        private void ScheduleReap()
        {
            if (clients.Count > 0 && disposed == 0)
            {
                double delay = (clients.Values.Min(c => c.Used).AddSeconds(60) - DateTime.UtcNow).TotalMilliseconds;
                idle.Change((int)Math.Max(1, Math.Min(60000, delay)), Timeout.Infinite);
            }
        }

        private void Reap(object state)
        {
            gate.Wait();
            try
            {
                if (disposed != 0)
                    return;
                foreach (var key in clients.Where(p => p.Value.Used <= DateTime.UtcNow.AddSeconds(-60)).Select(p => p.Key).ToList())
                {
                    clients[key].Client.Dispose();
                    clients.Remove(key);
                }
                ScheduleReap();
            }
            finally { gate.Release(); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            if (!gate.Wait(0))
            {
                closing.Cancel();
                gate.Wait();
            }
            try
            {
                idle.Dispose();
                foreach (var connection in clients.Values)
                    connection.Client.Dispose();
                clients.Clear();
                recent.Clear();
                closing.Dispose();
            }
            finally { gate.Release(); }
        }
    }
}
