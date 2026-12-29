
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using FluentFTP;

namespace mpvnet.Remote.Clients
{
    public sealed class FtpRemoteClient : IRemoteFileClient
    {
        public RemoteSource Source { get; }

        public FtpRemoteClient(RemoteSource source)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));
        }

        public string NormalizePath(string path) => RemoteSource.NormalizeUnixPath(path);

        public string GetParentPath(string path) => RemoteSource.GetUnixParentPath(path);

        public string TryGetDirectPlayPath(string path) => null;

        public void PrepareDirectPlay(string path) { }

        AsyncFtpClient CreateClient()
        {
            string host = (Source.Host ?? "").Trim();
            if (host.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase))
                host = host.Substring(6).TrimEnd('/');
            else if (host.StartsWith("ftps://", StringComparison.OrdinalIgnoreCase))
                host = host.Substring(7).TrimEnd('/');

            if (string.IsNullOrEmpty(host))
                throw new InvalidOperationException("FTP host is required.");

            var config = new FtpConfig
            {
                ConnectTimeout = 15000,
                ReadTimeout = 30000,
                DataConnectionConnectTimeout = 15000,
                DataConnectionReadTimeout = 30000,
                DataConnectionType = Source.FtpPassive
                    ? FtpDataConnectionType.AutoPassive
                    : FtpDataConnectionType.AutoActive,
                ValidateAnyCertificate = Source.IgnoreTlsErrors
            };

            switch (Source.FtpEncryption)
            {
                case FtpEncryptionMode.ExplicitTls:
                    config.EncryptionMode = FluentFTP.FtpEncryptionMode.Explicit;
                    break;
                case FtpEncryptionMode.ImplicitTls:
                    config.EncryptionMode = FluentFTP.FtpEncryptionMode.Implicit;
                    break;
                default:
                    config.EncryptionMode = FluentFTP.FtpEncryptionMode.None;
                    break;
            }

            string user = string.IsNullOrEmpty(Source.Username) ? "anonymous" : Source.Username;
            string pass = string.IsNullOrEmpty(Source.Username) ? "anonymous@mpvnet" : (Source.Password ?? "");

            var client = new AsyncFtpClient(host, new NetworkCredential(user, pass), Source.EffectivePort, config);

            string enc = (Source.FtpEncoding ?? "auto").Trim().ToLowerInvariant();
            if (enc == "utf-8" || enc == "utf8")
                client.Encoding = Encoding.UTF8;
            else if (enc == "gbk" || enc == "gb2312" || enc == "gb18030")
                client.Encoding = Encoding.GetEncoding(936);

            return client;
        }

        string MapToServerPath(string virtualPath)
        {
            string basePath = string.IsNullOrWhiteSpace(Source.BasePath)
                ? "/"
                : RemoteSource.NormalizeUnixPath(Source.BasePath);
            string norm = NormalizePath(virtualPath);
            if (basePath == "/")
                return norm;

            return norm == "/" ? basePath : RemoteSource.CombineUnixPath(basePath, norm.TrimStart('/'));
        }

        public async Task TestConnectionAsync(CancellationToken ct)
        {
            using (AsyncFtpClient client = CreateClient())
            {
                await client.Connect(ct).ConfigureAwait(false);
                string serverPath = MapToServerPath("/");
                await client.GetListing(serverPath, ct).ConfigureAwait(false);
            }
        }

        public async Task<IReadOnlyList<RemoteFileItem>> ListDirectoryAsync(string path, CancellationToken ct)
        {
            string norm = NormalizePath(path);
            string serverPath = MapToServerPath(norm);

            using (AsyncFtpClient client = CreateClient())
            {
                await client.Connect(ct).ConfigureAwait(false);
                FtpListItem[] listing = await client.GetListing(serverPath, ct).ConfigureAwait(false);

                var items = new List<RemoteFileItem>();
                foreach (FtpListItem entry in listing)
                {
                    if (entry == null || string.IsNullOrEmpty(entry.Name) || entry.Name == "." || entry.Name == "..")
                        continue;

                    bool isDir = entry.Type == FtpObjectType.Directory;
                    if (entry.Type == FtpObjectType.Link && entry.LinkObject != null)
                        isDir = entry.LinkObject.Type == FtpObjectType.Directory;

                    DateTime? mod = entry.Modified != DateTime.MinValue ? (DateTime?)entry.Modified : null;

                    items.Add(new RemoteFileItem
                    {
                        Name = entry.Name,
                        FullPath = RemoteSource.CombineUnixPath(norm, entry.Name),
                        IsDirectory = isDir,
                        Size = isDir ? -1 : entry.Size,
                        ModifiedTime = mod
                    });
                }

                return items;
            }
        }

        public async Task<long> GetFileSizeAsync(string path, CancellationToken ct)
        {
            string serverPath = MapToServerPath(path);
            using (AsyncFtpClient client = CreateClient())
            {
                await client.Connect(ct).ConfigureAwait(false);
                return await client.GetFileSize(serverPath, -1, ct).ConfigureAwait(false);
            }
        }

        public async Task<RemoteStreamHandle> OpenReadAsync(string path, long offset, long? length, CancellationToken ct)
        {
            string serverPath = MapToServerPath(path);
            AsyncFtpClient client = CreateClient();
            try
            {
                await client.Connect(ct).ConfigureAwait(false);
                long fileSize = await client.GetFileSize(serverPath, -1, ct).ConfigureAwait(false);
                Stream stream = await client.OpenRead(serverPath, FtpDataType.Binary, offset, false, ct).ConfigureAwait(false);

                long remaining = fileSize >= 0 ? Math.Max(0, fileSize - offset) : -1;
                if (length.HasValue && remaining >= 0 && length.Value < remaining)
                    remaining = length.Value;

                var capturedClient = client;
                return new RemoteStreamHandle(stream, remaining, "application/octet-stream", () =>
                {
                    try { capturedClient.Dispose(); } catch { }
                });
            }
            catch
            {
                try { client.Dispose(); } catch { }
                throw;
            }
        }

        public async Task DeleteAsync(string path, bool isDirectory, CancellationToken ct)
        {
            string norm = NormalizePath(path);
            if (norm == "/")
                throw new InvalidOperationException("Cannot delete root directory.");

            string serverPath = MapToServerPath(norm);
            using (AsyncFtpClient client = CreateClient())
            {
                await client.Connect(ct).ConfigureAwait(false);
                if (isDirectory)
                    await client.DeleteDirectory(serverPath, ct).ConfigureAwait(false);
                else
                    await client.DeleteFile(serverPath, ct).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
        }
    }
}
