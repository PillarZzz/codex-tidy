using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexTidy
{
    internal enum Kind
    {
        Session,
        Work,
        Cache,
        Log,
        Runtime,
        State
    }

    internal enum Advice
    {
        Clean,
        Review,
        Keep
    }

    internal enum Origin
    {
        Home,
        Projects,
        Desktop,
        DesktopLogs,
        Installed
    }

    internal sealed class Source
    {
        public string Name, Path;
        public Origin Type;
        public bool Enabled = true;
        public Source(string name, string path, Origin type)
        {
            Name = name;
            Path = Paths.Full(path);
            Type = type;
        }
    }

    internal static class Labels
    {
        public static readonly string[] Groups =
        {
            "会话记录",
            "任务与产物",
            "缓存与临时文件",
            "运行日志",
            "扩展与运行环境",
            "配置与其他"
        };
        public static readonly string[] Colors =
        {
            "ChartSession",
            "ChartWork",
            "ChartCache",
            "ChartLog",
            "ChartRuntime",
            "ChartState"
        };
        public static string Group(Kind k)
        {
            return Groups[(int)k];
        }

        public static string Size(long bytes)
        {
            double n = bytes;
            string[] units =
            {
                "B",
                "KiB",
                "MiB",
                "GiB",
                "TiB"
            };
            int i = 0;
            while (n >= 1024 && i < units.Length - 1)
            {
                n /= 1024;
                i++;
            }

            return n.ToString(i == 0 ? "0" : n < 10 ? "0.##" : "0.#", CultureInfo.CurrentCulture) + " " + units[i];
        }

        public static string Count(int n)
        {
            return n.ToString("N0");
        }

        public static string When(DateTime utc)
        {
            return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }

        public static int Days(DateTime utc)
        {
            return Math.Max(0, (int)(DateTime.UtcNow - utc).TotalDays);
        }
    }

    internal sealed class Entry
    {
        public Source Source;
        public string Relative, Path, Name, Title, SessionId, Project, Reason, Identity;
        public long Size;
        public DateTime Modified, Created, Activity;
        public Kind Kind;
        public Advice Advice;
        public bool DirectCleanable, IsFoldedDirectory, UsesColdThreshold;
        public int FoldedFileCount;
        public bool Movable, Starred, Archived, Pinned, PhysicalArchive, IndexedActivity;
        public string Display
        {
            get
            {
                return String.IsNullOrWhiteSpace(Title) ? Name : Title;
            }
        }

        public string Status
        {
            get
            {
                return Starred ? "已标记保留" : Advice == Advice.Clean ? "建议清理" : Advice == Advice.Review ? "建议复核" : "建议保留";
            }
        }

        public string RelativeFolder
        {
            get { return System.IO.Path.GetDirectoryName(Relative) ?? ""; }
        }

        public bool InFolder(string folder)
        {
            return Paths.Within(Path, folder) || (IsFoldedDirectory && Paths.Comparer.Equals(Path, folder));
        }

        public string ChildFolder(string parent)
        {
            if (!Paths.Within(Path, parent))
                return null;
            int end = Path.IndexOf('\\', parent.TrimEnd('\\').Length + 1);
            return end < 0 ? (IsFoldedDirectory ? Path : null) : Path.Substring(0, end);
        }

        public string TopFolder
        {
            get { return ChildFolder(Source.Path) ?? Source.Path; }
        }

        public string Folder
        {
            get { return TopFolder; }
        }

        public bool Matches(string query)
        {
            return Has(Path, query) || Has(Title, query) || Has(Project, query) || Has(SessionId, query) || Has(Labels.Group(Kind), query);
        }

        private static bool Has(string s, string q)
        {
            return s != null && s.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    internal sealed class ProjectGroup
    {
        public string ProjectPath, DisplayName;
        public int SessionCount, ArchivableCount;
        public long TotalSize;
        public bool DirectoryMissing;

        public static string Key(string path)
        {
            if (String.IsNullOrWhiteSpace(path))
                return "";
            string key = path.Trim().Replace('/', '\\');
            string trimmed = key.TrimEnd('\\');
            return trimmed.Length == 0 || (trimmed.Length == 2 && trimmed[1] == ':') ? trimmed + "\\" : trimmed;
        }

        public static List<ProjectGroup> Collect(IEnumerable<Entry> files)
        {
            return files.Where(e => e.Kind == Kind.Session).GroupBy(e => Key(e.Project), Paths.Comparer)
                .Select(g =>
                {
                    string name = g.Key.Substring(g.Key.LastIndexOf('\\') + 1);
                    return new ProjectGroup {
                        ProjectPath = g.Key, DisplayName = g.Key == "" ? "未关联项目目录" : name == "" ? g.Key : name,
                        SessionCount = g.Count(), TotalSize = g.Sum(e => e.Size),
                        ArchivableCount = g.Count(e => !e.Archived && CodexClient.Eligible(e)),
                        DirectoryMissing = g.Key != "" && !Directory.Exists(g.Key)
                    };
                }).OrderByDescending(g => g.TotalSize).ThenBy(g => g.ProjectPath, Paths.Comparer).ToList();
        }
    }

    internal sealed class ScanResult
    {
        public readonly List<Entry> Files = new List<Entry>();
        public readonly List<string> Notices = new List<string>();
        public int SkippedLinks, Unreadable, VisitedSources;
        public DateTime Finished;
    }

    internal sealed class Preferences
    {
        public string Theme { get; set; }
        public bool ShowInspector { get; set; }
        public string Sort { get; set; }
        public double WindowWidth { get; set; }
        public double WindowHeight { get; set; }
        public bool WindowMaximized { get; set; }

        internal static readonly string[] SortOptions = { "占用从大到小", "最近活动优先", "最久未动优先", "名称顺序", "占用从小到大", "名称逆序", "类别顺序", "类别逆序", "状态顺序", "状态逆序" };
        internal const double DefaultWidth = 1190, DefaultHeight = 830;
        public int ColdDays { get; set; }
        public List<string> Keep { get; set; }
        public List<string> Disabled { get; set; }
        public List<string> VaultRoots { get; set; }
        public List<string> ExtraProjects { get; set; }

        public Preferences()
        {
            Theme = "System";
            ShowInspector = true;
            Sort = SortOptions[0];
            WindowWidth = DefaultWidth;
            WindowHeight = DefaultHeight;
            WindowMaximized = false;
            ColdDays = 90;
            Keep = new List<string>();
            Disabled = new List<string>();
            VaultRoots = new List<string>();
            ExtraProjects = new List<string>();
        }
    }

    internal sealed class Store
    {
        public readonly string DirectoryPath;
        public readonly Preferences Settings;
        public readonly HashSet<string> Kept;
        public Store(string dir)
        {
            DirectoryPath = Paths.Full(dir);
            string file = System.IO.Path.Combine(dir, "settings.json");
            Settings = File.Exists(file) ? ReadSettings(file) : new Preferences();
            if (Settings == null || Settings.Keep == null || Settings.Disabled == null || Settings.VaultRoots == null)
                throw new InvalidDataException("设置文件不完整，请检查 " + file);
            if (Settings.ExtraProjects == null)
                Settings.ExtraProjects = new List<string>();
            if (Settings.ColdDays < 7 || Settings.ColdDays > 730)
                Settings.ColdDays = 90;
            if (Settings.Theme != "Light" && Settings.Theme != "Dark" && Settings.Theme != "System")
                Settings.Theme = "System";
            if (!Preferences.SortOptions.Contains(Settings.Sort))
                Settings.Sort = Preferences.SortOptions[0];
            if (!(Settings.WindowWidth >= 900 && Settings.WindowWidth <= 32768))
                Settings.WindowWidth = Preferences.DefaultWidth;
            if (!(Settings.WindowHeight >= 610 && Settings.WindowHeight <= 32768))
                Settings.WindowHeight = Preferences.DefaultHeight;
            Kept = new HashSet<string>(Settings.Keep, StringComparer.OrdinalIgnoreCase);
        }

        private static Preferences ReadSettings(string file)
        {
            // Treat explicit nulls on optional display preferences like omitted legacy fields.
            var fields = Json.Read<Dictionary<string, object>>(file);
            if (fields == null)
                return null;
            foreach (string key in new[] { "Theme", "ShowInspector", "Sort", "WindowWidth", "WindowHeight", "WindowMaximized" })
            {
                object value;
                if (fields.TryGetValue(key, out value) && value == null)
                    fields.Remove(key);
            }
            return new JavaScriptSerializer().ConvertToType<Preferences>(fields);
        }

        public void Save()
        {
            Directory.CreateDirectory(DirectoryPath);
            Settings.Keep = Kept.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            string dest = System.IO.Path.Combine(DirectoryPath, "settings.json");
            string tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Json.WriteNew(tmp, Settings);
                if (File.Exists(dest))
                    File.Replace(tmp, dest, null);
                else
                    File.Move(tmp, dest);
            }
            finally
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
        }
    }

    internal static class Json
    {
        internal static T Read<T>(string file)
        {
            return new JavaScriptSerializer().Deserialize<T>(File.ReadAllText(file, Encoding.UTF8));
        }

        internal static void WriteNew(string file, object value)
        {
            byte[] data = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(value));
            using (var s = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                s.Write(data, 0, data.Length);
                s.Flush(true);
            }
        }
    }

    internal static class Paths
    {
        public const string Bin = ".codex-tidy-bin";
        public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
        public static string Full(string path)
        {
            string full = System.IO.Path.GetFullPath(path);
            if (full.Length <= System.IO.Path.GetPathRoot(full).Length)
                return full;
            return full.TrimEnd('\\', '/');
        }

        public static bool Within(string path, string root)
        {
            return path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        public static void CheckChain(string path)
        {
            for (string p = path; p != null; p = System.IO.Path.GetDirectoryName(p))
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("路径包含链接或挂载点，已跳过。");
            }
        }

        public static string Original(string root, string relative)
        {
            if (String.IsNullOrWhiteSpace(relative) || System.IO.Path.IsPathRooted(relative) || relative.Split('\\', '/').Any(x => x == "" || x == "." || x == ".." || Comparer.Equals(x, Bin) || x.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || x.EndsWith(".") || x.EndsWith(" ")))
                throw new InvalidDataException("原路径无效。");
            string path = Full(System.IO.Path.Combine(root, relative));
            if (!Within(path, root))
                throw new InvalidDataException("文件超出扫描范围。");
            return path;
        }
    }
}
