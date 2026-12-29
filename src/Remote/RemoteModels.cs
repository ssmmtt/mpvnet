
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;

namespace mpvnet.Remote
{
    public enum RemoteProtocol
    {
        Smb,
        WebDav,
        Ftp,
        Sftp
    }

    public enum FtpEncryptionMode
    {
        None,
        ExplicitTls,
        ImplicitTls
    }

    public enum SftpAuthMode
    {
        Password,
        PrivateKey
    }

    [Serializable]
    public class RemoteSource
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        public RemoteProtocol Protocol { get; set; } = RemoteProtocol.Smb;
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public string ShareName { get; set; } = "";
        public string Domain { get; set; } = "";
        public string BasePath { get; set; } = "/";
        public bool UseHttps { get; set; } = true;
        public bool IgnoreTlsErrors { get; set; }
        public FtpEncryptionMode FtpEncryption { get; set; } = FtpEncryptionMode.None;
        public bool FtpPassive { get; set; } = true;
        public string FtpEncoding { get; set; } = "auto";
        public SftpAuthMode SftpAuth { get; set; } = SftpAuthMode.Password;
        public string PrivateKeyPath { get; set; } = "";
        public string Username { get; set; } = "";
        public string EncryptedPassword { get; set; } = "";
        public string EncryptedKeyPassphrase { get; set; } = "";
        public string EncryptedPrivateKeyContent { get; set; } = "";
        public string LastPath { get; set; } = "";

        [XmlIgnore]
        public string Password { get; set; } = "";

        [XmlIgnore]
        public string KeyPassphrase { get; set; } = "";

        [XmlIgnore]
        public string PrivateKeyContent { get; set; } = "";

        [XmlIgnore]
        public int EffectivePort
        {
            get
            {
                if (Port > 0 && Port <= 65535)
                    return Port;

                switch (Protocol)
                {
                    case RemoteProtocol.Smb:
                        return 445;
                    case RemoteProtocol.WebDav:
                        return UseHttps ? 443 : 80;
                    case RemoteProtocol.Ftp:
                        return FtpEncryption == FtpEncryptionMode.ImplicitTls ? 990 : 21;
                    case RemoteProtocol.Sftp:
                        return 22;
                    default:
                        return 0;
                }
            }
        }

        [XmlIgnore]
        public string ProtocolBadge
        {
            get
            {
                switch (Protocol)
                {
                    case RemoteProtocol.Smb: return "SMB";
                    case RemoteProtocol.WebDav: return "DAV";
                    case RemoteProtocol.Ftp: return FtpEncryption == FtpEncryptionMode.None ? "FTP" : "FTPS";
                    case RemoteProtocol.Sftp: return "SFTP";
                    default: return Protocol.ToString().ToUpperInvariant();
                }
            }
        }

        [XmlIgnore]
        public string BadgeBackground
        {
            get
            {
                switch (Protocol)
                {
                    case RemoteProtocol.Smb: return "#2B7A78";
                    case RemoteProtocol.WebDav: return "#3C7DC8";
                    case RemoteProtocol.Ftp: return "#C27D2E";
                    case RemoteProtocol.Sftp: return "#7B4EB2";
                    default: return "#555555";
                }
            }
        }

        [XmlIgnore]
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Summary : Name.Trim();

        [XmlIgnore]
        public string Summary
        {
            get
            {
                string host = (Host ?? "").Trim();
                switch (Protocol)
                {
                    case RemoteProtocol.Smb:
                        return string.IsNullOrWhiteSpace(ShareName)
                            ? @"\\" + host.TrimStart('\\')
                            : @"\\" + host.TrimStart('\\') + @"\" + ShareName.Trim('\\', '/');
                    case RemoteProtocol.WebDav:
                        if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            host.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                            return host;
                        string scheme = UseHttps ? "https" : "http";
                        return Port > 0 ? $"{scheme}://{host}:{Port}" : $"{scheme}://{host}";
                    case RemoteProtocol.Ftp:
                    case RemoteProtocol.Sftp:
                        return $"{host}:{EffectivePort}";
                    default:
                        return host;
                }
            }
        }

        public RemoteSource Clone()
        {
            return new RemoteSource
            {
                Id = Id,
                Name = Name,
                Protocol = Protocol,
                Host = Host,
                Port = Port,
                ShareName = ShareName,
                Domain = Domain,
                BasePath = BasePath,
                UseHttps = UseHttps,
                IgnoreTlsErrors = IgnoreTlsErrors,
                FtpEncryption = FtpEncryption,
                FtpPassive = FtpPassive,
                FtpEncoding = FtpEncoding,
                SftpAuth = SftpAuth,
                PrivateKeyPath = PrivateKeyPath,
                Username = Username,
                EncryptedPassword = EncryptedPassword,
                EncryptedKeyPassphrase = EncryptedKeyPassphrase,
                EncryptedPrivateKeyContent = EncryptedPrivateKeyContent,
                LastPath = LastPath,
                Password = Password,
                KeyPassphrase = KeyPassphrase,
                PrivateKeyContent = PrivateKeyContent
            };
        }

        public static string NormalizeUnixPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "/";

            string cleaned = path.Replace('\\', '/').Trim();
            while (cleaned.Contains("//"))
                cleaned = cleaned.Replace("//", "/");

            if (!cleaned.StartsWith("/", StringComparison.Ordinal))
                cleaned = "/" + cleaned;

            if (cleaned.Length > 1 && cleaned.EndsWith("/", StringComparison.Ordinal))
                cleaned = cleaned.TrimEnd('/');

            return cleaned;
        }

        public static string GetUnixParentPath(string path)
        {
            string norm = NormalizeUnixPath(path);
            if (norm == "/")
                return "/";

            int idx = norm.LastIndexOf('/');
            if (idx <= 0)
                return "/";

            return norm.Substring(0, idx);
        }

        public static string CombineUnixPath(string parent, string child)
        {
            string p = NormalizeUnixPath(parent);
            string c = (child ?? "").Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(c))
                return p;

            return p == "/" ? "/" + c : p + "/" + c;
        }
    }

    public class RemoteFileItem : INotifyPropertyChanged
    {
        static readonly HashSet<string> ExtraSubtitleTypes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "vtt", "lrc" };

        bool _isPlaying;
        System.Windows.Media.ImageSource _thumbnail;
        bool _isThumbnailLoading;

        public string Name { get; set; } = "";
        public string FullPath { get; set; } = "/";
        public bool IsDirectory { get; set; }
        public long Size { get; set; } = -1;
        public DateTime? ModifiedTime { get; set; }

        public string Extension => IsDirectory ? "" : (Name ?? "").Ext();

        public bool IsVideo => !IsDirectory && CorePlayer.VideoTypes.Contains(Extension);
        public bool IsAudio => !IsDirectory && CorePlayer.AudioTypes.Contains(Extension);
        public bool IsImage => !IsDirectory && CorePlayer.ImageTypes.Contains(Extension);
        public bool IsMedia => IsVideo || IsAudio || IsImage;

        public bool IsSubtitle => !IsDirectory &&
            (CorePlayer.SubtitleTypes.Contains(Extension) || ExtraSubtitleTypes.Contains(Extension));

        public bool IsPlaying
        {
            get => _isPlaying;
            set
            {
                if (_isPlaying == value)
                    return;

                _isPlaying = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPlaying)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconText)));
            }
        }

        public System.Windows.Media.ImageSource Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (ReferenceEquals(_thumbnail, value))
                    return;

                _thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasThumbnail)));
            }
        }

        public bool HasThumbnail => _thumbnail != null;

        public bool IsThumbnailLoading
        {
            get => _isThumbnailLoading;
            set
            {
                if (_isThumbnailLoading == value)
                    return;

                _isThumbnailLoading = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsThumbnailLoading)));
            }
        }

        public string ItemKind
        {
            get
            {
                if (IsDirectory) return "Folder";
                if (IsVideo) return "Video";
                if (IsAudio) return "Audio";
                if (IsImage) return "Image";
                if (IsSubtitle) return "Subtitle";
                return "File";
            }
        }

        public string ExtensionBadgeText
        {
            get
            {
                if (IsDirectory)
                    return "";

                string ext = Extension;
                if (string.IsNullOrEmpty(ext))
                    return "";

                string upper = ext.ToUpperInvariant();
                return upper.Length > 6 ? upper.Substring(0, 6) : upper;
            }
        }

        public string IconTooltipText
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(TypeText))
                    parts.Add(TypeText);
                if (!string.IsNullOrWhiteSpace(SizeText))
                    parts.Add(SizeText);
                if (!string.IsNullOrWhiteSpace(ModifiedText))
                    parts.Add(ModifiedText);

                string meta = string.Join(" · ", parts);
                return string.IsNullOrEmpty(meta) ? (Name ?? "") : (Name ?? "") + "\n" + meta;
            }
        }

        public string IconText
        {
            get
            {
                if (IsPlaying) return "▶";
                if (IsDirectory) return "📁";
                if (IsVideo) return "🎬";
                if (IsAudio) return "🎵";
                if (IsImage) return "🖼";
                if (IsSubtitle) return "💬";
                return "📄";
            }
        }

        public string TypeText => IsDirectory
            ? I18n._("Folder")
            : (string.IsNullOrEmpty(Extension) ? I18n._("File") : Extension.ToUpperInvariant());

        public string SizeText => IsDirectory || Size < 0 ? "" : FormatSize(Size);

        public string ModifiedText => ModifiedTime.HasValue
            ? ModifiedTime.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : "";

        public event PropertyChangedEventHandler PropertyChanged;

        public static string FormatSize(long bytes)
        {
            if (bytes < 0)
                return "";

            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double val = bytes;
            int idx = 0;

            while (val >= 1024 && idx < units.Length - 1)
            {
                val /= 1024;
                idx++;
            }

            return idx == 0 ? $"{bytes} B" : $"{val:0.##} {units[idx]}";
        }
    }

    public sealed class RemoteStreamHandle : IDisposable
    {
        Action _onDispose;
        int _disposed;

        public Stream Stream { get; }
        public long Length { get; }
        public string ContentType { get; }

        public RemoteStreamHandle(Stream stream, long length, string contentType = "application/octet-stream", Action onDispose = null)
        {
            Stream = stream ?? throw new ArgumentNullException(nameof(stream));
            Length = length;
            ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
            _onDispose = onDispose;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { Stream.Dispose(); } catch { }
            try { _onDispose?.Invoke(); } catch { }
            _onDispose = null;
        }
    }

    public interface IRemoteFileClient : IDisposable
    {
        RemoteSource Source { get; }
        string NormalizePath(string path);
        string GetParentPath(string path);
        Task TestConnectionAsync(CancellationToken ct);
        Task<IReadOnlyList<RemoteFileItem>> ListDirectoryAsync(string path, CancellationToken ct);
        Task<long> GetFileSizeAsync(string path, CancellationToken ct);
        Task<RemoteStreamHandle> OpenReadAsync(string path, long offset, long? length, CancellationToken ct);
        Task DeleteAsync(string path, bool isDirectory, CancellationToken ct);
        string TryGetDirectPlayPath(string path);
        void PrepareDirectPlay(string path);
    }
}
