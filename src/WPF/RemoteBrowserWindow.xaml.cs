
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using mpvnet.Remote;
using static mpvnet.Global;

namespace mpvnet
{
    public partial class RemoteBrowserWindow : Window
    {
        static RemoteBrowserWindow _instance;

        readonly ObservableCollection<RemoteSource> _sources = new ObservableCollection<RemoteSource>();
        readonly ObservableCollection<RemoteFileItem> _visibleItems = new ObservableCollection<RemoteFileItem>();
        readonly List<RemoteFileItem> _allCurrentItems = new List<RemoteFileItem>();
        readonly Stack<string> _backHistory = new Stack<string>();
        readonly Stack<string> _forwardHistory = new Stack<string>();

        RemoteSource _activeSource;
        string _currentPath = "/";
        string _sortColumn = "Name";
        bool _sortAscending = true;
        CancellationTokenSource _loadCts;
        long _loadGeneration;
        CancellationTokenSource _transferCts;
        bool _suppressOptionSave = true;

        public Theme Theme => Theme.Current;

        public static void ShowOrActivate()
        {
            App.InvokeOnMainThread(() =>
            {
                MainForm.Instance?.CloseContextMenu();

                if (_instance != null && _instance.IsLoaded)
                {
                    if (_instance.WindowState == WindowState.Minimized)
                        _instance.WindowState = WindowState.Normal;

                    _instance.Show();
                    _instance.Activate();
                    return;
                }

                _instance = new RemoteBrowserWindow();
                System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(_instance);
                _instance.Show();
                _instance.Activate();
            });
        }

        public static void CloseIfOpen()
        {
            RemoteBrowserWindow win = _instance;
            if (win == null)
                return;

            try
            {
                if (win.Dispatcher.CheckAccess())
                    win.Close();
                else
                    win.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { win.Close(); } catch { }
                    }));
            }
            catch { }
        }

        public RemoteBrowserWindow()
        {
            InitializeComponent();
            DataContext = this;

            SourcesListBox.ItemsSource = _sources;
            FilesListView.ItemsSource = _visibleItems;
            MenuHelp.DisableCloseAnimation(SourceContextMenu);
            MenuHelp.DisableCloseAnimation(FileContextMenu);

            ApplyLocalization();
            RestorePreferences();

            ContentRendered += RemoteBrowserWindow_ContentRendered;
            Core.FileLoaded += Core_FileLoaded;
            RemotePlaybackService.EnsureInitialized();
        }

        bool _sourcesInitialized;

        void RemoteBrowserWindow_ContentRendered(object sender, EventArgs e)
        {
            if (_sourcesInitialized)
                return;

            _sourcesInitialized = true;
            LoadSourcesFromDisk();
        }

        void ApplyLocalization()
        {
            Title = I18n._("Remote Media Browser");
            SourcesHeaderText.Text = I18n._("Remote Connections");
            AddSourceButton.Content = "+ " + I18n._("Add");

            CtxConnectSource.Header = I18n._("Connect / Refresh");
            CtxEditSource.Header = I18n._("Edit...");
            CtxTestSource.Header = I18n._("Test Connection");
            CtxDeleteSource.Header = I18n._("Delete");

            BackButton.ToolTip = I18n._("Back");
            ForwardButton.ToolTip = I18n._("Forward");
            UpButton.ToolTip = I18n._("Parent Folder") + " (Backspace)";
            RefreshButton.ToolTip = I18n._("Refresh") + " (F5)";
            EditPathButton.ToolTip = I18n._("Edit Path") + " (Ctrl+L)";

            SearchHintText.Text = I18n._("Filter files in current folder...") + " (Ctrl+F)";
            DownloadButton.Content = "⬇ " + I18n._("Download");
            DownloadButton.ToolTip = I18n._("Download selected files or folders");
            DeleteButton.Content = "🗑 " + I18n._("Delete");
            DeleteButton.ToolTip = I18n._("Delete selected files or folders (Del)");
            MediaOnlyCheck.Content = I18n._("Media files only");
            AutoLoadFolderCheck.Content = I18n._("Auto-load folder");
            AutoLoadSubtitlesCheck.Content = I18n._("Auto-load subtitles");
            CancelLoadButton.Content = I18n._("Cancel");

            HdrName.Content = I18n._("Name");
            HdrType.Content = I18n._("Type");
            HdrSize.Content = I18n._("Size");
            HdrModified.Content = I18n._("Modified");

            CtxOpenOrPlay.Header = I18n._("Play");
            CtxAppendPlaylist.Header = I18n._("Add to Playlist");
            CtxLoadSubtitle.Header = I18n._("Load as Subtitle");
            CtxDownload.Header = I18n._("Download...");
            CtxCopyPath.Header = I18n._("Copy Path");
            CtxDelete.Header = I18n._("Delete");
            CtxRefreshDir.Header = I18n._("Refresh");
        }

        void RestorePreferences()
        {
            _suppressOptionSave = true;
            try
            {
                MediaOnlyCheck.IsChecked = App.Settings.RemoteMediaOnly;
                AutoLoadFolderCheck.IsChecked = App.Settings.RemoteAutoLoadFolder;
                AutoLoadSubtitlesCheck.IsChecked = App.Settings.RemoteAutoLoadSubtitles;

                var rect = App.Settings.RemoteBrowserBounds;
                if (rect.Width >= 500 && rect.Height >= 360)
                {
                    var probe = new System.Drawing.Rectangle(rect.X, rect.Y, rect.Width, rect.Height);
                    bool visibleOnAnyScreen = System.Windows.Forms.Screen.AllScreens.Any(s =>
                        s.WorkingArea.IntersectsWith(probe));

                    if (visibleOnAnyScreen)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual;
                        Left = rect.X;
                        Top = rect.Y;
                        Width = rect.Width;
                        Height = rect.Height;
                    }
                }
            }
            finally
            {
                _suppressOptionSave = false;
            }
        }

        void SavePreferences()
        {
            App.Settings.RemoteMediaOnly = MediaOnlyCheck.IsChecked == true;
            App.Settings.RemoteAutoLoadFolder = AutoLoadFolderCheck.IsChecked == true;
            App.Settings.RemoteAutoLoadSubtitles = AutoLoadSubtitlesCheck.IsChecked == true;
            App.Settings.RemoteLastSourceId = _activeSource?.Id ?? "";

            if (WindowState == WindowState.Normal && Width >= 500 && Height >= 360)
            {
                App.Settings.RemoteBrowserBounds = new System.Drawing.Rectangle(
                    (int)Math.Round(Left),
                    (int)Math.Round(Top),
                    (int)Math.Round(Width),
                    (int)Math.Round(Height));
            }
        }

        void LoadSourcesFromDisk()
        {
            _sources.Clear();
            foreach (RemoteSource src in RemoteSourceStore.Load())
                _sources.Add(src);

            if (_sources.Count == 0)
            {
                ShowEmptyState(I18n._("No remote connections yet. Click '+ Add' on the left to add SMB, WebDAV, FTP, or SFTP."));
                StatusText.Text = I18n._("Ready");
                UpdateNavButtons();
                return;
            }

            string lastId = App.Settings.RemoteLastSourceId;
            RemoteSource initial = _sources.FirstOrDefault(s => s.Id == lastId) ?? _sources[0];
            SourcesListBox.SelectedItem = initial;
        }

        void PersistSources()
        {
            try
            {
                RemoteSourceStore.Save(_sources);
            }
            catch (Exception ex)
            {
                SetStatus(I18n._("Failed to save connections:") + " " + ex.Message, isError: true);
            }
        }

        void AddSourceButton_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new RemoteSourceDialog { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ResultSource != null)
            {
                _sources.Add(dlg.ResultSource);
                PersistSources();
                SourcesListBox.SelectedItem = dlg.ResultSource;
            }
        }

        void EditSelectedSource()
        {
            RemoteSource selected = SourcesListBox.SelectedItem as RemoteSource;
            if (selected == null)
                return;

            var dlg = new RemoteSourceDialog(selected) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ResultSource != null)
            {
                int idx = _sources.IndexOf(selected);
                if (idx >= 0)
                {
                    _sources[idx] = dlg.ResultSource;
                    PersistSources();
                    SourcesListBox.SelectedItem = dlg.ResultSource;
                    NavigateToPath(GetInitialPathForSource(dlg.ResultSource), recordHistory: false);
                }
            }
        }

        void CtxConnectSource_Click(object sender, RoutedEventArgs e)
        {
            if (SourcesListBox.SelectedItem is RemoteSource src)
                ActivateSource(src, forceReload: true);
        }

        void CtxEditSource_Click(object sender, RoutedEventArgs e)
        {
            MenuHelp.CloseImmediately(SourceContextMenu);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(EditSelectedSource));
        }

        async void CtxTestSource_Click(object sender, RoutedEventArgs e)
        {
            RemoteSource selected = SourcesListBox.SelectedItem as RemoteSource;
            if (selected == null)
                return;

            SetLoading(true, I18n._("Testing connection..."));
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                using (IRemoteFileClient client = RemoteClientFactory.Create(selected))
                    await client.TestConnectionAsync(cts.Token);

                SetStatus(selected.DisplayName + ": " + I18n._("Connection succeeded!"), isError: false);
            }
            catch (Exception ex)
            {
                SetStatus(selected.DisplayName + ": " + I18n._("Connection failed:") + " " + ex.Message, isError: true);
            }
            finally
            {
                SetLoading(false, null);
            }
        }

        void CtxDeleteSource_Click(object sender, RoutedEventArgs e)
        {
            RemoteSource selected = SourcesListBox.SelectedItem as RemoteSource;
            MenuHelp.CloseImmediately(SourceContextMenu);
            if (selected == null)
                return;

            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => DeleteSource(selected)));
        }

        void DeleteSource(RemoteSource selected)
        {
            if (selected == null || !_sources.Contains(selected))
                return;

            MessageBoxResult confirm = MessageBox.Show(
                this,
                string.Format(I18n._("Delete remote connection '{0}'?"), selected.DisplayName),
                I18n._("Confirm Delete"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
                return;

            bool wasActive = _activeSource != null && _activeSource.Id == selected.Id;
            _sources.Remove(selected);
            PersistSources();

            if (wasActive)
            {
                CancelActiveLoad();
                _activeSource = null;
                _allCurrentItems.Clear();
                _visibleItems.Clear();
                _backHistory.Clear();
                _forwardHistory.Clear();
                RebuildBreadcrumbs();
                UpdateNavButtons();

                if (_sources.Count > 0)
                    SourcesListBox.SelectedItem = _sources[0];
                else
                    ShowEmptyState(I18n._("No remote connections yet. Click '+ Add' on the left to add SMB, WebDAV, FTP, or SFTP."));
            }
        }

        void SourcesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SourcesListBox.SelectedItem is RemoteSource src)
                ActivateSource(src, forceReload: false);
        }

        void SourcesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (SourcesListBox.SelectedItem is RemoteSource src)
                ActivateSource(src, forceReload: true);
        }

        static T FindVisualAncestor<T>(DependencyObject current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T match)
                    return match;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        void SourcesListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            ListBoxItem item = FindVisualAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
            if (item != null)
                item.IsSelected = true;
        }

        void SourcesListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            bool hasSelection = SourcesListBox.SelectedItem is RemoteSource;
            if (!hasSelection)
                e.Handled = true;
        }

        void ActivateSource(RemoteSource source, bool forceReload)
        {
            if (source == null)
                return;

            if (!forceReload && _activeSource != null && _activeSource.Id == source.Id)
                return;

            _activeSource = source;
            _backHistory.Clear();
            _forwardHistory.Clear();
            SearchBox.Text = "";
            string startPath = GetInitialPathForSource(source);
            NavigateToPath(startPath, recordHistory: false, forceRefresh: forceReload);
        }

        static string GetInitialPathForSource(RemoteSource source)
        {
            if (source == null)
                return "/";

            if (!string.IsNullOrWhiteSpace(source.LastPath))
                return RemoteSource.NormalizeUnixPath(source.LastPath);

            if (source.Protocol == RemoteProtocol.Smb && !string.IsNullOrWhiteSpace(source.BasePath))
                return RemoteSource.NormalizeUnixPath(source.BasePath);

            return "/";
        }

        public static bool IsCurrentDirectoryLoad(
            long requestGen,
            long currentGen,
            bool isCancelled,
            string targetSourceId,
            string activeSourceId,
            string targetPath,
            string activePath)
        {
            if (isCancelled || requestGen != currentGen)
                return false;

            if (string.IsNullOrWhiteSpace(targetSourceId) || string.IsNullOrWhiteSpace(activeSourceId))
                return false;

            if (!string.Equals(targetSourceId.Trim(), activeSourceId.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            string normTarget = RemoteSource.NormalizeUnixPath(targetPath);
            string normActive = RemoteSource.NormalizeUnixPath(activePath);
            return string.Equals(normTarget, normActive, StringComparison.OrdinalIgnoreCase);
        }

        async void NavigateToPath(string path, bool recordHistory, bool forceRefresh = false)
        {
            if (_activeSource == null)
                return;

            CancelActiveLoad(userCancelled: false);

            RemoteSource targetSource = _activeSource;
            string normPath = RemoteSource.NormalizeUnixPath(path);

            if (recordHistory && !string.Equals(_currentPath, normPath, StringComparison.OrdinalIgnoreCase))
            {
                _backHistory.Push(_currentPath);
                _forwardHistory.Clear();
            }

            _currentPath = normPath;
            RebuildBreadcrumbs();
            UpdateNavButtons();
            HidePathEditor();

            long loadGen = ++_loadGeneration;
            _loadCts = new CancellationTokenSource();
            CancellationToken ct = _loadCts.Token;

            SetLoading(true, I18n._("Loading directory..."));
            if (_visibleItems.Count == 0)
                ShowEmptyState(I18n._("Loading..."));

            try
            {
                IReadOnlyList<RemoteFileItem> listed;
                using (IRemoteFileClient client = RemoteClientFactory.Create(targetSource))
                {
                    if (client is mpvnet.Remote.Clients.SmbRemoteClient smbClient)
                        listed = await smbClient.ListDirectoryAsync(normPath, forceRefresh, ct);
                    else
                        listed = await client.ListDirectoryAsync(normPath, ct);
                }

                if (!IsCurrentDirectoryLoad(loadGen, _loadGeneration, ct.IsCancellationRequested, targetSource.Id, _activeSource?.Id, normPath, _currentPath))
                    return;

                _allCurrentItems.Clear();
                if (listed != null)
                    _allCurrentItems.AddRange(listed);

                targetSource.LastPath = normPath;
                PersistSources();

                RefreshVisibleItems();
                UpdatePlayingHighlight();
                UpdateDirectoryCountStatus();
            }
            catch (OperationCanceledException)
            {
                if (!IsCurrentDirectoryLoad(loadGen, _loadGeneration, ct.IsCancellationRequested, targetSource.Id, _activeSource?.Id, normPath, _currentPath))
                    return;

                SetStatus(I18n._("Loading cancelled."), isError: false);
            }
            catch (Exception ex)
            {
                if (!IsCurrentDirectoryLoad(loadGen, _loadGeneration, ct.IsCancellationRequested, targetSource.Id, _activeSource?.Id, normPath, _currentPath))
                    return;

                _allCurrentItems.Clear();
                _visibleItems.Clear();
                string errMsg = I18n._("Failed to load directory:") + " " + ex.Message;
                ShowEmptyState(errMsg);
                SetStatus(errMsg, isError: true);
            }
            finally
            {
                if (loadGen == _loadGeneration && !ct.IsCancellationRequested)
                    SetLoading(false, null);
            }
        }

        void RefreshVisibleItems()
        {
            string query = (SearchBox.Text ?? "").Trim();
            bool mediaOnly = MediaOnlyCheck.IsChecked == true;

            IEnumerable<RemoteFileItem> filtered = _allCurrentItems;
            if (mediaOnly)
                filtered = filtered.Where(i => i.IsDirectory || i.IsMedia);

            if (!string.IsNullOrEmpty(query))
                filtered = filtered.Where(i => (i.Name ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);

            List<RemoteFileItem> dirs = filtered.Where(i => i.IsDirectory).ToList();
            List<RemoteFileItem> files = filtered.Where(i => !i.IsDirectory).ToList();

            SortItemList(dirs);
            SortItemList(files);

            _visibleItems.Clear();
            foreach (RemoteFileItem d in dirs)
                _visibleItems.Add(d);
            foreach (RemoteFileItem f in files)
                _visibleItems.Add(f);

            if (_visibleItems.Count == 0)
            {
                ShowEmptyState(_allCurrentItems.Count == 0
                    ? I18n._("This folder is empty.")
                    : I18n._("No matching media files in this folder."));
            }
            else
            {
                EmptyStatePanel.Visibility = Visibility.Collapsed;
            }

            UpdateActionButtons();
        }

        void SortItemList(List<RemoteFileItem> list)
        {
            var logical = new StringLogicalComparer();
            IComparer<string> strCmp = logical;

            list.Sort((a, b) =>
            {
                int cmp;
                switch (_sortColumn)
                {
                    case "Type":
                        cmp = string.Compare(a.TypeText, b.TypeText, StringComparison.OrdinalIgnoreCase);
                        if (cmp == 0) cmp = strCmp.Compare(a.Name ?? "", b.Name ?? "");
                        break;
                    case "Size":
                        cmp = a.Size.CompareTo(b.Size);
                        if (cmp == 0) cmp = strCmp.Compare(a.Name ?? "", b.Name ?? "");
                        break;
                    case "Modified":
                        DateTime da = a.ModifiedTime ?? DateTime.MinValue;
                        DateTime db = b.ModifiedTime ?? DateTime.MinValue;
                        cmp = da.CompareTo(db);
                        if (cmp == 0) cmp = strCmp.Compare(a.Name ?? "", b.Name ?? "");
                        break;
                    default:
                        cmp = strCmp.Compare(a.Name ?? "", b.Name ?? "");
                        break;
                }

                return _sortAscending ? cmp : -cmp;
            });
        }

        void ColumnHeader_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is GridViewColumnHeader hdr) || !(hdr.Tag is string col))
                return;

            if (_sortColumn == col)
                _sortAscending = !_sortAscending;
            else
            {
                _sortColumn = col;
                _sortAscending = true;
            }

            RefreshVisibleItems();
        }

        void RebuildBreadcrumbs()
        {
            BreadcrumbPanel.Children.Clear();
            if (_activeSource == null)
                return;

            AddBreadcrumbButton(_activeSource.DisplayName, "/");

            string trimmed = (_currentPath ?? "/").Trim('/');
            if (string.IsNullOrEmpty(trimmed))
                return;

            string[] parts = trimmed.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            string accum = "";
            foreach (string part in parts)
            {
                accum += "/" + part;
                BreadcrumbPanel.Children.Add(new TextBlock
                {
                    Text = "›",
                    Margin = new Thickness(2, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Theme.Foreground2
                });
                AddBreadcrumbButton(part, accum);
            }
        }

        void AddBreadcrumbButton(string label, string targetPath)
        {
            var btn = new Button
            {
                Content = label,
                Style = (Style)FindResource("BreadcrumbButtonStyle")
            };
            btn.Click += (s, ev) => NavigateToPath(targetPath, recordHistory: true);
            BreadcrumbPanel.Children.Add(btn);
        }

        void UpdateNavButtons()
        {
            BackButton.IsEnabled = _activeSource != null && _backHistory.Count > 0;
            ForwardButton.IsEnabled = _activeSource != null && _forwardHistory.Count > 0;
            UpButton.IsEnabled = _activeSource != null && RemoteSource.NormalizeUnixPath(_currentPath) != "/";
            RefreshButton.IsEnabled = _activeSource != null;
            EditPathButton.IsEnabled = _activeSource != null;
        }

        void UpdateDirectoryCountStatus()
        {
            int dirCount = _allCurrentItems.Count(i => i.IsDirectory);
            int mediaCount = _allCurrentItems.Count(i => !i.IsDirectory && i.IsMedia);
            int totalFiles = _allCurrentItems.Count(i => !i.IsDirectory);

            string summary = MediaOnlyCheck.IsChecked == true
                ? string.Format(I18n._("{0} media, {1} folders"), mediaCount, dirCount)
                : string.Format(I18n._("{0} files, {1} folders"), totalFiles, dirCount);

            SetStatus((_activeSource?.DisplayName ?? "") + "  ·  " + summary, isError: false);
        }

        void ShowEmptyState(string message)
        {
            EmptyStateText.Text = message ?? "";
            EmptyStatePanel.Visibility = Visibility.Visible;
        }

        void SetLoading(bool loading, string statusMessage)
        {
            if (_transferCts != null && !loading)
                return;

            LoadingBar.IsIndeterminate = true;
            LoadingBar.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            CancelLoadButton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            if (statusMessage != null)
                SetStatus(statusMessage, isError: false);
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

        void CancelActiveLoad(bool userCancelled = false)
        {
            _loadGeneration++;
            try { _loadCts?.Cancel(); } catch { }
            try { _loadCts?.Dispose(); } catch { }
            _loadCts = null;
            if (_transferCts == null)
            {
                LoadingBar.Visibility = Visibility.Collapsed;
                CancelLoadButton.Visibility = Visibility.Collapsed;
            }
            if (userCancelled)
                SetStatus(I18n._("Loading cancelled."), isError: false);
        }

        void CancelActiveTransfer()
        {
            try { _transferCts?.Cancel(); } catch { }
        }

        void CancelLoadButton_Click(object sender, RoutedEventArgs e)
        {
            if (_transferCts != null)
                CancelActiveTransfer();
            else
                CancelActiveLoad(userCancelled: true);
        }

        void BackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_backHistory.Count == 0)
                return;

            _forwardHistory.Push(_currentPath);
            string prev = _backHistory.Pop();
            NavigateToPath(prev, recordHistory: false);
        }

        void ForwardButton_Click(object sender, RoutedEventArgs e)
        {
            if (_forwardHistory.Count == 0)
                return;

            _backHistory.Push(_currentPath);
            string next = _forwardHistory.Pop();
            NavigateToPath(next, recordHistory: false);
        }

        void UpButton_Click(object sender, RoutedEventArgs e)
        {
            if (_activeSource == null)
                return;

            string parent = RemoteSource.GetUnixParentPath(_currentPath);
            if (!string.Equals(parent, _currentPath, StringComparison.OrdinalIgnoreCase))
                NavigateToPath(parent, recordHistory: true);
        }

        void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            if (_activeSource != null)
                NavigateToPath(_currentPath, recordHistory: false, forceRefresh: true);
        }

        void BreadcrumbBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource == BreadcrumbBorder || e.ClickCount == 2)
                ShowPathEditor();
        }

        void EditPathButton_Click(object sender, RoutedEventArgs e)
        {
            if (PathInputBox.Visibility == Visibility.Visible)
                HidePathEditor();
            else
                ShowPathEditor();
        }

        void ShowPathEditor()
        {
            if (_activeSource == null)
                return;

            PathInputBox.Text = _currentPath;
            BreadcrumbBorder.Visibility = Visibility.Collapsed;
            PathInputBox.Visibility = Visibility.Visible;
            PathInputBox.Focus();
            PathInputBox.SelectAll();
        }

        void HidePathEditor()
        {
            PathInputBox.Visibility = Visibility.Collapsed;
            BreadcrumbBorder.Visibility = Visibility.Visible;
        }

        void PathInputBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                string target = PathInputBox.Text;
                HidePathEditor();
                NavigateToPath(target, recordHistory: true);
                e.Handled = true;
            }
            else if (e.Key == Key.Delete && !SearchBox.IsFocused && !PathInputBox.IsFocused && FilesListView.SelectedItems.Count > 0)
            {
                var _ = DeleteSelectedItemsAsync();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                HidePathEditor();
                e.Handled = true;
            }
        }

        void PathInputBox_LostFocus(object sender, RoutedEventArgs e) => HidePathEditor();

        void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            SearchHintText.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            RefreshVisibleItems();
        }

        void MediaOnlyCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressOptionSave)
                return;

            RefreshVisibleItems();
            if (_activeSource != null)
                UpdateDirectoryCountStatus();
        }

        void OptionCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (!_suppressOptionSave)
                SavePreferences();
        }

        void FilesListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (FilesListView.SelectedItem is RemoteFileItem item)
                OpenOrPlayItem(item, append: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        }

        void OpenOrPlayItem(RemoteFileItem item, bool append)
        {
            if (item == null || _activeSource == null)
                return;

            if (item.IsDirectory)
            {
                NavigateToPath(item.FullPath, recordHistory: true);
                return;
            }

            if (item.IsSubtitle)
            {
                RemotePlaybackService.LoadSubtitleItem(_activeSource, item);
                SetStatus(I18n._("Loaded subtitle:") + " " + item.Name, isError: false);
                return;
            }

            // Pass ordered visible media + all cached items (so subtitles are found even when MediaOnlyCheck is on)
            var orderedDirItems = new List<RemoteFileItem>(_visibleItems.Where(i => !i.IsDirectory && i.IsMedia));
            foreach (RemoteFileItem sub in _allCurrentItems.Where(i => !i.IsDirectory && i.IsSubtitle))
                orderedDirItems.Add(sub);

            bool autoFolder = AutoLoadFolderCheck.IsChecked == true;
            bool autoSubs = AutoLoadSubtitlesCheck.IsChecked == true;

            try
            {
                RemotePlaybackService.PlayItem(_activeSource, item, orderedDirItems, append, autoFolder, autoSubs);
                SetStatus((append ? I18n._("Added to playlist:") : I18n._("Playing:")) + " " + item.Name, isError: false);
                if (!append)
                    MarkSinglePlaying(item);
            }
            catch (Exception ex)
            {
                SetStatus(I18n._("Playback failed:") + " " + ex.Message, isError: true);
            }
        }

        void MarkSinglePlaying(RemoteFileItem active)
        {
            foreach (RemoteFileItem it in _allCurrentItems)
                it.IsPlaying = ReferenceEquals(it, active);
        }

        bool IsOnSmbShareListRoot()
        {
            return _activeSource != null &&
                   _activeSource.Protocol == RemoteProtocol.Smb &&
                   string.IsNullOrWhiteSpace(_activeSource.ShareName) &&
                   RemoteSource.NormalizeUnixPath(_currentPath) == "/";
        }

        List<RemoteFileItem> GetSelectedFileItems()
        {
            return FilesListView.SelectedItems.Cast<RemoteFileItem>()
                .Where(i => i != null)
                .ToList();
        }

        void UpdateActionButtons()
        {
            bool canOperate = _activeSource != null &&
                              _transferCts == null &&
                              !IsOnSmbShareListRoot() &&
                              FilesListView.SelectedItems.Count > 0;

            DownloadButton.IsEnabled = canOperate;
            DeleteButton.IsEnabled = canOperate;
        }

        void FilesListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateActionButtons();
        }

        void FilesListView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            ListViewItem item = FindVisualAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
            if (item != null && !item.IsSelected)
            {
                FilesListView.SelectedItems.Clear();
                item.IsSelected = true;
            }
        }

        void FilesListView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            RemoteFileItem item = FilesListView.SelectedItem as RemoteFileItem;
            if (item == null)
            {
                CtxOpenOrPlay.Visibility = Visibility.Collapsed;
                CtxAppendPlaylist.Visibility = Visibility.Collapsed;
                CtxLoadSubtitle.Visibility = Visibility.Collapsed;
                CtxFileSeparator.Visibility = Visibility.Collapsed;
                CtxDownload.Visibility = Visibility.Collapsed;
                CtxCopyPath.Visibility = Visibility.Collapsed;
                CtxDeleteSeparator.Visibility = Visibility.Collapsed;
                CtxDelete.Visibility = Visibility.Collapsed;
                CtxRefreshSeparator.Visibility = Visibility.Collapsed;
                return;
            }

            bool canModify = !IsOnSmbShareListRoot();
            bool transferBusy = _transferCts != null;

            CtxOpenOrPlay.Visibility = Visibility.Visible;
            CtxOpenOrPlay.Header = item.IsDirectory ? I18n._("Open Folder") : I18n._("Play");
            CtxAppendPlaylist.Visibility = !item.IsDirectory && !item.IsSubtitle ? Visibility.Visible : Visibility.Collapsed;
            CtxLoadSubtitle.Visibility = !item.IsDirectory && item.IsSubtitle ? Visibility.Visible : Visibility.Collapsed;
            CtxFileSeparator.Visibility = Visibility.Visible;

            CtxDownload.Visibility = canModify ? Visibility.Visible : Visibility.Collapsed;
            CtxDownload.IsEnabled = !transferBusy;
            CtxCopyPath.Visibility = Visibility.Visible;

            CtxDeleteSeparator.Visibility = canModify ? Visibility.Visible : Visibility.Collapsed;
            CtxDelete.Visibility = canModify ? Visibility.Visible : Visibility.Collapsed;
            CtxDelete.IsEnabled = !transferBusy;
            CtxRefreshSeparator.Visibility = Visibility.Visible;
        }

        string GetDefaultDownloadDirectory()
        {
            if (!string.IsNullOrWhiteSpace(App.Settings.RemoteLastDownloadDir) &&
                System.IO.Directory.Exists(App.Settings.RemoteLastDownloadDir))
                return App.Settings.RemoteLastDownloadDir;

            string downloads = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (System.IO.Directory.Exists(downloads))
                return downloads;

            return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        }

        async void CtxDownload_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem)
            {
                MenuHelp.CloseImmediately(FileContextMenu);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }

            await DownloadSelectedItemsAsync();
        }

        async Task DownloadSelectedItemsAsync()
        {
            if (_activeSource == null || _transferCts != null || IsOnSmbShareListRoot())
                return;

            List<RemoteFileItem> selected = GetSelectedFileItems();
            if (selected.Count == 0)
                return;

            RemoteSource targetSource = _activeSource.Clone();
            string initialDir = GetDefaultDownloadDirectory();

            bool singleFile = selected.Count == 1 && !selected[0].IsDirectory;
            string singleSavePath = null;
            string folderTargetDir = null;

            if (singleFile)
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = I18n._("Save Remote File"),
                    FileName = RemoteTransferService.SanitizeLocalName(selected[0].Name),
                    InitialDirectory = initialDir,
                    OverwritePrompt = true
                };

                if (dlg.ShowDialog(this) != true)
                    return;

                singleSavePath = dlg.FileName;
                string chosenDir = System.IO.Path.GetDirectoryName(singleSavePath);
                if (!string.IsNullOrEmpty(chosenDir))
                    App.Settings.RemoteLastDownloadDir = chosenDir;
            }
            else
            {
                var fb = new FolderBrowser { InitialDirectory = initialDir };
                IntPtr ownerHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (!fb.Show(ownerHwnd) || string.IsNullOrWhiteSpace(fb.SelectedPath))
                    return;

                folderTargetDir = fb.SelectedPath;
                App.Settings.RemoteLastDownloadDir = folderTargetDir;
            }

            _transferCts = new CancellationTokenSource();
            CancellationToken ct = _transferCts.Token;
            UpdateActionButtons();

            LoadingBar.Visibility = Visibility.Visible;
            LoadingBar.IsIndeterminate = true;
            CancelLoadButton.Visibility = Visibility.Visible;

            var progress = new Progress<RemoteTransferProgress>(p =>
            {
                if (p == null)
                    return;

                if (p.Phase == "scanning")
                {
                    LoadingBar.IsIndeterminate = true;
                    SetStatus(I18n._("Scanning remote folder:") + " " + p.CurrentFileName, isError: false);
                    return;
                }

                if (p.Percent >= 0)
                {
                    LoadingBar.IsIndeterminate = false;
                    LoadingBar.Value = p.Percent;
                }
                else
                {
                    LoadingBar.IsIndeterminate = true;
                }

                string prefix = p.TotalFiles > 1 ? $"[{p.FileIndex}/{p.TotalFiles}] " : "";
                string pctPart = p.Percent >= 0 ? $" · {p.Percent}%" : "";
                string speedPart = p.BytesPerSecond > 0
                    ? $" ({RemoteFileItem.FormatSize((long)p.BytesPerSecond)}/s)"
                    : "";

                SetStatus(I18n._("Downloading:") + " " + prefix + p.CurrentFileName + pctPart + speedPart, isError: false);
            });

            try
            {
                if (singleFile)
                {
                    await RemoteTransferService.DownloadFileAsync(targetSource, selected[0], singleSavePath, progress, ct);
                    SetStatus(I18n._("Download complete:") + " " + singleSavePath, isError: false, isSuccess: true);
                }
                else
                {
                    int count = await RemoteTransferService.DownloadItemsToFolderAsync(targetSource, selected, folderTargetDir, progress, ct);
                    SetStatus(string.Format(I18n._("Download complete: {0} files saved to {1}"), count, folderTargetDir), isError: false, isSuccess: true);
                }
            }
            catch (OperationCanceledException)
            {
                SetStatus(I18n._("Download cancelled."), isError: false);
            }
            catch (Exception ex)
            {
                SetStatus(I18n._("Download failed:") + " " + ex.Message, isError: true);
            }
            finally
            {
                try { _transferCts?.Dispose(); } catch { }
                _transferCts = null;
                LoadingBar.IsIndeterminate = true;
                LoadingBar.Visibility = Visibility.Collapsed;
                CancelLoadButton.Visibility = Visibility.Collapsed;
                UpdateActionButtons();
            }
        }

        async void CtxDelete_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem)
            {
                MenuHelp.CloseImmediately(FileContextMenu);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }

            await DeleteSelectedItemsAsync();
        }

        async Task DeleteSelectedItemsAsync()
        {
            if (_activeSource == null || _transferCts != null || IsOnSmbShareListRoot())
                return;

            List<RemoteFileItem> selected = GetSelectedFileItems();
            if (selected.Count == 0)
                return;

            string confirmText;
            if (selected.Count == 1)
            {
                RemoteFileItem one = selected[0];
                confirmText = one.IsDirectory
                    ? string.Format(I18n._("Permanently delete remote folder '{0}' and all of its contents? This action cannot be undone."), one.Name)
                    : string.Format(I18n._("Permanently delete remote file '{0}'? This action cannot be undone."), one.Name);
            }
            else
            {
                bool hasDir = selected.Any(i => i.IsDirectory);
                confirmText = hasDir
                    ? string.Format(I18n._("Permanently delete {0} selected remote items (including folders and all their contents)? This action cannot be undone."), selected.Count)
                    : string.Format(I18n._("Permanently delete {0} selected remote files? This action cannot be undone."), selected.Count);
            }

            MessageBoxResult confirm = MessageBox.Show(
                this,
                confirmText,
                I18n._("Confirm Delete"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes)
                return;

            RemoteSource targetSource = _activeSource.Clone();
            string targetSourceId = _activeSource.Id;
            string targetDirPath = _currentPath;

            _transferCts = new CancellationTokenSource();
            CancellationToken ct = _transferCts.Token;
            UpdateActionButtons();

            LoadingBar.IsIndeterminate = true;
            LoadingBar.Visibility = Visibility.Visible;
            CancelLoadButton.Visibility = Visibility.Visible;

            var progress = new Progress<string>(name =>
            {
                SetStatus(I18n._("Deleting:") + " " + name, isError: false);
            });

            List<RemoteFileItem> deleted = new List<RemoteFileItem>();
            try
            {
                await RemoteTransferService.DeleteItemsAsync(
                    targetSource,
                    selected,
                    progress,
                    ct,
                    item => deleted.Add(item));
                RemoveDeletedFromView(targetSourceId, targetDirPath, deleted);

                string doneMsg = deleted.Count == 1
                    ? I18n._("Deleted:") + " " + deleted[0].Name
                    : string.Format(I18n._("Deleted {0} items."), deleted.Count);
                SetStatus(doneMsg, isError: false, isSuccess: true);
            }
            catch (OperationCanceledException)
            {
                RemoveDeletedFromView(targetSourceId, targetDirPath, deleted);
                SetStatus(I18n._("Delete cancelled."), isError: false);
            }
            catch (Exception ex)
            {
                RemoveDeletedFromView(targetSourceId, targetDirPath, deleted);
                SetStatus(I18n._("Delete failed:") + " " + ex.Message, isError: true);
            }
            finally
            {
                try { _transferCts?.Dispose(); } catch { }
                _transferCts = null;
                LoadingBar.Visibility = Visibility.Collapsed;
                CancelLoadButton.Visibility = Visibility.Collapsed;
                UpdateActionButtons();
            }
        }

        void RemoveDeletedFromView(string sourceId, string dirPath, List<RemoteFileItem> deleted)
        {
            if (deleted == null || deleted.Count == 0)
                return;

            if (_activeSource == null || _activeSource.Id != sourceId ||
                !string.Equals(_currentPath, dirPath, StringComparison.OrdinalIgnoreCase))
                return;

            var deletedPaths = new HashSet<string>(deleted.Select(d => d.FullPath), StringComparer.OrdinalIgnoreCase);
            _allCurrentItems.RemoveAll(i => deletedPaths.Contains(i.FullPath));
            RefreshVisibleItems();
        }

        void CtxOpenOrPlay_Click(object sender, RoutedEventArgs e)
        {
            if (FilesListView.SelectedItem is RemoteFileItem item)
                OpenOrPlayItem(item, append: false);
        }

        void CtxAppendPlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (_activeSource == null)
                return;

            var selectedFiles = FilesListView.SelectedItems.Cast<RemoteFileItem>()
                .Where(i => i != null && !i.IsDirectory && !i.IsSubtitle)
                .ToList();

            foreach (RemoteFileItem item in selectedFiles)
                OpenOrPlayItem(item, append: true);
        }

        void CtxLoadSubtitle_Click(object sender, RoutedEventArgs e)
        {
            if (_activeSource == null || !(FilesListView.SelectedItem is RemoteFileItem item) || item.IsDirectory)
                return;

            RemotePlaybackService.LoadSubtitleItem(_activeSource, item);
            SetStatus(I18n._("Loaded subtitle:") + " " + item.Name, isError: false);
        }

        void CtxCopyPath_Click(object sender, RoutedEventArgs e)
        {
            if (_activeSource == null || !(FilesListView.SelectedItem is RemoteFileItem item))
                return;

            string text = item.FullPath;
            using (IRemoteFileClient client = RemoteClientFactory.Create(_activeSource))
            {
                string direct = client.TryGetDirectPlayPath(item.FullPath);
                if (!string.IsNullOrEmpty(direct))
                    text = direct;
            }

            try
            {
                Clipboard.SetText(text);
                SetStatus(I18n._("Copied:") + " " + text, isError: false);
            }
            catch { }
        }

        void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F5)
            {
                RefreshButton_Click(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
            {
                ShowPathEditor();
                e.Handled = true;
            }
            else if (e.Key == Key.Back && !SearchBox.IsFocused && !PathInputBox.IsFocused)
            {
                UpButton_Click(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && !SearchBox.IsFocused && !PathInputBox.IsFocused && FilesListView.SelectedItem is RemoteFileItem item)
            {
                OpenOrPlayItem(item, append: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
                e.Handled = true;
            }
            else if (e.Key == Key.Delete && !SearchBox.IsFocused && !PathInputBox.IsFocused && FilesListView.SelectedItems.Count > 0)
            {
                var _ = DeleteSelectedItemsAsync();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                if (PathInputBox.Visibility == Visibility.Visible)
                {
                    HidePathEditor();
                    e.Handled = true;
                }
                else if (!string.IsNullOrEmpty(SearchBox.Text))
                {
                    SearchBox.Text = "";
                    e.Handled = true;
                }
                else
                {
                    Close();
                    e.Handled = true;
                }
            }
        }

        void Core_FileLoaded()
        {
            try
            {
                string corePath = Core.GetPropertyString("path");
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (IsLoaded)
                        UpdatePlayingHighlight(corePath);
                }));
            }
            catch { }
        }

        void UpdatePlayingHighlight(string corePathOverride = null)
        {
            if (_activeSource == null || _allCurrentItems.Count == 0)
                return;

            string corePath = corePathOverride ?? Core.GetPropertyString("path");
            if (string.IsNullOrEmpty(corePath))
            {
                foreach (RemoteFileItem it in _allCurrentItems)
                    it.IsPlaying = false;
                return;
            }

            if (LocalStreamProxy.Instance.TryResolveDisplayInfo(corePath, out string srcId, out string remPath, out _))
            {
                bool sameSource = string.Equals(srcId, _activeSource.Id, StringComparison.OrdinalIgnoreCase);
                foreach (RemoteFileItem it in _allCurrentItems)
                    it.IsPlaying = sameSource && !it.IsDirectory && string.Equals(it.FullPath, remPath, StringComparison.OrdinalIgnoreCase);
                return;
            }

            if (_activeSource.Protocol == RemoteProtocol.Smb)
            {
                string normCore = Core.ConvertFilePath(corePath);
                using (IRemoteFileClient client = RemoteClientFactory.Create(_activeSource))
                {
                    foreach (RemoteFileItem it in _allCurrentItems)
                    {
                        if (it.IsDirectory)
                        {
                            it.IsPlaying = false;
                            continue;
                        }

                        string direct = client.TryGetDirectPlayPath(it.FullPath);
                        it.IsPlaying = !string.IsNullOrEmpty(direct) &&
                            string.Equals(direct, normCore, StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            Core.FileLoaded -= Core_FileLoaded;
            CancelActiveLoad();
            CancelActiveTransfer();
            SavePreferences();
            if (ReferenceEquals(_instance, this))
                _instance = null;
            base.OnClosed(e);
        }
    }
}
