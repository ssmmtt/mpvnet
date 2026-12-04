
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Serialization;

using static mpvnet.Global;

namespace mpvnet.Remote
{
    /// <summary>
    /// Portable AES-256-CBC + HMAC-SHA256 (Encrypt-then-MAC) protector backed by a
    /// random key file stored inside the mpv.net config folder so the entire config
    /// folder can be migrated cleanly across machines.
    /// </summary>
    public static class RemoteSecretProtector
    {
        const string Prefix = "aes:";
        const byte FormatVersion = 1;
        const int KeyPartLength = 32; // 256-bit AES key + 256-bit HMAC key
        const int IvLength = 16;
        const int MacLength = 32;
        const string KeyFileName = "remote-secret.key";

        static readonly object KeyLock = new object();

        public static string GetKeyFilePath(string configDir = null)
        {
            string dir = string.IsNullOrWhiteSpace(configDir) ? Core.ConfigFolder : configDir;
            return Path.Combine(dir, KeyFileName);
        }

        static void LoadOrCreateKeys(string configDir, bool createIfMissing, out byte[] encKey, out byte[] macKey)
        {
            encKey = null;
            macKey = null;

            string keyPath = GetKeyFilePath(configDir);
            lock (KeyLock)
            {
                byte[] master = null;
                if (File.Exists(keyPath))
                {
                    try
                    {
                        string raw = File.ReadAllText(keyPath, Encoding.ASCII).Trim();
                        byte[] parsed = Convert.FromBase64String(raw);
                        if (parsed.Length == KeyPartLength * 2)
                            master = parsed;
                    }
                    catch { }
                }

                if (master == null)
                {
                    if (!createIfMissing)
                        return;

                    string dir = Path.GetDirectoryName(keyPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    master = new byte[KeyPartLength * 2];
                    using (var rng = RandomNumberGenerator.Create())
                        rng.GetBytes(master);

                    string tmpPath = keyPath + ".tmp";
                    try
                    {
                        File.WriteAllText(tmpPath, Convert.ToBase64String(master), Encoding.ASCII);
                        if (File.Exists(keyPath))
                            File.Replace(tmpPath, keyPath, null);
                        else
                            File.Move(tmpPath, keyPath);
                    }
                    finally
                    {
                        try
                        {
                            if (File.Exists(tmpPath))
                                File.Delete(tmpPath);
                        }
                        catch { }
                    }
                }

                encKey = new byte[KeyPartLength];
                macKey = new byte[KeyPartLength];
                Buffer.BlockCopy(master, 0, encKey, 0, KeyPartLength);
                Buffer.BlockCopy(master, KeyPartLength, macKey, 0, KeyPartLength);
            }
        }

        public static string Protect(string plainText, string configDir = null)
        {
            if (string.IsNullOrEmpty(plainText))
                return "";

            LoadOrCreateKeys(configDir, createIfMissing: true, out byte[] encKey, out byte[] macKey);

            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
            byte[] iv = new byte[IvLength];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(iv);

            byte[] cipherBytes;
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = encKey;
                aes.IV = iv;

                using (ICryptoTransform encryptor = aes.CreateEncryptor())
                    cipherBytes = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
            }

            // Compute HMAC-SHA256 over (version || iv || ciphertext)
            byte[] macInput = new byte[1 + IvLength + cipherBytes.Length];
            macInput[0] = FormatVersion;
            Buffer.BlockCopy(iv, 0, macInput, 1, IvLength);
            Buffer.BlockCopy(cipherBytes, 0, macInput, 1 + IvLength, cipherBytes.Length);

            byte[] mac;
            using (var hmac = new HMACSHA256(macKey))
                mac = hmac.ComputeHash(macInput);

            // Payload: version[1] || iv[16] || mac[32] || ciphertext[N]
            byte[] payload = new byte[1 + IvLength + MacLength + cipherBytes.Length];
            payload[0] = FormatVersion;
            Buffer.BlockCopy(iv, 0, payload, 1, IvLength);
            Buffer.BlockCopy(mac, 0, payload, 1 + IvLength, MacLength);
            Buffer.BlockCopy(cipherBytes, 0, payload, 1 + IvLength + MacLength, cipherBytes.Length);

            return Prefix + Convert.ToBase64String(payload);
        }

        public static string Unprotect(string protectedText, string configDir = null)
        {
            if (string.IsNullOrWhiteSpace(protectedText))
                return "";

            if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
                return "";

            try
            {
                LoadOrCreateKeys(configDir, createIfMissing: false, out byte[] encKey, out byte[] macKey);
                if (encKey == null || macKey == null)
                    return "";

                byte[] payload = Convert.FromBase64String(protectedText.Substring(Prefix.Length));
                int headerLen = 1 + IvLength + MacLength;
                if (payload.Length <= headerLen || payload[0] != FormatVersion)
                    return "";

                int cipherLen = payload.Length - headerLen;
                byte[] iv = new byte[IvLength];
                byte[] expectedMac = new byte[MacLength];
                byte[] cipherBytes = new byte[cipherLen];

                Buffer.BlockCopy(payload, 1, iv, 0, IvLength);
                Buffer.BlockCopy(payload, 1 + IvLength, expectedMac, 0, MacLength);
                Buffer.BlockCopy(payload, headerLen, cipherBytes, 0, cipherLen);

                byte[] macInput = new byte[1 + IvLength + cipherLen];
                macInput[0] = payload[0];
                Buffer.BlockCopy(iv, 0, macInput, 1, IvLength);
                Buffer.BlockCopy(cipherBytes, 0, macInput, 1 + IvLength, cipherLen);

                byte[] actualMac;
                using (var hmac = new HMACSHA256(macKey))
                    actualMac = hmac.ComputeHash(macInput);

                if (!FixedTimeEquals(expectedMac, actualMac))
                    return "";

                using (var aes = Aes.Create())
                {
                    aes.KeySize = 256;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = encKey;
                    aes.IV = iv;

                    using (ICryptoTransform decryptor = aes.CreateDecryptor())
                    {
                        byte[] plainBytes = decryptor.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
                        return Encoding.UTF8.GetString(plainBytes);
                    }
                }
            }
            catch
            {
                return "";
            }
        }

        static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= a[i] ^ b[i];

            return diff == 0;
        }
    }

    [Serializable]
    [XmlRoot("RemoteSources")]
    public class RemoteSourceCollection
    {
        [XmlElement("Source")]
        public List<RemoteSource> Items { get; set; } = new List<RemoteSource>();
    }

    public static class RemoteSourceStore
    {
        static readonly object SyncLock = new object();

        public static string DefaultFilePath => Core.ConfigFolder + "remote-sources.xml";

        public static List<RemoteSource> Load(string filePath = null)
        {
            string path = string.IsNullOrEmpty(filePath) ? DefaultFilePath : filePath;
            string configDir = Path.GetDirectoryName(path);

            lock (SyncLock)
            {
                if (!File.Exists(path))
                    return new List<RemoteSource>();

                try
                {
                    var serializer = new XmlSerializer(typeof(RemoteSourceCollection));
                    RemoteSourceCollection collection;

                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                        collection = serializer.Deserialize(fs) as RemoteSourceCollection;

                    var items = collection?.Items ?? new List<RemoteSource>();
                    foreach (RemoteSource item in items)
                    {
                        if (string.IsNullOrWhiteSpace(item.Id))
                            item.Id = Guid.NewGuid().ToString("N");

                        item.Password = RemoteSecretProtector.Unprotect(item.EncryptedPassword, configDir);
                        item.KeyPassphrase = RemoteSecretProtector.Unprotect(item.EncryptedKeyPassphrase, configDir);
                        item.PrivateKeyContent = RemoteSecretProtector.Unprotect(item.EncryptedPrivateKeyContent, configDir);
                    }

                    return items;
                }
                catch (Exception ex)
                {
                    Terminal.WriteError("Failed to load remote sources: " + ex);
                    return new List<RemoteSource>();
                }
            }
        }

        public static void Save(IEnumerable<RemoteSource> sources, string filePath = null)
        {
            string path = string.IsNullOrEmpty(filePath) ? DefaultFilePath : filePath;
            string configDir = Path.GetDirectoryName(path);

            lock (SyncLock)
            {
                if (!string.IsNullOrEmpty(configDir) && !Directory.Exists(configDir))
                    Directory.CreateDirectory(configDir);

                var collection = new RemoteSourceCollection();
                if (sources != null)
                {
                    foreach (RemoteSource src in sources)
                    {
                        if (src == null)
                            continue;

                        RemoteSource copy = src.Clone();
                        if (string.IsNullOrWhiteSpace(copy.Id))
                            copy.Id = Guid.NewGuid().ToString("N");

                        copy.EncryptedPassword = RemoteSecretProtector.Protect(copy.Password, configDir);
                        copy.EncryptedKeyPassphrase = RemoteSecretProtector.Protect(copy.KeyPassphrase, configDir);

                        if (!string.IsNullOrEmpty(copy.PrivateKeyContent))
                        {
                            copy.EncryptedPrivateKeyContent = RemoteSecretProtector.Protect(copy.PrivateKeyContent, configDir);
                            if (!string.IsNullOrWhiteSpace(copy.PrivateKeyPath))
                                copy.PrivateKeyPath = Path.GetFileName(copy.PrivateKeyPath);
                        }
                        else
                        {
                            copy.EncryptedPrivateKeyContent = "";
                        }

                        collection.Items.Add(copy);
                    }
                }

                string tempPath = path + ".tmp";
                try
                {
                    using (var writer = new XmlTextWriter(tempPath, new UTF8Encoding(false)))
                    {
                        writer.Formatting = Formatting.Indented;
                        writer.Indentation = 4;
                        var serializer = new XmlSerializer(typeof(RemoteSourceCollection));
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
        }
    }
}
