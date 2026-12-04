
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using static mpvnet.Global;

namespace mpvnet.Remote
{
    /// <summary>
    /// Bridges remote browser items to CorePlayer playback, including sibling media
    /// auto-queueing and automatic matching of remote external subtitles.
    /// </summary>
    public static class RemotePlaybackService
    {
        sealed class PendingSubEntry
        {
            public string Url;
            public string Title;
        }

        static readonly ConcurrentDictionary<string, List<PendingSubEntry>> PendingSubtitles =
            new ConcurrentDictionary<string, List<PendingSubEntry>>(StringComparer.OrdinalIgnoreCase);

        static int _hooked;

        public static void EnsureInitialized()
        {
            if (System.Threading.Interlocked.Exchange(ref _hooked, 1) == 0)
                Core.FileLoaded += OnCoreFileLoaded;
        }

        static void OnCoreFileLoaded()
        {
            try
            {
                string currentPath = Core.GetPropertyString("path");
                if (string.IsNullOrEmpty(currentPath))
                    return;

                if (!PendingSubtitles.TryGetValue(currentPath, out List<PendingSubEntry> subs) || subs == null || subs.Count == 0)
                    return;

                foreach (PendingSubEntry sub in subs)
                    Core.CommandV("sub-add", sub.Url, "auto", sub.Title);
            }
            catch { }
        }

        public static void PlayItem(
            RemoteSource source,
            RemoteFileItem target,
            IReadOnlyList<RemoteFileItem> directoryItems,
            bool append,
            bool autoLoadFolder,
            bool autoLoadSubtitles)
        {
            if (source == null || target == null || target.IsDirectory)
                return;

            EnsureInitialized();

            using (IRemoteFileClient client = RemoteClientFactory.Create(source))
            {
                string directPath = client.TryGetDirectPlayPath(target.FullPath);
                if (!string.IsNullOrEmpty(directPath))
                {
                    if (append)
                    {
                        Core.LoadFiles(new[] { directPath }, false, true, false);
                    }
                    else if (autoLoadFolder)
                    {
                        Core.LoadFiles(new[] { directPath }, true, false, false);
                    }
                    else
                    {
                        Core.CommandV("loadfile", directPath, "replace");
                    }

                    return;
                }
            }

            // Proxy playback for WebDAV / FTP / SFTP
            string targetUrl = LocalStreamProxy.Instance.Register(source, target.FullPath, target.Name, target.Size);
            RegisterMatchingSubtitles(source, target, targetUrl, directoryItems, autoLoadSubtitles);

            if (append)
            {
                LoadProxyFile(targetUrl, target.Name, "append-play");
                return;
            }

            LoadProxyFile(targetUrl, target.Name, "replace");

            if (!autoLoadFolder || directoryItems == null)
                return;

            List<RemoteFileItem> mediaList = directoryItems
                .Where(i => i != null && !i.IsDirectory && i.IsMedia)
                .ToList();

            if (mediaList.Count <= 1)
                return;

            int index = mediaList.FindIndex(i => string.Equals(i.FullPath, target.FullPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                mediaList.RemoveAt(index);

            foreach (RemoteFileItem sibling in mediaList)
            {
                string siblingUrl = LocalStreamProxy.Instance.Register(source, sibling.FullPath, sibling.Name, sibling.Size);
                RegisterMatchingSubtitles(source, sibling, siblingUrl, directoryItems, autoLoadSubtitles);
                LoadProxyFile(siblingUrl, sibling.Name, "append");
            }

            if (index > 0)
                Core.CommandV("playlist-move", "0", (index + 1).ToString());
        }

        public static void LoadSubtitleItem(RemoteSource source, RemoteFileItem subtitleItem)
        {
            if (source == null || subtitleItem == null || subtitleItem.IsDirectory)
                return;

            using (IRemoteFileClient client = RemoteClientFactory.Create(source))
            {
                string directPath = client.TryGetDirectPlayPath(subtitleItem.FullPath);
                if (!string.IsNullOrEmpty(directPath))
                {
                    Core.CommandV("sub-add", directPath, "select", subtitleItem.Name);
                    return;
                }
            }

            string proxyUrl = LocalStreamProxy.Instance.Register(source, subtitleItem.FullPath, subtitleItem.Name, subtitleItem.Size);
            Core.CommandV("sub-add", proxyUrl, "select", subtitleItem.Name);
        }

        public static List<RemoteFileItem> FindMatchingSubtitles(RemoteFileItem videoItem, IReadOnlyList<RemoteFileItem> directoryItems)
        {
            var matched = new List<RemoteFileItem>();
            if (videoItem == null || videoItem.IsDirectory || directoryItems == null)
                return matched;

            string stem = Path.GetFileNameWithoutExtension(videoItem.Name ?? "");
            if (string.IsNullOrEmpty(stem))
                return matched;

            foreach (RemoteFileItem item in directoryItems)
            {
                if (item == null || item.IsDirectory || !item.IsSubtitle)
                    continue;

                string subStem = Path.GetFileNameWithoutExtension(item.Name ?? "");
                if (string.IsNullOrEmpty(subStem))
                    continue;

                if (string.Equals(subStem, stem, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(item);
                    continue;
                }

                if (subStem.Length > stem.Length &&
                    subStem.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
                {
                    char sep = subStem[stem.Length];
                    if (sep == '.' || sep == '_' || sep == '-' || sep == ' ')
                        matched.Add(item);
                }
            }

            return matched;
        }

        static void RegisterMatchingSubtitles(
            RemoteSource source,
            RemoteFileItem mediaItem,
            string mediaProxyUrl,
            IReadOnlyList<RemoteFileItem> directoryItems,
            bool enabled)
        {
            if (!enabled)
            {
                PendingSubtitles.TryRemove(mediaProxyUrl, out _);
                return;
            }

            List<RemoteFileItem> matched = FindMatchingSubtitles(mediaItem, directoryItems);
            if (matched.Count == 0)
            {
                PendingSubtitles.TryRemove(mediaProxyUrl, out _);
                return;
            }

            var list = new List<PendingSubEntry>(matched.Count);
            foreach (RemoteFileItem sub in matched)
            {
                string subUrl = LocalStreamProxy.Instance.Register(source, sub.FullPath, sub.Name, sub.Size);
                list.Add(new PendingSubEntry { Url = subUrl, Title = sub.Name });
            }

            PendingSubtitles[mediaProxyUrl] = list;
        }

        static void LoadProxyFile(string proxyUrl, string displayName, string flags)
        {
            string title = string.IsNullOrWhiteSpace(displayName) ? "Remote Media" : displayName;
            int byteLen = Encoding.UTF8.GetByteCount(title);
            string options = $"force-media-title=%{byteLen}%{title}";
            Core.CommandV("loadfile", proxyUrl, flags, "-1", options);

            int count = Core.GetPropertyInt("playlist-count");
            if (count > 0)
            {
                int entryIdx = count - 1;
                if (string.Equals(Core.GetPropertyString($"playlist/{entryIdx}/filename"), proxyUrl, StringComparison.OrdinalIgnoreCase))
                    Core.SetPropertyString($"playlist/{entryIdx}/title", title);
            }
        }
    }
}
