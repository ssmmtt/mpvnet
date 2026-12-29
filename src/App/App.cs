
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using System.Threading.Tasks;

using static mpvnet.Global;

namespace mpvnet
{
    public static class App
    {
        static readonly object TempFilesLock = new object();
        public static readonly object RecentFilesLock = new object();
        public static List<string> TempFiles { get; } = new List<string>();

        public static void AddTempFile(string path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            lock (TempFilesLock)
                TempFiles.Add(path);
        }

        public static void AddRecentFile(string path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            lock (RecentFilesLock)
            {
                var recent = Settings.RecentFiles;
                for (int i = recent.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(recent[i], path, StringComparison.OrdinalIgnoreCase))
                        recent.RemoveAt(i);
                }

                if (RecentCount <= 0)
                {
                    recent.Clear();
                    return;
                }

                recent.Insert(0, path);

                while (recent.Count > RecentCount)
                    recent.RemoveAt(recent.Count - 1);
            }
        }

        public static List<string> GetRecentFilesSnapshot()
        {
            lock (RecentFilesLock)
                return new List<string>(Settings.RecentFiles);
        }

        public static void ClearRecentFiles()
        {
            lock (RecentFilesLock)
                Settings.RecentFiles.Clear();
        }

        public static string ConfPath { get => Core.ConfigFolder + "mpvnet.conf"; }
        public static string ProcessInstance { get; set; } = "single";
        public static string DarkMode { get; set; } = "always";
        public static string DarkTheme { get; set; } = "dark";
        public static string LightTheme { get; set; } = "light";
        public static string LanguagePreference { get; set; } = "system";
        public static string StartSize { get; set; } = "video";

        public static bool AutoLoadFolder { get; set; } = true;
        public static bool AutoPlay { get; set; }
        public static bool ResumeLast { get; set; } = true;
        public static bool DebugMode { get; set; }
        public static bool Exit { get; set; }
        public static float HoldSpeedRight { get; set; } = 3; // >1 enable; ≤1 off
        public static string HoldSpeedKey { get; set; } = "RIGHT";
        public static int HoldSpeedVk { get; set; } = 0x27; // VK_RIGHT
        public static bool IsTerminalAttached { get; } = Environment.GetEnvironmentVariable("_started_from_console") == "yes";
        public static bool MediaInfo { get; set; } = true;
        public static bool Queue { get; set; }
        public static bool RememberSpeed { get; set; } = true;
        public static bool RememberVolume { get; set; } = true;
        public static bool RememberWindowPosition { get; set; } = true;
        public static bool SavePositionOnQuit { get; set; } = true;
        public static bool ShowLogo { get; set; } = true;
        public static bool ShowSantaLogo { get; set; } = true;
        public static bool SpeedBoosting { get; set; }
        public static double SpeedBeforeBoost { get; set; } = 1;

        public static int StartThreshold { get; set; } = 1500;
        public static int RecentCount { get; set; } = 50;

        public static float AutofitAudio { get; set; } = 0.7f;
        public static float AutofitImage { get; set; } = 0.8f;
        public static float MinimumAspectRatio { get; set; }
        public static float MinimumAspectRatioAudio { get; set; }
        public static float QuickBookmark { get; set; }

        public static Extension Extension { get; set; }

        public static bool IsDarkMode => (DarkMode == "system" && Sys.IsDarkTheme) || DarkMode == "always";

        static AppSettings _Settings;

        public static AppSettings Settings {
            get {
                if (_Settings == null)
                    _Settings = SettingsManager.Load();

                return _Settings;
            }
        }

        public static void Init()
        {
            var useless1 = Core.ConfigFolder;
            var useless2 = Core.Conf;

            foreach (var i in Conf)
                ProcessProperty(i.Key, i.Value, true);

            I18n.Init(LanguagePreference);

            if (DebugMode)
            {
                try
                {
                    string filePath = Core.ConfigFolder + "mpvnet-debug.log";

                    if (File.Exists(filePath))
                        File.Delete(filePath);

                    Trace.Listeners.Add(new TextWriterTraceListener(filePath));
                    Trace.AutoFlush = true;

                    //if (App.DebugMode)
                    //    Trace.WriteLine("");
                }
                catch (Exception e)
                {
                    Msg.ShowException(e);
                }
            }

            InitTheme();

            Core.Shutdown += Core_Shutdown;
            Core.Initialized += Core_Initialized;
        }

        public static void InitTheme()
        {
            string themeContent = null;

            if (File.Exists(Core.ConfigFolder + "theme.conf"))
                themeContent = File.ReadAllText(Core.ConfigFolder + "theme.conf");

            Theme.Init(
                themeContent,
                Properties.Resources.theme,
                IsDarkMode ? DarkTheme : LightTheme);
        }

        public static void UpdateWpfColors()
        {
            if (System.Windows.Application.Current == null || Theme.Current == null)
                return;

            var dic = System.Windows.Application.Current.Resources;

            dic["BorderColor"] = Theme.Current.GetColor("menu-highlight");
            dic["RegionColor"] = Theme.Current.GetColor("menu-background");
            dic["SecondaryRegionColor"] = Theme.Current.GetColor("menu-highlight");
            dic["PrimaryTextColor"] = Theme.Current.GetColor("menu-foreground");
            dic["HighlightColor"] = Theme.Current.GetColor("highlight");
        }

        public static void RunTask(Action action)
        {
            Task.Run(() => {
                try {
                    action.Invoke();
                }
                catch (Exception e) {
                    ShowException(e);
                }
            });
        }

        public static string Version
        {
            get
            {
                string mediaInfoPath = Path.Combine(Application.StartupPath, "MediaInfo.dll");
                string mediaInfoLine = File.Exists(mediaInfoPath)
                    ? $"MediaInfo {FileVersionInfo.GetVersionInfo(mediaInfoPath).FileVersion}{GetLastWriteTime(mediaInfoPath)}"
                    : "MediaInfo (not found)";

                return "Copyright (C) 2000-2022 mpv.net/mpv/mplayer\n" +
                    $"mpv.net {Application.ProductVersion}" + GetLastWriteTime(Application.ExecutablePath) + "\n" +
                    $"{Core.GetPropertyString("mpv-version")}" + GetLastWriteTime(Folder.Startup + "libmpv-2.dll") + "\n" +
                    $"ffmpeg {Core.GetPropertyString("ffmpeg-version")}\n" +
                    mediaInfoLine + "\nGPL v2 License";
            }
        }

        static string GetLastWriteTime(string path)
        {
            if (IsStoreVersion || !File.Exists(path))
                return "";

            return $" ({File.GetLastWriteTime(path).ToShortDateString()})";
        }

        static bool IsStoreVersion => Application.StartupPath.Contains("FrankSkare.mpv.net");

        public static void ShowException(object obj)
        {
            if (obj == null)
                return;

            if (IsTerminalAttached)
                Terminal.WriteError(obj.ToString());
            else
            {
                if (obj is Exception e)
                    InvokeOnMainThread(() => Msg.ShowException(e));
                else
                    InvokeOnMainThread(() => Msg.ShowError(obj.ToString()));
            }
        }

        public static void InvokeOnMainThread(Action action)
        {
            if (action == null)
                return;

            MainForm form = MainForm.Instance;
            if (form == null || form.IsDisposed || !form.IsHandleCreated)
                action.Invoke();
            else
            {
                try
                {
                    form.BeginInvoke(action);
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
        }

        public static void ShowInfo(string msg)
        {
            if (IsTerminalAttached)
            {
                if (msg != null)
                    Terminal.Write(msg);
            }
            else
                InvokeOnMainThread(() => Msg.ShowInfo(msg));
        }

        public static void ShowError(string msg)
        {
            if (IsTerminalAttached)
            {
                if (msg != null)
                    Terminal.WriteError(msg);
            }
            else
                InvokeOnMainThread(() => Msg.ShowError(msg));
        }

        static void Core_Initialized()
        {
            if (RememberVolume)
            {
                Core.SetPropertyInt("volume", Settings.Volume);
                Core.SetPropertyString("mute", Settings.Mute);
            }

            if (RememberSpeed)
            {
                double? speed = SpeedPersistence.Read(Core.ConfPath);
                if (speed.HasValue)
                    Core.SetPropertyDouble("speed", speed.Value);
            }
        }

        static void Core_Shutdown()
        {
            try
            {
                Settings.Volume = Core.GetPropertyInt("volume");
                Settings.Mute = Core.GetPropertyString("mute");
            }
            catch (Exception ex)
            {
                Terminal.WriteError(ex.ToString());
            }

            if (RememberSpeed)
            {
                try
                {
                    double speed = SpeedBoosting ? SpeedBeforeBoost : Core.GetPropertyDouble("speed");
                    SpeedPersistence.Write(Core.ConfPath, speed);
                }
                catch (Exception ex)
                {
                    Terminal.WriteError(ex.ToString());
                }
            }

            SaveSettingsSafe();

            List<string> filesToDelete;
            lock (TempFilesLock)
            {
                filesToDelete = new List<string>(TempFiles);
                TempFiles.Clear();
            }

            foreach (string file in filesToDelete)
                FileHelp.Delete(file);

            PowerShell.DisposeAll();
            mpvnet.Remote.LocalStreamProxy.ShutdownShared();
        }

        public static void SaveSettingsSafe()
        {
            try
            {
                lock (RecentFilesLock)
                    SettingsManager.Save(Settings);
            }
            catch (Exception ex)
            {
                Terminal.WriteError(ex.ToString());
            }
        }

        static Dictionary<string, string> _Conf;

        public static Dictionary<string, string> Conf {
            get {
                if (_Conf == null)
                {
                    _Conf = new Dictionary<string, string>();

                    if (File.Exists(ConfPath))
                        foreach (string i in File.ReadAllLines(ConfPath))
                        {
                            string trimmed = i.TrimStart();
                            if (!trimmed.Contains("=") || trimmed.StartsWith("#"))
                                continue;

                            int eq = trimmed.IndexOf('=');
                            string key = trimmed.Substring(0, eq).Trim();
                            string val = trimmed.Substring(eq + 1).Trim();

                            if (val.Contains("#") && !val.StartsWith("#") &&
                                !val.StartsWith("'") && !val.StartsWith("\""))
                                val = val.Substring(0, val.IndexOf("#")).Trim();

                            _Conf[key] = val;
                        }
                }
                return _Conf;
            }
        }

        public static bool ProcessProperty(string name, string value, bool writeError = false)
        {
            switch (name)
            {
                case "audio-file-extensions": CorePlayer.AudioTypes = value.Split(" ,;".ToCharArray(), StringSplitOptions.RemoveEmptyEntries); return true;
                case "auto-load-folder": AutoLoadFolder = value == "yes"; return true;
                case "auto-play": AutoPlay = value == "yes"; return true;
                case "resume-last": ResumeLast = value == "yes"; return true;
                case "autofit-audio": AutofitAudio = value.Trim('%').ToInt() / 100f; return true;
                case "autofit-image": AutofitImage = value.Trim('%').ToInt() / 100f; return true;
                case "dark-mode": DarkMode = value; return true;
                case "dark-theme": DarkTheme = value.Trim('\'', '"'); return true;
                case "debug-mode": DebugMode = value == "yes"; return true;
                case "hold-speed-right": HoldSpeedRight = value.ToFloat(); return true;
                case "hold-speed-key":
                    HoldSpeedKey = value.Trim().Trim('\'', '"');
                    int vk = GlobalHotkey.ParseVirtualKey(HoldSpeedKey);
                    HoldSpeedVk = vk > 0 ? vk : 0x27;
                    return true;
                case "image-file-extensions": CorePlayer.ImageTypes = value.Split(" ,;".ToCharArray(), StringSplitOptions.RemoveEmptyEntries); return true;
                case "language": LanguagePreference = value.Trim('\'', '"'); return true;
                case "light-theme": LightTheme = value.Trim('\'', '"'); return true;
                case "media-info": MediaInfo = value == "yes"; return true;
                case "minimum-aspect-ratio-audio": MinimumAspectRatioAudio = value.ToFloat(); return true;
                case "minimum-aspect-ratio": MinimumAspectRatio = value.ToFloat(); return true;
                case "process-instance": ProcessInstance = value; return true;
                case "queue": Queue = value == "yes"; return true;
                case "recent-count": RecentCount = value.ToInt(); return true;
                case "remember-speed": RememberSpeed = value == "yes"; return true;
                case "remember-volume": RememberVolume = value == "yes"; return true;
                case "remember-window-position": RememberWindowPosition = value == "yes"; return true;
                case "show-logo": ShowLogo = value == "yes"; return true;
                case "show-santa-logo": ShowSantaLogo = value == "yes"; return true;
                case "start-size": StartSize = value; return true;
                case "start-threshold": StartThreshold = value.ToInt(); return true;
                case "video-file-extensions": CorePlayer.VideoTypes = value.Split(" ,;".ToCharArray(), StringSplitOptions.RemoveEmptyEntries); return true;

                default:
                    if (writeError)
                        Terminal.WriteError($"unknown mpvnet.conf property: {name}");
                    return false;
            }
        }

        public static void CopyMpvnetCom()
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).AddSep() +
                "Microsoft\\WindowsApps\\";

            if (File.Exists(dir + "mpvnet.exe") && !File.Exists(dir + "mpvnet.com"))
                File.Copy(Folder.Startup + "mpvnet.com", dir + "mpvnet.com");
        }

        public static (string Title, string Path) GetTitleAndPath(string input)
        {
            if (string.IsNullOrEmpty(input))
                return ("", "");

            int idx = input.IndexOf('|');
            if (idx >= 0)
                return (input.Substring(idx + 1), input.Substring(0, idx));

            return (input, input);
        }
    }
}
