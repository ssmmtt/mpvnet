
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace mpvnet.Remote.Clients
{
    public sealed class WebDavRemoteClient : IRemoteFileClient
    {
        const string PropfindBody =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<D:propfind xmlns:D=\"DAV:\">" +
            "<D:prop>" +
            "<D:displayname/>" +
            "<D:resourcetype/>" +
            "<D:getcontentlength/>" +
            "<D:getlastmodified/>" +
            "</D:prop>" +
            "</D:propfind>";

        readonly Uri _rootUri;
        readonly string _basePathPrefix;

        static WebDavRemoteClient()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                if (ServicePointManager.DefaultConnectionLimit < 64)
                    ServicePointManager.DefaultConnectionLimit = 64;
                ServicePointManager.Expect100Continue = false;
            }
            catch { }
        }

        public RemoteSource Source { get; }

        public WebDavRemoteClient(RemoteSource source)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));
            BuildBaseUri(source, out _rootUri, out _basePathPrefix);
        }

        static void BuildBaseUri(RemoteSource source, out Uri rootUri, out string basePathPrefix)
        {
            string rawHost = (source.Host ?? "").Trim();
            if (string.IsNullOrEmpty(rawHost))
                throw new InvalidOperationException("WebDAV host or URL is required.");

            Uri parsed;
            if (rawHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                rawHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                parsed = new Uri(rawHost);
                var ub = new UriBuilder(parsed);
                if (source.Port > 0 && parsed.IsDefaultPort)
                    ub.Port = source.Port;

                string pathPart = parsed.AbsolutePath;
                string extraBase = (source.BasePath ?? "").Trim();
                if ((string.IsNullOrEmpty(pathPart) || pathPart == "/") && !string.IsNullOrEmpty(extraBase) && extraBase != "/")
                    pathPart = extraBase;

                basePathPrefix = NormalizePrefix(pathPart);
                ub.Path = "/";
                ub.Query = "";
                ub.Fragment = "";
                rootUri = ub.Uri;
            }
            else
            {
                string scheme = source.UseHttps ? "https" : "http";
                int port = source.Port > 0 ? source.Port : (source.UseHttps ? 443 : 80);
                var ub = new UriBuilder(scheme, rawHost.Trim('/'), port, "/");
                rootUri = ub.Uri;
                basePathPrefix = NormalizePrefix(source.BasePath);
            }
        }

        static string NormalizePrefix(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Trim() == "/")
                return "";

            string p = RemoteSource.NormalizeUnixPath(path);
            return p == "/" ? "" : p;
        }

        public string NormalizePath(string path) => RemoteSource.NormalizeUnixPath(path);

        public string GetParentPath(string path) => RemoteSource.GetUnixParentPath(path);

        public string TryGetDirectPlayPath(string path) => null;

        public void PrepareDirectPlay(string path) { }

        public Uri BuildItemUri(string virtualPath, bool trailingSlash = false)
        {
            string norm = NormalizePath(virtualPath);
            string combined = string.IsNullOrEmpty(_basePathPrefix)
                ? norm
                : (norm == "/" ? _basePathPrefix : _basePathPrefix + norm);

            string[] segments = combined.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder();
            sb.Append(_rootUri.GetLeftPart(UriPartial.Authority));
            foreach (string seg in segments)
            {
                sb.Append('/');
                sb.Append(Uri.EscapeDataString(seg));
            }

            if (segments.Length == 0 || trailingSlash)
                sb.Append('/');

            return new Uri(sb.ToString(), UriKind.Absolute);
        }

        const int MetadataTimeoutSeconds = 20;
        const int StreamOpenTimeoutSeconds = 20;

        HttpWebRequest CreateRequest(Uri uri, string method, string connectionGroup = null)
        {
            var req = (HttpWebRequest)WebRequest.Create(uri);
            req.Method = method;
            req.UserAgent = "mpv.net-remote/1.0";
            req.AllowAutoRedirect = true;
            req.Timeout = MetadataTimeoutSeconds * 1000;
            req.ReadWriteTimeout = 30000;
            req.KeepAlive = true;

            try
            {
                if (req.ServicePoint.ConnectionLimit < 64)
                    req.ServicePoint.ConnectionLimit = 64;
            }
            catch { }

            if (!string.IsNullOrEmpty(connectionGroup))
                req.ConnectionGroupName = connectionGroup;

            if (!string.IsNullOrEmpty(Source.Username))
            {
                req.Credentials = new NetworkCredential(Source.Username, Source.Password ?? "");
                req.PreAuthenticate = true;
            }

            if (Source.IgnoreTlsErrors)
            {
                req.ServerCertificateValidationCallback = (sender, cert, chain, sslErrors) => true;
            }

            return req;
        }

        public async Task TestConnectionAsync(CancellationToken ct)
        {
            await ListDirectoryAsync("/", ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<RemoteFileItem>> ListDirectoryAsync(string path, CancellationToken ct)
        {
            string norm = NormalizePath(path);
            Uri uri = BuildItemUri(norm, trailingSlash: true);
            byte[] bodyBytes = Encoding.UTF8.GetBytes(PropfindBody);

            HttpWebRequest req = CreateRequest(uri, "PROPFIND", "dav-meta");
            req.CachePolicy = new RequestCachePolicy(RequestCacheLevel.BypassCache);
            req.Headers["Cache-Control"] = "no-cache";
            req.Headers["Depth"] = "1";
            req.ContentType = "application/xml; charset=utf-8";
            req.ContentLength = bodyBytes.Length;

            using (CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(MetadataTimeoutSeconds));
                CancellationToken linkedCt = timeoutCts.Token;

                using (linkedCt.Register(() => { try { req.Abort(); } catch { } }))
                {
                    try
                    {
                        using (Stream reqStream = await req.GetRequestStreamAsync().ConfigureAwait(false))
                            await reqStream.WriteAsync(bodyBytes, 0, bodyBytes.Length, linkedCt).ConfigureAwait(false);

                        string xmlText;
                        using (var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                        using (Stream respStream = resp.GetResponseStream())
                        using (var reader = new StreamReader(respStream, Encoding.UTF8))
                        {
                            xmlText = await reader.ReadToEndAsync().ConfigureAwait(false);
                        }

                        return ParsePropfindResponse(xmlText, norm, _basePathPrefix);
                    }
                    catch (WebException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        throw new TimeoutException($"WebDAV PROPFIND timed out after {MetadataTimeoutSeconds}s.");
                    }
                    catch (ObjectDisposedException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        throw new TimeoutException($"WebDAV PROPFIND timed out after {MetadataTimeoutSeconds}s.");
                    }
                }
            }
        }

        public static List<RemoteFileItem> ParsePropfindResponse(string xmlText, string requestedVirtualPath, string basePathPrefix)
        {
            var items = new List<RemoteFileItem>();
            if (string.IsNullOrWhiteSpace(xmlText))
                return items;

            XDocument doc = XDocument.Parse(xmlText);
            string reqNorm = RemoteSource.NormalizeUnixPath(requestedVirtualPath);
            string reqServerPath = string.IsNullOrEmpty(basePathPrefix)
                ? reqNorm
                : (reqNorm == "/" ? basePathPrefix : basePathPrefix + reqNorm);
            reqServerPath = RemoteSource.NormalizeUnixPath(reqServerPath);

            foreach (XElement resp in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, "response", StringComparison.OrdinalIgnoreCase)))
            {
                XElement hrefEl = resp.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "href", StringComparison.OrdinalIgnoreCase));
                if (hrefEl == null || string.IsNullOrWhiteSpace(hrefEl.Value))
                    continue;

                string rawHref = hrefEl.Value.Trim();
                string decodedPath = ExtractDecodedPath(rawHref);
                string serverNorm = RemoteSource.NormalizeUnixPath(decodedPath);

                // Skip the requested directory itself
                if (string.Equals(serverNorm, reqServerPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                string virtualPath = StripPrefix(serverNorm, basePathPrefix);
                if (string.Equals(virtualPath, reqNorm, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Pick the OK propstat if multiple propstat blocks exist
                XElement prop = FindBestPropElement(resp);
                if (prop == null)
                    continue;

                bool isDir = rawHref.EndsWith("/", StringComparison.Ordinal);
                XElement resType = prop.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "resourcetype", StringComparison.OrdinalIgnoreCase));
                if (resType != null && resType.Elements().Any(e => string.Equals(e.Name.LocalName, "collection", StringComparison.OrdinalIgnoreCase)))
                    isDir = true;

                long size = -1;
                XElement lenEl = prop.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "getcontentlength", StringComparison.OrdinalIgnoreCase));
                if (lenEl != null && long.TryParse(lenEl.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSize))
                    size = parsedSize;

                DateTime? mod = null;
                XElement modEl = prop.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "getlastmodified", StringComparison.OrdinalIgnoreCase));
                if (modEl != null && DateTimeOffset.TryParse(modEl.Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
                    mod = dto.UtcDateTime;

                string name = ExtractFileName(virtualPath);
                if (string.IsNullOrEmpty(name))
                    continue;

                items.Add(new RemoteFileItem
                {
                    Name = name,
                    FullPath = virtualPath,
                    IsDirectory = isDir,
                    Size = isDir ? -1 : size,
                    ModifiedTime = mod
                });
            }

            return items;
        }

        static XElement FindBestPropElement(XElement responseEl)
        {
            var propstats = responseEl.Elements()
                .Where(e => string.Equals(e.Name.LocalName, "propstat", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (XElement ps in propstats)
            {
                XElement status = ps.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "status", StringComparison.OrdinalIgnoreCase));
                if (status != null && status.Value.Contains(" 200 "))
                {
                    XElement prop = ps.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "prop", StringComparison.OrdinalIgnoreCase));
                    if (prop != null)
                        return prop;
                }
            }

            return propstats
                .Select(ps => ps.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "prop", StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(p => p != null);
        }

        static string ExtractDecodedPath(string rawHref)
        {
            string pathPart = rawHref;
            if (Uri.TryCreate(rawHref, UriKind.Absolute, out Uri abs))
                pathPart = abs.AbsolutePath;

            int qIdx = pathPart.IndexOf('?');
            if (qIdx >= 0)
                pathPart = pathPart.Substring(0, qIdx);

            try { return Uri.UnescapeDataString(pathPart); }
            catch { return pathPart; }
        }

        static string StripPrefix(string serverNorm, string basePathPrefix)
        {
            if (string.IsNullOrEmpty(basePathPrefix))
                return serverNorm;

            if (string.Equals(serverNorm, basePathPrefix, StringComparison.OrdinalIgnoreCase))
                return "/";

            string prefixWithSlash = basePathPrefix + "/";
            if (serverNorm.StartsWith(prefixWithSlash, StringComparison.OrdinalIgnoreCase))
                return serverNorm.Substring(basePathPrefix.Length);

            return serverNorm;
        }

        static string ExtractFileName(string virtualPath)
        {
            string trimmed = (virtualPath ?? "").Trim('/');
            if (string.IsNullOrEmpty(trimmed))
                return "";

            int slash = trimmed.LastIndexOf('/');
            return slash >= 0 ? trimmed.Substring(slash + 1) : trimmed;
        }

        public async Task<long> GetFileSizeAsync(string path, CancellationToken ct)
        {
            Uri uri = BuildItemUri(path, trailingSlash: false);
            HttpWebRequest req = CreateRequest(uri, "HEAD", "dav-meta");
            req.CachePolicy = new RequestCachePolicy(RequestCacheLevel.BypassCache);
            req.Headers["Cache-Control"] = "no-cache";

            using (CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(MetadataTimeoutSeconds));
                using (timeoutCts.Token.Register(() => { try { req.Abort(); } catch { } }))
                {
                    try
                    {
                        using (var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                            return resp.ContentLength;
                    }
                    catch
                    {
                        return -1;
                    }
                }
            }
        }

        public async Task<RemoteStreamHandle> OpenReadAsync(string path, long offset, long? length, CancellationToken ct)
        {
            Uri uri = BuildItemUri(path, trailingSlash: false);
            HttpWebRequest req = CreateRequest(uri, "GET", "dav-stream");

            if (offset > 0 || length.HasValue)
            {
                if (length.HasValue && length.Value > 0)
                    req.AddRange(offset, offset + length.Value - 1);
                else
                    req.AddRange(offset);
            }

            CancellationTokenRegistration reg = ct.Register(() => { try { req.Abort(); } catch { } });
            HttpWebResponse resp = null;
            try
            {
                using (CancellationTokenSource openTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    openTimeoutCts.CancelAfter(TimeSpan.FromSeconds(StreamOpenTimeoutSeconds));
                    using (openTimeoutCts.Token.Register(() => { try { req.Abort(); } catch { } }))
                    {
                        try
                        {
                            resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false);
                        }
                        catch (WebException) when (openTimeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            throw new TimeoutException($"WebDAV GET timed out after {StreamOpenTimeoutSeconds}s.");
                        }
                    }
                }

                Stream stream = resp.GetResponseStream();
                long contentLen = resp.ContentLength;
                string contentType = resp.ContentType;

                HttpWebRequest capturedReq = req;
                HttpWebResponse capturedResp = resp;
                CancellationTokenRegistration capturedReg = reg;
                return new RemoteStreamHandle(stream, contentLen, contentType, () =>
                {
                    try { capturedReg.Dispose(); } catch { }
                    // Abort BEFORE disposing so partially read Range streams release the
                    // ServicePoint connection immediately instead of draining unread bytes.
                    try { capturedReq.Abort(); } catch { }
                    try { capturedResp.Dispose(); } catch { }
                });
            }
            catch
            {
                try { reg.Dispose(); } catch { }
                try { req.Abort(); } catch { }
                try { resp?.Dispose(); } catch { }
                throw;
            }
        }

        public async Task DeleteAsync(string path, bool isDirectory, CancellationToken ct)
        {
            string norm = NormalizePath(path);
            if (norm == "/")
                throw new InvalidOperationException("Cannot delete root directory.");

            Uri uri = BuildItemUri(norm, trailingSlash: isDirectory);
            HttpWebRequest req = CreateRequest(uri, "DELETE", "dav-meta");

            using (CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(MetadataTimeoutSeconds));
                using (timeoutCts.Token.Register(() => { try { req.Abort(); } catch { } }))
                {
                    try
                    {
                        using (var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                        {
                            int code = (int)resp.StatusCode;
                            if (code < 200 || code >= 300)
                                throw new WebException($"WebDAV DELETE failed with HTTP {code}.");
                        }
                    }
                    catch (WebException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        throw new TimeoutException($"WebDAV DELETE timed out after {MetadataTimeoutSeconds}s.");
                    }
                }
            }
        }

        public void Dispose()
        {
        }
    }
}
