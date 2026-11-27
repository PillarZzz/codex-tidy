using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CodexTidy
{
    internal sealed class SessionTurn
    {
        public string Role, Text;
    }

    internal sealed class SessionPreviewData
    {
        public string Model, Cwd, Note;
        public readonly List<SessionTurn> Turns = new List<SessionTurn>();
        public bool OmittedMiddle;
        public int HeadCount;
    }

    internal static class SessionPreview
    {
        private const int WindowBytes = 256 * 1024;
        private static readonly Regex Wrappers = new Regex(
            @"<(environment_context|permissions instructions|collaboration_mode|skills_instructions|user_instructions|INSTRUCTIONS|system-reminder)(?:\s[^>]*)?>[\s\S]*?(?:</\1>|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static object Value(Dictionary<string, object> obj, string key)
        {
            object value;
            return obj != null && obj.TryGetValue(key, out value) ? value : null;
        }

        internal static IEnumerable<Dictionary<string, object>> Objects(Dictionary<string, object> obj, string key)
        {
            var values = Value(obj, key) as IList;
            return values == null ? Enumerable.Empty<Dictionary<string, object>>() : values.OfType<Dictionary<string, object>>();
        }

        internal static void Add(List<SessionTurn> turns, string role, string raw)
        {
            if (role != "user" && role != "assistant")
                return;
            string text = MessageText(raw);
            if (text.Length == 0)
                return;
            if (text.Length > 600)
                text = text.Substring(0, Char.IsHighSurrogate(text[598]) ? 598 : 599) + "…";
            turns.Add(new SessionTurn { Role = role, Text = text });
        }

        internal static string MessageText(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw))
                return "";
            string text = Wrappers.Replace(raw, "").Trim();
            if (text.StartsWith("# AGENTS.md instructions", StringComparison.OrdinalIgnoreCase))
            {
                int newline = text.IndexOf('\n');
                return newline < 0 ? "" : text.Substring(newline + 1).Trim();
            }
            return text;
        }

        public static SessionPreviewData ReadLocal(string path)
        {
            if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("仅支持本地 JSON Lines 会话。");
            using (var input = NativeFile.OpenPreview(path, Path.GetDirectoryName(Paths.Full(path))))
                return ReadLocal(input);
        }

        internal static SessionPreviewData ReadLocal(Stream input)
        {
            var data = new SessionPreviewData();
            long length = input.Length;
            var parser = new JavaScriptSerializer();
            if (length <= 2 * WindowBytes)
                ParseWindow(input, (int)length, false, false, parser, data, data.Turns);
            else
            {
                var head = new List<SessionTurn>();
                ParseWindow(input, WindowBytes, false, true, parser, data, head);
                data.Turns.AddRange(head.Take(2));
                data.HeadCount = data.Turns.Count;
                data.OmittedMiddle = true;
                input.Position = length - WindowBytes - 1;
                bool partial = input.ReadByte() != '\n';
                var tail = new List<SessionTurn>();
                ParseWindow(input, WindowBytes, partial, false, parser, data, tail);
                data.Turns.AddRange(tail.Skip(Math.Max(0, tail.Count - 4)));
            }
            if (data.Turns.Count == 0)
                data.Note = "当前记录中没有可预览的对话。";
            return data;
        }

        internal static byte[] ReadBytes(Stream stream, int count)
        {
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                return reader.ReadBytes(count);
        }

        private static void ParseWindow(Stream stream, int count, bool partialFirst, bool partialLast,
            JavaScriptSerializer json, SessionPreviewData data, List<SessionTurn> turns)
        {
            var bytes = ReadBytes(stream, count);
            var lines = Encoding.UTF8.GetString(bytes).Split('\n');
            string previousEncoding = null;
            for (int i = partialFirst ? 1 : 0; i < lines.Length - (partialLast ? 1 : 0); i++)
            {
                Dictionary<string, object> record;
                try { record = json.Deserialize<Dictionary<string, object>>(lines[i].TrimStart('\uFEFF')); }
                catch (ArgumentException) { continue; }
                catch (InvalidOperationException) { continue; }
                int before = turns.Count;
                var p = Value(record, "payload") as Dictionary<string, object>;
                string type = Value(record, "type") as string;
                string item = Value(p, "type") as string;
                if (type == "session_meta" || type == "turn_context")
                {
                    data.Cwd = Value(p, "cwd") as string ?? data.Cwd;
                    data.Model = Value(p, "model") as string ?? data.Model;
                }
                else if (type == "event_msg" && (item == "user_message" || item == "agent_message"))
                    Add(turns, item == "user_message" ? "user" : "assistant", Value(p, "message") as string);
                else if (type == "response_item" && item == "message")
                {
                    var parts = Objects(p, "content").Where(c =>
                        Object.Equals(Value(c, "type"), "input_text") || Object.Equals(Value(c, "type"), "output_text"));
                    Add(turns, Value(p, "role") as string, String.Join("\n", parts.Select(c => Value(c, "text") as string)));
                }
                // Rollouts often record both encodings for the same message.
                if (turns.Count > before)
                {
                    if (before > 0 && previousEncoding != null && previousEncoding != type &&
                        turns[before].Role == turns[before - 1].Role && turns[before].Text == turns[before - 1].Text)
                    {
                        turns.RemoveAt(before);
                        previousEncoding = null;
                    }
                    else
                        previousEncoding = type;
                }
            }
        }
    }

    internal sealed class Session
    {
        public string Title, Project;
        public DateTime Updated;
        public bool? Archived;
        public bool Pinned;
    }

    internal sealed class Sessions
    {
        private readonly Dictionary<string, Session> records = new Dictionary<string, Session>(Paths.Comparer);
        private static readonly Regex IdAtEnd = new Regex(@"([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\.jsonl(?:\.zst)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public bool ArchiveStateUnavailable;
        public static string Id(string file)
        {
            var m = IdAtEnd.Match(file);
            return m.Success ? m.Groups[1].Value : null;
        }

        public Session Find(string id)
        {
            Session s;
            return id != null && records.TryGetValue(id, out s) ? s : new Session();
        }

        private Session For(string id)
        {
            Session s;
            if (!records.TryGetValue(id, out s))
                records[id] = s = new Session();
            return s;
        }

        public Sessions(string home, List<string> notices)
        {
            string index = Path.Combine(home, "session_index.jsonl");
            if (File.Exists(index))
            {
                try
                {
                    Paths.CheckChain(index);
                    var json = new JavaScriptSerializer();
                    using (var f = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(f))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (line.Length > 1024 * 1024)
                                continue;
                            Dictionary<string, object> d;
                            try
                            {
                                d = json.Deserialize<Dictionary<string, object>>(line);
                            }
                            catch (ArgumentException)
                            {
                                continue;
                            }
                            catch (InvalidOperationException)
                            {
                                continue;
                            }

                            string id = Field(d, "id");
                            if (String.IsNullOrEmpty(id))
                                continue;
                            var s = For(id);
                            string title = Compact(Field(d, "thread_name"));
                            if (title.Length > 0)
                                s.Title = title;
                            DateTime t;
                            if (DateTime.TryParse(Field(d, "updated_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t) && t > s.Updated)
                                s.Updated = t;
                        }
                    }
                }
                catch (Exception e)
                {
                    notices.Add("会话标题索引暂不可读。" + e.Message);
                }
            }

            try
            {
                var database = Directory.GetFiles(home, "state_*.sqlite").Select(p => new { Path = p, Match = Regex.Match(Path.GetFileName(p), @"^state_(\d+)\.sqlite$") }).Where(x => x.Match.Success).OrderByDescending(x => Decimal.Parse(x.Match.Groups[1].Value, CultureInfo.InvariantCulture)).FirstOrDefault();
                if (database != null)
                {
                    Paths.CheckChain(database.Path);
                    using (var db = new ThreadDatabase(database.Path))
                    {
                        var columns = new HashSet<string>(db.Query("PRAGMA table_info(threads)").Select(r => r[1]));
                        if (!columns.Contains("id"))
                            throw new InvalidDataException("未识别的会话表");
                        string[] fields =
                        {
                            "id",
                            "name",
                            "title",
                            "cwd",
                            "updated_at",
                            "archived",
                            "is_pinned",
                            "recency_at"
                        };
                        var selected = fields.Select(s => columns.Contains(s) ? s : "NULL").ToArray();
                        string sql = "SELECT " + String.Join(",", selected) + " FROM threads";
                        foreach (string[] row in db.Query(sql))
                        {
                            if (String.IsNullOrWhiteSpace(row[0]))
                                continue;
                            Session s = For(row[0]);
                            string title = Compact(row[1]);
                            if (title.Length > 0)
                                s.Title = title;
                            else if (String.IsNullOrEmpty(s.Title))
                                s.Title = Compact(row[2]);
                            s.Project = row[3];
                            // Archiving can bump updated_at without any conversation activity.
                            // Prefer recency or the rollout index for an archived conversation.
                            DateTime activity;
                            bool dated = TryTimestamp(row[7], out activity);
                            if (!dated && (row[5] != "1" || s.Updated == default(DateTime)))
                                dated = TryTimestamp(row[4], out activity);
                            if (dated && activity > s.Updated)
                                s.Updated = activity;

                            if (row[5] != null)
                                s.Archived = row[5] == "1";
                            s.Pinned = row[6] == "1";
                        }
                    }
                }
            }
            catch (Exception e)
            {
                ArchiveStateUnavailable = true;
                notices.Add("会话数据库暂不可读，使用文件索引，归档记录暂时只读。" + e.Message);
            }
        }

        private static bool TryTimestamp(string value, out DateTime timestamp)
        {
            long seconds;
            timestamp = default(DateTime);
            if (!Int64.TryParse(value, out seconds) || seconds <= 0 || seconds >= 253402300800L)
                return false;
            timestamp = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
            return true;
        }

        private static string Field(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as string ?? "" : "";
        }

        private static string Compact(string text)
        {
            if (String.IsNullOrWhiteSpace(text))
                return "";
            text = Regex.Replace(text.Length > 600 ? text.Substring(0, 600) : text, @"\s+", " ").Trim();
            return text.Length <= 180 ? text : text.Substring(0, 179) + "…";
        }

        public void Describe(Entry e)
        {
            e.SessionId = Id(e.Name);
            Session s = Find(e.SessionId);
            e.Title = s.Title;
            e.Project = s.Project;
            e.Pinned = s.Pinned;
            e.Archived = s.Archived ?? e.PhysicalArchive;
            e.IndexedActivity = s.Updated != default(DateTime);
            e.Activity = e.IndexedActivity ? s.Updated : e.Modified;
            if ((String.IsNullOrWhiteSpace(e.Title) || String.IsNullOrWhiteSpace(e.Project)) && e.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                PreviewMetadata(e);
            if (String.IsNullOrWhiteSpace(e.Title))
                e.Title = e.SessionId == null ? e.Name : "会话 · " + e.SessionId.Substring(0, 8);
        }

        // Older rollouts may only have session_meta and user events. Read a bounded prefix.
        private static void PreviewMetadata(Entry e)
        {
            try
            {
                var parser = new JavaScriptSerializer();
                using (var f = NativeFile.OpenPreview(e.Path, e.Source.Path))
                {
                    byte[] buffer = new byte[Math.Min(192 * 1024L, f.Length)];
                    int n = f.Read(buffer, 0, buffer.Length);
                    foreach (string line in Encoding.UTF8.GetString(buffer, 0, n).Split('\n'))
                    {
                        Dictionary<string, object> d;
                        try
                        {
                            d = parser.Deserialize<Dictionary<string, object>>(line);
                        }
                        catch (ArgumentException)
                        {
                            continue;
                        }
                        catch (InvalidOperationException)
                        {
                            continue;
                        }

                        object payload;
                        if (d == null || !d.TryGetValue("payload", out payload))
                            continue;
                        var p = payload as Dictionary<string, object>;
                        if (p == null)
                            continue;
                        if (Field(d, "type") == "session_meta" && String.IsNullOrEmpty(e.Project))
                            e.Project = Field(p, "cwd");
                        if (String.IsNullOrWhiteSpace(e.Title) && Field(d, "type") == "event_msg" && Field(p, "type") == "user_message")
                            e.Title = Compact(SessionPreview.MessageText(Field(p, "message")));
                        if (!String.IsNullOrWhiteSpace(e.Title) && !String.IsNullOrWhiteSpace(e.Project))
                            return;
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // Windows includes WinSQLite. Select only the thread metadata needed by the UI.
    internal sealed class ThreadDatabase : IDisposable
    {
        private IntPtr db;
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_close(IntPtr db);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_step(IntPtr statement);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_finalize(IntPtr statement);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_column_count(IntPtr statement);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr sqlite3_column_text16(IntPtr statement, int column);
        public ThreadDatabase(string path)
        {
            // With existing WAL/SHM we can see live commits read-only. An immutable URI on a
            // checkpointed file avoids SQLite creating sidecars merely to display metadata.
            bool wal = File.Exists(path + "-wal") && new FileInfo(path + "-wal").Length > 0;
            if (wal && !File.Exists(path + "-shm"))
                throw new IOException("正在等待 Codex 完成数据库写入。");
            if (wal)
            {
                Paths.CheckChain(path + "-shm");
                Paths.CheckChain(path + "-wal");
            }

            string uri = new Uri(path).AbsoluteUri + (wal ? "?mode=ro" : "?mode=ro&immutable=1");
            int rc = sqlite3_open_v2(Encoding.UTF8.GetBytes(uri + "\0"), out db, 0x41, IntPtr.Zero);
            if (rc != 0)
            {
                Dispose();
                throw new IOException("无法读取索引 (" + rc + ")");
            }
        }

        public IEnumerable<string[]> Query(string sql)
        {
            IntPtr stmt;
            if (sqlite3_prepare_v2(db, Encoding.UTF8.GetBytes(sql + "\0"), -1, out stmt, IntPtr.Zero) != 0)
                throw new InvalidDataException("索引结构暂不支持。");
            try
            {
                int rc;
                while ((rc = sqlite3_step(stmt)) == 100)
                {
                    var row = new string[sqlite3_column_count(stmt)];
                    for (int i = 0; i < row.Length; i++)
                        row[i] = Marshal.PtrToStringUni(sqlite3_column_text16(stmt, i));
                    yield return row;
                }

                if (rc != 101)
                    throw new IOException("会话索引忙，请稍后重新扫描。");
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        }

        public void Dispose()
        {
            if (db != IntPtr.Zero)
            {
                sqlite3_close(db);
                db = IntPtr.Zero;
            }
        }
    }
}
