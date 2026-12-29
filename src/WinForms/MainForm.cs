
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using System.Windows.Threading;

using MsgBoxEx;
using WpfControls = System.Windows.Controls;

using static mpvnet.Native;
using static mpvnet.Global;

namespace mpvnet
{
    public partial class MainForm : Form
    {
        public SnapManager SnapManager = new SnapManager();
        public ElementHost CommandPaletteHost { get; set; }
        public IntPtr mpvWindowHandle { get; set; }
        public static MainForm Instance { get; set; }
        public Dictionary<string, WpfControls.MenuItem> MenuItemDuplicate = new Dictionary<string, WpfControls.MenuItem>();

        new WpfControls.ContextMenu ContextMenu { get; set; }
        WpfControls.MenuItem _trackMenuItem;
        WpfControls.MenuItem _chaptersMenuItem;
        WpfControls.MenuItem _recentMenuItem;
        WpfControls.MenuItem _titlesMenuItem;
        WpfControls.MenuItem _profilesMenuItem;
        bool _profilesMenuBuilt;
        bool _suppressVoodooForMenu;
        bool _contextMenuWarmedUp;
        bool _closeConfirmedByPrompt;
        List<QuitKeyBinding> _quitKeyBindings;
        string _quitKeyBindingsSource;
        string _lastRecentSignature;
        int _menuShowPending;
        static readonly Stopwatch Clock = Stopwatch.StartNew();
        Point LastCursorPosition;
        Taskbar Taskbar;

        long LastCursorChanged;
        long LastCycleFullscreen;
        int TaskbarButtonCreatedMessage;

        bool WasMaximized;
        bool _closing;
        bool _initFailed;
        public bool IsClosing => _closing;
        public bool InitFailed => _initFailed;
        bool _suspendWindowSave;
        // Last user-intended top-left. Programmatic SetSize may clamp on-screen for
        // display only — must not overwrite this or open/close drifts the anchor.
        Point _anchorPosition;
        bool _anchorValid;
        bool _openRevealPending = true;

        readonly HoldSpeedController HoldSpeed = new HoldSpeedController();

        public MainForm()
        {
            InitializeComponent();
            // Hide first paint until OnLoad/VideoSizeChanged applies the real size.
            // (Do not use SetVisibleCore — that broke startup earlier.)
            Opacity = 0;

            try
            {
                Instance = this;

                Core.FileLoaded += Core_FileLoaded;
                Core.MoveWindow += Core_MoveWindow;
                Core.Pause += Core_Pause;
                Core.PlaylistPosChanged += Core_PlaylistPosChanged;
                Core.ScaleWindow += Core_ScaleWindow;
                Core.Seek += () => UpdateProgressBar();
                Core.ShowMenu += Core_ShowMenu;
                Core.Shutdown += Core_Shutdown;
                Core.VideoSizeChanged += Core_VideoSizeChanged;
                Core.WindowScaleMpv += Core_WindowScaleMpv;
                Core.WindowScaleNET += Core_WindowScaleNET;

                if (Core.GPUAPI != "vulkan")
                    Init();

                AppDomain.CurrentDomain.UnhandledException += (sender, e) => App.ShowException(e.ExceptionObject);
                Application.ThreadException += (sender, e) => App.ShowException(e.Exception);

                TaskbarButtonCreatedMessage = RegisterWindowMessage("TaskbarButtonCreated");

                // Size before position — position math uses Width/Height.
                ApplyStartupClientSize();

                if (Core.Screen > -1)
                {
                    int targetIndex = Core.Screen;
                    Screen[] screens = Screen.AllScreens;

                    if (targetIndex < 0)
                        targetIndex = 0;

                    if (targetIndex > screens.Length - 1)
                        targetIndex = screens.Length - 1;

                    Screen screen = screens[Array.IndexOf(screens, screens[targetIndex])];
                    Rectangle target = screen.Bounds;
                    Left = target.X + (target.Width - Width) / 2;
                    Top = target.Y + (target.Height - Height) / 2;
                }

                if (!Core.Border)
                    FormBorderStyle = FormBorderStyle.None;

                if (App.RememberWindowPosition)
                    RestoreWindowPosition();

                if (Core.WindowMaximized)
                {
                    SetFormPosAndSize(true);
                    WindowState = FormWindowState.Maximized;
                }

                if (Core.WindowMinimized)
                {
                    SetFormPosAndSize(true);
                    WindowState = FormWindowState.Minimized;
                }
            }
            catch (Exception ex)
            {
                _initFailed = true;
                Msg.ShowException(ex);
            }
        }

        void Core_MoveWindow(string direction)
        {
            App.InvokeOnMainThread(() => {
                if (_closing || IsDisposed)
                    return;

                Screen screen = Screen.FromControl(this);
                Rectangle workingArea = GetWorkingArea(Handle, screen.WorkingArea);

                switch (direction)
                {
                    case "left":
                        Left = workingArea.Left;
                        break;
                    case "top":
                        Top = workingArea.Top;
                        break;
                    case "right":
                        Left = workingArea.Right - Width;
                        break;
                    case "bottom":
                        Top = workingArea.Bottom - Height;
                        break;
                    case "center":
                        Left = screen.Bounds.X + (screen.Bounds.Width - Width) / 2;
                        Top = screen.Bounds.Y + (screen.Bounds.Height - Height) / 2;
                        break;
                }
            });
        }

        void Core_PlaylistPosChanged(int pos)
        {
            if (pos == -1)
                SetTitle();
        }

        void Init()
        {
            Core.Init(Handle);

            // bool methods not working correctly
            Core.ObserveProperty("window-maximized", PropChangeWindowMaximized);
            Core.ObserveProperty("window-minimized", PropChangeWindowMinimized);

            Core.ObservePropertyBool("border", PropChangeBorder);
            Core.ObservePropertyBool("fullscreen", PropChangeFullscreen);
            Core.ObservePropertyBool("keepaspect-window", value => Core.KeepaspectWindow = value);
            Core.ObservePropertyBool("ontop", PropChangeOnTop);

            Core.ObservePropertyString("sid", PropChangeSid);
            Core.ObservePropertyString("aid", PropChangeAid);
            Core.ObservePropertyString("vid", PropChangeVid);

            Core.ObservePropertyString("title", PropChangeTitle);

            Core.ObservePropertyInt("edition", PropChangeEdition);

            Core.ProcessCommandLine(false);
        }

        sealed class MenuSnapshot
        {
            public List<MediaTrack> Tracks;
            public string[] SubPrefs;
            public List<Chapter> Chapters;
            public List<string> RecentFiles;
            public List<(int Index, TimeSpan Length)> Titles;
            public string[] Profiles;
        }

        MenuSnapshot CaptureMenuSnapshot()
        {
            var snap = new MenuSnapshot
            {
                RecentFiles = App.GetRecentFilesSnapshot(),
                Profiles = Core.ProfileNames
            };

            if (Core.PlaylistPos != -1)
            {
                if (Monitor.TryEnter(Core.MediaTracksLock, 50))
                {
                    try
                    {
                        Core.UpdateExternalTracksUnlocked();
                        snap.Tracks = new List<MediaTrack>(Core.MediaTracks);
                    }
                    finally
                    {
                        Monitor.Exit(Core.MediaTracksLock);
                    }
                }

                snap.SubPrefs = SubtitleTrackUi.ParsePreferenceList(
                    Core.Conf.TryGetValue("slang", out string slangRaw) ? slangRaw : null);
                snap.Chapters = Core.GetChapters();
            }
            else
            {
                snap.Tracks = new List<MediaTrack>();
                snap.Chapters = new List<Chapter>();
            }

            lock (Core.BluRayTitles)
            {
                var items = new List<(int Index, TimeSpan Length)>(Core.BluRayTitles.Count);
                for (int i = 0; i < Core.BluRayTitles.Count; i++)
                    items.Add((i, Core.BluRayTitles[i]));

                snap.Titles = items.OrderByDescending(item => item.Length)
                                   .Take(20)
                                   .OrderBy(item => item.Index)
                                   .ToList();
            }

            return snap;
        }

        public void CloseContextMenu()
        {
            App.InvokeOnMainThread(() =>
            {
                MenuHelp.CloseImmediately(ContextMenu);
            });
        }

        void Core_ShowMenu()
        {
            if (_closing || IsDisposed)
                return;

            if (Interlocked.Exchange(ref _menuShowPending, 1) != 0)
                return;

            Action work = () =>
            {
                try
                {
                    MenuSnapshot snap = CaptureMenuSnapshot();
                    App.InvokeOnMainThread(() =>
                    {
                        try
                        {
                            if (_closing || IsDisposed || ContextMenu == null || IsMouseInOSC())
                                return;

                            _contextMenuWarmedUp = true;

                            // Ensure MainForm is foreground before opening WPF ContextMenu;
                            // suppress Voodoo() (WM_LBUTTONUP) during activation so it doesn't dismiss the menu.
                            if (ActiveForm != this)
                            {
                                _suppressVoodooForMenu = true;
                                try { Activate(); }
                                finally { _suppressVoodooForMenu = false; }
                            }

                            CursorHelp.Show();
                            ApplyMenuSnapshot(snap);
                            ContextMenu.Opacity = 1;
                            ContextMenu.IsHitTestVisible = true;
                            ContextMenu.HorizontalOffset = 0;
                            ContextMenu.VerticalOffset = 0;
                            ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                            if (ContextMenu.IsOpen)
                                ContextMenu.IsOpen = false;
                            ContextMenu.IsOpen = true;
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _menuShowPending, 0);
                        }
                    });
                }
                catch
                {
                    Interlocked.Exchange(ref _menuShowPending, 0);
                }
            };

            // Avoid redundant ThreadPool hop when already invoked from mpv's background command task.
            if (InvokeRequired)
                work();
            else
                App.RunTask(work);
        }

        void ScheduleContextMenuWarmup()
        {
            // Fetch libmpv profile list immediately in the background, then warm up WPF's
            // wpfgfx/DirectWrite/Popup pipeline after video playback has already started.
            App.RunTask(() =>
            {
                string[] profiles = Core.ProfileNames;
                List<string> recent = App.GetRecentFilesSnapshot();

                App.InvokeOnMainThread(() =>
                {
                    if (_closing || IsDisposed || ContextMenu == null)
                        return;

                    ApplyMenuSnapshot(new MenuSnapshot
                    {
                        Profiles = profiles,
                        RecentFiles = recent
                    });
                });
            });

            int attempts = 0;
            var warmupTimer = new System.Windows.Forms.Timer { Interval = 350 };
            warmupTimer.Tick += (sender, e) =>
            {
                if (_closing || IsDisposed || ContextMenu == null || _contextMenuWarmedUp)
                {
                    warmupTimer.Stop();
                    warmupTimer.Dispose();
                    return;
                }

                // Do not interfere if the user is pressing a mouse button or opening the menu right now.
                if (ContextMenu.IsOpen || Volatile.Read(ref _menuShowPending) != 0 || Control.MouseButtons != MouseButtons.None)
                {
                    if (++attempts >= 10)
                    {
                        warmupTimer.Stop();
                        warmupTimer.Dispose();
                    }
                    return;
                }

                warmupTimer.Stop();
                warmupTimer.Dispose();
                WarmUpContextMenuOnUiThread();
            };
            warmupTimer.Start();
        }

        void WarmUpContextMenuOnUiThread()
        {
            if (_closing || IsDisposed || ContextMenu == null || _contextMenuWarmedUp || ContextMenu.IsOpen)
                return;

            _contextMenuWarmedUp = true;

            double prevOpacity = ContextMenu.Opacity;
            bool prevHitTest = ContextMenu.IsHitTestVisible;
            var prevPlacement = ContextMenu.Placement;
            double prevH = ContextMenu.HorizontalOffset;
            double prevV = ContextMenu.VerticalOffset;

            _suppressVoodooForMenu = true;
            try
            {
                // Synchronously open & close with Opacity=0 so WPF initializes wpfgfx, DirectWrite,
                // PopupRoot, ScrollViewerUpDown, and all top-level MenuItem templates without any
                // visible flash, focus steal, or lingering mouse capture.
                ContextMenu.Opacity = 0;
                ContextMenu.IsHitTestVisible = false;
                ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.AbsolutePoint;
                ContextMenu.HorizontalOffset = -32000;
                ContextMenu.VerticalOffset = -32000;
                ContextMenu.IsOpen = true;
                MenuHelp.CloseImmediately(ContextMenu);
            }
            catch
            {
            }
            finally
            {
                ContextMenu.Opacity = prevOpacity;
                ContextMenu.IsHitTestVisible = prevHitTest;
                ContextMenu.Placement = prevPlacement;
                ContextMenu.HorizontalOffset = prevH;
                ContextMenu.VerticalOffset = prevV;
                _suppressVoodooForMenu = false;
            }
        }

        void Core_ScaleWindow(float scale) {
            App.InvokeOnMainThread(() => {
                if (_closing || _openRevealPending || scale <= 0)
                    return;

                int w, h;

                if (KeepSize() || Core.VideoSize.Width <= 0 || Core.VideoSize.Height <= 0)
                {
                    w = (int)(ClientSize.Width * scale);
                    h = (int)(ClientSize.Height * scale);
                }
                else
                {
                    w = (int)(ClientSize.Width * scale);
                    h = (int)Math.Ceiling(w * Core.VideoSize.Height / (double)Core.VideoSize.Width);
                }

                SetSize(w, h, Screen.FromControl(this), false);
            });
        }

        void Core_WindowScaleNET(float scale)
        {
            App.InvokeOnMainThread(() => {
                if (_closing || _openRevealPending || scale <= 0 ||
                    Core.VideoSize.Width <= 0 || Core.VideoSize.Height <= 0)
                    return;

                SetSize(
                    (int)(Core.VideoSize.Width * scale),
                    (int)Math.Ceiling(Core.VideoSize.Height * scale),
                    Screen.FromControl(this), true);
                Core.Command($"show-text \"window-scale {scale.ToString(CultureInfo.InvariantCulture)}\"");
            });
        }

        void Core_WindowScaleMpv(double scale)
        {
            if (!Core.Shown || _closing || _openRevealPending || scale <= 0)
                return;

            // video layout is owned by SetFormPosAndSize; mpv window-scale would
            // re-apply raw video*scale and flash a full-res window.
            if (App.StartSize == "video")
                return;

            App.InvokeOnMainThread(() => {
                if (_closing || _openRevealPending || App.StartSize == "video" ||
                    Core.VideoSize.Width <= 0 || Core.VideoSize.Height <= 0)
                    return;

                SetSize(
                    (int)(Core.VideoSize.Width * scale),
                    (int)Math.Ceiling(Core.VideoSize.Height * scale),
                    Screen.FromControl(this), true);
            });
        }

        void Core_Shutdown()
        {
            if (!_closing && !IsDisposed && IsHandleCreated)
                App.InvokeOnMainThread(() => {
                    if (!_closing && !IsDisposed)
                        Close();
                });
        }

        void CM_Popup(object sender, EventArgs e) => CursorHelp.Show();

        void Core_VideoSizeChanged(Size value) => BeginInvoke(new Action(() =>
        {
            if (_closing)
                return;

            if (!KeepSize())
                SetFormPosAndSize();

            RevealAfterLayout();
        }));

        void RevealAfterLayout()
        {
            if (!_openRevealPending || _closing)
                return;

            _openRevealPending = false;
            Opacity = 1;
        }

        void PropChangeFullscreen(bool value) => BeginInvoke(new Action(() =>
        {
            if (_closing)
                return;
            CycleFullscreen(value);
        }));

        bool IsFullscreen => WindowState == FormWindowState.Maximized && FormBorderStyle == FormBorderStyle.None;

        bool IsCommandPaletteVissible() => CommandPaletteHost != null && CommandPaletteHost.Visible;

        bool KeepSize() => App.StartSize == "session" || App.StartSize == "always";

        // video: size follows media (not persisted). always*: size from settings.
        // session*: in-process only via WasInitialSizeSet — do not restore from disk.
        bool RememberWindowSize() =>
            App.StartSize == "always" ||
            App.StartSize == "height-always" ||
            App.StartSize == "width-always";

        void ApplyStartupClientSize()
        {
            _suspendWindowSave = true;
            try
            {
                if (App.StartSize == "video")
                {
                    // Default window before media; SetFormPosAndSize replaces once VideoSize is known.
                    Screen screen = Screen.FromControl(this);
                    int h = Convert.ToInt32(GetWorkingArea(Handle, screen.WorkingArea).Height * Core.Autofit);
                    if (h < 1) h = 360;
                    ClientSize = new Size((int)(h * (16 / 9f)), h);
                    return;
                }

                if (!RememberWindowSize())
                    return;

                Size saved = App.Settings.WindowSize;
                if (saved.Width <= 0 || saved.Height <= 0)
                    return;

                ClientSize = saved;
            }
            finally
            {
                _suspendWindowSave = false;
            }
        }

        bool IsMouseInOSC()
        {
            Point pos = PointToClient(MousePosition);
            float top = 0;

            if (!Core.Border)
                top = ClientSize.Height * 0.1f;

            return pos.Y > ClientSize.Height * 0.78 || pos.Y < top;
        }

        void ApplyMenuSnapshot(MenuSnapshot snap)
        {
            if (snap == null)
                return;

            if (snap.Tracks != null && _trackMenuItem != null)
            {
                var audTracks = snap.Tracks.Where(track => track.Type == "a").ToList();
                var subTracks = SubtitleTrackUi.OrderSubtitleTracksForUi(
                    snap.Tracks.Where(track => track.Type == "s"), snap.SubPrefs);
                var vidTracks = snap.Tracks.Where(track => track.Type == "v").ToList();
                var ediTracks = snap.Tracks.Where(track => track.Type == "e").ToList();

                _trackMenuItem.Items.Clear();

                foreach (MediaTrack track in vidTracks)
                {
                    int trackId = track.ID;
                    var mi = new WpfControls.MenuItem() { Header = track.Text.Replace("_", "__") };
                    mi.Click += (sender, args) => Core.CommandV("set", "vid", trackId.ToString());
                    mi.IsChecked = Core.VID == trackId.ToString();
                    _trackMenuItem.Items.Add(mi);
                }

                if (vidTracks.Count > 0)
                    _trackMenuItem.Items.Add(new WpfControls.Separator());

                foreach (MediaTrack track in audTracks)
                {
                    int trackId = track.ID;
                    var mi = new WpfControls.MenuItem() { Header = track.Text.Replace("_", "__") };
                    mi.Click += (sender, args) => Core.CommandV("set", "aid", trackId.ToString());
                    mi.IsChecked = Core.AID == trackId.ToString();
                    _trackMenuItem.Items.Add(mi);
                }

                if (subTracks.Count > 0)
                    _trackMenuItem.Items.Add(new WpfControls.Separator());

                foreach (MediaTrack track in subTracks)
                {
                    int trackId = track.ID;
                    var mi = new WpfControls.MenuItem() { Header = track.Text.Replace("_", "__") };
                    mi.Click += (sender, args) => Core.CommandV("set", "sid", trackId.ToString());
                    mi.IsChecked = Core.SID == trackId.ToString();
                    _trackMenuItem.Items.Add(mi);
                }

                if (subTracks.Count > 0)
                {
                    var mi = new WpfControls.MenuItem() { Header = I18n._("No subtitles") };
                    mi.Click += (sender, args) => Core.CommandV("set", "sid", "no");
                    mi.IsChecked = Core.SID == "no";
                    _trackMenuItem.Items.Add(mi);
                }

                if (ediTracks.Count > 0)
                    _trackMenuItem.Items.Add(new WpfControls.Separator());

                foreach (MediaTrack track in ediTracks)
                {
                    int trackId = track.ID;
                    var mi = new WpfControls.MenuItem() { Header = track.Text.Replace("_", "__") };
                    mi.Click += (sender, args) => Core.CommandV("set", "edition", trackId.ToString());
                    mi.IsChecked = Core.Edition == trackId;
                    _trackMenuItem.Items.Add(mi);
                }
            }

            if (_chaptersMenuItem != null && snap.Chapters != null)
            {
                _chaptersMenuItem.Items.Clear();

                foreach (Chapter chapter in snap.Chapters)
                {
                    double chapterTime = chapter.Time;
                    var chapterMenuItem = new WpfControls.MenuItem() { Header = (chapter.Title ?? "").Replace("_", "__") };
                    chapterMenuItem.InputGestureText = chapter.TimeDisplay;
                    chapterMenuItem.Click += (sender, args) => Core.CommandV("seek", chapterTime.ToString(CultureInfo.InvariantCulture), "absolute");
                    _chaptersMenuItem.Items.Add(chapterMenuItem);
                }
            }

            if (_recentMenuItem != null && snap.RecentFiles != null)
            {
                string recentSig = string.Join("\n", snap.RecentFiles);
                if (!string.Equals(recentSig, _lastRecentSignature, StringComparison.Ordinal))
                {
                    _lastRecentSignature = recentSig;
                    _recentMenuItem.Items.Clear();

                    foreach (string path in snap.RecentFiles)
                    {
                        var file = App.GetTitleAndPath(path);
                        string filePath = file.Path;
                        var mi = new WpfControls.MenuItem() { Header = file.Title.ShortPath(100).Replace("_", "__") };
                        mi.Click += (sender, args) =>
                            Core.LoadFiles(new[] { filePath }, true, ModifierKeys.HasFlag(Keys.Control));
                        _recentMenuItem.Items.Add(mi);
                    }

                    _recentMenuItem.Items.Add(new WpfControls.Separator());
                    var clearMenuItem = new WpfControls.MenuItem() { Header = I18n._("Clear List") };
                    clearMenuItem.Click += (sender, args) =>
                    {
                        App.ClearRecentFiles();
                        _lastRecentSignature = null;
                    };
                    _recentMenuItem.Items.Add(clearMenuItem);
                }
            }

            if (_titlesMenuItem != null && snap.Titles != null)
            {
                _titlesMenuItem.Items.Clear();

                foreach (var item in snap.Titles)
                {
                    if (item.Length != TimeSpan.Zero)
                    {
                        var mi = new WpfControls.MenuItem() { Header = $"Title {item.Index + 1}" };
                        mi.InputGestureText = item.Length.ToString();
                        int titleIndex = item.Index;
                        mi.Click += (sender, args) => Core.SetBluRayTitle(titleIndex);
                        _titlesMenuItem.Items.Add(mi);
                    }
                }
            }

            if (_profilesMenuItem != null && !_profilesMenuBuilt && snap.Profiles != null && snap.Profiles.Length > 0)
            {
                _profilesMenuItem.Items.Clear();

                foreach (string profile in snap.Profiles)
                {
                    if (!profile.StartsWith("extension."))
                    {
                        string profileName = profile;
                        var mi = new WpfControls.MenuItem() { Header = profileName.Replace("_", "__") };
                        mi.Click += (sender, args) => {
                            Core.CommandV("show-text", profileName);
                            Core.CommandV("apply-profile", profileName);
                        };
                        _profilesMenuItem.Items.Add(mi);
                    }
                }

                _profilesMenuBuilt = true;
            }
        }

        public WpfControls.MenuItem FindMenuItem(string text) => FindMenuItem(I18n._(text), ContextMenu.Items);

        WpfControls.MenuItem FindMenuItem(string text, WpfControls.ItemCollection items)
        {
            foreach (object item in items)
            {
                if (item is WpfControls.MenuItem mi)
                {
                    string header = mi.Header?.ToString()?.Replace("__", "_");
                    if (header != null && header.Trim() == text)
                        return mi;

                    if (mi.Items.Count > 0)
                    {
                        WpfControls.MenuItem val = FindMenuItem(text, mi.Items);

                        if (val != null)
                            return val;
                    }
                }
            }
            return null;
        }

        void SetFormPosAndSize(bool force = false, bool checkAutofit = true)
        {
            if (!force)
            {
                if (WindowState != FormWindowState.Normal)
                    return;

                if (Core.Fullscreen)
                {
                    CycleFullscreen(true);
                    return;
                }
            }

            _suspendWindowSave = true;
            try
            {
                SetFormPosAndSizeCore(force, checkAutofit);
            }
            finally
            {
                _suspendWindowSave = false;
            }
        }

        void SetFormPosAndSizeCore(bool force, bool checkAutofit)
        {
            Screen screen = Screen.FromControl(this);
            Rectangle workingArea = GetWorkingArea(Handle, screen.WorkingArea);
            int autoFitHeight = Convert.ToInt32(workingArea.Height * Core.Autofit);

            if (App.AutofitAudio > 1) App.AutofitAudio = 1;
            if (App.AutofitImage > 1) App.AutofitImage = 1;

            if (Core.IsAudio) autoFitHeight = Convert.ToInt32(workingArea.Height * App.AutofitAudio);
            if (Core.IsImage) autoFitHeight = Convert.ToInt32(workingArea.Height * App.AutofitImage);

            Size windowSize = App.Settings.WindowSize;

            // Upstream: unknown media → autofit 16:9 placeholder; always* then overrides below.
            if (Core.VideoSize.Height == 0 || Core.VideoSize.Width == 0)
                Core.VideoSize = new Size((int)(autoFitHeight * (16 / 9f)), autoFitHeight);

            float minAspectRatio = Core.IsAudio ? App.MinimumAspectRatioAudio : App.MinimumAspectRatio;

            if (minAspectRatio != 0 && Core.VideoSize.Width / (float)Core.VideoSize.Height < minAspectRatio)
                Core.VideoSize = new Size((int)(autoFitHeight * minAspectRatio), autoFitHeight);

            Size videoSize = Core.VideoSize;

            int height = videoSize.Height;
            int width  = videoSize.Width;

            if (App.StartSize == "previous")
                App.StartSize = "height-session";

            if (Core.WasInitialSizeSet)
            {
                if (KeepSize())
                {
                    width = ClientSize.Width;
                    height = ClientSize.Height;
                }
                else if (App.StartSize == "height-always" || App.StartSize == "height-session")
                {
                    height = ClientSize.Height;
                    width = height * videoSize.Width / videoSize.Height;
                }
                else if (App.StartSize == "width-always" || App.StartSize == "width-session")
                {
                    width = ClientSize.Width;
                    height = (int)Math.Ceiling(width * videoSize.Height / (double)videoSize.Width);
                }
            }
            else
            {
                if (App.StartSize == "height-always" && windowSize.Height != 0)
                {
                    height = windowSize.Height;
                    width = height * videoSize.Width / videoSize.Height;
                }
                else if (App.StartSize == "height-session" || App.StartSize == "session")
                {
                    height = autoFitHeight;
                    width = height * videoSize.Width / videoSize.Height;
                }
                else if (App.StartSize == "width-always" && windowSize.Width != 0)
                {
                    width = windowSize.Width;
                    height = (int)Math.Ceiling(width * videoSize.Height / (double)videoSize.Width);
                }
                else if (App.StartSize == "width-session")
                {
                    width = autoFitHeight / 9 * 16;
                    height = (int)Math.Ceiling(width * videoSize.Height / (double)videoSize.Width);
                }
                else if (App.StartSize == "always" && windowSize.Height != 0)
                {
                    height = windowSize.Height;
                    width = windowSize.Width;
                }

                Core.WasInitialSizeSet = true;
            }

            SetSize(width, height, screen, checkAutofit);
        }

        void SetSize(int width, int height, Screen screen, bool checkAutofit = true)
        {
            if (width <= 0 || height <= 0)
                return;

            Rectangle workingArea = GetWorkingArea(Handle, screen.WorkingArea);

            int maxHeight = workingArea.Height - (Height - ClientSize.Height) - 2;
            int maxWidth = workingArea.Width - (Width - ClientSize.Width);

            int startWidth = width;
            int startHeight = height;

            if (checkAutofit)
            {
                if (height < maxHeight * Core.AutofitSmaller)
                {
                    height = Convert.ToInt32(maxHeight * Core.AutofitSmaller);
                    width = Convert.ToInt32(height * startWidth / (double)startHeight);
                }

                if (height > maxHeight * Core.AutofitLarger)
                {
                    height = Convert.ToInt32(maxHeight * Core.AutofitLarger);
                    width = Convert.ToInt32(height * startWidth / (double)startHeight);
                }
            }

            if (width > maxWidth)
            {
                width = maxWidth;
                height = (int)Math.Ceiling(width * startHeight / (double)startWidth);
            }

            if (height > maxHeight)
            {
                height = maxHeight;
                width = Convert.ToInt32(height * startWidth / (double)startHeight);
            }

            if (height < maxHeight * 0.1)
            {
                height = Convert.ToInt32(maxHeight * 0.1);
                width = Convert.ToInt32(height * startWidth / (double)startHeight);
            }

            var rect = new RECT(new Rectangle(screen.Bounds.X, screen.Bounds.Y, width, height));
            AddWindowBorders(Handle, ref rect, GetDPI(Handle));

            // Remember-position: pin to user anchor (not live Left after prior clamps).
            // Otherwise grow/shrink around the center.
            int left, top;
            bool pinAnchor = App.RememberWindowPosition && _anchorValid;
            if (pinAnchor)
            {
                left = _anchorPosition.X;
                top = _anchorPosition.Y;
            }
            else if (App.RememberWindowPosition)
            {
                left = Left;
                top = Top;
            }
            else
            {
                Point middlePos = new Point(Left + Width / 2, Top + Height / 2);
                left = middlePos.X - rect.Width / 2;
                top = middlePos.Y - rect.Height / 2;

                // Legacy edge flush only when not pinning a remembered anchor.
                int hLoc = GetHorizontalLocation(screen);
                int vLoc = GetVerticalLocation(screen);

                if (hLoc == -1) left = workingArea.Left;
                else if (hLoc == 1) left = workingArea.Right - rect.Width;

                if (vLoc == -1) top = workingArea.Top;
                else if (vLoc == 1) top = workingArea.Bottom - rect.Height;
            }

            Screen[] screens = Screen.AllScreens;

            int minLeft   = screens.Select(val => GetWorkingArea(Handle, val.WorkingArea).X).Min();
            int maxRight  = screens.Select(val => GetWorkingArea(Handle, val.WorkingArea).Right).Max();
            int minTop    = screens.Select(val => GetWorkingArea(Handle, val.WorkingArea).Y).Min();
            int maxBottom = screens.Select(val => GetWorkingArea(Handle, val.WorkingArea).Bottom).Max();

            // Display clamp only — do not write back into _anchorPosition.
            if (left < minLeft)
                left = minLeft;

            if (left + rect.Width > maxRight)
                left = maxRight - rect.Width;

            if (top < minTop)
                top = minTop;

            if (top + rect.Height > maxBottom)
                top = maxBottom - rect.Height;

            bool wasSuspended = _suspendWindowSave;
            _suspendWindowSave = true;
            try
            {
                uint SWP_NOACTIVATE = 0x0010;
                SetWindowPos(Handle, IntPtr.Zero, left, top, rect.Width, rect.Height, SWP_NOACTIVATE);
            }
            finally
            {
                _suspendWindowSave = wasSuspended;
            }
        }

        public void CycleFullscreen(bool enabled)
        {
            LastCycleFullscreen = Clock.ElapsedMilliseconds;
            Core.Fullscreen = enabled;

            if (enabled)
            {
                if (WindowState != FormWindowState.Maximized || FormBorderStyle != FormBorderStyle.None)
                {
                    FormBorderStyle = FormBorderStyle.None;
                    WindowState = FormWindowState.Maximized;

                    if (WasMaximized)
                    {
                        Rectangle bounds = Screen.FromControl(this).Bounds;
                        uint SWP_SHOWWINDOW = 0x0040;
                        IntPtr HWND_TOP= IntPtr.Zero;
                        SetWindowPos(Handle, HWND_TOP, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_SHOWWINDOW);
                    }
                }
            }
            else
            {
                if (WindowState == FormWindowState.Maximized && FormBorderStyle == FormBorderStyle.None)
                {
                    WindowState = FormWindowState.Normal;
                    FormBorderStyle = Core.Border ? FormBorderStyle.Sizable : FormBorderStyle.None;

                    if (WasMaximized && Core.Border)
                        WindowState = FormWindowState.Maximized;
                    else if (!Core.WasInitialSizeSet || !KeepSize())
                        SetFormPosAndSize();
                }
            }
        }

        /// <summary>Only true edge contact (±8px). No "mostly left/right" heuristics.</summary>
        public int GetHorizontalLocation(Screen screen)
        {
            Rectangle workingArea = GetWorkingArea(Handle, screen.WorkingArea);
            Rectangle rect = new Rectangle(Left - workingArea.X, Top - workingArea.Y, Width, Height);

            if (workingArea.Width / (float)Width < 1.1)
                return 0;

            const int edgeTolerance = 8;
            if (Math.Abs(rect.X) <= edgeTolerance)
                return -1;
            if (Math.Abs(workingArea.Width - rect.Right) <= edgeTolerance)
                return 1;

            return 0;
        }

        /// <summary>Only true edge contact (±8px). No "mostly top/bottom" heuristics.</summary>
        public int GetVerticalLocation(Screen screen)
        {
            Rectangle workingArea = GetWorkingArea(Handle, screen.WorkingArea);
            Rectangle rect = new Rectangle(Left - workingArea.X, Top - workingArea.Y, Width, Height);

            if (workingArea.Height / (float)Height < 1.1)
                return 0;

            const int edgeTolerance = 8;
            if (Math.Abs(rect.Y) <= edgeTolerance)
                return -1;
            if (Math.Abs(workingArea.Height - rect.Bottom) <= edgeTolerance)
                return 1;

            return 0;
        }

        public void BuildMenu()
        {
            var items = CommandItem.GetItems(Core.InputConfContent);

            if (!Core.InputConfContent.Contains("#menu:"))
            {
                var defaultItems = CommandItem.GetItems(Properties.Resources.input_conf);

                foreach (CommandItem item in items)
                    foreach (CommandItem defaultItem in defaultItems)
                        if (item.Command == defaultItem.Command)
                            defaultItem.Input = item.Input;

                items = defaultItems;
            }

            foreach (CommandItem item in items)
            {
                CommandItem tempItem = item;

                if (string.IsNullOrEmpty(tempItem.Path))
                    continue;

                if (MenuItemDuplicate.ContainsKey(tempItem.Path))
                {
                    var mi = MenuItemDuplicate[tempItem.Path];
                    mi.InputGestureText = mi.InputGestureText + ", " + tempItem.Input;
                }
                else
                {
                    string menuPath = I18n.TranslateMenuPath(tempItem.Path);
                    var menuItem = MenuHelp.Add(ContextMenu.Items, menuPath);

                    if (menuItem != null)
                    {
                        MenuItemDuplicate[tempItem.Path] = menuItem;
                        menuItem.Click += (sender, args) => {
                            try {
                                MenuHelp.CloseImmediately(ContextMenu);

                                System.Windows.Application.Current.Dispatcher.BeginInvoke(
                                    DispatcherPriority.Background, new Action(() => {
                                        if (string.IsNullOrEmpty(tempItem.Command))
                                            return;

                                        if (string.Equals(tempItem.Command.Trim(), "quit", StringComparison.OrdinalIgnoreCase))
                                        {
                                            App.InvokeOnMainThread(() => Close());
                                            return;
                                        }

                                        App.RunTask(() => Core.Command(tempItem.Command));
                                    }));
                            }
                            catch (Exception ex) {
                                Msg.ShowException(ex);
                            }
                        };

                        menuItem.InputGestureText = tempItem.Input;
                    }
                }
            }

            _trackMenuItem = FindMenuItem("Track");
            _chaptersMenuItem = FindMenuItem("Chapters");
            _recentMenuItem = FindMenuItem("Recent");
            _titlesMenuItem = FindMenuItem("Titles");
            _profilesMenuItem = FindMenuItem("Profile");
            _profilesMenuBuilt = false;
            _lastRecentSignature = null;
        }

        void Core_FileLoaded()
        {
            BeginInvoke(new Action(() => {
                SetTitleInternal();

                int interval = (int)(Core.Duration.TotalMilliseconds / 100);

                if (interval < 100)
                    interval = 100;

                if (interval > 1000)
                    interval = 1000;

                ProgressTimer.Interval = interval;
                UpdateProgressBar();
            }));

            string path = Core.GetPropertyString("path");

            path = Core.ConvertFilePath(path);

            if (mpvnet.Remote.RemotePlaybackService.TryBuildRecentEntry(path, out string remoteRecentEntry))
            {
                App.AddRecentFile(remoteRecentEntry);
            }
            else
            {
                if (path.Contains("://"))
                {
                    string title = Core.GetPropertyString("media-title");

                    if (!string.IsNullOrEmpty(title) && path != title)
                        path = path + "|" + title;
                }

                if (!string.IsNullOrEmpty(path) && path != @"bd://" && path != @"dvd://" &&
                    !mpvnet.Remote.LocalStreamProxy.IsSharedProxyUrl(path))
                    App.AddRecentFile(path);
            }

        }

        void SetTitle() => BeginInvoke(new Action(() => SetTitleInternal()));

        void SetTitleInternal()
        {
            string title = Title;

            if (title == "${filename}" && Core.Path.ContainsEx("://"))
                title = "${media-title}";

            string text = Core.Expand(title);

            if (text == "(unavailable)" || Core.PlaylistPos == -1)
                text = "mpv.net";

            Text = text;
        }

        public void Voodoo()
        {
            Message m = new Message() { Msg = 0x0202 }; // WM_LBUTTONUP
            SendMessage(Handle, m.Msg, m.WParam, m.LParam);
        }

        void SaveWindowProperties()
        {
            if (_suspendWindowSave || _closing)
                return;

            if (WindowState != FormWindowState.Normal || !Core.Shown)
                return;

            CommitAnchorFromWindow();
            if (RememberWindowSize())
                App.Settings.WindowSize = ClientSize;
        }

        void CommitAnchorFromWindow()
        {
            _anchorPosition = new Point(Left, Top);
            _anchorValid = true;
            App.Settings.WindowPosition = _anchorPosition;
            App.Settings.WindowLocation = Point.Empty;
        }

        void PersistWindowSettings()
        {
            if (WindowState != FormWindowState.Normal)
                return;

            if (_anchorValid)
                App.Settings.WindowPosition = _anchorPosition;
            else if (Core.Shown)
                App.Settings.WindowPosition = new Point(Left, Top);

            App.Settings.WindowLocation = Point.Empty;

            // Only always* persist size; video/session must not leave a stale WindowSize.
            if (RememberWindowSize())
                App.Settings.WindowSize = ClientSize;
            else
                App.Settings.WindowSize = Size.Empty;
        }

        void RestoreWindowPosition()
        {
            Point pos = App.Settings.WindowPosition;
            // (0,0) is the unset sentinel from a fresh settings.xml.
            if (pos.X == 0 && pos.Y == 0)
                return;

            _anchorPosition = pos;
            _anchorValid = true;

            _suspendWindowSave = true;
            try
            {
                Left = pos.X;
                Top = pos.Y;

                // Display-only clamp; anchor stays at saved coords.
                Screen screen = Screen.FromControl(this);
                Rectangle wa = GetWorkingArea(Handle, screen.WorkingArea);
                int left = Left, top = Top;
                if (left + Width > wa.Right)
                    left = wa.Right - Width;
                if (top + Height > wa.Bottom)
                    top = wa.Bottom - Height;
                if (left < wa.Left)
                    left = wa.Left;
                if (top < wa.Top)
                    top = wa.Top;
                Left = left;
                Top = top;
            }
            finally
            {
                _suspendWindowSave = false;
            }
        }

        protected override CreateParams CreateParams {
            get {
                CreateParams cp = base.CreateParams;
                cp.Style |= 0x00020000 /* WS_MINIMIZEBOX */;
                return cp;
            }
        }

        string _Title;

        public string Title {
            get => _Title;
            set {
                if (string.IsNullOrEmpty(value))
                    return;

                if (value.EndsWith("} - mpv"))
                    value = value.Replace("} - mpv", "} - mpv.net");

                _Title = value;
            }
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x100: // WM_KEYDOWN
                case 0x101: // WM_KEYUP
                    if (m.Msg == 0x100 && (int)m.WParam == 0x1B /* VK_ESCAPE */ &&
                        ModifierKeys == Keys.None && (IsFullscreen || Core.Fullscreen))
                    {
                        if (mpvWindowHandle == IntPtr.Zero)
                            mpvWindowHandle = FindWindowEx(Handle, IntPtr.Zero, "mpv", null);

                        if (mpvWindowHandle == IntPtr.Zero)
                        {
                            Core.SetPropertyBool("fullscreen", false);
                            CycleFullscreen(false);
                            m.Result = IntPtr.Zero;
                            return;
                        }
                    }
                    if (m.Msg == 0x100 && RemoteBrowserWindow.IsOpen && IsQuitKeyDown((int)m.WParam, ModifierKeys))
                    {
                        BeginInvoke(new Action(Close));
                        m.Result = IntPtr.Zero;
                        return;
                    }
                    if (App.HoldSpeedRight > 1 && App.HoldSpeedVk > 0 && (int)m.WParam == App.HoldSpeedVk)
                    {
                        bool isDown = m.Msg == 0x100;
                        if (isDown)
                        {
                            if (ModifierKeys == Keys.None || HoldSpeed.IsPressed)
                            {
                                bool isRepeat = (m.LParam.ToInt64() & (1L << 30)) != 0;
                                HoldSpeed.OnKeyDown(isRepeat);
                                m.Result = IntPtr.Zero;
                                return;
                            }
                        }
                        else if (HoldSpeed.IsPressed)
                        {
                            HoldSpeed.OnKeyUp();
                            m.Result = IntPtr.Zero;
                            return;
                        }
                    }
                    goto case 0x201;
                case 0x104: // WM_SYSKEYDOWN
                case 0x105: // WM_SYSKEYUP
                    goto case 0x201;
                case 0x201: // WM_LBUTTONDOWN
                case 0x202: // WM_LBUTTONUP
                case 0x204: // WM_RBUTTONDOWN
                case 0x205: // WM_RBUTTONUP
                case 0x207: // WM_MBUTTONDOWN
                case 0x208: // WM_MBUTTONUP
                case 0x20a: // WM_MOUSEWHEEL
                case 0x20b: // WM_XBUTTONDOWN
                case 0x20c: // WM_XBUTTONUP
                case 0x20e: // WM_MOUSEHWHEEL
                case 0x2a3: // WM_MOUSELEAVE
                    if (mpvWindowHandle == IntPtr.Zero)
                        mpvWindowHandle = FindWindowEx(Handle, IntPtr.Zero, "mpv", null);

                    if (mpvWindowHandle != IntPtr.Zero)
                        m.Result = SendMessage(mpvWindowHandle, m.Msg, m.WParam, m.LParam);
                    break;
                case 0x51: // WM_INPUTLANGCHANGE
                    ActivateKeyboardLayout(m.LParam, 0x00000100u /*KLF_SETFORPROCESS*/);
                    break;
                case 0x319: // WM_APPCOMMAND
                    {
                        string value = Input.WM_APPCOMMAND_to_mpv_key((int)(m.LParam.ToInt64() >> 16 & ~0xf000));

                        if (value != null)
                        {
                            Core.Command("keypress " + value);
                            m.Result = new IntPtr(1);
                            return;
                        }
                    }
                    break;
                case 0x312: // WM_HOTKEY
                    GlobalHotkey.Execute(m.WParam.ToInt32());
                    break;
                case 0x200: // WM_MOUSEMOVE
                    if (Clock.ElapsedMilliseconds - LastCycleFullscreen > 500)
                    {
                        Point pos = PointToClient(Cursor.Position);
                        Core.Command($"mouse {pos.X} {pos.Y}");
                    }

                    if (CursorHelp.IsPosDifferent(LastCursorPosition))
                        CursorHelp.Show();
                    break;
                case 0x203: // WM_LBUTTONDBLCLK
                    {
                        Point pos = PointToClient(Cursor.Position);
                        Core.Command($"mouse {pos.X} {pos.Y} 0 double");
                    }
                    break;
                case 0x2E0: // WM_DPICHANGED
                    {
                        if (!Core.Shown)
                            break;

                        RECT rect = Marshal.PtrToStructure<RECT>(m.LParam);
                        SetWindowPos(Handle, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height, 0);
                    }
                    break;
                case 0x214: // WM_SIZING
                    if (Core.KeepaspectWindow)
                    {
                        RECT rc = Marshal.PtrToStructure<RECT>(m.LParam);
                        RECT r = rc;
                        SubtractWindowBorders(Handle, ref r, GetDPI(Handle));

                        int c_w = r.Right - r.Left, c_h = r.Bottom - r.Top;
                        Size videoSize = Core.VideoSize;

                        if (videoSize == Size.Empty)
                            videoSize = new Size(16, 9);

                        float aspect = videoSize.Width / (float)videoSize.Height;
                        int d_w = (int)(c_h * aspect - c_w);
                        int d_h = (int)(c_w / aspect - c_h);

                        int[] d_corners = { d_w, d_h, -d_w, -d_h };
                        int[] corners = { rc.Left, rc.Top, rc.Right, rc.Bottom };
                        int corner = GetResizeBorder(m.WParam.ToInt32());

                        if (corner >= 0)
                            corners[corner] -= d_corners[corner];

                        Marshal.StructureToPtr(new RECT(corners[0], corners[1], corners[2], corners[3]), m.LParam, false);
                        m.Result = new IntPtr(1);
                    }
                    return;
                case 0x4A: // WM_COPYDATA
                    {
                        var copyData = (COPYDATASTRUCT)m.GetLParam(typeof(COPYDATASTRUCT));
                        if (!string.IsNullOrEmpty(copyData.lpData))
                        {
                            string[] args = copyData.lpData.Split('\n');
                            string mode = args[0];
                            args = args.Skip(1).ToArray();

                            switch (mode)
                            {
                                case "single":
                                    Core.LoadFiles(args, true, ModifierKeys.HasFlag(Keys.Control));
                                    break;
                                case "queue":
                                    Core.LoadFiles(args, false, true);
                                    break;
                                case "command":
                                    if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
                                        Core.Command(args[0]);
                                    break;
                            }
                        }

                        Activate();
                    }
                    return;
                case 0x84: // WM_NCHITTEST
                    // resize borderless window
                    if (!Core.Border && !Core.Fullscreen) {
                        const int HTCLIENT = 1;
                        const int HTLEFT = 10;
                        const int HTRIGHT = 11;
                        const int HTTOP = 12;
                        const int HTTOPLEFT = 13;
                        const int HTTOPRIGHT = 14;
                        const int HTBOTTOM = 15;
                        const int HTBOTTOMLEFT = 16;
                        const int HTBOTTOMRIGHT = 17;

                        int lp = unchecked((int)m.LParam.ToInt64());
                        int x = (short)(lp & 0xFFFF); // LoWord
                        int y = (short)(lp >> 16);    // HiWord

                        Point pt = PointToClient(new Point(x, y));
                        Size cs = ClientSize;
                        m.Result = new IntPtr(HTCLIENT);
                        int distance = FontHeight / 3;

                        if (pt.X >= cs.Width - distance && pt.Y >= cs.Height - distance && cs.Height >= distance)
                            m.Result = (IntPtr)HTBOTTOMRIGHT;
                        else if (pt.X <= distance && pt.Y >= cs.Height - distance && cs.Height >= distance)
                            m.Result = (IntPtr)HTBOTTOMLEFT;
                        else if (pt.X <= distance && pt.Y <= distance && cs.Height >= distance)
                            m.Result = (IntPtr)HTTOPLEFT;
                        else if (pt.X >= cs.Width - distance && pt.Y <= distance && cs.Height >= distance)
                            m.Result = (IntPtr)HTTOPRIGHT;
                        else if (pt.Y <= distance && cs.Height >= distance)
                            m.Result = (IntPtr)HTTOP;
                        else if (pt.Y >= cs.Height - distance && cs.Height >= distance)
                            m.Result = (IntPtr)HTBOTTOM;
                        else if (pt.X <= distance && cs.Height >= distance)
                            m.Result = (IntPtr)HTLEFT;
                        else if (pt.X >= cs.Width - distance && cs.Height >= distance)
                            m.Result = (IntPtr)HTRIGHT;

                        return;
                    }
                    break;
                case 0x231: // WM_ENTERSIZEMOVE
                case 0x005: // WM_SIZE
                    if (Core.SnapWindow)
                        SnapManager.OnSizeAndEnterSizeMove(this);
                    break;
                case 0x216: // WM_MOVING
                    if (Core.SnapWindow)
                        SnapManager.OnMoving(ref m);
                    break;
            }

            if (m.Msg == TaskbarButtonCreatedMessage && Core.TaskbarProgress)
            {
                Taskbar = new Taskbar(Handle);
                ProgressTimer.Start();
            }

            // beep sound when closed using taskbar due to exception
            if (!IsDisposed)
                base.WndProc(ref m);
        }

        void CursorTimer_Tick(object sender, EventArgs e)
        {
            long now = Clock.ElapsedMilliseconds;
            if (CursorHelp.IsPosDifferent(LastCursorPosition))
            {
                LastCursorPosition = MousePosition;
                LastCursorChanged = now;
            }
            else if (((now - LastCursorChanged > 1500 &&
                !IsMouseInOSC()) || now - LastCursorChanged > 5000) &&
                ClientRectangle.Contains(PointToClient(MousePosition)) &&
                ActiveForm == this && (ContextMenu == null || !ContextMenu.IsVisible) && !IsCommandPaletteVissible())

                CursorHelp.Hide();
        }

        void ProgressTimer_Tick(object sender, EventArgs e) => UpdateProgressBar();

        void UpdateProgressBar()
        {
            if (_closing || IsDisposed || !Core.TaskbarProgress || Taskbar == null)
                return;

            if (InvokeRequired)
            {
                App.InvokeOnMainThread(UpdateProgressBar);
                return;
            }

            if (_closing || IsDisposed || Taskbar == null)
                return;

            Taskbar.SetValue(Core.GetPropertyDouble("time-pos", false), Core.Duration.TotalSeconds);
        }

        void PropChangeOnTop(bool value) => BeginInvoke(new Action(() => TopMost = value));

        void PropChangeAid(string value) => Core.AID = value;

        void PropChangeSid(string value) => Core.SID = value;

        void PropChangeVid(string value) => Core.VID = value;

        void PropChangeTitle(string value) { Title = value; SetTitle(); }
        
        void PropChangeEdition(int value) => Core.Edition = value;
        
        void PropChangeWindowMaximized()
        {
            if (!Core.Shown || _closing)
                return;

            BeginInvoke(new Action(() =>
            {
                if (_closing)
                    return;

                Core.WindowMaximized = Core.GetPropertyBool("window-maximized");

                if (Core.WindowMaximized && WindowState != FormWindowState.Maximized)
                    WindowState = FormWindowState.Maximized;
                else if (!Core.WindowMaximized && WindowState == FormWindowState.Maximized)
                    WindowState = FormWindowState.Normal;
            }));
        }

        void PropChangeWindowMinimized()
        {
            if (!Core.Shown || _closing)
                return;

            BeginInvoke(new Action(() =>
            {
                if (_closing)
                    return;

                Core.WindowMinimized = Core.GetPropertyBool("window-minimized");

                if (Core.WindowMinimized && WindowState != FormWindowState.Minimized)
                    WindowState = FormWindowState.Minimized;
                else if (!Core.WindowMinimized && WindowState == FormWindowState.Minimized)
                    WindowState = FormWindowState.Normal;
            }));
        }

        void PropChangeBorder(bool enabled) {
            Core.Border = enabled;

            BeginInvoke(new Action(() => {
                if (_closing || IsFullscreen)
                    return;

                if (Core.Border && FormBorderStyle == FormBorderStyle.None)
                    FormBorderStyle = FormBorderStyle.Sizable;

                if (!Core.Border && FormBorderStyle == FormBorderStyle.Sizable)
                    FormBorderStyle = FormBorderStyle.None;
            }));
        }

        void Core_Pause()
        {
            if (_closing || IsDisposed || !Core.TaskbarProgress || Taskbar == null)
                return;

            if (InvokeRequired)
            {
                App.InvokeOnMainThread(Core_Pause);
                return;
            }

            if (_closing || IsDisposed || Taskbar == null)
                return;

            if (Core.Paused)
                Taskbar.SetState(TaskbarStates.Paused);
            else
                Taskbar.SetState(TaskbarStates.Normal);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // Short wait only — long WaitOne on UI thread looks like "未响应".
            if (Core.GPUAPI != "vulkan")
                Core.VideoSizeAutoResetEvent.WaitOne(Math.Min(App.StartThreshold, 400));
            LastCycleFullscreen = Clock.ElapsedMilliseconds;
            SetFormPosAndSize();

            if (Core.VideoSize.Width > 0 && Core.VideoSize.Height > 0)
                RevealAfterLayout();
            else
            {
                // Idle / slow probe: show soon so the window is not stuck invisible.
                var timer = new System.Windows.Forms.Timer { Interval = 200 };
                timer.Tick += (s, ev) =>
                {
                    timer.Stop();
                    timer.Dispose();
                    if (_closing)
                        return;
                    SetFormPosAndSize();
                    RevealAfterLayout();
                };
                timer.Start();
            }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (!_suppressVoodooForMenu && (ContextMenu == null || !ContextMenu.IsOpen))
                Voodoo();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            if (Core.GPUAPI == "vulkan")
            {
                try
                {
                    Init();
                }
                catch (Exception ex)
                {
                    _initFailed = true;
                    Msg.ShowException(ex);
                    Close();
                    return;
                }
            }

            if (WindowState == FormWindowState.Maximized)
                Core.SetPropertyBool("window-maximized", true);

            WPF.Init();
            App.UpdateWpfColors();
            MessageBoxEx.MessageForeground = Theme.Current.GetBrush("heading");
            MessageBoxEx.MessageBackground = Theme.Current.GetBrush("background");
            MessageBoxEx.ButtonBackground  = Theme.Current.GetBrush("highlight");
            ContextMenu = new WpfControls.ContextMenu();
            ContextMenu.UseLayoutRounding = true;
            MenuHelp.DisableCloseAnimation(ContextMenu);
            BuildMenu();
            System.Windows.Application.Current.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            ScheduleContextMenuWarmup();
            Cursor.Position = new Point(Cursor.Position.X + 1, Cursor.Position.Y);
            Core.LoadScripts();
            GlobalHotkey.RegisterGlobalHotkeys(Handle);
            App.RunTask(() => App.Extension = new Extension());
            App.RunTask(() => App.CopyMpvnetCom());
            CSharpScriptHost.ExecuteScriptsInFolder(Core.ConfigFolder + "scripts-cs");
            Core.Shown = true;
            // Logo uses ClientRectangle; OnLoad runs before final size settles.
            if (Core.PlaylistPos == -1)
                Core.ShowLogo();
            ResumeLastPlayback.MaybeStart();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            SaveWindowProperties(); // no-op while _suspendWindowSave (programmatic SetSize)

            if (Core.PlaylistPos == -1 && Core.Shown)
                Core.ShowLogo();

            if (FormBorderStyle != FormBorderStyle.None)
            {
                if (WindowState == FormWindowState.Maximized)
                    WasMaximized = true;
                else if (WindowState == FormWindowState.Normal)
                    WasMaximized = false;
            }

            if (Core.Shown)
            {
                if (WindowState == FormWindowState.Minimized)
                    Core.SetPropertyBool("window-minimized", true);
                else if (WindowState == FormWindowState.Normal)
                {
                    Core.SetPropertyBool("window-maximized", false);
                    Core.SetPropertyBool("window-minimized", false);
                }
                else if (WindowState == FormWindowState.Maximized)
                    Core.SetPropertyBool("window-maximized", true);
            }
        }

        public struct QuitKeyBinding
        {
            public int VirtualKey;
            public Keys Modifiers;
        }

        public static bool ShouldConfirmCloseOnRemoteBrowserOpen(
            bool remoteBrowserOpen,
            CloseReason closeReason,
            bool initFailed,
            bool isQuitNeeded,
            bool alreadyConfirmed)
        {
            return remoteBrowserOpen &&
                   closeReason == CloseReason.UserClosing &&
                   !initFailed &&
                   isQuitNeeded &&
                   !alreadyConfirmed;
        }

        public static List<QuitKeyBinding> ParseQuitKeyBindings(string inputConfContent)
        {
            var result = new List<QuitKeyBinding>();
            if (string.IsNullOrWhiteSpace(inputConfContent))
                return result;

            string[] lines = inputConfContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#"))
                    continue;

                int commentIdx = line.IndexOf('#');
                if (commentIdx >= 0)
                    line = line.Substring(0, commentIdx).Trim();

                int wsIdx = line.IndexOfAny(new[] { ' ', '\t' });
                if (wsIdx <= 0)
                    continue;

                string keySpec = line.Substring(0, wsIdx).Trim();
                string cmdSpec = line.Substring(wsIdx).Trim();
                if (keySpec == "_" || !string.Equals(cmdSpec, "quit", StringComparison.OrdinalIgnoreCase))
                    continue;

                string[] parts = keySpec.Split('+');
                Keys mods = Keys.None;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    string mod = parts[i].Trim().ToUpperInvariant();
                    if (mod == "CTRL" || mod == "CONTROL") mods |= Keys.Control;
                    else if (mod == "ALT") mods |= Keys.Alt;
                    else if (mod == "SHIFT") mods |= Keys.Shift;
                }

                string keyName = parts[parts.Length - 1].Trim();
                int vk = 0;
                if (keyName.Length == 1)
                {
                    char ch = keyName[0];
                    if (ch >= 'A' && ch <= 'Z')
                    {
                        mods |= Keys.Shift;
                        vk = ch;
                    }
                    else if (ch >= 'a' && ch <= 'z')
                    {
                        vk = char.ToUpperInvariant(ch);
                    }
                    else
                    {
                        vk = GlobalHotkey.ParseVirtualKey(keyName);
                    }
                }
                else
                {
                    vk = GlobalHotkey.ParseVirtualKey(keyName);
                }

                if (vk > 0)
                    result.Add(new QuitKeyBinding { VirtualKey = vk, Modifiers = mods });
            }

            return result;
        }

        public static bool MatchesQuitKeyBinding(IReadOnlyList<QuitKeyBinding> bindings, int vk, Keys modifiers)
        {
            if (bindings == null || bindings.Count == 0 || vk <= 0)
                return false;

            Keys normMods = modifiers & (Keys.Control | Keys.Alt | Keys.Shift);
            for (int i = 0; i < bindings.Count; i++)
            {
                if (bindings[i].VirtualKey == vk && bindings[i].Modifiers == normMods)
                    return true;
            }

            return false;
        }

        bool IsQuitKeyDown(int vk, Keys modifiers)
        {
            string conf = Core.InputConfContent ?? "";
            if (_quitKeyBindings == null || !string.Equals(_quitKeyBindingsSource, conf, StringComparison.Ordinal))
            {
                _quitKeyBindingsSource = conf;
                _quitKeyBindings = ParseQuitKeyBindings(conf);
            }

            return MatchesQuitKeyBinding(_quitKeyBindings, vk, modifiers);
        }

        public bool ConfirmCloseIfRemoteBrowserOpen()
        {
            if (!RemoteBrowserWindow.IsOpen || _initFailed || !Core.IsQuitNeeded || _closeConfirmedByPrompt)
                return true;

            string message = RemoteBrowserWindow.HasActiveTransfer
                ? I18n._("The Remote Media Browser is open and a remote download or delete task is currently running. Closing the player will interrupt the task and close both windows. Exit anyway?")
                : I18n._("The Remote Media Browser is currently open. Closing the player will also close the Remote Media Browser. Exit anyway?");

            DialogResult result = MessageBox.Show(
                this,
                message,
                I18n._("Confirm Exit"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (result == DialogResult.Yes)
            {
                _closeConfirmedByPrompt = true;
                return true;
            }

            return false;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (ShouldConfirmCloseOnRemoteBrowserOpen(
                    RemoteBrowserWindow.IsOpen,
                    e.CloseReason,
                    _initFailed,
                    Core.IsQuitNeeded,
                    _closeConfirmedByPrompt))
            {
                if (!ConfirmCloseIfRemoteBrowserOpen())
                {
                    e.Cancel = true;
                    return;
                }
            }

            base.OnFormClosing(e);

            // Persist user anchor before quit; ignore later size/scale/logo callbacks.
            _closing = true;
            Core.Shown = false;
            CursorTimer.Stop();
            ProgressTimer.Stop();
            HoldSpeed.Reset();
            GlobalHotkey.UnregisterGlobalHotkeys();
            RemoteBrowserWindow.CloseIfOpen();
            PersistWindowSettings();

            // Hide before mpv tears down the VO — otherwise a blank/white small
            // window can flash when playlist clears and the swapchain is destroyed.
            try { Opacity = 0; }
            catch { }

            if (Core.Handle != IntPtr.Zero && Core.NamedHandle != IntPtr.Zero)
            {
                mpvnet.Remote.RemotePlaybackService.FlushActivePlaybackState();

                if (Core.IsQuitNeeded)
                    Core.CommandV("quit");

                if (!Core.ShutdownAutoResetEvent.WaitOne(10000))
                    Msg.ShowError("Shutdown thread failed to complete within 10 seconds.");
            }

            Core.Destroy();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);

            if (WindowState == FormWindowState.Normal &&
                e.Button == MouseButtons.Left && !IsMouseInOSC())
            {
                var HTCAPTION = new IntPtr(2);
                ReleaseCapture();
                PostMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, HTCAPTION, IntPtr.Zero);
            }

            if (e.Button == MouseButtons.Left && (!Core.Border || IsFullscreen) &&
                ClientSize.Width - e.Location.X < 10 && e.Location.Y < 10)
                Close();
        }

        protected override void OnMove(EventArgs e)
        {
            base.OnMove(e);
            SaveWindowProperties();
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);

            if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Text))
                e.Effect = DragDropEffects.Copy;
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                Core.LoadFiles(e.Data.GetData(DataFormats.FileDrop) as String[], true, ModifierKeys.HasFlag(Keys.Control));
            else if (e.Data.GetDataPresent(DataFormats.Text))
                Core.LoadFiles(new[] { e.Data.GetData(DataFormats.Text).ToString() }, true, ModifierKeys.HasFlag(Keys.Control));
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            HoldSpeed.Reset();
            CursorHelp.Show();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            HoldSpeed.Reset();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            // prevent annoying beep using alt key
            if (ModifierKeys == Keys.Alt)
                e.SuppressKeyPress = true;

            base.OnKeyDown(e);
        }

        protected override void OnLayout(LayoutEventArgs args)
        {
            base.OnLayout(args);
            AdjustCommandPaletteLeftAndWidth();
        }

        class ElementHostEx : ElementHost
        {
            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                const int LWA_ColorKey = 1;
                
                if (Environment.OSVersion.Version > new Version(10, 0))
                    SetLayeredWindowAttributes(Handle, 0x111111, 255, LWA_ColorKey);
            }

            protected override CreateParams CreateParams {
                get {
                    const int WS_EX_LAYERED = 0x00080000;
                    CreateParams cp = base.CreateParams;

                    if (Environment.OSVersion.Version > new Version(10, 0))
                        cp.ExStyle = cp.ExStyle | WS_EX_LAYERED;

                    return cp;
                }
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                try {
                    return base.ProcessCmdKey(ref msg, keyData);
                } catch (Exception) {
                    return true;
                }
            }

            [DllImport("user32.dll")]
            public static extern bool SetLayeredWindowAttributes(IntPtr hWnd, int crKey, byte alpha, int dwFlags);
        }

        public void ShowCommandPalette()
        {
            if (CommandPaletteHost == null)
            {
                CommandPaletteHost = new ElementHostEx();
                CommandPaletteHost.BackColor = Color.FromArgb(0x111111);

                AdjustCommandPaletteLeftAndWidth();
                CommandPaletteHost.Child = CommandPalette.Instance;
                CommandPalette.Instance.AdjustHeight();
                Controls.Add(CommandPaletteHost);
            }
        }

        public void HideCommandPalette()
        {
            if (CommandPaletteHost != null)
            {
                CommandPaletteHost.Visible = false;

                CommandPalette.Instance.Items.Clear();
                CommandPalette.Instance.SearchControl.SearchTextBox.Text = "";
                CommandPalette.Instance.UpdateLayout();

                ActiveControl = null;
                Controls.Remove(CommandPaletteHost);

                CommandPaletteHost.Child = null;
                CommandPaletteHost.Dispose();
                CommandPaletteHost = null;
            }
        }

        void AdjustCommandPaletteLeftAndWidth()
        {
            if (CommandPaletteHost == null)
                return;

            CommandPaletteHost.Width = FontHeight * 26;

            if (CommandPaletteHost.Width > ClientSize.Width)
                CommandPaletteHost.Width = ClientSize.Width;

            CommandPaletteHost.Left = (ClientSize.Width - CommandPaletteHost.Size.Width) / 2;
        }
    }
}
