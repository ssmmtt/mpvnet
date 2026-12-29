
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace mpvnet.Remote.Clients
{
    public sealed class SmbRemoteClient : IRemoteFileClient
    {
        const int RESOURCETYPE_DISK = 0x00000001;
        const int RESOURCETYPE_ANY = 0x00000000;
        const int ERROR_SUCCESS = 0;
        const int ERROR_FILE_NOT_FOUND = 2;
        const int ERROR_PATH_NOT_FOUND = 3;
        const int ERROR_NO_MORE_FILES = 18;
        const int ERROR_ALREADY_ASSIGNED = 85;
        const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;
        const uint STYPE_DISKTREE = 0;
        const uint STYPE_SPECIAL = 0x80000000;
        const uint MAX_PREFERRED_LENGTH = 0xFFFFFFFF;

        const uint FILE_LIST_DIRECTORY = 0x00000001;
        const uint FILE_READ_ATTRIBUTES = 0x00000080;
        const uint FILE_SHARE_ALL = 0x00000007;
        const uint OPEN_EXISTING = 3;
        const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        const int FileIdBothDirectoryInfo = 10;
        const int FileIdBothDirectoryRestartInfo = 11;
        const long MaxValidFileTime = 2650467743999999999L;
        static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct NETRESOURCE
        {
            public int dwScope;
            public int dwType;
            public int dwDisplayType;
            public int dwUsage;
            public string lpLocalName;
            public string lpRemoteName;
            public string lpComment;
            public string lpProvider;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHARE_INFO_1
        {
            public string shi1_netname;
            public uint shi1_type;
            public string shi1_remark;
        }

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetAddConnection2W(ref NETRESOURCE lpNetResource, string lpPassword, string lpUsername, int dwFlags);

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        static extern int NetShareEnum(
            string servername,
            int level,
            out IntPtr bufptr,
            uint prefmaxlen,
            out int entriesread,
            out int totalentries,
            ref int resume_handle);

        [DllImport("netapi32.dll")]
        static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(
            IntPtr hFile,
            int fileInformationClass,
            IntPtr lpFileInformation,
            uint dwBufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        readonly string _host;
        readonly string _shareName;

        public RemoteSource Source { get; }

        public SmbRemoteClient(RemoteSource source)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));
            _host = NormalizeHost(source.Host);
            _shareName = (source.ShareName ?? "").Trim().Trim('\\', '/');
        }

        static string NormalizeHost(string raw)
        {
            string h = (raw ?? "").Trim();
            if (h.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
                h = h.Substring(6);

            h = h.TrimStart('\\', '/');
            int slash = h.IndexOfAny(new[] { '\\', '/' });
            if (slash > 0)
                h = h.Substring(0, slash);

            return h;
        }

        public string NormalizePath(string path) => RemoteSource.NormalizeUnixPath(path);

        public string GetParentPath(string path) => RemoteSource.GetUnixParentPath(path);

        public string TryGetDirectPlayPath(string path) => MapVirtualToUnc(path);

        public void PrepareDirectPlay(string path)
        {
            if (string.IsNullOrEmpty(_host))
                return;

            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(_shareName) && norm == "/")
                return;

            EnsureAuthenticated(GetShareRootUnc(norm), false);
        }

        public string MapVirtualToUnc(string virtualPath)
        {
            if (string.IsNullOrEmpty(_host))
                return null;

            string norm = NormalizePath(virtualPath);
            string trimmed = norm.Trim('/');

            if (!string.IsNullOrEmpty(_shareName))
            {
                string shareRoot = $@"\\{_host}\{_shareName}";
                return string.IsNullOrEmpty(trimmed)
                    ? shareRoot
                    : shareRoot + @"\" + trimmed.Replace('/', '\\');
            }

            if (string.IsNullOrEmpty(trimmed))
                return null;

            return $@"\\{_host}\" + trimmed.Replace('/', '\\');
        }

        string GetShareRootUnc(string virtualPath)
        {
            if (!string.IsNullOrEmpty(_shareName))
                return $@"\\{_host}\{_shareName}";

            string trimmed = NormalizePath(virtualPath).Trim('/');
            if (string.IsNullOrEmpty(trimmed))
                return $@"\\{_host}\IPC$";

            int slash = trimmed.IndexOf('/');
            string share = slash >= 0 ? trimmed.Substring(0, slash) : trimmed;
            return $@"\\{_host}\{share}";
        }

        void EnsureAuthenticated(string targetResource, bool isIpc)
        {
            if (string.IsNullOrEmpty(_host))
                throw new InvalidOperationException("SMB host is empty.");

            if (string.IsNullOrWhiteSpace(Source.Username))
                return;

            string fullUser = string.IsNullOrWhiteSpace(Source.Domain)
                ? Source.Username.Trim()
                : Source.Domain.Trim() + @"\" + Source.Username.Trim();

            var nr = new NETRESOURCE
            {
                dwType = isIpc ? RESOURCETYPE_ANY : RESOURCETYPE_DISK,
                lpRemoteName = targetResource
            };

            int rc = WNetAddConnection2W(ref nr, Source.Password ?? "", fullUser, 0);
            if (rc == ERROR_SUCCESS || rc == ERROR_ALREADY_ASSIGNED)
                return;

            if (rc == ERROR_SESSION_CREDENTIAL_CONFLICT)
                return;

            throw new Win32Exception(rc, $"SMB authentication failed for {targetResource} (Win32 error {rc}): {new Win32Exception(rc).Message}");
        }

        public Task TestConnectionAsync(CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(_host))
                    throw new InvalidOperationException("SMB host is required.");

                string startPath = string.IsNullOrWhiteSpace(Source.BasePath) ? "/" : NormalizePath(Source.BasePath);
                if (string.IsNullOrEmpty(_shareName) && startPath == "/")
                {
                    EnsureAuthenticated($@"\\{_host}\IPC$", true);
                    ListSharesInternal();
                }
                else
                {
                    EnsureAuthenticated(GetShareRootUnc(startPath), false);
                    string unc = MapVirtualToUnc(startPath);
                    if (string.IsNullOrEmpty(unc) || !Directory.Exists(unc))
                        throw new DirectoryNotFoundException($"SMB directory not found: {unc}");
                }
            }, ct);
        }

        public Task<IReadOnlyList<RemoteFileItem>> ListDirectoryAsync(string path, CancellationToken ct)
            => ListDirectoryAsync(path, forceRefresh: false, ct);

        public Task<IReadOnlyList<RemoteFileItem>> ListDirectoryAsync(string path, bool forceRefresh, CancellationToken ct)
        {
            return Task.Run<IReadOnlyList<RemoteFileItem>>(() =>
            {
                ct.ThrowIfCancellationRequested();
                string norm = NormalizePath(path);

                if (string.IsNullOrEmpty(_shareName) && norm == "/")
                {
                    EnsureAuthenticated($@"\\{_host}\IPC$", true);
                    return ListSharesInternal();
                }

                string unc = MapVirtualToUnc(norm);
                EnsureAuthenticated(GetShareRootUnc(norm), false);

                if (string.IsNullOrEmpty(unc))
                    throw new DirectoryNotFoundException($"Directory not accessible: {unc}");

                List<RemoteFileItem> result = TryListDirectoryNative(unc, norm, ct);
                if (result == null)
                    result = ListDirectoryManaged(unc, norm, ct);

                FilterStaleGhostEntries(unc, result, forceRefresh, ct);
                return result;
            }, ct);
        }

        static string ToExtendedUnc(string unc)
        {
            if (string.IsNullOrEmpty(unc))
                return unc;

            if (unc.StartsWith(@"\\?\", StringComparison.Ordinal))
                return unc;

            if (unc.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\\?\UNC\" + unc.Substring(2);

            return unc;
        }

        static List<RemoteFileItem> TryListDirectoryNative(string unc, string normPath, CancellationToken ct)
        {
            string extUnc = ToExtendedUnc(unc);
            IntPtr hDir = CreateFileW(
                extUnc,
                FILE_LIST_DIRECTORY,
                FILE_SHARE_ALL,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_NO_BUFFERING,
                IntPtr.Zero);

            if (hDir == INVALID_HANDLE_VALUE)
            {
                int openErr = Marshal.GetLastWin32Error();
                if (openErr == ERROR_FILE_NOT_FOUND || openErr == ERROR_PATH_NOT_FOUND)
                    throw new DirectoryNotFoundException($"Directory not accessible: {unc}");

                return null;
            }

            const int bufSize = 65536;
            IntPtr buffer = Marshal.AllocHGlobal(bufSize);
            try
            {
                var items = new List<RemoteFileItem>();
                bool first = true;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int infoClass = first ? FileIdBothDirectoryRestartInfo : FileIdBothDirectoryInfo;
                    bool ok = GetFileInformationByHandleEx(hDir, infoClass, buffer, (uint)bufSize);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == ERROR_NO_MORE_FILES)
                            break;

                        // If the first call failed with an unsupported error, fall back to managed enumeration.
                        if (first)
                            return null;

                        break;
                    }

                    first = false;
                    int offset = 0;

                    while (offset >= 0 && offset + 104 <= bufSize)
                    {
                        ct.ThrowIfCancellationRequested();

                        int nextOffset = Marshal.ReadInt32(buffer, offset);
                        long lastWriteTime = Marshal.ReadInt64(buffer, offset + 24);
                        long endOfFile = Marshal.ReadInt64(buffer, offset + 40);
                        uint attrs = (uint)Marshal.ReadInt32(buffer, offset + 56);
                        int nameLengthBytes = Marshal.ReadInt32(buffer, offset + 60);

                        if (nameLengthBytes > 0 && offset + 104 + nameLengthBytes <= bufSize)
                        {
                            string name = Marshal.PtrToStringUni(IntPtr.Add(buffer, offset + 104), nameLengthBytes / 2);
                            if (!string.IsNullOrEmpty(name) && name != "." && name != "..")
                            {
                                bool isDir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                                DateTime? mod = null;
                                if (lastWriteTime > 0 && lastWriteTime <= MaxValidFileTime)
                                {
                                    try { mod = DateTime.FromFileTimeUtc(lastWriteTime); }
                                    catch { }
                                }

                                items.Add(new RemoteFileItem
                                {
                                    Name = name,
                                    FullPath = RemoteSource.CombineUnixPath(normPath, name),
                                    IsDirectory = isDir,
                                    Size = isDir ? -1 : endOfFile,
                                    ModifiedTime = mod
                                });
                            }
                        }

                        if (nextOffset <= 0)
                            break;

                        offset += nextOffset;
                    }
                }

                return items;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
                CloseHandle(hDir);
            }
        }

        static List<RemoteFileItem> ListDirectoryManaged(string unc, string normPath, CancellationToken ct)
        {
            if (!Directory.Exists(unc))
                throw new DirectoryNotFoundException($"Directory not accessible: {unc}");

            var result = new List<RemoteFileItem>();
            var dirInfo = new DirectoryInfo(unc);

            foreach (FileSystemInfo entry in dirInfo.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();

                bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                long size = -1;
                if (!isDir && entry is FileInfo fi)
                {
                    try { size = fi.Length; }
                    catch { size = -1; }
                }

                DateTime? mod = null;
                try { mod = entry.LastWriteTimeUtc; }
                catch { }

                result.Add(new RemoteFileItem
                {
                    Name = entry.Name,
                    FullPath = RemoteSource.CombineUnixPath(normPath, entry.Name),
                    IsDirectory = isDir,
                    Size = size,
                    ModifiedTime = mod
                });
            }

            return result;
        }

        static void FilterStaleGhostEntries(string uncDir, List<RemoteFileItem> items, bool forceRefresh, CancellationToken ct)
        {
            if (items == null || items.Count == 0)
                return;

            int maxCheck = forceRefresh ? 512 : 128;
            if (!forceRefresh && items.Count > maxCheck)
                return;

            // Prioritize directories first so externally deleted folders are always validated first.
            var candidates = items
                .OrderByDescending(i => i.IsDirectory)
                .Take(maxCheck)
                .ToList();

            string extBase = ToExtendedUnc(uncDir).TrimEnd('\\');
            var staleSet = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var sw = Stopwatch.StartNew();
            const long maxBudgetMs = 2500;

            try
            {
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount),
                    CancellationToken = ct
                };

                Parallel.ForEach(candidates, options, (item, loopState) =>
                {
                    if (sw.ElapsedMilliseconds > maxBudgetMs)
                    {
                        loopState.Stop();
                        return;
                    }

                    string childExt = extBase + @"\" + item.Name;
                    IntPtr h = CreateFileW(
                        childExt,
                        FILE_READ_ATTRIBUTES,
                        FILE_SHARE_ALL,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                        IntPtr.Zero);

                    if (h != INVALID_HANDLE_VALUE)
                    {
                        CloseHandle(h);
                        return;
                    }

                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
                        staleSet[item.FullPath] = 1;
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return;
            }

            if (staleSet.Count > 0)
                items.RemoveAll(i => staleSet.ContainsKey(i.FullPath));
        }

        List<RemoteFileItem> ListSharesInternal()
        {
            IntPtr bufPtr = IntPtr.Zero;
            int entriesRead;
            int totalEntries;
            int resumeHandle = 0;

            int rc = NetShareEnum(@"\\" + _host, 1, out bufPtr, MAX_PREFERRED_LENGTH, out entriesRead, out totalEntries, ref resumeHandle);
            if (rc != ERROR_SUCCESS)
                throw new Win32Exception(rc, $"Failed to enumerate SMB shares on \\\\{_host} (Win32 error {rc}): {new Win32Exception(rc).Message}");

            var shares = new List<RemoteFileItem>();
            try
            {
                int structSize = Marshal.SizeOf(typeof(SHARE_INFO_1));
                for (int i = 0; i < entriesRead; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(bufPtr, i * structSize);
                    SHARE_INFO_1 info = Marshal.PtrToStructure<SHARE_INFO_1>(itemPtr);
                    if (string.IsNullOrEmpty(info.shi1_netname))
                        continue;

                    bool isSpecial = (info.shi1_type & STYPE_SPECIAL) != 0 || info.shi1_netname.EndsWith("$", StringComparison.Ordinal);
                    bool isDisk = (info.shi1_type & 0x0FFFFFFF) == STYPE_DISKTREE;
                    if (!isDisk || isSpecial)
                        continue;

                    shares.Add(new RemoteFileItem
                    {
                        Name = info.shi1_netname,
                        FullPath = "/" + info.shi1_netname,
                        IsDirectory = true,
                        Size = -1
                    });
                }
            }
            finally
            {
                if (bufPtr != IntPtr.Zero)
                    NetApiBufferFree(bufPtr);
            }

            return shares.OrderBy(s => s.Name, new StringLogicalComparer()).ToList();
        }

        public Task<long> GetFileSizeAsync(string path, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                string unc = MapVirtualToUnc(path);
                EnsureAuthenticated(GetShareRootUnc(path), false);
                return File.Exists(unc) ? new FileInfo(unc).Length : -1L;
            }, ct);
        }

        public Task<RemoteStreamHandle> OpenReadAsync(string path, long offset, long? length, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                string unc = MapVirtualToUnc(path);
                EnsureAuthenticated(GetShareRootUnc(path), false);

                var fs = new FileStream(unc, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long total = fs.Length;
                if (offset > 0)
                    fs.Seek(offset, SeekOrigin.Begin);

                long remaining = Math.Max(0, total - offset);
                if (length.HasValue && length.Value < remaining)
                    remaining = length.Value;

                return new RemoteStreamHandle(fs, remaining);
            }, ct);
        }

        public Task DeleteAsync(string path, bool isDirectory, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                string norm = NormalizePath(path);
                if (norm == "/")
                    throw new InvalidOperationException("Cannot delete root directory.");

                if (string.IsNullOrEmpty(_shareName))
                {
                    string trimmed = norm.Trim('/');
                    if (!trimmed.Contains("/"))
                        throw new InvalidOperationException("Cannot delete an SMB share root.");
                }

                string unc = MapVirtualToUnc(norm);
                if (string.IsNullOrEmpty(unc))
                    throw new InvalidOperationException("Invalid SMB path.");

                EnsureAuthenticated(GetShareRootUnc(norm), false);

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(unc);
                }
                catch (FileNotFoundException)
                {
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    return;
                }

                bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
                bool actualDir = (attrs & FileAttributes.Directory) != 0;

                if (isReparse)
                {
                    if (actualDir)
                    {
                        try { Directory.Delete(unc, recursive: false); }
                        catch (DirectoryNotFoundException) { }
                    }
                    else
                    {
                        try { File.Delete(unc); }
                        catch (FileNotFoundException) { }
                    }
                    return;
                }

                if (isDirectory || actualDir)
                {
                    try
                    {
                        Directory.Delete(unc, recursive: true);
                    }
                    catch (DirectoryNotFoundException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                        ClearReadOnlyAttributes(unc, ct);
                        try { Directory.Delete(unc, recursive: true); }
                        catch (DirectoryNotFoundException) { }
                    }
                }
                else
                {
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        try { File.SetAttributes(unc, attrs & ~FileAttributes.ReadOnly); }
                        catch { }
                    }

                    try { File.Delete(unc); }
                    catch (FileNotFoundException) { }
                }
            }, ct);
        }

        static void ClearReadOnlyAttributes(string dirPath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                FileAttributes dirAttrs = File.GetAttributes(dirPath);
                if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(dirPath, dirAttrs & ~FileAttributes.ReadOnly);

                if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                    return;
            }
            catch
            {
                return;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(dirPath))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        FileAttributes a = File.GetAttributes(file);
                        if ((a & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(file, a & ~FileAttributes.ReadOnly);
                    }
                    catch { }
                }

                foreach (string subDir in Directory.EnumerateDirectories(dirPath))
                {
                    ct.ThrowIfCancellationRequested();
                    ClearReadOnlyAttributes(subDir, ct);
                }
            }
            catch { }
        }

        public void Dispose()
        {
        }
    }
}
