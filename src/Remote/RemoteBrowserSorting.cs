using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace mpvnet.Remote
{
    public enum RemoteBrowserViewMode
    {
        Details,
        MediumIcons,
        LargeIcons,
        ExtraLargeIcons
    }

    public enum RemoteBrowserSortColumn
    {
        Name,
        Modified,
        Size,
        Type
    }

    public static class RemoteBrowserSortHelper
    {
        static readonly RemoteBrowserViewMode[] OrderedViewModes =
        {
            RemoteBrowserViewMode.Details,
            RemoteBrowserViewMode.MediumIcons,
            RemoteBrowserViewMode.LargeIcons,
            RemoteBrowserViewMode.ExtraLargeIcons
        };

        static readonly string[] ExactCoverExtensions = { "jpg", "jpeg", "png", "webp", "bmp", "tbn" };
        static readonly string[] SuffixCoverExtensions = { "jpg", "jpeg", "png", "webp", "bmp" };
        static readonly string[] VideoAudioSuffixes = { "-poster", "-thumb", "-cover", "-fanart" };
        static readonly string[] AudioFolderCoverNames = { "cover", "folder", "front" };

        public static readonly HashSet<string> CoverExtensions =
            new HashSet<string>(ExactCoverExtensions, StringComparer.OrdinalIgnoreCase);

        public static RemoteBrowserViewMode ParseViewMode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return RemoteBrowserViewMode.Details;

            RemoteBrowserViewMode parsed;
            if (Enum.TryParse(raw.Trim(), true, out parsed) && Enum.IsDefined(typeof(RemoteBrowserViewMode), parsed))
                return parsed;

            return RemoteBrowserViewMode.Details;
        }

        public static RemoteBrowserViewMode ParseIconSize(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return RemoteBrowserViewMode.LargeIcons;

            RemoteBrowserViewMode parsed;
            if (Enum.TryParse(raw.Trim(), true, out parsed) &&
                Enum.IsDefined(typeof(RemoteBrowserViewMode), parsed) &&
                parsed != RemoteBrowserViewMode.Details)
                return parsed;

            return RemoteBrowserViewMode.LargeIcons;
        }

        public static RemoteBrowserSortColumn ParseSortColumn(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return RemoteBrowserSortColumn.Name;

            RemoteBrowserSortColumn parsed;
            if (Enum.TryParse(raw.Trim(), true, out parsed) && Enum.IsDefined(typeof(RemoteBrowserSortColumn), parsed))
                return parsed;

            return RemoteBrowserSortColumn.Name;
        }

        public static bool IsIconView(RemoteBrowserViewMode mode)
        {
            return mode != RemoteBrowserViewMode.Details;
        }

        public static RemoteBrowserViewMode StepViewMode(RemoteBrowserViewMode current, int delta)
        {
            int idx = Array.IndexOf(OrderedViewModes, current);
            if (idx < 0)
                idx = 0;

            int next = idx + (delta > 0 ? 1 : (delta < 0 ? -1 : 0));
            if (next < 0)
                next = 0;
            else if (next >= OrderedViewModes.Length)
                next = OrderedViewModes.Length - 1;

            return OrderedViewModes[next];
        }

        public static void GetCardMetrics(
            RemoteBrowserViewMode mode,
            out double itemWidth,
            out double itemHeight,
            out double previewWidth,
            out double previewHeight)
        {
            switch (mode)
            {
                case RemoteBrowserViewMode.MediumIcons:
                    itemWidth = 128;
                    itemHeight = 126;
                    previewWidth = 108;
                    previewHeight = 74;
                    break;
                case RemoteBrowserViewMode.ExtraLargeIcons:
                    itemWidth = 240;
                    itemHeight = 216;
                    previewWidth = 220;
                    previewHeight = 152;
                    break;
                case RemoteBrowserViewMode.LargeIcons:
                default:
                    itemWidth = 176;
                    itemHeight = 166;
                    previewWidth = 156;
                    previewHeight = 108;
                    break;
            }
        }

        public static List<RemoteFileItem> SortItems(
            IEnumerable<RemoteFileItem> items,
            RemoteBrowserSortColumn column,
            bool ascending,
            bool foldersFirst)
        {
            if (items == null)
                return new List<RemoteFileItem>();

            List<RemoteFileItem> list = items.Where(i => i != null).ToList();
            if (list.Count <= 1)
                return list;

            IComparer<string> strCmp = new StringLogicalComparer();

            list.Sort((a, b) =>
            {
                if (foldersFirst && a.IsDirectory != b.IsDirectory)
                    return a.IsDirectory ? -1 : 1;

                int cmp;
                switch (column)
                {
                    case RemoteBrowserSortColumn.Modified:
                        DateTime da = a.ModifiedTime ?? DateTime.MinValue;
                        DateTime db = b.ModifiedTime ?? DateTime.MinValue;
                        cmp = da.CompareTo(db);
                        break;
                    case RemoteBrowserSortColumn.Size:
                        cmp = a.Size.CompareTo(b.Size);
                        break;
                    case RemoteBrowserSortColumn.Type:
                        cmp = string.Compare(a.TypeText ?? "", b.TypeText ?? "", StringComparison.OrdinalIgnoreCase);
                        break;
                    case RemoteBrowserSortColumn.Name:
                    default:
                        cmp = strCmp.Compare(a.Name ?? "", b.Name ?? "");
                        break;
                }

                if (cmp != 0)
                    return ascending ? cmp : -cmp;

                if (column != RemoteBrowserSortColumn.Name)
                    return strCmp.Compare(a.Name ?? "", b.Name ?? "");

                return 0;
            });

            return list;
        }

        public static Dictionary<string, RemoteFileItem> BuildCoverLookup(IEnumerable<RemoteFileItem> allItems)
        {
            var map = new Dictionary<string, RemoteFileItem>(StringComparer.OrdinalIgnoreCase);
            if (allItems == null)
                return map;

            foreach (RemoteFileItem item in allItems)
            {
                if (item == null || item.IsDirectory || string.IsNullOrEmpty(item.Name))
                    continue;

                if (CoverExtensions.Contains(item.Extension) && !map.ContainsKey(item.Name))
                    map[item.Name] = item;
            }

            return map;
        }

        public static RemoteFileItem FindSidecarCover(
            RemoteFileItem item,
            IReadOnlyDictionary<string, RemoteFileItem> coverByName)
        {
            if (item == null || item.IsDirectory || item.IsImage || coverByName == null || coverByName.Count == 0)
                return null;

            if (!item.IsVideo && !item.IsAudio)
                return null;

            string name = item.Name ?? "";
            string stem = "";
            try
            {
                stem = Path.GetFileNameWithoutExtension(name);
            }
            catch
            {
                int dot = name.LastIndexOf('.');
                stem = dot > 0 ? name.Substring(0, dot) : name;
            }

            if (!string.IsNullOrEmpty(stem))
            {
                foreach (string ext in ExactCoverExtensions)
                {
                    RemoteFileItem match;
                    if (coverByName.TryGetValue(stem + "." + ext, out match) &&
                        match != null &&
                        !ReferenceEquals(match, item) &&
                        !string.Equals(match.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase))
                        return match;
                }

                foreach (string suffix in VideoAudioSuffixes)
                {
                    foreach (string ext in SuffixCoverExtensions)
                    {
                        RemoteFileItem match;
                        if (coverByName.TryGetValue(stem + suffix + "." + ext, out match) &&
                            match != null &&
                            !ReferenceEquals(match, item) &&
                            !string.Equals(match.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase))
                            return match;
                    }
                }
            }

            if (item.IsAudio)
            {
                foreach (string coverName in AudioFolderCoverNames)
                {
                    foreach (string ext in SuffixCoverExtensions)
                    {
                        RemoteFileItem match;
                        if (coverByName.TryGetValue(coverName + "." + ext, out match) &&
                            match != null &&
                            !ReferenceEquals(match, item) &&
                            !string.Equals(match.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase))
                            return match;
                    }
                }
            }

            return null;
        }
    }
}
