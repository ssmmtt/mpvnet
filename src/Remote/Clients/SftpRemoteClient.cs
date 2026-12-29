
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace mpvnet.Remote.Clients
{
    public sealed class SftpRemoteClient : IRemoteFileClient
    {
        public RemoteSource Source { get; }

        public SftpRemoteClient(RemoteSource source)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));
        }

        public string NormalizePath(string path) => RemoteSource.NormalizeUnixPath(path);

        public string GetParentPath(string path) => RemoteSource.GetUnixParentPath(path);

        public string TryGetDirectPlayPath(string path) => null;

        public void PrepareDirectPlay(string path) { }

        SftpClient CreateClient()
        {
            string host = (Source.Host ?? "").Trim();
            if (host.StartsWith("sftp://", StringComparison.OrdinalIgnoreCase))
                host = host.Substring(7).TrimEnd('/');

            if (string.IsNullOrEmpty(host))
                throw new InvalidOperationException("SFTP host is required.");

            string username = (Source.Username ?? "").Trim();
            if (string.IsNullOrEmpty(username))
                throw new InvalidOperationException("SFTP username is required.");

            var authMethods = new List<AuthenticationMethod>();

            if (Source.SftpAuth == SftpAuthMode.PrivateKey)
            {
                PrivateKeyFile keyFile;
                if (!string.IsNullOrEmpty(Source.PrivateKeyContent))
                {
                    byte[] keyBytes = Encoding.UTF8.GetBytes(Source.PrivateKeyContent);
                    using (var ms = new MemoryStream(keyBytes, writable: false))
                    {
                        keyFile = string.IsNullOrEmpty(Source.KeyPassphrase)
                            ? new PrivateKeyFile(ms)
                            : new PrivateKeyFile(ms, Source.KeyPassphrase);
                    }
                }
                else
                {
                    string keyPath = (Source.PrivateKeyPath ?? "").Trim();
                    if (string.IsNullOrEmpty(keyPath) || !File.Exists(keyPath))
                        throw new FileNotFoundException("SSH private key file not found.", keyPath);

                    keyFile = string.IsNullOrEmpty(Source.KeyPassphrase)
                        ? new PrivateKeyFile(keyPath)
                        : new PrivateKeyFile(keyPath, Source.KeyPassphrase);
                }

                authMethods.Add(new PrivateKeyAuthenticationMethod(username, keyFile));
            }
            else
            {
                string pwd = Source.Password ?? "";
                authMethods.Add(new PasswordAuthenticationMethod(username, pwd));

                var kbd = new KeyboardInteractiveAuthenticationMethod(username);
                kbd.AuthenticationPrompt += (sender, e) =>
                {
                    foreach (var prompt in e.Prompts)
                        prompt.Response = pwd;
                };
                authMethods.Add(kbd);
            }

            var connInfo = new ConnectionInfo(host, Source.EffectivePort, username, authMethods.ToArray())
            {
                Timeout = TimeSpan.FromSeconds(15)
            };

            var client = new SftpClient(connInfo);
            client.OperationTimeout = TimeSpan.FromSeconds(30);
            client.BufferSize = 64 * 1024;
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
            using (SftpClient client = CreateClient())
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
                string serverPath = MapToServerPath("/");
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!client.Exists(serverPath))
                        throw new DirectoryNotFoundException($"Remote SFTP directory not found: {serverPath}");
                }, ct).ConfigureAwait(false);
            }
        }

        public async Task<IReadOnlyList<RemoteFileItem>> ListDirectoryAsync(string path, CancellationToken ct)
        {
            string norm = NormalizePath(path);
            string serverPath = MapToServerPath(norm);

            using (SftpClient client = CreateClient())
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);

                return await Task.Run<IReadOnlyList<RemoteFileItem>>(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    var items = new List<RemoteFileItem>();

                    foreach (ISftpFile entry in client.ListDirectory(serverPath))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (entry == null || string.IsNullOrEmpty(entry.Name) || entry.Name == "." || entry.Name == "..")
                            continue;

                        bool isDir = entry.IsDirectory;
                        long size = entry.Length;

                        if (entry.IsSymbolicLink)
                        {
                            try
                            {
                                SftpFileAttributes attrs = client.GetAttributes(entry.FullName);
                                isDir = attrs.IsDirectory;
                                size = attrs.Size;
                            }
                            catch { }
                        }

                        items.Add(new RemoteFileItem
                        {
                            Name = entry.Name,
                            FullPath = RemoteSource.CombineUnixPath(norm, entry.Name),
                            IsDirectory = isDir,
                            Size = isDir ? -1 : size,
                            ModifiedTime = entry.LastWriteTimeUtc
                        });
                    }

                    return items;
                }, ct).ConfigureAwait(false);
            }
        }

        public async Task<long> GetFileSizeAsync(string path, CancellationToken ct)
        {
            string serverPath = MapToServerPath(path);
            using (SftpClient client = CreateClient())
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
                return await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return client.GetAttributes(serverPath).Size;
                }, ct).ConfigureAwait(false);
            }
        }

        public async Task<RemoteStreamHandle> OpenReadAsync(string path, long offset, long? length, CancellationToken ct)
        {
            string serverPath = MapToServerPath(path);
            SftpClient client = CreateClient();
            try
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);

                SftpFileStream stream = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    SftpFileStream s = client.OpenRead(serverPath);
                    if (offset > 0)
                        s.Seek(offset, SeekOrigin.Begin);
                    return s;
                }, ct).ConfigureAwait(false);

                long total = stream.Length;
                long remaining = Math.Max(0, total - offset);
                if (length.HasValue && length.Value < remaining)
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
            using (SftpClient client = CreateClient())
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (isDirectory)
                        DeleteDirectoryRecursive(client, serverPath, ct);
                    else
                        client.DeleteFile(serverPath);
                }, ct).ConfigureAwait(false);
            }
        }

        static void DeleteDirectoryRecursive(SftpClient client, string serverPath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            foreach (ISftpFile entry in client.ListDirectory(serverPath))
            {
                ct.ThrowIfCancellationRequested();
                if (entry == null || string.IsNullOrEmpty(entry.Name) || entry.Name == "." || entry.Name == "..")
                    continue;

                // Never traverse into symlinks — unlink the symlink itself.
                if (entry.IsSymbolicLink)
                    client.DeleteFile(entry.FullName);
                else if (entry.IsDirectory)
                    DeleteDirectoryRecursive(client, entry.FullName, ct);
                else
                    client.DeleteFile(entry.FullName);
            }

            client.DeleteDirectory(serverPath);
        }

        public void Dispose()
        {
        }
    }
}
