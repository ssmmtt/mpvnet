
using System;
using System.Collections.Generic;

namespace mpvnet.Remote
{
    /// <summary>
    /// Formats and parses credential-free logical remote media URIs:
    /// mpvnet-remote://&lt;sourceId&gt;/&lt;encodedPath&gt;
    /// </summary>
    public static class RemoteUri
    {
        public const string SchemePrefix = "mpvnet-remote://";

        public static bool IsRemoteUri(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;

            string raw = StripDisplayTitle(value);
            return raw.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase);
        }

        public static string Build(string sourceId, string remotePath)
        {
            string id = (sourceId ?? "").Trim();
            if (string.IsNullOrEmpty(id))
                throw new ArgumentException("Remote sourceId must not be empty.", nameof(sourceId));

            if (id.IndexOf('/') >= 0 || id.IndexOf('\\') >= 0 || id.IndexOf('|') >= 0)
                throw new ArgumentException("Remote sourceId contains invalid separator characters.", nameof(sourceId));

            string normalized = RemoteSource.NormalizeUnixPath(remotePath);
            string[] segments = normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var encodedSegments = new List<string>(segments.Length);
            foreach (string seg in segments)
                encodedSegments.Add(Uri.EscapeDataString(seg));

            string encodedId = Uri.EscapeDataString(id);
            return encodedSegments.Count == 0
                ? SchemePrefix + encodedId + "/"
                : SchemePrefix + encodedId + "/" + string.Join("/", encodedSegments);
        }

        public static bool TryParse(string input, out string sourceId, out string remotePath)
        {
            sourceId = null;
            remotePath = null;

            if (string.IsNullOrEmpty(input))
                return false;

            string raw = StripDisplayTitle(input).Trim();
            if (!raw.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            string rest = raw.Substring(SchemePrefix.Length);
            int slash = rest.IndexOf('/');
            if (slash <= 0)
                return false;

            string encodedId = rest.Substring(0, slash);
            string encodedPath = rest.Substring(slash + 1);

            string decodedId;
            if (!TryUnescapeSegment(encodedId, out decodedId))
                return false;
            decodedId = decodedId.Trim();

            if (string.IsNullOrEmpty(decodedId) ||
                decodedId.IndexOf('/') >= 0 ||
                decodedId.IndexOf('\\') >= 0 ||
                decodedId.IndexOf('|') >= 0)
                return false;

            string[] segments = encodedPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                return false;

            var decodedSegments = new List<string>(segments.Length);
            foreach (string seg in segments)
            {
                string decodedSeg;
                if (!TryUnescapeSegment(seg, out decodedSeg))
                    return false;
                decodedSegments.Add(decodedSeg);
            }

            string combined = "/" + string.Join("/", decodedSegments);
            string normalized = RemoteSource.NormalizeUnixPath(combined);
            if (string.IsNullOrEmpty(normalized) || normalized == "/")
                return false;

            sourceId = decodedId;
            remotePath = normalized;
            return true;
        }

        public static string BuildRecentEntry(string sourceId, string remotePath, string displayTitle)
        {
            string uri = Build(sourceId, remotePath);
            string title = displayTitle;
            if (string.IsNullOrWhiteSpace(title))
                title = GetFileName(remotePath);

            title = (title ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (string.IsNullOrEmpty(title))
                return uri;

            return uri + "|" + title;
        }

        public static string GetFileName(string remotePath)
        {
            string normalized = RemoteSource.NormalizeUnixPath(remotePath);
            if (string.IsNullOrEmpty(normalized) || normalized == "/")
                return "";

            int slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        static string StripDisplayTitle(string value)
        {
            int pipe = value.IndexOf('|');
            return pipe >= 0 ? value.Substring(0, pipe) : value;
        }

        static bool TryUnescapeSegment(string segment, out string decoded)
        {
            decoded = null;
            if (segment == null)
                return false;

            for (int i = 0; i < segment.Length; i++)
            {
                if (segment[i] != '%')
                    continue;

                if (i + 2 >= segment.Length || !IsHexDigit(segment[i + 1]) || !IsHexDigit(segment[i + 2]))
                    return false;

                i += 2;
            }

            try
            {
                decoded = Uri.UnescapeDataString(segment);
                return true;
            }
            catch (UriFormatException)
            {
                return false;
            }
        }

        static bool IsHexDigit(char c)
        {
            return (c >= '0' && c <= '9') ||
                   (c >= 'a' && c <= 'f') ||
                   (c >= 'A' && c <= 'F');
        }
    }
}
