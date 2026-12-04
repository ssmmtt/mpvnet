
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace mpvnet.Remote
{
    public sealed class RemoteTransferProgress
    {
        public string Phase { get; set; } = "downloading";
        public string CurrentFileName { get; set; } = "";
        public int FileIndex { get; set; }
        public int TotalFiles { get; set; }
        public long BytesTransferred { get; set; }
        public long TotalBytes { get; set; } = -1;
        public double BytesPerSecond { get; set; }

        public int Percent
        {
            get
            {
                if (TotalBytes <= 0)
                    return -1;

                double pct = (BytesTransferred * 100.0) / TotalBytes;
                if (pct < 0) return 0;
                if (pct > 100) return 100;
                return (int)Math.Round(pct);
            }
        }
    }

    public static class RemoteTransferService
    {
        const int MaxRecursionDepth = 32;
        static readonly HashSet<char> InvalidFileChars = new HashSet<char>(Path.GetInvalidFileNameChars());

        sealed class PlannedFile
        {
            public string RemotePath;
            public string DisplayName;
            public string LocalPath;
            public long Size;
        }

        public static string SanitizeLocalName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "file";

            char[] chars = name.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (InvalidFileChars.Contains(chars[i]))
                    chars[i] = '_';
            }

            string cleaned = new string(chars).TrimEnd(' ', '.');
            if (string.IsNullOrEmpty(cleaned) || cleaned == "." || cleaned == "..")
                return "file";

            return cleaned;
        }

        public static async Task DownloadFileAsync(
            RemoteSource source,
            RemoteFileItem item,
            string localFilePath,
            IProgress<RemoteTransferProgress> progress,
            CancellationToken ct)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (item == null) throw new ArgumentNullException(nameof(item));
            if (string.IsNullOrWhiteSpace(localFilePath)) throw new ArgumentException("Local path is required.", nameof(localFilePath));

            var planned = new PlannedFile
            {
                RemotePath = item.FullPath,
                DisplayName = item.Name,
                LocalPath = localFilePath,
                Size = item.Size
            };

            using (IRemoteFileClient client = RemoteClientFactory.Create(source))
            {
                long knownTotal = item.Size;
                if (knownTotal < 0)
                    knownTotal = await client.GetFileSizeAsync(item.FullPath, ct).ConfigureAwait(false);

                planned.Size = knownTotal;
                await DownloadPlannedFileAsync(client, planned, 1, 1, 0, knownTotal, progress, ct).ConfigureAwait(false);
            }
        }

        public static async Task<int> DownloadItemsToFolderAsync(
            RemoteSource source,
            IReadOnlyList<RemoteFileItem> items,
            string localRootDir,
            IProgress<RemoteTransferProgress> progress,
            CancellationToken ct)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (items == null || items.Count == 0) return 0;
            if (string.IsNullOrWhiteSpace(localRootDir)) throw new ArgumentException("Local folder is required.", nameof(localRootDir));

            Directory.CreateDirectory(localRootDir);

            var plan = new List<PlannedFile>();
            var emptyDirs = new List<string>();
            var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (IRemoteFileClient client = RemoteClientFactory.Create(source))
            {
                progress?.Report(new RemoteTransferProgress
                {
                    Phase = "scanning",
                    CurrentFileName = items[0].Name
                });

                foreach (RemoteFileItem item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    if (item == null)
                        continue;

                    string safeName = SanitizeLocalName(item.Name);
                    string targetPath = Path.Combine(localRootDir, safeName);

                    if (item.IsDirectory)
                    {
                        await CollectDirectoryRecursiveAsync(client, item.FullPath, targetPath, 0, visitedDirs, plan, emptyDirs, progress, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        long size = item.Size;
                        if (size < 0)
                            size = await client.GetFileSizeAsync(item.FullPath, ct).ConfigureAwait(false);

                        plan.Add(new PlannedFile
                        {
                            RemotePath = item.FullPath,
                            DisplayName = item.Name,
                            LocalPath = targetPath,
                            Size = size
                        });
                    }
                }

                foreach (string dir in emptyDirs)
                    Directory.CreateDirectory(dir);

                long grandTotalBytes = 0;
                bool allSizesKnown = plan.Count > 0;
                foreach (PlannedFile f in plan)
                {
                    if (f.Size < 0)
                    {
                        allSizesKnown = false;
                        break;
                    }
                    grandTotalBytes += f.Size;
                }

                long totalBytesForBar = allSizesKnown ? grandTotalBytes : -1;
                long completedBytes = 0;

                for (int i = 0; i < plan.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    PlannedFile file = plan[i];
                    long downloaded = await DownloadPlannedFileAsync(
                        client,
                        file,
                        i + 1,
                        plan.Count,
                        completedBytes,
                        totalBytesForBar,
                        progress,
                        ct).ConfigureAwait(false);

                    completedBytes += downloaded;
                }
            }

            return plan.Count;
        }

        static async Task CollectDirectoryRecursiveAsync(
            IRemoteFileClient client,
            string remoteDir,
            string localDir,
            int depth,
            HashSet<string> visitedDirs,
            List<PlannedFile> plan,
            List<string> emptyDirs,
            IProgress<RemoteTransferProgress> progress,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (depth > MaxRecursionDepth)
                return;

            string normDir = client.NormalizePath(remoteDir);
            if (!visitedDirs.Add(normDir))
                return;

            progress?.Report(new RemoteTransferProgress
            {
                Phase = "scanning",
                CurrentFileName = normDir
            });

            IReadOnlyList<RemoteFileItem> children = await client.ListDirectoryAsync(normDir, ct).ConfigureAwait(false);
            if (children == null || children.Count == 0)
            {
                emptyDirs.Add(localDir);
                return;
            }

            foreach (RemoteFileItem child in children)
            {
                ct.ThrowIfCancellationRequested();
                if (child == null)
                    continue;

                string safeName = SanitizeLocalName(child.Name);
                string childLocalPath = Path.Combine(localDir, safeName);

                if (child.IsDirectory)
                {
                    await CollectDirectoryRecursiveAsync(client, child.FullPath, childLocalPath, depth + 1, visitedDirs, plan, emptyDirs, progress, ct).ConfigureAwait(false);
                }
                else
                {
                    plan.Add(new PlannedFile
                    {
                        RemotePath = child.FullPath,
                        DisplayName = child.Name,
                        LocalPath = childLocalPath,
                        Size = child.Size
                    });
                }
            }
        }

        static async Task<long> DownloadPlannedFileAsync(
            IRemoteFileClient client,
            PlannedFile file,
            int fileIndex,
            int totalFiles,
            long completedBefore,
            long overallTotalBytes,
            IProgress<RemoteTransferProgress> progress,
            CancellationToken ct)
        {
            string parentDir = Path.GetDirectoryName(file.LocalPath);
            if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
                Directory.CreateDirectory(parentDir);

            string partPath = file.LocalPath + ".mpvnet.part";
            long written = 0;

            try
            {
                using (RemoteStreamHandle handle = await client.OpenReadAsync(file.RemotePath, 0, null, ct).ConfigureAwait(false))
                {
                    long effectiveTotal = overallTotalBytes >= 0
                        ? overallTotalBytes
                        : (file.Size >= 0 ? file.Size : handle.Length);

                    byte[] buffer = new byte[64 * 1024];
                    Stopwatch sw = Stopwatch.StartNew();
                    long lastReportMs = -1000;

                    using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                    {
                        while (true)
                        {
                            int read = await handle.Stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                            if (read <= 0)
                                break;

                            await fs.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            written += read;

                            long elapsedMs = sw.ElapsedMilliseconds;
                            if (elapsedMs - lastReportMs >= 120)
                            {
                                lastReportMs = elapsedMs;
                                double speed = elapsedMs > 0 ? (written * 1000.0 / elapsedMs) : 0;
                                progress?.Report(new RemoteTransferProgress
                                {
                                    Phase = "downloading",
                                    CurrentFileName = file.DisplayName,
                                    FileIndex = fileIndex,
                                    TotalFiles = totalFiles,
                                    BytesTransferred = overallTotalBytes >= 0 ? completedBefore + written : written,
                                    TotalBytes = effectiveTotal,
                                    BytesPerSecond = speed
                                });
                            }
                        }

                        await fs.FlushAsync(ct).ConfigureAwait(false);
                    }

                    double finalSpeed = sw.ElapsedMilliseconds > 0 ? (written * 1000.0 / sw.ElapsedMilliseconds) : 0;
                    progress?.Report(new RemoteTransferProgress
                    {
                        Phase = "downloading",
                        CurrentFileName = file.DisplayName,
                        FileIndex = fileIndex,
                        TotalFiles = totalFiles,
                        BytesTransferred = overallTotalBytes >= 0 ? completedBefore + written : written,
                        TotalBytes = effectiveTotal,
                        BytesPerSecond = finalSpeed
                    });
                }

                if (File.Exists(file.LocalPath))
                    File.Delete(file.LocalPath);
                File.Move(partPath, file.LocalPath);

                return written;
            }
            catch
            {
                try
                {
                    if (File.Exists(partPath))
                        File.Delete(partPath);
                }
                catch { }
                throw;
            }
        }

        public static async Task<List<RemoteFileItem>> DeleteItemsAsync(
            RemoteSource source,
            IReadOnlyList<RemoteFileItem> items,
            IProgress<string> progress,
            CancellationToken ct,
            Action<RemoteFileItem> onItemDeleted = null)
        {
            var deleted = new List<RemoteFileItem>();
            if (source == null || items == null || items.Count == 0)
                return deleted;

            using (IRemoteFileClient client = RemoteClientFactory.Create(source))
            {
                for (int i = 0; i < items.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    RemoteFileItem item = items[i];
                    if (item == null)
                        continue;

                    progress?.Report(item.Name);
                    await client.DeleteAsync(item.FullPath, item.IsDirectory, ct).ConfigureAwait(false);
                    deleted.Add(item);
                    onItemDeleted?.Invoke(item);
                }
            }

            return deleted;
        }
    }
}
