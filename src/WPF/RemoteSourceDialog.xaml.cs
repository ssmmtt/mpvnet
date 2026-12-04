
using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using Microsoft.Win32;
using mpvnet.Remote;

namespace mpvnet
{
    public partial class RemoteSourceDialog : Window
    {
        sealed class ComboOption<T>
        {
            public T Value { get; set; }
            public string Label { get; set; }
            public override string ToString() => Label;
        }

        static Geometry CreateFrozenGeometry(string data)
        {
            Geometry g = Geometry.Parse(data);
            if (g.CanFreeze)
                g.Freeze();
            return g;
        }

        static readonly Geometry EyeOpenGeometry = CreateFrozenGeometry(
            "M12,4.5 C7,4.5 2.73,7.61 1,12 C2.73,16.39 7,19.5 12,19.5 C17,19.5 21.27,16.39 23,12 C21.27,7.61 17,4.5 12,4.5 Z " +
            "M12,17 C9.24,17 7,14.76 7,12 C7,9.24 9.24,7 12,7 C14.76,7 17,9.24 17,12 C17,14.76 14.76,17 12,17 Z " +
            "M12,9 C10.34,9 9,10.34 9,12 C9,13.66 10.34,15 12,15 C13.66,15 15,13.66 15,12 C15,10.34 13.66,9 12,9 Z");

        static readonly Geometry EyeClosedGeometry = CreateFrozenGeometry(
            "M12,7 C14.76,7 17,9.24 17,12 C17,12.65 16.87,13.26 16.64,13.83 L19.56,16.75 C21.07,15.49 22.26,13.86 23,12 C21.27,7.61 17,4.5 12,4.5 C10.6,4.5 9.26,4.75 8.04,5.2 L10.2,7.36 C10.74,7.13 11.35,7 12,7 Z " +
            "M2,4.27 L4.28,6.55 L4.74,7.01 C3.08,8.3 1.78,10.02 1,12 C2.73,16.39 7,19.5 12,19.5 C13.55,19.5 15.03,19.2 16.38,18.66 L16.8,19.08 L19.73,22 L21,20.73 L3.27,3 L2,4.27 Z " +
            "M7.53,9.8 L9.08,11.35 C9.03,11.56 9,11.78 9,12 C9,13.66 10.34,15 12,15 C12.22,15 12.44,14.97 12.65,14.92 L14.2,16.47 C13.53,16.8 12.79,17 12,17 C9.24,17 7,14.76 7,12 C7,11.21 7.2,10.47 7.53,9.8 Z");

        readonly RemoteSource _editing;
        string _keyFileLabel;
        bool _passwordVisible;
        bool _passphraseVisible;
        CancellationTokenSource _testCts;
        bool _initializing = true;

        public Theme Theme => Theme.Current;
        public RemoteSource ResultSource { get; private set; }

        public RemoteSourceDialog(RemoteSource existing = null)
        {
            InitializeComponent();
            DataContext = this;

            _editing = existing != null ? existing.Clone() : new RemoteSource();
            _keyFileLabel = _editing.PrivateKeyPath ?? "";

            ApplyLocalization();
            PopulateCombos();
            LoadFields();
            UpdateEyeIcons();

            _initializing = false;
            UpdateProtocolPanels();
        }

        void ApplyLocalization()
        {
            Title = string.IsNullOrWhiteSpace(_editing.Host)
                ? I18n._("Add Remote Connection")
                : I18n._("Edit Remote Connection");

            ProtocolLabel.Content = I18n._("Protocol:");
            NameLabel.Content = I18n._("Name:");
            HostLabel.Content = I18n._("Host:");
            PortLabel.Content = I18n._("Port:");
            ShareLabel.Content = I18n._("Share:");
            ShareBox.ToolTip = I18n._("Leave blank to list all shares on the server");
            DomainLabel.Content = I18n._("Domain:");
            WebDavOptionsLabel.Content = I18n._("Options:");
            WebDavIgnoreTlsCheck.Content = I18n._("Ignore TLS certificate errors");
            FtpEncryptionLabel.Content = I18n._("Encryption:");
            FtpEncodingLabel.Content = I18n._("Encoding:");
            FtpPassiveCheck.Content = I18n._("Passive mode (PASV)");
            FtpIgnoreTlsCheck.Content = I18n._("Ignore TLS certificate errors");
            BasePathLabel.Content = I18n._("Initial Path:");
            SftpAuthLabel.Content = I18n._("Auth Mode:");
            UsernameLabel.Content = I18n._("Username:");
            PasswordLabel.Content = I18n._("Password:");
            PrivateKeyLabel.Content = I18n._("Private Key:");
            BrowseKeyButton.Content = I18n._("Import File...");
            PasteKeyButton.Content = I18n._("Paste");
            ClearKeyButton.Content = I18n._("Clear");
            PrivateKeyPlaceholder.Text = I18n._("Paste SSH private key content here (-----BEGIN ... PRIVATE KEY-----) or import a file.");
            PassphraseLabel.Content = I18n._("Passphrase:");
            TestButton.Content = I18n._("Test Connection");
            SaveButton.Content = I18n._("Save");
            CancelButton.Content = I18n._("Cancel");
            StatusText.Text = I18n._("Passwords and private keys are AES-256 encrypted in the config folder for easy migration.");
        }

        void PopulateCombos()
        {
            ProtocolCombo.ItemsSource = new[]
            {
                new ComboOption<RemoteProtocol> { Value = RemoteProtocol.Smb, Label = "SMB (Windows / NAS)" },
                new ComboOption<RemoteProtocol> { Value = RemoteProtocol.WebDav, Label = "WebDAV (HTTP / HTTPS)" },
                new ComboOption<RemoteProtocol> { Value = RemoteProtocol.Ftp, Label = "FTP / FTPS" },
                new ComboOption<RemoteProtocol> { Value = RemoteProtocol.Sftp, Label = "SFTP (SSH)" }
            };

            FtpEncryptionCombo.ItemsSource = new[]
            {
                new ComboOption<FtpEncryptionMode> { Value = FtpEncryptionMode.None, Label = I18n._("None (Plain FTP)") },
                new ComboOption<FtpEncryptionMode> { Value = FtpEncryptionMode.ExplicitTls, Label = I18n._("Explicit FTPS (TLS)") },
                new ComboOption<FtpEncryptionMode> { Value = FtpEncryptionMode.ImplicitTls, Label = I18n._("Implicit FTPS (Port 990)") }
            };

            FtpEncodingCombo.ItemsSource = new[]
            {
                new ComboOption<string> { Value = "auto", Label = I18n._("Auto (UTF-8)") },
                new ComboOption<string> { Value = "utf-8", Label = "UTF-8" },
                new ComboOption<string> { Value = "gbk", Label = "GBK / GB2312" }
            };

            SftpAuthCombo.ItemsSource = new[]
            {
                new ComboOption<SftpAuthMode> { Value = SftpAuthMode.Password, Label = I18n._("Password") },
                new ComboOption<SftpAuthMode> { Value = SftpAuthMode.PrivateKey, Label = I18n._("SSH Private Key") }
            };
        }

        void SelectOption<T>(ComboBox box, T value)
        {
            foreach (object item in box.Items)
            {
                if (item is ComboOption<T> opt && Equals(opt.Value, value))
                {
                    box.SelectedItem = item;
                    return;
                }
            }

            if (box.Items.Count > 0)
                box.SelectedIndex = 0;
        }

        T GetSelectedOption<T>(ComboBox box, T fallback)
        {
            return box.SelectedItem is ComboOption<T> opt ? opt.Value : fallback;
        }

        void LoadFields()
        {
            SelectOption(ProtocolCombo, _editing.Protocol);
            NameBox.Text = _editing.Name ?? "";
            HostBox.Text = _editing.Host ?? "";
            PortBox.Text = _editing.Port > 0
                ? _editing.Port.ToString(CultureInfo.InvariantCulture)
                : GetDefaultPort(_editing.Protocol, _editing.UseHttps, _editing.FtpEncryption).ToString(CultureInfo.InvariantCulture);

            ShareBox.Text = _editing.ShareName ?? "";
            DomainBox.Text = _editing.Domain ?? "";
            UseHttpsCheck.IsChecked = _editing.UseHttps;
            WebDavIgnoreTlsCheck.IsChecked = _editing.IgnoreTlsErrors;
            FtpIgnoreTlsCheck.IsChecked = _editing.IgnoreTlsErrors;
            SelectOption(FtpEncryptionCombo, _editing.FtpEncryption);
            SelectOption(FtpEncodingCombo, string.IsNullOrWhiteSpace(_editing.FtpEncoding) ? "auto" : _editing.FtpEncoding.ToLowerInvariant());
            FtpPassiveCheck.IsChecked = _editing.FtpPassive;
            BasePathBox.Text = string.IsNullOrWhiteSpace(_editing.BasePath) ? "/" : _editing.BasePath;
            SelectOption(SftpAuthCombo, _editing.SftpAuth);
            UsernameBox.Text = _editing.Username ?? "";
            PasswordBox.Password = _editing.Password ?? "";
            PasswordPlainBox.Text = _editing.Password ?? "";
            PrivateKeyContentBox.Text = _editing.PrivateKeyContent ?? "";
            UpdatePrivateKeyHint();
            KeyPassphraseBox.Password = _editing.KeyPassphrase ?? "";
            KeyPassphrasePlainBox.Text = _editing.KeyPassphrase ?? "";
        }

        void UpdateEyeIcons()
        {
            PasswordEyePath.Data = _passwordVisible ? EyeClosedGeometry : EyeOpenGeometry;
            TogglePasswordButton.ToolTip = _passwordVisible ? I18n._("Hide password") : I18n._("Show password");

            PassphraseEyePath.Data = _passphraseVisible ? EyeClosedGeometry : EyeOpenGeometry;
            TogglePassphraseButton.ToolTip = _passphraseVisible ? I18n._("Hide password") : I18n._("Show password");
        }

        void UpdatePrivateKeyHint()
        {
            bool empty = string.IsNullOrWhiteSpace(PrivateKeyContentBox.Text);
            PrivateKeyPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            PrivateKeyFileHint.Text = empty ? "" : (_keyFileLabel ?? "");
        }

        string GetPasswordText() => _passwordVisible ? (PasswordPlainBox.Text ?? "") : (PasswordBox.Password ?? "");

        string GetPassphraseText() => _passphraseVisible ? (KeyPassphrasePlainBox.Text ?? "") : (KeyPassphraseBox.Password ?? "");

        void TogglePasswordButton_Click(object sender, RoutedEventArgs e)
        {
            if (_passwordVisible)
            {
                PasswordBox.Password = PasswordPlainBox.Text ?? "";
                PasswordPlainBox.Visibility = Visibility.Collapsed;
                PasswordBox.Visibility = Visibility.Visible;
                _passwordVisible = false;
                PasswordBox.Focus();
            }
            else
            {
                PasswordPlainBox.Text = PasswordBox.Password ?? "";
                PasswordBox.Visibility = Visibility.Collapsed;
                PasswordPlainBox.Visibility = Visibility.Visible;
                _passwordVisible = true;
                PasswordPlainBox.Focus();
                PasswordPlainBox.CaretIndex = PasswordPlainBox.Text.Length;
            }

            UpdateEyeIcons();
        }

        void TogglePassphraseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_passphraseVisible)
            {
                KeyPassphraseBox.Password = KeyPassphrasePlainBox.Text ?? "";
                KeyPassphrasePlainBox.Visibility = Visibility.Collapsed;
                KeyPassphraseBox.Visibility = Visibility.Visible;
                _passphraseVisible = false;
                KeyPassphraseBox.Focus();
            }
            else
            {
                KeyPassphrasePlainBox.Text = KeyPassphraseBox.Password ?? "";
                KeyPassphraseBox.Visibility = Visibility.Collapsed;
                KeyPassphrasePlainBox.Visibility = Visibility.Visible;
                _passphraseVisible = true;
                KeyPassphrasePlainBox.Focus();
                KeyPassphrasePlainBox.CaretIndex = KeyPassphrasePlainBox.Text.Length;
            }

            UpdateEyeIcons();
        }

        void PrivateKeyContentBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdatePrivateKeyHint();
        }

        static int GetDefaultPort(RemoteProtocol protocol, bool useHttps, FtpEncryptionMode ftpEnc)
        {
            switch (protocol)
            {
                case RemoteProtocol.Smb: return 445;
                case RemoteProtocol.WebDav: return useHttps ? 443 : 80;
                case RemoteProtocol.Ftp: return ftpEnc == FtpEncryptionMode.ImplicitTls ? 990 : 21;
                case RemoteProtocol.Sftp: return 22;
                default: return 0;
            }
        }

        void UpdateProtocolPanels()
        {
            RemoteProtocol proto = GetSelectedOption(ProtocolCombo, RemoteProtocol.Smb);
            SmbPanel.Visibility = proto == RemoteProtocol.Smb ? Visibility.Visible : Visibility.Collapsed;
            WebDavPanel.Visibility = proto == RemoteProtocol.WebDav ? Visibility.Visible : Visibility.Collapsed;
            FtpPanel.Visibility = proto == RemoteProtocol.Ftp ? Visibility.Visible : Visibility.Collapsed;
            SftpAuthModePanel.Visibility = proto == RemoteProtocol.Sftp ? Visibility.Visible : Visibility.Collapsed;

            bool isSftpKey = proto == RemoteProtocol.Sftp &&
                GetSelectedOption(SftpAuthCombo, SftpAuthMode.Password) == SftpAuthMode.PrivateKey;
            PasswordPanel.Visibility = isSftpKey ? Visibility.Collapsed : Visibility.Visible;
            SftpKeyPanel.Visibility = isSftpKey ? Visibility.Visible : Visibility.Collapsed;

            PortLabel.Visibility = proto == RemoteProtocol.Smb ? Visibility.Collapsed : Visibility.Visible;
            PortBox.Visibility = proto == RemoteProtocol.Smb ? Visibility.Collapsed : Visibility.Visible;

            if (proto == RemoteProtocol.WebDav)
                HostLabel.Content = I18n._("Host / URL:");
            else
                HostLabel.Content = I18n._("Host:");
        }

        void UpdatePortToDefaultIfStandard()
        {
            if (_initializing)
                return;

            string cur = (PortBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(cur) || cur == "445" || cur == "80" || cur == "443" || cur == "21" || cur == "990" || cur == "22")
            {
                RemoteProtocol proto = GetSelectedOption(ProtocolCombo, RemoteProtocol.Smb);
                bool https = UseHttpsCheck.IsChecked == true;
                FtpEncryptionMode ftpEnc = GetSelectedOption(FtpEncryptionCombo, FtpEncryptionMode.None);
                PortBox.Text = GetDefaultPort(proto, https, ftpEnc).ToString(CultureInfo.InvariantCulture);
            }
        }

        void ProtocolCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing)
                return;

            UpdateProtocolPanels();
            UpdatePortToDefaultIfStandard();
        }

        void UseHttpsCheck_Changed(object sender, RoutedEventArgs e)
        {
            UpdatePortToDefaultIfStandard();
        }

        void FtpEncryptionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdatePortToDefaultIfStandard();
        }

        void SftpAuthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initializing)
                UpdateProtocolPanels();
        }

        void BrowseKeyButton_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = I18n._("Select SSH Private Key"),
                Filter = "All Files (*.*)|*.*|Key Files (*.pem;*.key;*.ppk)|*.pem;*.key;*.ppk"
            };

            if (dlg.ShowDialog(this) == true)
            {
                try
                {
                    _keyFileLabel = System.IO.Path.GetFileName(dlg.FileName);
                    PrivateKeyContentBox.Text = System.IO.File.ReadAllText(dlg.FileName);
                    UpdatePrivateKeyHint();
                    SetStatus(I18n._("Private key loaded and will be AES-256 encrypted in the config folder."), isError: false, isSuccess: true);
                }
                catch (Exception ex)
                {
                    SetStatus(I18n._("Failed to read private key file:") + " " + ex.Message, isError: true);
                }
            }
        }

        void PasteKeyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!Clipboard.ContainsText())
                    return;

                string text = (Clipboard.GetText() ?? "").Trim();
                if (string.IsNullOrEmpty(text))
                    return;

                _keyFileLabel = I18n._("Pasted key");
                PrivateKeyContentBox.Text = text;
                UpdatePrivateKeyHint();
                SetStatus(I18n._("Private key loaded and will be AES-256 encrypted in the config folder."), isError: false, isSuccess: true);
            }
            catch { }
        }

        void ClearKeyButton_Click(object sender, RoutedEventArgs e)
        {
            _keyFileLabel = "";
            PrivateKeyContentBox.Text = "";
            UpdatePrivateKeyHint();
        }

        bool TryBuildSource(out RemoteSource source, out string error)
        {
            source = null;
            error = null;

            RemoteProtocol proto = GetSelectedOption(ProtocolCombo, RemoteProtocol.Smb);
            string host = (HostBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(host))
            {
                error = I18n._("Host cannot be empty.");
                return false;
            }

            int port = 0;
            if (proto != RemoteProtocol.Smb)
            {
                string portStr = (PortBox.Text ?? "").Trim();
                if (!string.IsNullOrEmpty(portStr))
                {
                    if (!int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                    {
                        error = I18n._("Port must be a number between 1 and 65535.");
                        return false;
                    }
                }
            }

            SftpAuthMode sftpAuth = GetSelectedOption(SftpAuthCombo, SftpAuthMode.Password);
            string resolvedKeyContent = "";
            string resolvedKeyLabel = (_keyFileLabel ?? "").Trim();

            if (proto == RemoteProtocol.Sftp)
            {
                if (string.IsNullOrWhiteSpace(UsernameBox.Text))
                {
                    error = I18n._("SFTP requires a username.");
                    return false;
                }

                if (sftpAuth == SftpAuthMode.PrivateKey)
                {
                    string rawKey = (PrivateKeyContentBox.Text ?? "").Trim();
                    if (string.IsNullOrEmpty(rawKey))
                    {
                        error = I18n._("Please paste an SSH private key or import a key file.");
                        return false;
                    }

                    // Also allow pasting a single-line local key file path directly into the box
                    if (!rawKey.Contains("\n") && !rawKey.Contains("\r") &&
                        rawKey.IndexOf("PRIVATE KEY", StringComparison.OrdinalIgnoreCase) < 0 &&
                        System.IO.File.Exists(rawKey))
                    {
                        try
                        {
                            resolvedKeyContent = System.IO.File.ReadAllText(rawKey);
                            resolvedKeyLabel = System.IO.Path.GetFileName(rawKey);
                        }
                        catch (Exception ex)
                        {
                            error = I18n._("Failed to read private key file:") + " " + ex.Message;
                            return false;
                        }
                    }
                    else
                    {
                        resolvedKeyContent = rawKey;
                        if (string.IsNullOrWhiteSpace(resolvedKeyLabel))
                            resolvedKeyLabel = I18n._("Pasted key");
                    }
                }
            }

            source = _editing.Clone();
            source.Protocol = proto;
            source.Name = (NameBox.Text ?? "").Trim();
            source.Host = host;
            source.Port = port;
            source.ShareName = (ShareBox.Text ?? "").Trim();
            source.Domain = (DomainBox.Text ?? "").Trim();
            source.UseHttps = UseHttpsCheck.IsChecked == true;
            source.IgnoreTlsErrors = proto == RemoteProtocol.WebDav
                ? WebDavIgnoreTlsCheck.IsChecked == true
                : FtpIgnoreTlsCheck.IsChecked == true;
            source.FtpEncryption = GetSelectedOption(FtpEncryptionCombo, FtpEncryptionMode.None);
            source.FtpEncoding = GetSelectedOption(FtpEncodingCombo, "auto");
            source.FtpPassive = FtpPassiveCheck.IsChecked != false;
            source.BasePath = string.IsNullOrWhiteSpace(BasePathBox.Text) ? "/" : BasePathBox.Text.Trim();
            source.SftpAuth = sftpAuth;
            source.Username = (UsernameBox.Text ?? "").Trim();
            source.Password = GetPasswordText();
            source.PrivateKeyPath = resolvedKeyLabel;
            source.PrivateKeyContent = resolvedKeyContent;
            source.KeyPassphrase = GetPassphraseText();

            bool endpointChanged =
                source.Protocol != _editing.Protocol ||
                !string.Equals(source.Host, _editing.Host, StringComparison.OrdinalIgnoreCase) ||
                source.Port != _editing.Port ||
                !string.Equals(source.ShareName, _editing.ShareName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(source.BasePath, _editing.BasePath, StringComparison.OrdinalIgnoreCase);

            if (endpointChanged)
                source.LastPath = "";

            if (string.IsNullOrWhiteSpace(source.Name))
                source.Name = source.Summary;

            return true;
        }

        async void TestButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryBuildSource(out RemoteSource candidate, out string validationError))
            {
                SetStatus(validationError, isError: true);
                return;
            }

            CancelPendingTest();
            _testCts = new CancellationTokenSource();
            CancellationToken ct = _testCts.Token;

            TestButton.IsEnabled = false;
            SetStatus(I18n._("Testing connection..."), isError: false);

            try
            {
                using (IRemoteFileClient client = RemoteClientFactory.Create(candidate))
                    await client.TestConnectionAsync(ct);

                SetStatus(I18n._("Connection succeeded!"), isError: false, isSuccess: true);
            }
            catch (OperationCanceledException)
            {
                SetStatus(I18n._("Connection test cancelled."), isError: false);
            }
            catch (Exception ex)
            {
                SetStatus(I18n._("Connection failed:") + " " + ex.Message, isError: true);
            }
            finally
            {
                TestButton.IsEnabled = true;
            }
        }

        void SetStatus(string text, bool isError, bool isSuccess = false)
        {
            StatusText.Text = text ?? "";
            if (isError)
                StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0x6C, 0x75));
            else if (isSuccess)
                StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xC9, 0x6B));
            else
                StatusText.Foreground = Theme.Foreground2;
        }

        void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryBuildSource(out RemoteSource built, out string validationError))
            {
                SetStatus(validationError, isError: true);
                return;
            }

            CancelPendingTest();
            ResultSource = built;
            DialogResult = true;
            Close();
        }

        void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            CancelPendingTest();
            DialogResult = false;
            Close();
        }

        void CancelPendingTest()
        {
            try { _testCts?.Cancel(); } catch { }
            try { _testCts?.Dispose(); } catch { }
            _testCts = null;
        }

        protected override void OnClosed(EventArgs e)
        {
            CancelPendingTest();
            base.OnClosed(e);
        }
    }
}
