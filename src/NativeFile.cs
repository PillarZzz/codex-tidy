using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexTidy
{
    // Handle-based operations keep a changed path from redirecting a pending move/delete.
    internal sealed class NativeFile : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Info
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int type, IntPtr data, uint size);
        private readonly SafeFileHandle handle;
        public readonly string Id;
        public readonly long Length;
        public readonly DateTime Modified;
        public readonly uint Links;
        public readonly bool IsDirectory;
        private static string NativePath(string path)
        {
            return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
        }

        // Validate the very handle supplying the bytes, even when another writer can rename the path.
        public static FileStream OpenPreview(string path, string root, string identity = null, long? size = null, DateTime? modified = null)
        {
            path = Paths.Full(path);
            if (Policy.IsSensitive(path))
                throw new IOException("受保护的凭据、配置或数据库，不提供内容预览。");
            using (new DirectoryLease(Path.GetDirectoryName(path), root))
            {
                var share = FileShare.ReadWrite | FileShare.Delete;
                var handle = CreateFile(NativePath(path), 0x80000000, (uint)share, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
                try
                {
                    Info info;
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info))
                        throw Error(Marshal.GetLastWin32Error());
                    if ((info.Attributes & 0x410) != 0 || info.Links != 1 ||
                        (identity != null && identity != FileId(info)) ||
                        (size.HasValue && size != FileLength(info)) || (modified.HasValue && modified != WriteTime(info)))
                        throw new IOException("文件已变化或包含链接，请重新扫描。");
                    return new FileStream(handle, FileAccess.Read);
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }
        }

        private static string FileId(Info info)
        {
            return info.Volume.ToString("X8") + "-" + info.IndexHigh.ToString("X8") + info.IndexLow.ToString("X8");
        }

        private static long FileLength(Info info)
        {
            return ((long)info.SizeHigh << 32) | info.SizeLow;
        }

        private static DateTime WriteTime(Info info)
        {
            return DateTime.FromFileTimeUtc(((long)(uint)info.Written.dwHighDateTime << 32) | (uint)info.Written.dwLowDateTime);
        }

        public NativeFile(string path, bool edit, bool anchorDirectory = false)
        {
            handle = CreateFile(NativePath(path), edit ? 0x10080u : 0x80u, edit ? 0u : anchorDirectory ? 3u : 7u, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException(Error(error).Message + " (" + path + ")");
            }

            try
            {
                Info info;
                if (!GetFileInformationByHandle(handle, out info))
                    throw Error(Marshal.GetLastWin32Error());
                if ((info.Attributes & 0x400) != 0)
                    throw new IOException("这是链接或挂载点，已跳过。");
                IsDirectory = (info.Attributes & 0x10) != 0;
                if (anchorDirectory && !IsDirectory)
                    throw new IOException("父目录已经改变。");
                if (edit && IsDirectory)
                    throw new IOException("只能整理扫描到的普通文件。");
                Id = FileId(info);
                Links = info.Links;
                Length = FileLength(info);
                Modified = WriteTime(info);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static IOException Error(int code)
        {
            return new IOException(code == 32 || code == 33 ? "文件正被其他程序占用，请稍后重试。" : new Win32Exception(code).Message);
        }

        public void Verify(string id, long size, DateTime modified)
        {
            if (Id != id || Length != size || Modified != modified || Links != 1 || IsDirectory)
                throw new IOException("文件已变化或具有多个硬链接，请重新扫描后核对。");
        }

        public void Rename(string absoluteDestination)
        {
            byte[] name = Encoding.Unicode.GetBytes(absoluteDestination);
            int lengthOffset = IntPtr.Size * 2, nameOffset = lengthOffset + 4;
            int bytes = Math.Max(nameOffset + name.Length + 2, IntPtr.Size * 3);
            IntPtr buffer = Marshal.AllocHGlobal(bytes);
            try
            {
                Marshal.Copy(new byte[bytes], 0, buffer, bytes); // ReplaceIfExists = false, RootDirectory = NULL
                Marshal.WriteInt32(buffer, lengthOffset, name.Length);
                Marshal.Copy(name, 0, IntPtr.Add(buffer, nameOffset), name.Length);
                if (!SetFileInformationByHandle(handle, 3, buffer, (uint)bytes))
                    throw Error(Marshal.GetLastWin32Error());
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        public void Delete()
        {
            IntPtr flag = Marshal.AllocHGlobal(1);
            try
            {
                Marshal.WriteByte(flag, 1);
                if (!SetFileInformationByHandle(handle, 4, flag, 1))
                    throw Error(Marshal.GetLastWin32Error());
            }
            finally
            {
                Marshal.FreeHGlobal(flag);
            }
        }

        public void Dispose()
        {
            handle.Dispose();
        }
    }
}
