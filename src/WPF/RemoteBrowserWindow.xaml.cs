
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

using mpvnet.Remote;
using static mpvnet.Global;

namespace mpvnet
{
    public partial class RemoteBrowserWindow : Window, INotifyPropertyChanged
    {
        static RemoteBrowserWindow _instance;
        static volatile bool _isOpen;
        static volatile bool _hasActiveTransfer;

        public static bool IsOpen => _isOpen;
        public static bool HasActiveTransfer => _hasActiveTransfer;

        public event PropertyChangedEventHandler PropertyChanged;

        readonly ObservableCollection<RemoteSource> _sources = new ObservableCollection<RemoteSource>();
        readonly ObservableCollection<RemoteFileItem> _visibleItems = new ObservableCollection<RemoteFileItem>();
        readonly List<RemoteFileItem> _allCurrentItems = new List<RemoteFileItem>();
        readonly Stack<string> _backHistory = new Stack<string>();
        readonly Stack<string> _forwardHistory = new Stack<string>();

        RemoteSource _activeSource;
        string _currentPath = "/";
        RemoteBrowserViewMode _viewMode = RemoteBrowserViewMode.Details;
        RemoteBrowserViewMode _lastIconSize = RemoteBrowserViewMode.LargeIcons;
        RemoteBrowserSortColumn _sortColumn = RemoteBrowserSortColumn.Name;
        bool _sortAscending = true;
        bool _foldersFirst = true;
        bool _syncingSelection;
        bool _rightClickOnItem;
        bool _pendingForceThumbnailRefresh;
        bool _clearingThumbCache;

        double _iconItemWidth = 176;
        double _iconItemHeight = 166;
        double _iconPreviewWidth = 156;
        double _iconPreviewHeight = 108;

        RemoteThumbnailService _thumbnailService;
        VirtualizingWrapPanel _iconWrapPanel;
        ContextMenu _fileContextMenu;
        ContextMenu _blankAreaContextMenu;

        CancellationTokenSource _loadCts;
        long _loadGeneration;
        CancellationTokenSource _transferCts;
        bool _suppressOptionSave = true;

        public Theme Theme => Theme.Current;

        public double IconItemWidth => _iconItemWidth;
        public double IconItemHeight => _iconItemHeight;
        public double IconCardInnerWidth => Math.Max(80, _iconItemWidth - 22);
        public double IconPreviewWidth => _iconPreviewWidth;
        public double IconPreviewHeight => _iconPreviewHeight;

        void NotifyPropertyChanged(string name)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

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
            _isOpen = true;

            _fileContextMenu = FileContextMenu;
            _blankAreaContextMenu = BlankAreaContextMenu;
            FilesIconListBox.ContextMenu = FileContextMenu;
            _thumbnailService = new RemoteThumbnailService(Dispatcher);

            SourcesListBox.ItemsSource = _sources;
            FilesListView.ItemsSource = _visibleItems;
            FilesIconListBox.ItemsSource = _visibleItems;

            MenuHelp.DisableCloseAnimation(SourceContextMenu);
            MenuHelp.DisableCloseAnimation(_fileContextMenu);
            MenuHelp.DisableCloseAnimation(_blankAreaContextMenu);
            MenuHelp.DisableCloseAnimation(SortMenu);
            MenuHelp.DisableCloseAnimation(ViewMenu);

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

            SortButton.ToolTip = I18n._("Sort options");
            ViewToggleButton.ToolTip = I18n._("Switch between List and Icon view");
            ViewDropdownButton.ToolTip = I18n._("View options");

            ViewMenuDetails.Header = I18n._("Details");
            ViewMenuMedium.Header = I18n._("Medium Icons");
            ViewMenuLarge.Header = I18n._("Large Icons");
            ViewMenuExtraLarge.Header = I18n._("Extra Large Icons");
            ViewMenuClearDirThumbCache.Header = I18n._("Clear current folder thumbnail cache");
            ViewMenuClearAllThumbCache.Header = I18n._("Clear all thumbnail cache...");

            SortMenuName.Header = I18n._("Name");
            SortMenuModified.Header = I18n._("Modified");
            SortMenuSize.Header = I18n._("Size");
            SortMenuType.Header = I18n._("Type");
            SortMenuAsc.Header = I18n._("Ascending");
            SortMenuDesc.Header = I18n._("Descending");
            SortMenuFoldersFirst.Header = I18n._("Folders first");

            CtxViewSubmenu.Header = I18n._("View mode");
            CtxViewDetails.Header = I18n._("Details");
            CtxViewMedium.Header = I18n._("Medium Icons");
            CtxViewLarge.Header = I18n._("Large Icons");
            CtxViewExtraLarge.Header = I18n._("Extra Large Icons");

            CtxSortSubmenu.Header = I18n._("Sort by");
            CtxSortName.Header = I18n._("Name");
            CtxSortModified.Header = I18n._("Modified");
            CtxSortSize.Header = I18n._("Size");
            CtxSortType.Header = I18n._("Type");
            CtxSortAsc.Header = I18n._("Ascending");
            CtxSortDesc.Header = I18n._("Descending");
            CtxFoldersFirst.Header = I18n._("Folders first");
            CtxBlankRefresh.Header = I18n._("Refresh");

            CtxOpenOrPlay.Header = I18n._("Play");
            CtxAppendPlaylist.Header = I18n._("Add to Playlist");
            CtxLoadSubtitle.Header = I18n._("Load as Subtitle");
            CtxDownload.Header = I18n._("Download...");
            CtxCopyPath.Header = I18n._("Copy Path");
            CtxDelete.Header = I18n._("Delete");
            CtxRefreshDir.Header = I18n._("Refresh");

            UpdateSortIndicators();
            UpdateViewIndicators();
        }

        void RestorePreferences()
        {
            _suppressOptionSave = true;
            try
            {
                MediaOnlyCheck.IsChecked = App.Settings.RemoteMediaOnly;
                AutoLoadFolderCheck.IsChecked = App.Settings.RemoteAutoLoadFolder;
                AutoLoadSubtitlesCheck.IsChecked = App.Settings.RemoteAutoLoadSubtitles;

                _lastIconSize = RemoteBrowserSortHelper.ParseIconSize(App.Settings.RemoteBrowserLastIconSize);
                _viewMode = RemoteBrowserSortHelper.ParseViewMode(App.Settings.RemoteBrowserViewMode);
                if (RemoteBrowserSortHelper.IsIconView(_viewMode))
                    _lastIconSize = _viewMode;

                _sortColumn = RemoteBrowserSortHelper.ParseSortColumn(App.Settings.RemoteBrowserSortColumn);
                _sortAscending = App.Settings.RemoteBrowserSortAscending;
                _foldersFirst = App.Settings.RemoteBrowserFoldersFirst;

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

                ApplyViewMode(_viewMode, save: false);
                UpdateSortIndicators();
            }
            finally
            {
                _suppressOptionSave = false;
            }
        }

        void SavePreferences(bool persistToDisk = false)
        {
            App.Settings.RemoteMediaOnly = MediaOnlyCheck.IsChecked == true;
            App.Settings.RemoteAutoLoadFolder = AutoLoadFolderCheck.IsChecked == true;
            App.Settings.RemoteAutoLoadSubtitles = AutoLoadSubtitlesCheck.IsChecked == true;
            App.Settings.RemoteLastSourceId = _activeSource?.Id ?? "";
            App.Settings.RemoteBrowserViewMode = _viewMode.ToString();
            App.Settings.RemoteBrowserLastIconSize = _lastIconSize.ToString();
            App.Settings.RemoteBrowserSortColumn = _sortColumn.ToString();
            App.Settings.RemoteBrowserSortAscending = _sortAscending;
            App.Settings.RemoteBrowserFoldersFirst = _foldersFirst;

            if (WindowState == WindowState.Normal && Width >= 500 && Height >= 360)
            {
                App.Settings.RemoteBrowserBounds = new System.Drawing.Rectangle(
                    (int)Math.Round(Left),
                    (int)Math.Round(Top),
                    (int)Math.Round(Width),
                    (int)Math.Round(Height));
            }

            if (persistToDisk)
                App.SaveSettingsSafe();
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
                _thumbnailService?.CancelSession();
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
                UpdateSelectionStatus();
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
            _thumbnailService?.CancelSession();
            if (forceRefresh)
                _pendingForceThumbnailRefresh = true;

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
            CancellationTokenSource loadCts = new CancellationTokenSource();
            _loadCts = loadCts;
            CancellationToken ct = loadCts.Token;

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

                bool clearNeg = _pendingForceThumbnailRefresh;
                _pendingForceThumbnailRefresh = false;
                BeginAndScheduleThumbnails(clearNeg);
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
                bool cancelled = ct.IsCancellationRequested;
                if (ReferenceEquals(_loadCts, loadCts))
                {
                    _loadCts = null;
                    try { loadCts.Dispose(); } catch { }
                }
                if (loadGen == _loadGeneration && !cancelled)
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

            List<RemoteFileItem> sorted = RemoteBrowserSortHelper.SortItems(filtered, _sortColumn, _sortAscending, _foldersFirst);

            _visibleItems.Clear();
            foreach (RemoteFileItem item in sorted)
                _visibleItems.Add(item);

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
            if (RemoteBrowserSortHelper.IsIconView(_viewMode))
                ScheduleVisibleThumbnails();
        }

        string GetSortColumnLabel(RemoteBrowserSortColumn col)
        {
            switch (col)
            {
                case RemoteBrowserSortColumn.Modified: return I18n._("Modified");
                case RemoteBrowserSortColumn.Size: return I18n._("Size");
                case RemoteBrowserSortColumn.Type: return I18n._("Type");
                case RemoteBrowserSortColumn.Name:
                default: return I18n._("Name");
            }
        }

        void UpdateSortIndicators()
        {
            string arrow = _sortAscending ? " ▲" : " ▼";
            HdrName.Content = I18n._("Name") + (_sortColumn == RemoteBrowserSortColumn.Name ? arrow : "");
            HdrType.Content = I18n._("Type") + (_sortColumn == RemoteBrowserSortColumn.Type ? arrow : "");
            HdrSize.Content = I18n._("Size") + (_sortColumn == RemoteBrowserSortColumn.Size ? arrow : "");
            HdrModified.Content = I18n._("Modified") + (_sortColumn == RemoteBrowserSortColumn.Modified ? arrow : "");

            SortButton.Content = "⇅ " + GetSortColumnLabel(_sortColumn) + arrow + " ▾";

            SortMenuName.IsChecked = _sortColumn == RemoteBrowserSortColumn.Name;
            SortMenuModified.IsChecked = _sortColumn == RemoteBrowserSortColumn.Modified;
            SortMenuSize.IsChecked = _sortColumn == RemoteBrowserSortColumn.Size;
            SortMenuType.IsChecked = _sortColumn == RemoteBrowserSortColumn.Type;
            SortMenuAsc.IsChecked = _sortAscending;
            SortMenuDesc.IsChecked = !_sortAscending;
            SortMenuFoldersFirst.IsChecked = _foldersFirst;

            CtxSortName.IsChecked = _sortColumn == RemoteBrowserSortColumn.Name;
            CtxSortModified.IsChecked = _sortColumn == RemoteBrowserSortColumn.Modified;
            CtxSortSize.IsChecked = _sortColumn == RemoteBrowserSortColumn.Size;
            CtxSortType.IsChecked = _sortColumn == RemoteBrowserSortColumn.Type;
            CtxSortAsc.IsChecked = _sortAscending;
            CtxSortDesc.IsChecked = !_sortAscending;
            CtxFoldersFirst.IsChecked = _foldersFirst;
        }

        void UpdateViewIndicators()
        {
            bool isIcon = RemoteBrowserSortHelper.IsIconView(_viewMode);
            ViewToggleButton.Content = isIcon ? "☰" : "⊞";

            ViewMenuDetails.IsChecked = _viewMode == RemoteBrowserViewMode.Details;
            ViewMenuMedium.IsChecked = _viewMode == RemoteBrowserViewMode.MediumIcons;
            ViewMenuLarge.IsChecked = _viewMode == RemoteBrowserViewMode.LargeIcons;
            ViewMenuExtraLarge.IsChecked = _viewMode == RemoteBrowserViewMode.ExtraLargeIcons;

            CtxViewDetails.IsChecked = _viewMode == RemoteBrowserViewMode.Details;
            CtxViewMedium.IsChecked = _viewMode == RemoteBrowserViewMode.MediumIcons;
            CtxViewLarge.IsChecked = _viewMode == RemoteBrowserViewMode.LargeIcons;
            CtxViewExtraLarge.IsChecked = _viewMode == RemoteBrowserViewMode.ExtraLargeIcons;
        }

        void ApplySort(RemoteBrowserSortColumn col, bool ascending, bool foldersFirst, bool save = true)
        {
            _sortColumn = col;
            _sortAscending = ascending;
            _foldersFirst = foldersFirst;

            UpdateSortIndicators();
            RefreshVisibleItems();

            if (save && !_suppressOptionSave)
                SavePreferences(persistToDisk: true);
        }

        void ApplyViewMode(RemoteBrowserViewMode mode, bool save = true)
        {
            bool wasIcon = RemoteBrowserSortHelper.IsIconView(_viewMode);
            ListBox prevControl = GetActiveListBox();
            List<RemoteFileItem> prevSelected = prevControl != null
                ? prevControl.SelectedItems.Cast<RemoteFileItem>().Where(i => i != null).ToList()
                : new List<RemoteFileItem>();
            RemoteFileItem prevPrimary = prevControl != null ? prevControl.SelectedItem as RemoteFileItem : null;

            _viewMode = mode;
            bool isIcon = RemoteBrowserSortHelper.IsIconView(mode);
            if (isIcon)
            {
                _lastIconSize = mode;
                double itemW, itemH, prevW, prevH;
                RemoteBrowserSortHelper.GetCardMetrics(mode, out itemW, out itemH, out prevW, out prevH);
                _iconItemWidth = itemW;
                _iconItemHeight = itemH;
                _iconPreviewWidth = prevW;
                _iconPreviewHeight = prevH;
                NotifyPropertyChanged(nameof(IconItemWidth));
                NotifyPropertyChanged(nameof(IconItemHeight));
                NotifyPropertyChanged(nameof(IconCardInnerWidth));
                NotifyPropertyChanged(nameof(IconPreviewWidth));
                NotifyPropertyChanged(nameof(IconPreviewHeight));
            }

            FilesListView.Visibility = isIcon ? Visibility.Collapsed : Visibility.Visible;
            FilesIconListBox.Visibility = isIcon ? Visibility.Visible : Visibility.Collapsed;

            UpdateViewIndicators();

            ListBox nextControl = isIcon ? (ListBox)FilesIconListBox : FilesListView;
            RemoteFileItem scrollTarget = null;
            if (prevSelected.Count > 0)
            {
                _syncingSelection = true;
                try
                {
                    nextControl.SelectedItems.Clear();
                    foreach (RemoteFileItem it in prevSelected)
                    {
                        if (_visibleItems.Contains(it))
                            nextControl.SelectedItems.Add(it);
                    }
                    if (prevPrimary != null && _visibleItems.Contains(prevPrimary))
                        scrollTarget = prevPrimary;
                    else if (nextControl.SelectedItems.Count > 0)
                        scrollTarget = nextControl.SelectedItems[0] as RemoteFileItem;
                }
                finally
                {
                    _syncingSelection = false;
                }
            }

            if (isIcon)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    if (scrollTarget != null && _visibleItems.Contains(scrollTarget))
                        nextControl.ScrollIntoView(scrollTarget);

                    if (RemoteBrowserSortHelper.IsIconView(_viewMode))
                    {
                        if (!wasIcon)
                            BeginAndScheduleThumbnails(clearNegative: false);
                        else
                            ScheduleVisibleThumbnails();
                    }
                }));
            }
            else
            {
                _thumbnailService?.CancelSession();
                if (scrollTarget != null)
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                    {
                        if (!RemoteBrowserSortHelper.IsIconView(_viewMode) && _visibleItems.Contains(scrollTarget))
                            nextControl.ScrollIntoView(scrollTarget);
                    }));
                }
            }

            UpdateActionButtons();
            if (save && !_suppressOptionSave)
                SavePreferences(persistToDisk: true);
        }

        void BeginAndScheduleThumbnails(bool clearNegative)
        {
            if (_thumbnailService == null || _activeSource == null || !RemoteBrowserSortHelper.IsIconView(_viewMode))
                return;

            _thumbnailService.BeginSession(_activeSource, _allCurrentItems, clearNegative);
            ScheduleVisibleThumbnails();
        }

        void ScheduleVisibleThumbnails()
        {
            if (_thumbnailService == null || _activeSource == null || !RemoteBrowserSortHelper.IsIconView(_viewMode) || _visibleItems.Count == 0)
                return;

            int first = 0;
            int last = Math.Min(_visibleItems.Count - 1, 24);
            if (_iconWrapPanel != null)
            {
                int pf, pl;
                _iconWrapPanel.GetCurrentVisibleRange(out pf, out pl);
                if (pf >= 0 && pl >= pf)
                {
                    first = pf;
                    last = pl;
                }
            }

            _thumbnailService.UpdateViewport(first, last, _visibleItems);
        }

        void IconWrapPanel_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is VirtualizingWrapPanel panel && !ReferenceEquals(_iconWrapPanel, panel))
            {
                if (_iconWrapPanel != null)
                    _iconWrapPanel.VisibleRangeChanged -= IconWrapPanel_VisibleRangeChanged;

                _iconWrapPanel = panel;
                _iconWrapPanel.VisibleRangeChanged += IconWrapPanel_VisibleRangeChanged;
                ScheduleVisibleThumbnails();
            }
        }

        void IconWrapPanel_VisibleRangeChanged(int firstIndex, int lastIndex)
        {
            if (_thumbnailService == null || _activeSource == null || !RemoteBrowserSortHelper.IsIconView(_viewMode))
                return;

            if (firstIndex >= 0 && lastIndex >= firstIndex)
                _thumbnailService.UpdateViewport(firstIndex, lastIndex, _visibleItems);
        }

        void ColumnHeader_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is GridViewColumnHeader hdr) || !(hdr.Tag is string colStr))
                return;

            RemoteBrowserSortColumn col = RemoteBrowserSortHelper.ParseSortColumn(colStr);
            bool nextAsc = _sortColumn == col ? !_sortAscending : true;
            ApplySort(col, nextAsc, _foldersFirst, save: true);
        }

        void SortButton_Click(object sender, RoutedEventArgs e)
        {
            UpdateSortIndicators();
            SortMenu.PlacementTarget = SortButton;
            SortMenu.Placement = PlacementMode.Bottom;
            SortMenu.IsOpen = true;
        }

        void SortColumnMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is MenuItem mi) || !(mi.Tag is string colStr))
                return;

            RemoteBrowserSortColumn col = RemoteBrowserSortHelper.ParseSortColumn(colStr);
            ApplySort(col, _sortAscending, _foldersFirst, save: true);
        }

        void SortDirectionMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is MenuItem mi) || !(mi.Tag is string dir))
                return;

            bool asc = string.Equals(dir, "Asc", StringComparison.OrdinalIgnoreCase);
            ApplySort(_sortColumn, asc, _foldersFirst, save: true);
        }

        void FoldersFirstMenuItem_Click(object sender, RoutedEventArgs e)
        {
            ApplySort(_sortColumn, _sortAscending, !_foldersFirst, save: true);
        }

        void ViewToggleButton_Click(object sender, RoutedEventArgs e)
        {
            RemoteBrowserViewMode next = RemoteBrowserSortHelper.IsIconView(_viewMode)
                ? RemoteBrowserViewMode.Details
                : _lastIconSize;
            ApplyViewMode(next, save: true);
        }

        void ViewDropdownButton_Click(object sender, RoutedEventArgs e)
        {
            UpdateViewIndicators();
            bool busy = _clearingThumbCache || _transferCts != null || _loadCts != null || LoadingBar.Visibility == Visibility.Visible;
            ViewMenuClearDirThumbCache.IsEnabled = !busy && _activeSource != null && _allCurrentItems.Count > 0 && !IsOnSmbShareListRoot();
            ViewMenuClearAllThumbCache.IsEnabled = !_clearingThumbCache && _transferCts == null;
            ViewMenu.PlacementTarget = ViewDropdownButton;
            ViewMenu.Placement = PlacementMode.Bottom;
            ViewMenu.IsOpen = true;
        }

        async void ViewMenuClearDirThumbCache_Click(object sender, RoutedEventArgs e)
        {
            if (_clearingThumbCache || _thumbnailService == null || _activeSource == null || _allCurrentItems.Count == 0)
                return;

            RemoteSource src = _activeSource.Clone();
            string dirPath = _currentPath;
            List<RemoteFileItem> snapshot = _allCurrentItems.ToList();

            _clearingThumbCache = true;
            try
            {
                _thumbnailService.CancelSession();
                int cleared = await Task.Run(() =>
                {
                    List<RemoteFileItem> ignored;
                    return _thumbnailService.InvalidateItems(src, snapshot, snapshot, out ignored);
                });

                if (_activeSource != null && _activeSource.Id == src.Id &&
                    string.Equals(_currentPath, dirPath, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (RemoteFileItem item in _allCurrentItems)
                    {
                        item.Thumbnail = null;
                        item.IsThumbnailLoading = false;
                    }

                    if (RemoteBrowserSortHelper.IsIconView(_viewMode))
                        BeginAndScheduleThumbnails(clearNegative: true);
                }

                string msg = cleared > 0
                    ? string.Format(I18n._("Cleared {0} cached thumbnails in current folder."), cleared)
                    : I18n._("No cached thumbnails to clear in current folder.");
                SetStatus(msg, isError: false, isSuccess: cleared > 0);
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, isError: true);
            }
            finally
            {
                _clearingThumbCache = false;
            }
        }

        async void ViewMenuClearAllThumbCache_Click(object sender, RoutedEventArgs e)
        {
            if (_clearingThumbCache || _thumbnailService == null)
                return;

            _clearingThumbCache = true;
            try
            {
                RemoteThumbnailService.DiskCacheStats stats = await Task.Run(
                    () => RemoteThumbnailService.GetDiskCacheStats(_thumbnailService.DiskCacheDirectory));

                string prompt = stats.FileCount > 0
                    ? string.Format(
                        I18n._("Clear all cached remote thumbnails ({0} files, {1})? Thumbnails will be regenerated on demand when browsing."),
                        stats.FileCount,
                        RemoteFileItem.FormatSize(stats.TotalBytes))
                    : I18n._("Clear all cached remote thumbnails? Thumbnails will be regenerated on demand when browsing.");

                MessageBoxResult confirm = MessageBox.Show(
                    this,
                    prompt,
                    I18n._("Clear Thumbnail Cache"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No);

                if (confirm != MessageBoxResult.Yes)
                    return;

                int cleared = await _thumbnailService.ClearAllCacheAsync();

                foreach (RemoteFileItem item in _allCurrentItems)
                {
                    item.Thumbnail = null;
                    item.IsThumbnailLoading = false;
                }

                if (_activeSource != null && RemoteBrowserSortHelper.IsIconView(_viewMode))
                    BeginAndScheduleThumbnails(clearNegative: true);

                string msg = cleared > 0
                    ? string.Format(I18n._("Cleared all {0} cached thumbnails."), cleared)
                    : I18n._("Thumbnail cache is already empty.");
                SetStatus(msg, isError: false, isSuccess: cleared > 0);
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, isError: true);
            }
            finally
            {
                _clearingThumbCache = false;
            }
        }

        void ViewMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is MenuItem mi) || !(mi.Tag is string modeStr))
                return;

            RemoteBrowserViewMode mode = RemoteBrowserSortHelper.ParseViewMode(modeStr);
            ApplyViewMode(mode, save: true);
        }

        void FileAreaGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.Control)
                return;

            RemoteBrowserViewMode next = RemoteBrowserSortHelper.StepViewMode(_viewMode, e.Delta > 0 ? 1 : -1);
            if (next != _viewMode)
                ApplyViewMode(next, save: true);

            e.Handled = true;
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
            UpdateSelectionStatus();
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

        public static int ResolveNavigationDirection(MouseButton button)
        {
            if (button == MouseButton.XButton1)
                return -1;
            if (button == MouseButton.XButton2)
                return 1;
            return 0;
        }

        bool NavigateBack()
        {
            if (_activeSource == null || _backHistory.Count == 0)
                return false;

            _forwardHistory.Push(_currentPath);
            string prev = _backHistory.Pop();
            NavigateToPath(prev, recordHistory: false);
            return true;
        }

        bool NavigateForward()
        {
            if (_activeSource == null || _forwardHistory.Count == 0)
                return false;

            _backHistory.Push(_currentPath);
            string next = _forwardHistory.Pop();
            NavigateToPath(next, recordHistory: false);
            return true;
        }

        void BackButton_Click(object sender, RoutedEventArgs e)
        {
            NavigateBack();
        }

        void ForwardButton_Click(object sender, RoutedEventArgs e)
        {
            NavigateForward();
        }

        void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            int dir = ResolveNavigationDirection(e.ChangedButton);
            if (dir < 0)
            {
                NavigateBack();
                e.Handled = true;
            }
            else if (dir > 0)
            {
                NavigateForward();
                e.Handled = true;
            }
        }

        void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (ResolveNavigationDirection(e.ChangedButton) != 0)
                e.Handled = true;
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

            SavePreferences(persistToDisk: true);
        }

        void OptionCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (!_suppressOptionSave)
                SavePreferences(persistToDisk: true);
        }

        ListBox GetActiveListBox()
        {
            return RemoteBrowserSortHelper.IsIconView(_viewMode)
                ? (ListBox)FilesIconListBox
                : FilesListView;
        }

        RemoteFileItem GetPrimarySelectedItem()
        {
            ListBox lb = GetActiveListBox();
            return lb != null ? lb.SelectedItem as RemoteFileItem : null;
        }

        void FilesControl_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            DependencyObject dep = e.OriginalSource as DependencyObject;
            bool onItem = FindVisualAncestor<ListViewItem>(dep) != null || FindVisualAncestor<ListBoxItem>(dep) != null;
            if (!onItem)
                return;

            if (GetPrimarySelectedItem() is RemoteFileItem item)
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
            ListBox lb = GetActiveListBox();
            if (lb == null)
                return new List<RemoteFileItem>();

            return lb.SelectedItems.Cast<RemoteFileItem>()
                .Where(i => i != null)
                .ToList();
        }

        public static void FormatSelectionInfo(
            IReadOnlyList<RemoteFileItem> selected,
            out string nameText,
            out string metaText,
            out string fullTooltip)
        {
            nameText = "";
            metaText = "";
            fullTooltip = "";

            if (selected == null || selected.Count == 0)
                return;

            if (selected.Count == 1)
            {
                RemoteFileItem item = selected[0];
                if (item == null)
                    return;

                nameText = item.Name ?? "";
                var metaParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(item.TypeText))
                    metaParts.Add(item.TypeText);
                if (!string.IsNullOrWhiteSpace(item.SizeText))
                    metaParts.Add(item.SizeText);
                if (!string.IsNullOrWhiteSpace(item.ModifiedText))
                    metaParts.Add(item.ModifiedText);

                if (metaParts.Count > 0)
                {
                    string joined = string.Join(" · ", metaParts);
                    metaText = "· " + joined;
                    fullTooltip = nameText + "\n" + joined;
                }
                else
                {
                    fullTooltip = nameText;
                }
                return;
            }

            long totalBytes = 0;
            int sizedFileCount = 0;
            for (int i = 0; i < selected.Count; i++)
            {
                RemoteFileItem it = selected[i];
                if (it != null && !it.IsDirectory && it.Size >= 0)
                {
                    totalBytes += it.Size;
                    sizedFileCount++;
                }
            }

            nameText = string.Format(I18n._("{0} selected"), selected.Count);
            if (sizedFileCount > 0)
            {
                metaText = "· " + string.Format(I18n._("Total {0}"), RemoteFileItem.FormatSize(totalBytes));
                fullTooltip = nameText + " " + metaText;
            }
            else
            {
                fullTooltip = nameText;
            }
        }

        void UpdateSelectionStatus()
        {
            if (SelectionInfoPanel == null)
                return;

            if (_activeSource == null || LoadingBar.Visibility == Visibility.Visible)
            {
                SelectionInfoPanel.Visibility = Visibility.Collapsed;
                return;
            }

            string nameText;
            string metaText;
            string tooltip;
            FormatSelectionInfo(GetSelectedFileItems(), out nameText, out metaText, out tooltip);

            if (string.IsNullOrEmpty(nameText))
            {
                SelectionInfoPanel.Visibility = Visibility.Collapsed;
                return;
            }

            SelectionNameText.Text = nameText;
            SelectionMetaText.Text = metaText;
            SelectionMetaText.Visibility = string.IsNullOrEmpty(metaText) ? Visibility.Collapsed : Visibility.Visible;
            SelectionInfoPanel.ToolTip = tooltip;
            SelectionInfoPanel.Visibility = Visibility.Visible;
        }

        void UpdateActionButtons()
        {
            bool canOperate = _activeSource != null &&
                              _transferCts == null &&
                              !IsOnSmbShareListRoot() &&
                              GetSelectedFileItems().Count > 0;

            DownloadButton.IsEnabled = canOperate;
            DeleteButton.IsEnabled = canOperate;
            UpdateSelectionStatus();
        }

        void FilesControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingSelection)
                return;

            UpdateActionButtons();
        }

        void FilesListView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            ListViewItem item = FindVisualAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
            _rightClickOnItem = item != null;
            if (item != null && !item.IsSelected)
            {
                FilesListView.SelectedItems.Clear();
                item.IsSelected = true;
            }
        }

        void FilesIconListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            ListBoxItem item = FindVisualAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
            _rightClickOnItem = item != null;
            if (item != null && !item.IsSelected)
            {
                FilesIconListBox.SelectedItems.Clear();
                item.IsSelected = true;
            }
        }

        void FilesControl_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            bool isKeyboard = e.CursorLeft < 0 && e.CursorTop < 0;
            RemoteFileItem item = (_rightClickOnItem || isKeyboard) ? GetPrimarySelectedItem() : null;
            if (item == null)
            {
                e.Handled = true;
                UpdateViewIndicators();
                UpdateSortIndicators();
                if (_blankAreaContextMenu != null)
                {
                    _blankAreaContextMenu.PlacementTarget = sender as UIElement;
                    _blankAreaContextMenu.Placement = PlacementMode.MousePoint;
                    _blankAreaContextMenu.IsOpen = true;
                }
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
                MenuHelp.CloseImmediately(_fileContextMenu);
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
            _hasActiveTransfer = true;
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
                _hasActiveTransfer = false;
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
                MenuHelp.CloseImmediately(_fileContextMenu);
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
            _hasActiveTransfer = true;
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
                HandleDeletedItems(targetSource, targetDirPath, deleted);

                string doneMsg = deleted.Count == 1
                    ? I18n._("Deleted:") + " " + deleted[0].Name
                    : string.Format(I18n._("Deleted {0} items."), deleted.Count);
                SetStatus(doneMsg, isError: false, isSuccess: true);
            }
            catch (OperationCanceledException)
            {
                HandleDeletedItems(targetSource, targetDirPath, deleted);
                SetStatus(I18n._("Delete cancelled."), isError: false);
            }
            catch (Exception ex)
            {
                HandleDeletedItems(targetSource, targetDirPath, deleted);
                SetStatus(I18n._("Delete failed:") + " " + ex.Message, isError: true);
            }
            finally
            {
                try { _transferCts?.Dispose(); } catch { }
                _transferCts = null;
                _hasActiveTransfer = false;
                LoadingBar.Visibility = Visibility.Collapsed;
                CancelLoadButton.Visibility = Visibility.Collapsed;
                UpdateActionButtons();
            }
        }

        void HandleDeletedItems(RemoteSource targetSource, string dirPath, List<RemoteFileItem> deleted)
        {
            if (deleted == null || deleted.Count == 0)
                return;

            bool isCurrentDir = _activeSource != null && targetSource != null &&
                                _activeSource.Id == targetSource.Id &&
                                string.Equals(_currentPath, dirPath, StringComparison.OrdinalIgnoreCase);

            List<RemoteFileItem> dirBeforeDelete = isCurrentDir ? _allCurrentItems.ToList() : deleted;
            List<RemoteFileItem> affectedSiblings = null;
            if (_thumbnailService != null && targetSource != null)
            {
                if (isCurrentDir)
                    _thumbnailService.CancelSession();

                try
                {
                    _thumbnailService.InvalidateItems(targetSource, deleted, dirBeforeDelete, out affectedSiblings);
                }
                catch { }
            }

            if (affectedSiblings != null)
            {
                foreach (RemoteFileItem sib in affectedSiblings)
                {
                    sib.Thumbnail = null;
                    sib.IsThumbnailLoading = false;
                }
            }

            RemoveDeletedFromView(targetSource != null ? targetSource.Id : "", dirPath, deleted);

            if (isCurrentDir && RemoteBrowserSortHelper.IsIconView(_viewMode))
                BeginAndScheduleThumbnails(clearNegative: false);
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
            if (GetPrimarySelectedItem() is RemoteFileItem item)
                OpenOrPlayItem(item, append: false);
        }

        void CtxAppendPlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (_activeSource == null)
                return;

            var selectedFiles = GetSelectedFileItems()
                .Where(i => i != null && !i.IsDirectory && !i.IsSubtitle)
                .ToList();

            foreach (RemoteFileItem item in selectedFiles)
                OpenOrPlayItem(item, append: true);
        }

        void CtxLoadSubtitle_Click(object sender, RoutedEventArgs e)
        {
            if (_activeSource == null || !(GetPrimarySelectedItem() is RemoteFileItem item) || item.IsDirectory)
                return;

            RemotePlaybackService.LoadSubtitleItem(_activeSource, item);
            SetStatus(I18n._("Loaded subtitle:") + " " + item.Name, isError: false);
        }

        void CtxCopyPath_Click(object sender, RoutedEventArgs e)
        {
            if (_activeSource == null || !(GetPrimarySelectedItem() is RemoteFileItem item))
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
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.BrowserBack || (key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt))
            {
                NavigateBack();
                e.Handled = true;
            }
            else if (key == Key.BrowserForward || (key == Key.Right && Keyboard.Modifiers == ModifierKeys.Alt))
            {
                NavigateForward();
                e.Handled = true;
            }
            else if (e.Key == Key.F5)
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
            else if (e.Key == Key.Enter && !SearchBox.IsFocused && !PathInputBox.IsFocused && GetPrimarySelectedItem() is RemoteFileItem item)
            {
                OpenOrPlayItem(item, append: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
                e.Handled = true;
            }
            else if (e.Key == Key.Delete && !SearchBox.IsFocused && !PathInputBox.IsFocused && GetSelectedFileItems().Count > 0)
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
            _isOpen = false;
            _hasActiveTransfer = false;
            Core.FileLoaded -= Core_FileLoaded;
            if (_iconWrapPanel != null)
            {
                _iconWrapPanel.VisibleRangeChanged -= IconWrapPanel_VisibleRangeChanged;
                _iconWrapPanel = null;
            }
            CancelActiveLoad();
            CancelActiveTransfer();
            try { _thumbnailService?.Dispose(); } catch { }
            _thumbnailService = null;
            SavePreferences(persistToDisk: true);
            if (ReferenceEquals(_instance, this))
                _instance = null;
            base.OnClosed(e);
        }
    }
}
