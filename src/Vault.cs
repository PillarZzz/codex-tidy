using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CodexTidy
{
    internal sealed class Manifest
    {
        public int Version { get; set; }
        public string Relative { get; set; }
        public string Identity { get; set; }
        public long Size { get; set; }
        public long ModifiedTicks { get; set; }
        public long StoredTicks { get; set; }
        public string Title { get; set; }
    }

    internal sealed class StoredItem
    {
        public string Root, Key;
        public Manifest Meta;
        public string Original
        {
            get
            {
                return Paths.Original(Root, Meta.Relative);
            }
        }

        public string Display
        {
            get
            {
                return String.IsNullOrWhiteSpace(Meta.Title) ? Path.GetFileName(Original) : Meta.Title;
            }
        }

        public string Folder
        {
            get
            {
                return Path.Combine(Root, Paths.Bin, Key);
            }
        }
    }

    internal sealed class DirectoryLease : IDisposable
    {
        private readonly List<NativeFile> handles = new List<NativeFile>();
        public DirectoryLease(string folder, string root)
        {
            if (!Paths.Comparer.Equals(folder, root) && !Paths.Within(folder, root))
                throw new IOException("目录超出扫描范围。");
            Paths.CheckChain(root);
            var chain = new Stack<string>();
            for (string p = folder; p != null; p = Path.GetDirectoryName(p))
            {
                chain.Push(p);
                if (Paths.Comparer.Equals(p, root))
                    break;
            }

            try
            {
                while (chain.Count > 0)
                    handles.Add(new NativeFile(chain.Pop(), false, true));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            for (int i = handles.Count - 1; i >= 0; i--)
                handles[i].Dispose();
        }
    }

    internal sealed class Vault
    {
        private readonly Store store;
        private const string Signature = "Codex Tidy vault / 1";
        public Vault(Store store)
        {
            this.store = store;
        }

        private static string BinPath(string root, bool create)
        {
            string bin = Path.Combine(root, Paths.Bin);
            Paths.CheckChain(root);
            if (!Directory.Exists(bin))
            {
                if (!create)
                    throw new DirectoryNotFoundException(bin);
                Directory.CreateDirectory(bin);
                using (new DirectoryLease(bin, root))
                {
                    using (var f = new StreamWriter(new FileStream(Path.Combine(bin, ".owner"), FileMode.CreateNew, FileAccess.Write)))
                        f.Write(Signature);
                    using (var f = new StreamWriter(new FileStream(Path.Combine(bin, ".gitignore"), FileMode.CreateNew, FileAccess.Write)))
                        f.WriteLine("*");
                    File.SetAttributes(bin, File.GetAttributes(bin) | FileAttributes.Hidden);
                }
            }

            Paths.CheckChain(bin);
            string marker = Path.Combine(bin, ".owner");
            Paths.CheckChain(marker);
            if (new FileInfo(marker).Length > 100 || File.ReadAllText(marker) != Signature)
                throw new InvalidDataException("暂存目录标记不匹配，请检查 " + bin);
            return bin;
        }

        public List<StoredItem> List(IEnumerable<Source> sources, List<string> notices)
        {
            var rows = new List<StoredItem>();
            var seen = new HashSet<string>();
            foreach (string root in sources.Select(s => s.Path).Concat(store.Settings.VaultRoots).Distinct(Paths.Comparer))
            {
                if (!Directory.Exists(Path.Combine(root, Paths.Bin)))
                    continue;
                try
                {
                    string bin = BinPath(root, false);
                    using (var dir = new NativeFile(bin, false))
                        if (!seen.Add(dir.Id))
                            continue;
                    foreach (string folder in Directory.EnumerateDirectories(bin))
                    {
                        Guid guid;
                        string key = Path.GetFileName(folder);
                        if (!Guid.TryParseExact(key, "N", out guid))
                            continue;
                        try
                        {
                            Paths.CheckChain(folder);
                            if (!File.Exists(Path.Combine(folder, "content")))
                                continue; // No moved file, including interrupted preparation.
                            rows.Add(Read(root, key));
                        }
                        catch (Exception ex)
                        {
                            notices.Add("暂存记录需要检查：" + folder + " · " + ex.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    notices.Add("暂存箱：" + ex.Message);
                }
            }

            return rows.OrderByDescending(r => r.Meta.StoredTicks).ToList();
        }

        private static StoredItem Read(string root, string key)
        {
            Guid guid;
            if (!Guid.TryParseExact(key, "N", out guid))
                throw new InvalidDataException("无效暂存记录。");
            string folder = Path.Combine(root, Paths.Bin, key), file = Path.Combine(folder, "item.json");
            Paths.CheckChain(file);
            Paths.CheckChain(Path.Combine(folder, "content"));
            if (new FileInfo(file).Length > 128 * 1024)
                throw new InvalidDataException("暂存清单无效。");
            Manifest m = Json.Read<Manifest>(file);
            if (m == null || m.Version != 1 || m.Identity == null || m.Size < 0 || m.ModifiedTicks <= 0 || m.StoredTicks <= 0 || m.ModifiedTicks > DateTime.MaxValue.Ticks || m.StoredTicks > DateTime.MaxValue.Ticks)
                throw new InvalidDataException("暂存清单无效。");
            Paths.Original(root, m.Relative);
            // A forged or outdated manifest cannot authorize deleting a different payload.
            using (var payload = new NativeFile(Path.Combine(folder, "content"), false))
                payload.Verify(m.Identity, m.Size, new DateTime(m.ModifiedTicks, DateTimeKind.Utc));
            return new StoredItem
            {
                Root = root,
                Key = key,
                Meta = m
            };
        }

        private string CheckedSource(Entry e)
        {
            if (e.Identity == null || e.Starred || store.Kept.Contains(e.Path))
                throw new IOException("此项已保留或受保护。");
            string source = Paths.Original(e.Source.Path, e.Relative);
            if (!Paths.Comparer.Equals(source, e.Path))
                throw new IOException("原路径不匹配。");
            Paths.CheckChain(source);
            return source;
        }

        private static void CheckDesktop(Entry e)
        {
            if (e.Source.Type == Origin.Desktop && e.Kind == Kind.Cache && Policy.IsCodexDesktopRunning())
                throw new IOException("Codex 桌面端正在运行，关闭后可清理此缓存。");
        }

        public void DeleteDirect(Entry e)
        {
            if (!e.DirectCleanable || (e.Kind != Kind.Cache && e.Kind != Kind.Log))
                throw new IOException("只有可重建缓存和可清理日志允许直接清理。");
            string source = CheckedSource(e);
            using (new DirectoryLease(Path.GetDirectoryName(source), e.Source.Path))
            using (var live = new NativeFile(source, true))
            {
                live.Verify(e.Identity, e.Size, e.Modified);
                CheckDesktop(e);
                live.Delete();
            }
        }

        public StoredItem Move(Entry e, Sessions currentSessions)
        {
            if (!e.Movable)
                throw new IOException("此项受保护。");
            string source = CheckedSource(e);
            if (e.Kind == Kind.Session)
            {
                if (currentSessions == null || currentSessions.ArchiveStateUnavailable)
                    throw new IOException("无法核实会话状态。");
                var s = currentSessions.Find(e.SessionId);
                if (!e.PhysicalArchive || !e.Archived || e.Pinned || s.Pinned || s.Archived != true || Policy.WriterMarker(e))
                    throw new IOException("会话状态已改变，请重新扫描。");
            }

            if (!store.Settings.VaultRoots.Contains(e.Source.Path, Paths.Comparer))
            {
                store.Settings.VaultRoots.Add(e.Source.Path);
                try
                {
                    store.Save();
                }
                catch
                {
                    store.Settings.VaultRoots.Remove(e.Source.Path);
                    throw;
                }
            }

            using (new DirectoryLease(Path.GetDirectoryName(source), e.Source.Path))
            using (var live = new NativeFile(source, true))
            {
                live.Verify(e.Identity, e.Size, e.Modified);
                CheckDesktop(e);
                string bin = BinPath(e.Source.Path, true);
                using (new DirectoryLease(bin, e.Source.Path))
                {
                    string folder = Path.Combine(bin, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(folder);
                    try
                    {
                        using (new DirectoryLease(folder, e.Source.Path))
                        {
                            var m = new Manifest
                            {
                                Version = 1,
                                Relative = e.Relative,
                                Identity = live.Id,
                                Size = e.Size,
                                ModifiedTicks = e.Modified.Ticks,
                                StoredTicks = DateTime.UtcNow.Ticks,
                                Title = e.Title
                            };
                            Json.WriteNew(Path.Combine(folder, "item.json"), m);
                            live.Rename(Path.Combine(folder, "content"));
                            return new StoredItem { Root = e.Source.Path, Key = Path.GetFileName(folder), Meta = m };
                        }
                    }
                    catch
                    {
                        if (!File.Exists(Path.Combine(folder, "content")))
                            RemoveEmptyRecord(folder);
                        throw;
                    }
                }
            }
        }

        public void Finish(StoredItem selected, bool purge)
        {
            string bin = BinPath(selected.Root, false);
            using (new DirectoryLease(bin, selected.Root))
            {
                var item = Read(selected.Root, selected.Key);
                if (selected.Meta.Identity != item.Meta.Identity || selected.Meta.Relative != item.Meta.Relative)
                    throw new IOException("暂存清单已改变，请刷新列表。");
                using (new DirectoryLease(item.Folder, item.Root))
                using (var payload = new NativeFile(Path.Combine(item.Folder, "content"), true))
                {
                    payload.Verify(item.Meta.Identity, item.Meta.Size, new DateTime(item.Meta.ModifiedTicks, DateTimeKind.Utc));
                    if (purge)
                        payload.Delete();
                    else
                    {
                        string dest = item.Original;
                        if (File.Exists(dest) || Directory.Exists(dest))
                            throw new IOException("原位置已有同名文件，请先将其另存或移开。");
                        string parent = Path.GetDirectoryName(dest);
                        CreateParents(item.Root, parent);
                        using (new DirectoryLease(parent, item.Root))
                            payload.Rename(dest);
                    }
                }

                RemoveEmptyRecord(item.Folder);
            }
        }

        private static void CreateParents(string root, string path)
        {
            if (Directory.Exists(path))
            {
                Paths.CheckChain(path);
                return;
            }

            if (!Paths.Within(path, root))
                throw new IOException("原目录不可用。");
            string parent = Path.GetDirectoryName(path);
            CreateParents(root, parent);
            using (new DirectoryLease(parent, root))
                Directory.CreateDirectory(path);
        }

        private static void RemoveEmptyRecord(string folder)
        {
            // Payload state is authoritative. A locked journal can be left after a completed move.
            try
            {
                if (File.Exists(Path.Combine(folder, "content")))
                    return;
                File.Delete(Path.Combine(folder, "item.json"));
                Directory.Delete(folder, false);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
