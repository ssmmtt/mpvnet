
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Serialization;

using static mpvnet.Global;

namespace mpvnet.Remote
{
    [Serializable]
    public class RemotePlaybackState
    {
        public string SourceId { get; set; } = "";
        public string RemotePath { get; set; } = "";
        public double PositionSeconds { get; set; }
        public string Aid { get; set; } = "";
        public string Sid { get; set; } = "";
        public string ExternalSubtitleName { get; set; } = "";
        public long LastUpdatedUtcTicks { get; set; }

        public RemotePlaybackState Clone()
        {
            return new RemotePlaybackState
            {
                SourceId = SourceId ?? "",
                RemotePath = RemotePath ?? "",
                PositionSeconds = PositionSeconds,
                Aid = Aid ?? "",
                Sid = Sid ?? "",
                ExternalSubtitleName = ExternalSubtitleName ?? "",
                LastUpdatedUtcTicks = LastUpdatedUtcTicks
            };
        }
    }

    [Serializable]
    [XmlRoot("RemotePlaybackStates")]
    public class RemotePlaybackStateCollection
    {
        [XmlElement("State")]
        public List<RemotePlaybackState> Items { get; set; } = new List<RemotePlaybackState>();
    }

    /// <summary>
    /// Stores per-item remote playback progress and track selections keyed by
    /// (SourceId, NormalizedRemotePath) without relying on mpv watch_later MD5 files.
    /// </summary>
    public static class RemotePlaybackStateStore
    {
        public const int DefaultMaxEntries = 200;

        static readonly object SyncLock = new object();

        public static string DefaultFilePath => Core.ConfigFolder + "remote-playback-state.xml";

        static string MakeKey(string sourceId, string remotePath)
        {
            return (sourceId ?? "").Trim() + "|" + RemoteSource.NormalizeUnixPath(remotePath);
        }

        public static List<RemotePlaybackState> LoadAll(string filePath = null)
        {
            string path = string.IsNullOrEmpty(filePath) ? DefaultFilePath : filePath;

            lock (SyncLock)
            {
                return LoadAllUnlocked(path);
            }
        }

        static List<RemotePlaybackState> LoadAllUnlocked(string path)
        {
            if (!File.Exists(path))
                return new List<RemotePlaybackState>();

            try
            {
                var serializer = new XmlSerializer(typeof(RemotePlaybackStateCollection));
                RemotePlaybackStateCollection collection;

                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    collection = serializer.Deserialize(fs) as RemotePlaybackStateCollection;

                var result = new List<RemotePlaybackState>();
                if (collection?.Items != null)
                {
                    foreach (RemotePlaybackState item in collection.Items)
                    {
                        if (item == null || string.IsNullOrWhiteSpace(item.SourceId) || string.IsNullOrWhiteSpace(item.RemotePath))
                            continue;

                        RemotePlaybackState copy = item.Clone();
                        copy.SourceId = copy.SourceId.Trim();
                        copy.RemotePath = RemoteSource.NormalizeUnixPath(copy.RemotePath);
                        if (double.IsNaN(copy.PositionSeconds) || double.IsInfinity(copy.PositionSeconds) || copy.PositionSeconds < 0)
                            copy.PositionSeconds = 0;

                        result.Add(copy);
                    }
                }

                return result;
            }
            catch (Exception ex)
            {
                Terminal.WriteError("Failed to load remote playback states: " + ex);
                return new List<RemotePlaybackState>();
            }
        }

        static void SaveAllUnlocked(List<RemotePlaybackState> items, string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var collection = new RemotePlaybackStateCollection
            {
                Items = items ?? new List<RemotePlaybackState>()
            };

            string tempPath = path + ".tmp";
            try
            {
                using (var writer = new XmlTextWriter(tempPath, new UTF8Encoding(false)))
                {
                    writer.Formatting = Formatting.Indented;
                    writer.Indentation = 4;
                    var serializer = new XmlSerializer(typeof(RemotePlaybackStateCollection));
                    serializer.Serialize(writer, collection);
                }

                if (File.Exists(path))
                    File.Replace(tempPath, path, null);
                else
                    File.Move(tempPath, path);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch { }
            }
        }

        public static RemotePlaybackState Get(string sourceId, string remotePath, string filePath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(remotePath))
                return null;

            string path = string.IsNullOrEmpty(filePath) ? DefaultFilePath : filePath;
            string key = MakeKey(sourceId, remotePath);

            lock (SyncLock)
            {
                List<RemotePlaybackState> items = LoadAllUnlocked(path);
                foreach (RemotePlaybackState item in items)
                {
                    if (string.Equals(MakeKey(item.SourceId, item.RemotePath), key, StringComparison.OrdinalIgnoreCase))
                        return item.Clone();
                }

                return null;
            }
        }

        public static void Upsert(RemotePlaybackState state, string filePath = null, int maxEntries = DefaultMaxEntries)
        {
            if (state == null || string.IsNullOrWhiteSpace(state.SourceId) || string.IsNullOrWhiteSpace(state.RemotePath))
                return;

            string path = string.IsNullOrEmpty(filePath) ? DefaultFilePath : filePath;
            int limit = maxEntries > 0 ? maxEntries : DefaultMaxEntries;

            RemotePlaybackState copy = state.Clone();
            copy.SourceId = copy.SourceId.Trim();
            copy.RemotePath = RemoteSource.NormalizeUnixPath(copy.RemotePath);
            if (double.IsNaN(copy.PositionSeconds) || double.IsInfinity(copy.PositionSeconds) || copy.PositionSeconds < 0)
                copy.PositionSeconds = 0;

            if (copy.LastUpdatedUtcTicks <= 0)
                copy.LastUpdatedUtcTicks = DateTime.UtcNow.Ticks;

            string key = MakeKey(copy.SourceId, copy.RemotePath);

            lock (SyncLock)
            {
                List<RemotePlaybackState> items = LoadAllUnlocked(path);
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(MakeKey(items[i].SourceId, items[i].RemotePath), key, StringComparison.OrdinalIgnoreCase))
                        items.RemoveAt(i);
                }

                items.Add(copy);

                if (items.Count > limit)
                {
                    items = items
                        .OrderByDescending(s => s.LastUpdatedUtcTicks)
                        .Take(limit)
                        .ToList();
                }
                else
                {
                    items = items
                        .OrderByDescending(s => s.LastUpdatedUtcTicks)
                        .ToList();
                }

                SaveAllUnlocked(items, path);
            }
        }

        public static void ClearPosition(string sourceId, string remotePath, string filePath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(remotePath))
                return;

            string path = string.IsNullOrEmpty(filePath) ? DefaultFilePath : filePath;
            string key = MakeKey(sourceId, remotePath);

            lock (SyncLock)
            {
                List<RemotePlaybackState> items = LoadAllUnlocked(path);
                bool changed = false;

                foreach (RemotePlaybackState item in items)
                {
                    if (string.Equals(MakeKey(item.SourceId, item.RemotePath), key, StringComparison.OrdinalIgnoreCase))
                    {
                        item.PositionSeconds = 0;
                        item.LastUpdatedUtcTicks = DateTime.UtcNow.Ticks;
                        changed = true;
                    }
                }

                if (changed)
                    SaveAllUnlocked(items.OrderByDescending(s => s.LastUpdatedUtcTicks).ToList(), path);
            }
        }
    }
}
