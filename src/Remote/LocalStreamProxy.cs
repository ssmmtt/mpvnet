
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace mpvnet.Remote
{
    /// <summary>
    /// Loopback-only HTTP/1.1 Range streaming proxy for feeding authenticated
    /// WebDAV / FTP / SFTP files into libmpv without leaking credentials in URLs.
    /// </summary>
    public sealed class LocalStreamProxy : IDisposable
    {
        sealed class ProxyEntry
        {
            public string Id;
            public string LookupKey;
            public RemoteSource Source;
            public string RemotePath;
            public string FileName;
            public long KnownSize;
            public bool IsThumbnail;
            public Func<RemoteSource, IRemoteFileClient> ClientFactory;
            public readonly object CtsLock = new object();
            CancellationTokenSource _entryCts;

            public CancellationToken GetEntryToken()
            {
                lock (CtsLock)
                {
                    if (_entryCts == null)
                        _entryCts = new CancellationTokenSource();
                    return _entryCts.Token;
                }
            }

            public void ResetEntryCts(bool recreate)
            {
                CancellationTokenSource old;
                lock (CtsLock)
                {
                    old = _entryCts;
                    _entryCts = recreate ? new CancellationTokenSource() : null;
                }

                if (old != null)
                {
                    try { old.Cancel(); } catch { }
                    try { old.Dispose(); } catch { }
                }
            }
        }

        static readonly Lazy<LocalStreamProxy> SharedInstance =
            new Lazy<LocalStreamProxy>(() => new LocalStreamProxy());

        public static LocalStreamProxy Instance => SharedInstance.Value;

        readonly object _startLock = new object();
        readonly object _thumbCtsLock = new object();
        readonly Func<RemoteSource, IRemoteFileClient> _defaultClientFactory;
        readonly ConcurrentDictionary<string, ProxyEntry> _entriesById = new ConcurrentDictionary<string, ProxyEntry>(StringComparer.Ordinal);
        readonly ConcurrentDictionary<string, string> _idByKey = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        TcpListener _listener;
        CancellationTokenSource _cts;
        CancellationTokenSource _thumbCts = new CancellationTokenSource();
        string _token;
        int _port;
        int _nextId;
        bool _disposed;

        public LocalStreamProxy(Func<RemoteSource, IRemoteFileClient> clientFactory = null)
        {
            _defaultClientFactory = clientFactory ?? RemoteClientFactory.Create;
        }

        public int Port
        {
            get
            {
                EnsureStarted();
                return _port;
            }
        }

        public string BaseUrl
        {
            get
            {
                EnsureStarted();
                return $"http://127.0.0.1:{_port}/s/{_token}/";
            }
        }

        public void EnsureStarted()
        {
            if (_listener != null && !_disposed)
                return;

            lock (_startLock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(LocalStreamProxy));

                if (_listener != null)
                    return;

                _token = GenerateToken();
                _cts = new CancellationTokenSource();
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;

                Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
            }
        }

        public string Register(RemoteSource source, string remotePath, string fileName, long knownSize = -1, bool isThumbnail = false)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            EnsureStarted();

            string normPath = RemoteSource.NormalizeUnixPath(remotePath);
            string safeName = string.IsNullOrWhiteSpace(fileName) ? "media.bin" : fileName;
            string lookupKey = (isThumbnail ? "thumb|" : "") + (source.Id ?? "") + "|" + normPath;

            string id = _idByKey.GetOrAdd(lookupKey, _ =>
                Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture));

            _entriesById[id] = new ProxyEntry
            {
                Id = id,
                LookupKey = lookupKey,
                Source = source.Clone(),
                RemotePath = normPath,
                FileName = safeName,
                KnownSize = knownSize,
                IsThumbnail = isThumbnail,
                ClientFactory = _defaultClientFactory
            };

            return $"http://127.0.0.1:{_port}/s/{_token}/{id}/{Uri.EscapeDataString(safeName)}";
        }

        public void CancelThumbnailStreams()
        {
            CancellationTokenSource oldCts;
            lock (_thumbCtsLock)
            {
                oldCts = _thumbCts;
                _thumbCts = _disposed ? null : new CancellationTokenSource();
            }

            if (oldCts != null)
            {
                try { oldCts.Cancel(); } catch { }
                try { oldCts.Dispose(); } catch { }
            }

            foreach (KeyValuePair<string, ProxyEntry> kv in _entriesById.ToArray())
            {
                ProxyEntry entry = kv.Value;
                if (entry != null && entry.IsThumbnail)
                    RemoveThumbnailEntry(entry);
            }
        }

        public void UnregisterThumbnailUrl(string url)
        {
            if (!TryGetThumbnailEntry(url, out ProxyEntry entry))
                return;

            RemoveThumbnailEntry(entry);
        }

        void RemoveThumbnailEntry(ProxyEntry entry)
        {
            if (entry == null || !entry.IsThumbnail)
                return;

            entry.ResetEntryCts(recreate: false);
            _entriesById.TryRemove(entry.Id, out _);

            if (!string.IsNullOrEmpty(entry.LookupKey) &&
                _idByKey.TryGetValue(entry.LookupKey, out string mappedId) &&
                string.Equals(mappedId, entry.Id, StringComparison.Ordinal))
            {
                _idByKey.TryRemove(entry.LookupKey, out _);
            }
        }

        public void CancelThumbnailUrl(string url)
        {
            if (!TryGetThumbnailEntry(url, out ProxyEntry entry))
                return;

            entry.ResetEntryCts(recreate: !_disposed);
        }

        bool TryGetThumbnailEntry(string url, out ProxyEntry entry)
        {
            entry = null;
            if (!IsProxyUrl(url))
                return false;

            string prefix = $"http://127.0.0.1:{_port}/s/{_token}/";
            string rest = url.Substring(prefix.Length);
            int slash = rest.IndexOf('/');
            string id = slash >= 0 ? rest.Substring(0, slash) : rest;

            return _entriesById.TryGetValue(id, out entry) && entry.IsThumbnail;
        }

        CancellationToken GetCurrentThumbnailToken()
        {
            lock (_thumbCtsLock)
            {
                if (_thumbCts == null || _disposed)
                    return new CancellationToken(canceled: true);

                return _thumbCts.Token;
            }
        }

        public bool IsProxyUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || _port <= 0 || string.IsNullOrEmpty(_token))
                return false;

            return url.StartsWith($"http://127.0.0.1:{_port}/s/{_token}/", StringComparison.OrdinalIgnoreCase);
        }

        public bool TryResolveDisplayInfo(string url, out string sourceId, out string remotePath, out string fileName)
        {
            sourceId = null;
            remotePath = null;
            fileName = null;

            if (!IsProxyUrl(url))
                return false;

            string prefix = $"http://127.0.0.1:{_port}/s/{_token}/";
            string rest = url.Substring(prefix.Length);
            int slash = rest.IndexOf('/');
            string id = slash >= 0 ? rest.Substring(0, slash) : rest;

            if (!_entriesById.TryGetValue(id, out ProxyEntry entry) || entry.IsThumbnail)
                return false;

            sourceId = entry.Source?.Id;
            remotePath = entry.RemotePath;
            fileName = entry.FileName;
            return true;
        }

        public static bool IsSharedProxyUrl(string url)
        {
            return SharedInstance.IsValueCreated && SharedInstance.Value.IsProxyUrl(url);
        }

        public static bool TryResolveSharedDisplayName(string url, out string fileName)
        {
            fileName = null;
            return SharedInstance.IsValueCreated &&
                   SharedInstance.Value.TryResolveDisplayInfo(url, out _, out _, out fileName);
        }

        public static void ShutdownShared()
        {
            if (SharedInstance.IsValueCreated)
                SharedInstance.Value.Dispose();
        }

        async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    if (ct.IsCancellationRequested)
                        break;
                    continue;
                }

                var accepted = client;
                var _ = Task.Run(() => HandleClientAsync(accepted, ct));
            }
        }

        async Task HandleClientAsync(TcpClient tcpClient, CancellationToken serverCt)
        {
            using (tcpClient)
            using (CancellationTokenSource reqCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
            {
                tcpClient.NoDelay = true;
                tcpClient.ReceiveTimeout = 15000;

                NetworkStream netStream = tcpClient.GetStream();
                try
                {
                    string headerText = await ReadHttpHeadersAsync(netStream, reqCts.Token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(headerText))
                        return;

                    string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0)
                        return;

                    string[] reqParts = lines[0].Split(' ');
                    if (reqParts.Length < 2)
                    {
                        await WriteSimpleResponseAsync(netStream, 400, "Bad Request", null, reqCts.Token).ConfigureAwait(false);
                        return;
                    }

                    string method = reqParts[0].ToUpperInvariant();
                    string rawTarget = reqParts[1];
                    int qIdx = rawTarget.IndexOf('?');
                    if (qIdx >= 0)
                        rawTarget = rawTarget.Substring(0, qIdx);

                    if (method != "GET" && method != "HEAD")
                    {
                        await WriteSimpleResponseAsync(netStream, 405, "Method Not Allowed", null, reqCts.Token).ConfigureAwait(false);
                        return;
                    }

                    // Expected: /s/<token>/<id>/<filename>
                    string[] segments = rawTarget.TrimStart('/').Split('/');
                    if (segments.Length < 3 || !string.Equals(segments[0], "s", StringComparison.Ordinal))
                    {
                        await WriteSimpleResponseAsync(netStream, 404, "Not Found", null, reqCts.Token).ConfigureAwait(false);
                        return;
                    }

                    if (!FixedTimeEquals(segments[1], _token))
                    {
                        await WriteSimpleResponseAsync(netStream, 403, "Forbidden", null, reqCts.Token).ConfigureAwait(false);
                        return;
                    }

                    if (!_entriesById.TryGetValue(segments[2], out ProxyEntry entry))
                    {
                        await WriteSimpleResponseAsync(netStream, 404, "Not Found", null, reqCts.Token).ConfigureAwait(false);
                        return;
                    }

                    CancellationToken requestCt = reqCts.Token;
                    CancellationTokenSource thumbLinkedCts = null;
                    if (entry.IsThumbnail)
                    {
                        thumbLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                            reqCts.Token,
                            GetCurrentThumbnailToken(),
                            entry.GetEntryToken());
                        requestCt = thumbLinkedCts.Token;
                    }

                    string rangeHeader = null;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon <= 0)
                            continue;

                        string hName = lines[i].Substring(0, colon).Trim();
                        if (string.Equals(hName, "Range", StringComparison.OrdinalIgnoreCase))
                        {
                            rangeHeader = lines[i].Substring(colon + 1).Trim();
                            break;
                        }
                    }

                    try
                    {
                        // .NET Framework NetworkStream.ReadAsync/WriteAsync ignore CancellationToken;
                        // closing the underlying socket forces immediate unblock on cancel/timeout.
                        using (requestCt.Register(() => { try { tcpClient.Close(); } catch { } }))
                        {
                            await ServeEntryAsync(netStream, method, entry, rangeHeader, requestCt).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        try { thumbLinkedCts?.Dispose(); } catch { }
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Terminal.WriteError("LocalStreamProxy error: " + ex.Message);
                    try
                    {
                        await WriteSimpleResponseAsync(netStream, 502, "Bad Gateway", null, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }

        async Task ServeEntryAsync(NetworkStream netStream, string method, ProxyEntry entry, string rangeHeader, CancellationToken ct)
        {
            string contentType = GuessContentType(entry.FileName);

            using (IRemoteFileClient remoteClient = entry.ClientFactory(entry.Source))
            {
                long totalSize = entry.KnownSize;
                if (totalSize < 0)
                {
                    totalSize = await remoteClient.GetFileSizeAsync(entry.RemotePath, ct).ConfigureAwait(false);
                    if (totalSize >= 0)
                        entry.KnownSize = totalSize;
                }

                long start = 0;
                long end = totalSize > 0 ? totalSize - 1 : -1;
                bool isPartial = false;

                if (!string.IsNullOrWhiteSpace(rangeHeader))
                {
                    if (!TryParseByteRange(rangeHeader, totalSize, out start, out end))
                    {
                        string extra = totalSize >= 0 ? $"Content-Range: bytes */{totalSize}\r\n" : null;
                        await WriteSimpleResponseAsync(netStream, 416, "Range Not Satisfiable", extra, ct).ConfigureAwait(false);
                        return;
                    }

                    isPartial = true;
                }

                if (method == "HEAD")
                {
                    var headSb = new StringBuilder();
                    if (isPartial && totalSize > 0 && end >= start)
                    {
                        long len = end - start + 1;
                        headSb.Append("HTTP/1.1 206 Partial Content\r\n");
                        headSb.Append($"Content-Range: bytes {start}-{end}/{totalSize}\r\n");
                        headSb.Append($"Content-Length: {len}\r\n");
                    }
                    else
                    {
                        headSb.Append("HTTP/1.1 200 OK\r\n");
                        if (totalSize >= 0)
                            headSb.Append($"Content-Length: {totalSize}\r\n");
                    }

                    headSb.Append("Accept-Ranges: bytes\r\n");
                    headSb.Append($"Content-Type: {contentType}\r\n");
                    headSb.Append("Connection: close\r\n\r\n");

                    byte[] hdrBytes = Encoding.ASCII.GetBytes(headSb.ToString());
                    await netStream.WriteAsync(hdrBytes, 0, hdrBytes.Length, ct).ConfigureAwait(false);
                    await netStream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                long? requestedLength = null;
                if (isPartial && end >= start)
                    requestedLength = end - start + 1;
                else if (totalSize >= 0)
                    requestedLength = totalSize;

                using (RemoteStreamHandle handle = await remoteClient.OpenReadAsync(entry.RemotePath, start, requestedLength, ct).ConfigureAwait(false))
                {
                    if (totalSize < 0 && handle.Length >= 0)
                    {
                        totalSize = start + handle.Length;
                        entry.KnownSize = totalSize;
                        if (isPartial && end < 0)
                            end = totalSize - 1;
                    }

                    long contentLength = -1;
                    if (isPartial && end >= start)
                        contentLength = end - start + 1;
                    else if (totalSize >= 0)
                        contentLength = totalSize - start;
                    else if (handle.Length >= 0)
                        contentLength = handle.Length;

                    string respContentType = !string.IsNullOrWhiteSpace(handle.ContentType) &&
                        handle.ContentType != "application/octet-stream"
                        ? handle.ContentType
                        : contentType;

                    var sb = new StringBuilder();
                    if (isPartial && contentLength >= 0)
                    {
                        long rangeEnd = start + contentLength - 1;
                        string totalStr = totalSize >= 0 ? totalSize.ToString(CultureInfo.InvariantCulture) : "*";
                        sb.Append("HTTP/1.1 206 Partial Content\r\n");
                        sb.Append($"Content-Range: bytes {start}-{rangeEnd}/{totalStr}\r\n");
                        sb.Append($"Content-Length: {contentLength}\r\n");
                    }
                    else
                    {
                        sb.Append("HTTP/1.1 200 OK\r\n");
                        if (contentLength >= 0)
                            sb.Append($"Content-Length: {contentLength}\r\n");
                    }

                    sb.Append("Accept-Ranges: bytes\r\n");
                    sb.Append($"Content-Type: {respContentType}\r\n");
                    sb.Append("Connection: close\r\n\r\n");

                    byte[] hdrBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    await netStream.WriteAsync(hdrBytes, 0, hdrBytes.Length, ct).ConfigureAwait(false);

                    byte[] buffer = new byte[64 * 1024];
                    long remaining = contentLength >= 0 ? contentLength : long.MaxValue;

                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(buffer.Length, remaining);
                        int read = await handle.Stream.ReadAsync(buffer, 0, toRead, ct).ConfigureAwait(false);
                        if (read <= 0)
                            break;

                        await netStream.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);

                        if (contentLength >= 0)
                            remaining -= read;
                    }

                    await netStream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }

        static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken ct)
        {
            const int maxHeaderBytes = 16 * 1024;
            byte[] buf = new byte[4096];
            using (var ms = new MemoryStream())
            {
                while (ms.Length < maxHeaderBytes)
                {
                    int read = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;

                    ms.Write(buf, 0, read);

                    byte[] raw = ms.GetBuffer();
                    int len = (int)ms.Length;
                    for (int i = 3; i < len; i++)
                    {
                        if (raw[i - 3] == '\r' && raw[i - 2] == '\n' &&
                            raw[i - 1] == '\r' && raw[i] == '\n')
                        {
                            return Encoding.ASCII.GetString(raw, 0, i - 3);
                        }
                    }
                }
            }

            return "";
        }

        static async Task WriteSimpleResponseAsync(Stream stream, int code, string reason, string extraHeaders, CancellationToken ct)
        {
            string resp = $"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n" +
                          (extraHeaders ?? "") + "\r\n";
            byte[] bytes = Encoding.ASCII.GetBytes(resp);
            await stream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static bool TryParseByteRange(string rangeHeader, long totalSize, out long start, out long end)
        {
            start = 0;
            end = -1;

            if (string.IsNullOrWhiteSpace(rangeHeader))
                return false;

            string trimmed = rangeHeader.Trim();
            if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                return false;

            string spec = trimmed.Substring(6).Trim();
            int comma = spec.IndexOf(',');
            if (comma >= 0)
                spec = spec.Substring(0, comma).Trim();

            int dash = spec.IndexOf('-');
            if (dash < 0)
                return false;

            string left = spec.Substring(0, dash).Trim();
            string right = spec.Substring(dash + 1).Trim();

            if (string.IsNullOrEmpty(left))
            {
                if (totalSize <= 0 || !long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
                    return false;

                start = Math.Max(0, totalSize - suffix);
                end = totalSize - 1;
                return true;
            }

            if (!long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start < 0)
                return false;

            if (totalSize >= 0 && start >= totalSize)
                return false;

            if (string.IsNullOrEmpty(right))
            {
                end = totalSize > 0 ? totalSize - 1 : -1;
                return true;
            }

            if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start)
                return false;

            if (totalSize > 0 && end >= totalSize)
                end = totalSize - 1;

            return true;
        }

        static string GenerateToken()
        {
            byte[] bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);

            var sb = new StringBuilder(32);
            foreach (byte b in bytes)
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= a[i] ^ b[i];

            return diff == 0;
        }

        static string GuessContentType(string fileName)
        {
            string ext = (fileName ?? "").Ext();
            switch (ext)
            {
                case "mp4":
                case "m4v": return "video/mp4";
                case "mkv": return "video/x-matroska";
                case "webm": return "video/webm";
                case "avi": return "video/x-msvideo";
                case "mov": return "video/quicktime";
                case "ts":
                case "m2ts":
                case "mts": return "video/mp2t";
                case "flv": return "video/x-flv";
                case "wmv": return "video/x-ms-wmv";
                case "mp3": return "audio/mpeg";
                case "flac": return "audio/flac";
                case "m4a": return "audio/mp4";
                case "ogg": return "audio/ogg";
                case "opus": return "audio/opus";
                case "wav": return "audio/wav";
                case "aac": return "audio/aac";
                case "srt": return "application/x-subrip";
                case "ass":
                case "ssa": return "text/x-ssa";
                case "vtt": return "text/vtt";
                case "jpg":
                case "jpeg": return "image/jpeg";
                case "png": return "image/png";
                case "webp": return "image/webp";
                case "gif": return "image/gif";
                default: return "application/octet-stream";
            }
        }

        public void Dispose()
        {
            lock (_startLock)
            {
                if (_disposed)
                    return;

                _disposed = true;

                try { _cts?.Cancel(); } catch { }
                CancelThumbnailStreams();
                try { _listener?.Stop(); } catch { }
                try { _cts?.Dispose(); } catch { }

                foreach (ProxyEntry entry in _entriesById.Values)
                    entry.ResetEntryCts(recreate: false);

                _listener = null;
                _cts = null;
                _entriesById.Clear();
                _idByKey.Clear();
            }
        }
    }
}
