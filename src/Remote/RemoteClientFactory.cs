
using System;

using mpvnet.Remote.Clients;

namespace mpvnet.Remote
{
    public static class RemoteClientFactory
    {
        public static IRemoteFileClient Create(RemoteSource source)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            switch (source.Protocol)
            {
                case RemoteProtocol.Smb:
                    return new SmbRemoteClient(source);
                case RemoteProtocol.WebDav:
                    return new WebDavRemoteClient(source);
                case RemoteProtocol.Ftp:
                    return new FtpRemoteClient(source);
                case RemoteProtocol.Sftp:
                    return new SftpRemoteClient(source);
                default:
                    throw new NotSupportedException($"Unsupported protocol: {source.Protocol}");
            }
        }
    }
}
