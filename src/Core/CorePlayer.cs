
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

using static libmpv;
using static mpvnet.Global;
using System.Text.RegularExpressions;

namespace mpvnet
{
    public partial class CorePlayer
    {
        public static string[] VideoTypes { get; set; } = "mkv mp4 avi mov flv mpg webm wmv ts vob 264 265 asf avc avs dav h264 h265 hevc m2t m2ts m2v m4v mpeg mpv mts vpy y4m".Split(' ');
        public static string[] AudioTypes { get; set; } = "mp3 flac m4a mka mp2 ogg opus aac ac3 dts dtshd dtshr dtsma eac3 mpa mpc thd w64 wav".Split(' ');
        public static string[] ImageTypes { get; set; } = { "jpg", "bmp", "png", "gif", "webp" };
        public static string[] SubtitleTypes { get; } = { "srt", "ass", "idx", "sub", "sup", "ttxt", "txt", "ssa", "smi", "mks" };

        public event Action<mpv_log_level, string> LogMessageAsync; // log-message        MPV_EVENT_LOG_MESSAGE
        public event Action<mpv_end_file_reason> EndFileAsync;      // end-file           MPV_EVENT_END_FILE
        public event Action<string[]> ClientMessageAsync;           // client-message     MPV_EVENT_CLIENT_MESSAGE
        public event Action GetPropertyReplyAsync;                  // get-property-reply MPV_EVENT_GET_PROPERTY_REPLY
        public event Action SetPropertyReplyAsync;                  // set-property-reply MPV_EVENT_SET_PROPERTY_REPLY
        public event Action CommandReplyAsync;                      // command-reply      MPV_EVENT_COMMAND_REPLY
        public event Action StartFileAsync;                         // start-file         MPV_EVENT_START_FILE
        public event Action FileLoadedAsync;                        // file-loaded        MPV_EVENT_FILE_LOADED
        public event Action VideoReconfigAsync;                     // video-reconfig     MPV_EVENT_VIDEO_RECONFIG
        public event Action AudioReconfigAsync;                     // audio-reconfig     MPV_EVENT_AUDIO_RECONFIG
        public event Action SeekAsync;                              // seek               MPV_EVENT_SEEK
        public event Action PlaybackRestartAsync;                   // playback-restart   MPV_EVENT_PLAYBACK_RESTART

        public event Action<mpv_log_level, string>LogMessage; // log-message        MPV_EVENT_LOG_MESSAGE
        public event Action<mpv_end_file_reason> EndFile;     // end-file           MPV_EVENT_END_FILE
        public event Action<string[]> ClientMessage;          // client-message     MPV_EVENT_CLIENT_MESSAGE
        public event Action Shutdown;                         // shutdown           MPV_EVENT_SHUTDOWN
        public event Action GetPropertyReply;                 // get-property-reply MPV_EVENT_GET_PROPERTY_REPLY
        public event Action SetPropertyReply;                 // set-property-reply MPV_EVENT_SET_PROPERTY_REPLY
        public event Action CommandReply;                     // command-reply      MPV_EVENT_COMMAND_REPLY
        public event Action StartFile;                        // start-file         MPV_EVENT_START_FILE
        public event Action FileLoaded;                       // file-loaded        MPV_EVENT_FILE_LOADED
        public event Action VideoReconfig;                    // video-reconfig     MPV_EVENT_VIDEO_RECONFIG
        public event Action AudioReconfig;                    // audio-reconfig     MPV_EVENT_AUDIO_RECONFIG
        public event Action Seek;                             // seek               MPV_EVENT_SEEK
        public event Action PlaybackRestart;                  // playback-restart   MPV_EVENT_PLAYBACK_RESTART

        public event Action Initialized;
        public event Action InitializedAsync;
        public event Action Pause;
        public event Action ShowMenu;
        public event Action<double> WindowScaleMpv;
        public event Action<float> ScaleWindow;
        public event Action<float> WindowScaleNET;
        public event Action<int> PlaylistPosChanged;
        public event Action<int> PlaylistPosChangedAsync;
        public event Action<Size> VideoSizeChanged;
        public event Action<Size> VideoSizeChangedAsync;
        public event Action<string> MoveWindow;

        public Dictionary<string, List<Action>>               PropChangeActions { get; set; } = new Dictionary<string, List<Action>>();
        public Dictionary<string, List<Action<int>>>       IntPropChangeActions { get; set; } = new Dictionary<string, List<Action<int>>>();
        public Dictionary<string, List<Action<bool>>>     BoolPropChangeActions { get; set; } = new Dictionary<string, List<Action<bool>>>();
        public Dictionary<string, List<Action<double>>> DoublePropChangeActions { get; set; } = new Dictionary<string, List<Action<double>>>();
        public Dictionary<string, List<Action<string>>> StringPropChangeActions { get; set; } = new Dictionary<string, List<Action<string>>>();

        public AutoResetEvent ShutdownAutoResetEvent { get; } = new AutoResetEvent(false);
        public AutoResetEvent VideoSizeAutoResetEvent { get; } = new AutoResetEvent(false);
        public ManualResetEventSlim MainEventLoopExited { get; } = new ManualResetEventSlim(true);
        readonly object AutoSubPreferLock = new object();
        readonly object LogoLock = new object();
        public IntPtr Handle { get; set; }
        public IntPtr NamedHandle { get; set; }
        public List<MediaTrack> MediaTracks { get; set; } = new List<MediaTrack>();
        public List<TimeSpan> BluRayTitles { get; } = new List<TimeSpan>();
        public object MediaTracksLock { get; } = new object();
        public Size VideoSize { get; set; }
        public TimeSpan Duration;

        public string ConfPath { get => ConfigFolder + "mpv.conf"; }
        public string GPUAPI { get; set; } = "auto";
        public string InputConfPath => ConfigFolder + "input.conf";
        public string Path { get; set; } = "";
        public string VO { get; set; } = "gpu-next,gpu";

        public string VID { get; set; } = "";
        public string AID { get; set; } = "";
        public string SID { get; set; } = "";

        public bool Border { get; set; } = true;
        public bool FileEnded { get; set; }
        public bool Fullscreen { get; set; }
        public bool IsQuitNeeded { set; get; } = true;
        public bool KeepaspectWindow { get; set; }
        public bool Paused { get; set; }
        public bool Shown { get; set; }
        public bool SnapWindow { get; set; }
        public bool TaskbarProgress { get; set; } = true;
        public bool WasInitialSizeSet;
        public bool WindowMaximized { get; set; }
        public bool WindowMinimized { get; set; }

        public int Edition { get; set; }
        public int PlaylistPos { get; set; } = -1;
        public int Screen { get; set; } = -1;
        public int VideoRotate { get; set; }

        public float Autofit { get; set; } = 0.6f;
        public float AutofitSmaller { get; set; } = 0.3f;
        public float AutofitLarger { get; set; } = 0.8f;

        public void Init(IntPtr handle)
        {
            Handle = mpv_create();

            if (Handle == IntPtr.Zero)
                throw new Exception("error mpv_create");

            var events = Enum.GetValues(typeof(mpv_event_id)).Cast<mpv_event_id>();

            foreach (mpv_event_id i in events)
                if (i != mpv_event_id.MPV_EVENT_SHUTDOWN)
                    mpv_request_event(Handle, i, 0);

            mpv_request_log_messages(Handle, "no");

            if (App.IsTerminalAttached)
            {
                SetPropertyString("terminal", "yes");
                SetPropertyString("input-terminal", "yes");
            }

            SetPropertyInt("osd-duration", 2000);
            SetPropertyLong("wid", handle.ToInt64());

            SetPropertyBool("input-default-bindings", true);
            SetPropertyBool("input-builtin-bindings", false);

            // Per-file resume: position + audio/subtitle. Volume/mute are global (remember-volume).
            SetPropertyString("save-position-on-quit", "yes");
            SetPropertyString("watch-later-options", "start,aid,sid");
            SetPropertyString("screenshot-directory", "~~desktop/");
            SetPropertyString("osd-playing-msg", "${media-title}");
            SetPropertyString("osc", "yes");
            if (App.ShowLogo)
                mpv_set_option_string(Handle, GetUtf8Bytes("script-opts-append"), GetUtf8Bytes("osc-idlescreen=no"));
            SetPropertyString("force-window", "yes");
            SetPropertyString("config-dir", ConfigFolder);
            SetPropertyString("config", "yes");

            ProcessCommandLine(true);

            Environment.SetEnvironmentVariable("MPVNET_VERSION", Application.ProductVersion);

            mpv_error err = mpv_initialize(Handle);

            if (err < 0)
                throw new Exception("mpv_initialize error" + BR2 + GetError(err) + BR);

            // Capture user intent from mpv defaults + mpv.conf before per-file remote options suppress watch_later.
            App.SavePositionOnQuit = GetPropertyBool("save-position-on-quit");

            if (App.ShowLogo)
            {
                CommandV("change-list", "script-opts", "append", "osc-idlescreen=no");
                CommandV("script-message-to", "osc", "osc-idlescreen", "no", "no_osd");
            }

            MainEventLoopExited.Reset();
            App.RunTask(() => MainEventLoop());

            string idle = GetPropertyString("idle");
            App.Exit = idle == "no" || idle == "once";

            NamedHandle = mpv_create_client(Handle, "mpvnet");

            if (NamedHandle == IntPtr.Zero)
                throw new Exception("mpv_create_client error");

            mpv_request_log_messages(NamedHandle, "terminal-default");

            App.RunTask(() => EventLoop());

            // otherwise shutdown is raised before media files are loaded,
            // this means Lua scripts that use idle might not work correctly
            SetPropertyString("idle", "yes");

            ObservePropertyDouble("window-scale", value => WindowScaleMpv?.Invoke(value));
          
            ObservePropertyString("path", value => Path = value);

            ObservePropertyBool("pause", value => {
                Paused = value;
                Pause?.Invoke();
            });

            ObservePropertyInt("video-rotate", value => {
                VideoRotate = value;
                UpdateVideoSize("dwidth", "dheight");
            });

            ObserveProperty("osd-dimensions", () => {
                if (PlaylistPos == -1 && Core.Shown &&
                    MainForm.Instance != null && !MainForm.Instance.IsClosing)
                    ShowLogo();
            });

            ObservePropertyInt("playlist-pos", value => {
                PlaylistPos = value;
                InvokeEvent(PlaylistPosChanged, PlaylistPosChangedAsync, value);

                if (MainForm.Instance != null && MainForm.Instance.IsClosing)
                    return;

                if (value == -1 && Core.Shown)
                    ShowLogo();
                
                if (value != -1)
                    HideLogo();

                if (FileEnded && value == -1)
                {
                    if (GetPropertyString("keep-open") == "no" && App.Exit)
                        Core.CommandV("quit");
                }
            });

            if (!GetPropertyBool("osd-scale-by-window"))
                App.StartThreshold = 0;

            Initialized?.Invoke();
            InvokeAsync(InitializedAsync);
        }

        public void Destroy()
        {
            MainEventLoopExited.Wait(2000);

            IntPtr named = NamedHandle;
            NamedHandle = IntPtr.Zero;
            if (named != IntPtr.Zero)
                mpv_destroy(named);

            IntPtr main = Handle;
            Handle = IntPtr.Zero;
            if (main != IntPtr.Zero)
                mpv_destroy(main);
        }

        public void ProcessProperty(string name, string value)
        {
            switch (name)
            {
                case "autofit":
                    {
                        if (int.TryParse(value.Trim('%'), out int result))
                            Autofit = result / 100f;
                    }
                    break;
                case "autofit-smaller":
                    {
                        if (int.TryParse(value.Trim('%'), out int result))
                            AutofitSmaller = result / 100f;
                    }
                    break;
                case "autofit-larger":
                    {
                        if (int.TryParse(value.Trim('%'), out int result))
                            AutofitLarger = result / 100f;
                    }
                    break;
                case "border": Border = value == "yes"; break;
                case "fs":
                case "fullscreen": Fullscreen = value == "yes"; break;
                case "gpu-api": GPUAPI = value; break;
                case "keepaspect-window": KeepaspectWindow = value == "yes"; break;
                case "save-position-on-quit":
                    App.SavePositionOnQuit = string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                    break;
                case "screen":
                    {
                        if (int.TryParse(value, out int screen))
                            Screen = screen;
                    }
                    break;
                case "snap-window": SnapWindow = value == "yes"; break;
                case "taskbar-progress": TaskbarProgress = value == "yes"; break;
                case "vo": VO = value; break;
                case "window-maximized": WindowMaximized = value == "yes"; break;
                case "window-minimized": WindowMinimized = value == "yes"; break;
            }

            if (AutofitLarger > 1)
                AutofitLarger = 1;
        }

        string _InputConfContent;

        public string InputConfContent {
            get {
                if (_InputConfContent == null)
                    _InputConfContent = File.Exists(Core.InputConfPath) ? File.ReadAllText(Core.InputConfPath) : "";
                return _InputConfContent;
            }
        }

        string _ConfigFolder;

        public string ConfigFolder {
            get {
                if (_ConfigFolder == null)
                {
                    _ConfigFolder = Folder.Startup + "portable_config";

                    if (!Directory.Exists(_ConfigFolder))
                        _ConfigFolder = Folder.AppData + "mpv.net";

                    if (!Directory.Exists(_ConfigFolder))
                        Directory.CreateDirectory(_ConfigFolder);

                    _ConfigFolder = _ConfigFolder.AddSep();

                    string inputConfPath = _ConfigFolder + "input.conf";
                    if (!File.Exists(inputConfPath))
                    {
                        File.WriteAllText(inputConfPath, Properties.Resources.input_conf);

                        if (!File.Exists(_ConfigFolder + "mpv.conf"))
                            File.WriteAllText(_ConfigFolder + "mpv.conf", Properties.Resources.mpv_conf);

                        string scriptOptsPath = _ConfigFolder + "script-opts" + System.IO.Path.DirectorySeparatorChar;

                        if (!Directory.Exists(scriptOptsPath))
                        {
                            Directory.CreateDirectory(scriptOptsPath);
                            File.WriteAllText(scriptOptsPath + "console.conf", BR + "scale=1.5" + BR);
                            string content = BR + "deadzonesize=1.0" + BR + "idlescreen=no" + BR;
                            File.WriteAllText(scriptOptsPath + "osc.conf", content);
                        }
                    }
                    else
                    {
                        EnsureEscExitsFullscreen(inputConfPath);
                        EnsureRemoteBrowserMenuItem(inputConfPath);
                    }
                }

                return _ConfigFolder;
            }
        }

        public static void EnsureEscExitsFullscreen(string inputConfPath)
        {
            if (string.IsNullOrEmpty(inputConfPath) || !File.Exists(inputConfPath))
                return;

            try
            {
                string[] lines = File.ReadAllLines(inputConfPath);
                var updated = new List<string>(lines.Length + 1);
                bool changed = false;

                foreach (string line in lines)
                {
                    string trimmed = line.Trim();
                    if (!trimmed.StartsWith("#") &&
                        Regex.IsMatch(trimmed, @"^esc[ \t]+quit([ \t]+#.*)?$", RegexOptions.IgnoreCase))
                    {
                        changed = true;
                        updated.Add("ESC         set fullscreen no                   #menu: Exit Fullscreen");
                        int menuIdx = trimmed.IndexOf("#menu:", StringComparison.OrdinalIgnoreCase);
                        if (menuIdx >= 0)
                            updated.Add("_           quit                                " + trimmed.Substring(menuIdx));
                        continue;
                    }

                    updated.Add(line);
                }

                if (changed)
                    File.WriteAllText(inputConfPath, string.Join(BR, updated) + BR);
            }
            catch { }
        }

        public static void EnsureRemoteBrowserMenuItem(string inputConfPath)
        {
            if (string.IsNullOrEmpty(inputConfPath) || !File.Exists(inputConfPath))
                return;

            try
            {
                string content = File.ReadAllText(inputConfPath);
                if (content.IndexOf("show-remote-browser", StringComparison.OrdinalIgnoreCase) >= 0)
                    return;

                string[] lines = File.ReadAllLines(inputConfPath);
                var updated = new List<string>(lines.Length + 1);
                bool inserted = false;
                const string remoteLine = "Ctrl+o      script-message-to mpvnet show-remote-browser #menu: Open > Remote Media Browser...";

                foreach (string line in lines)
                {
                    updated.Add(line);
                    if (!inserted && line.IndexOf("script-message-to mpvnet open-files", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        line.IndexOf("append", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        updated.Add(remoteLine);
                        inserted = true;
                    }
                }

                if (!inserted)
                    updated.Insert(0, remoteLine);

                File.WriteAllText(inputConfPath, string.Join(BR, updated) + BR);
            }
            catch { }
        }

        Dictionary<string, string> _Conf;

        public Dictionary<string, string> Conf {
            get {
                if (_Conf == null)
                {
                    _Conf = new Dictionary<string, string>();

                    if (File.Exists(ConfPath))
                        foreach (var i in File.ReadAllLines(ConfPath))
                            if (i.Contains("=") && !i.TrimStart().StartsWith("#"))
                            {
                                string key = i.Substring(0, i.IndexOf("=")).Trim();
                                string value = i.Substring(i.IndexOf("=") + 1).Trim();

                                if (key.StartsWith("-"))
                                    key = key.TrimStart('-');

                                if (value.Contains("#") && !value.StartsWith("#") &&
                                    !value.StartsWith("'#") && !value.StartsWith("\"#"))

                                    value = value.Substring(0, value.IndexOf("#")).Trim();

                                _Conf[key] = value;
                            }

                    foreach (var i in _Conf)
                        ProcessProperty(i.Key, i.Value);
                }

                return _Conf;
            }
        }

        public void LoadScripts()
        {
            if (Directory.Exists(ConfigFolder + "scripts-ps"))
                foreach (string file in Directory.GetFiles(ConfigFolder + "scripts-ps", "*.ps1"))
                    App.RunTask(() => InvokePowerShellScript(file));
        }

        public void InvokePowerShellScript(string file)
        {
            PowerShell ps = new PowerShell();
            ps.Variables.Add(new KeyValuePair<string, object>("core", Core));
            ps.Variables.Add(new KeyValuePair<string, object>("window", MainForm.Instance));
            ps.Scripts.Add("Using namespace mpvnet; [Reflection.Assembly]::LoadWithPartialName('mpvnet')" + BR);

            string eventCode = @"
                $eventJob = Register-ObjectEvent -InputObject $mp -EventName Event -Action {
                    foreach ($pair in $mp.EventHandlers)
                    {
                        if ($pair.Key -eq $args[0])
                        {
                            if ($args.Length -gt 1)
                            {
                                $args2 = $args[1]
                            }

                            Invoke-Command -ScriptBlock $pair.Value -ArgumentList $args2
                        }
                    }
                }

                $mp.RedirectStreams($eventJob)
            ";

            string propertyChangedCode = @"
                $propertyChangedJob = Register-ObjectEvent -InputObject $mp -EventName PropertyChanged -Action {
                    foreach ($pair in $mp.PropChangedHandlers)
                    {
                        if ($pair.Key -eq $args[0])
                        {
                            if ($args.Length -gt 1)
                            {
                                $args2 = $args[1]
                            }

                            Invoke-Command -ScriptBlock $pair.Value -ArgumentList $args2
                        }
                    }
                }

                $mp.RedirectStreams($propertyChangedJob)
            ";

            ps.Scripts.Add(eventCode);
            ps.Scripts.Add(propertyChangedCode);
            ps.Scripts.Add(File.ReadAllText(file));
            ps.Module = System.IO.Path.GetFileName(file);
            ps.Print = true;

            lock (PowerShell.References)
                PowerShell.References.Add(ps);

            ps.Invoke();
        }

        void UpdateVideoSize(string w, string h)
        {
            Size size = new Size(GetPropertyInt(w), GetPropertyInt(h));

            if (size.Width == 0 || size.Height == 0)
                return;

            if (VideoRotate == 90 || VideoRotate == 270)
                size = new Size(size.Height, size.Width);

            if (VideoSize != size)
            {
                VideoSize = size;
                InvokeEvent(VideoSizeChanged, VideoSizeChangedAsync, size);
                VideoSizeAutoResetEvent.Set();
            }
        }

        public void Command(string command)
        {
            if (Handle == IntPtr.Zero || string.IsNullOrEmpty(command))
                return;

            mpv_error err = mpv_command_string(Handle, command);
            if (err < 0)
                HandleError(err, "error executing command: " + command);
        }

        public void CommandV(params string[] args)
        {
            if (Handle == IntPtr.Zero || args == null || args.Length == 0)
                return;

            int count = args.Length + 1;
            IntPtr[] pointers = new IntPtr[count];
            IntPtr rootPtr = IntPtr.Zero;
            mpv_error err;

            try
            {
                rootPtr = Marshal.AllocHGlobal(IntPtr.Size * count);

                for (int index = 0; index < args.Length; index++)
                {
                    var bytes = GetUtf8Bytes(args[index]);
                    IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
                    Marshal.Copy(bytes, 0, ptr, bytes.Length);
                    pointers[index] = ptr;
                }

                Marshal.Copy(pointers, 0, rootPtr, count);
                err = mpv_command(Handle, rootPtr);
            }
            finally
            {
                for (int index = 0; index < args.Length; index++)
                    if (pointers[index] != IntPtr.Zero)
                        Marshal.FreeHGlobal(pointers[index]);

                if (rootPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(rootPtr);
            }

            if (err < 0)
                HandleError(err, "error executing command: " + string.Join("\n", args));
        }

        public string Expand(string value)
        {
            if (value == null)
                return "";

            if (!value.Contains("${") || Handle == IntPtr.Zero)
                return value;

            string[] args = { "expand-text", value };
            int count = args.Length + 1;
            IntPtr[] pointers = new IntPtr[count];
            IntPtr rootPtr = IntPtr.Zero;
            IntPtr resultNodePtr = IntPtr.Zero;

            try
            {
                rootPtr = Marshal.AllocHGlobal(IntPtr.Size * count);

                for (int index = 0; index < args.Length; index++)
                {
                    var bytes = GetUtf8Bytes(args[index]);
                    IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
                    Marshal.Copy(bytes, 0, ptr, bytes.Length);
                    pointers[index] = ptr;
                }

                Marshal.Copy(pointers, 0, rootPtr, count);
                resultNodePtr = Marshal.AllocHGlobal(Marshal.SizeOf<mpv_node>());
                mpv_error err = mpv_command_ret(Handle, rootPtr, resultNodePtr);

                if (err < 0)
                {
                    HandleError(err, "error executing command: " + string.Join("\n", args));
                    return "property expansion error";
                }

                mpv_node resultNode = Marshal.PtrToStructure<mpv_node>(resultNodePtr);
                string ret = resultNode.format == mpv_format.MPV_FORMAT_STRING
                    ? ConvertFromUtf8(resultNode.str)
                    : "";
                mpv_free_node_contents(resultNodePtr);
                return ret;
            }
            finally
            {
                for (int index = 0; index < args.Length; index++)
                    if (pointers[index] != IntPtr.Zero)
                        Marshal.FreeHGlobal(pointers[index]);

                if (rootPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(rootPtr);

                if (resultNodePtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(resultNodePtr);
            }
        }

        public bool GetPropertyBool(string name)
        {
            if (Handle == IntPtr.Zero)
                return false;

            mpv_error err = mpv_get_property(Handle, GetUtf8Bytes(name),
                mpv_format.MPV_FORMAT_FLAG, out int value);
            if (err < 0)
            {
                HandleError(err, "error getting property: " + name);
                return false;
            }
            return value != 0;
        }

        public void SetPropertyBool(string name, bool value)
        {
            if (Handle == IntPtr.Zero)
                return;

            int val = value ? 1 : 0;
            mpv_error err = mpv_set_property(Handle, GetUtf8Bytes(name), mpv_format.MPV_FORMAT_FLAG, ref val);
            if (err < 0)
                HandleError(err, $"error setting property: {name} = {value}");
        }

        public int GetPropertyInt(string name)
        {
            if (Handle == IntPtr.Zero)
                return 0;

            mpv_error err = mpv_get_property(Handle, GetUtf8Bytes(name),
                mpv_format.MPV_FORMAT_INT64, out long value);
            if (err < 0)
            {
                if (App.DebugMode)
                    HandleError(err, "error getting property: " + name);
                return 0;
            }
            return unchecked((int)value);
        }

        public void SetPropertyInt(string name, int value)
        {
            if (Handle == IntPtr.Zero)
                return;

            long val = value;
            mpv_error err = mpv_set_property(Handle, GetUtf8Bytes(name), mpv_format.MPV_FORMAT_INT64, ref val);
            if (err < 0)
                HandleError(err, $"error setting property: {name} = {value}");
        }

        public void SetPropertyLong(string name, long value)
        {
            if (Handle == IntPtr.Zero)
                return;

            mpv_error err = mpv_set_property(Handle, GetUtf8Bytes(name), mpv_format.MPV_FORMAT_INT64, ref value);
            if (err < 0)
                HandleError(err, $"error setting property: {name} = {value}");
        }

        public long GetPropertyLong(string name)
        {
            if (Handle == IntPtr.Zero)
                return 0;

            mpv_error err = mpv_get_property(Handle, GetUtf8Bytes(name),
                mpv_format.MPV_FORMAT_INT64, out long value);
            if (err < 0)
            {
                HandleError(err, "error getting property: " + name);
                return 0;
            }
            return value;
        }

        public double GetPropertyDouble(string name, bool handleError = true)
        {
            if (Handle == IntPtr.Zero)
                return 0;

            mpv_error err = mpv_get_property(Handle, GetUtf8Bytes(name),
                mpv_format.MPV_FORMAT_DOUBLE, out double value);
            if (err < 0)
            {
                if (handleError && App.DebugMode)
                    HandleError(err, "error getting property: " + name);
                return 0;
            }
            return value;
        }

        public void SetPropertyDouble(string name, double value)
        {
            if (Handle == IntPtr.Zero)
                return;

            double val = value;
            mpv_error err = mpv_set_property(Handle, GetUtf8Bytes(name), mpv_format.MPV_FORMAT_DOUBLE, ref val);
            if (err < 0)
                HandleError(err, $"error setting property: {name} = {value}");
        }

        public string GetPropertyString(string name)
        {
            if (Handle == IntPtr.Zero)
                return "";

            mpv_error err = mpv_get_property(Handle, GetUtf8Bytes(name),
                mpv_format.MPV_FORMAT_STRING, out IntPtr lpBuffer);

            if (err == 0)
            {
                string ret = ConvertFromUtf8(lpBuffer);
                mpv_free(lpBuffer);
                return ret;
            }

            if (err < 0 && App.DebugMode)
                HandleError(err, "error getting property: " + name);

            return "";
        }

        public void SetPropertyString(string name, string value)
        {
            if (Handle == IntPtr.Zero)
                return;

            mpv_error err = mpv_set_property_string(Handle, GetUtf8Bytes(name), GetUtf8Bytes(value));
            if (err < 0)
                HandleError(err, $"error setting property: {name} = {value}");
        }

        public string GetPropertyOsdString(string name)
        {
            if (Handle == IntPtr.Zero)
                return "";

            mpv_error err = mpv_get_property(Handle, GetUtf8Bytes(name),
                mpv_format.MPV_FORMAT_OSD_STRING, out IntPtr lpBuffer);

            if (err == 0)
            {
                string ret = ConvertFromUtf8(lpBuffer);
                mpv_free(lpBuffer);
                return ret;
            }

            if (err < 0)
                HandleError(err, "error getting property: " + name);

            return "";
        }

        public void ObservePropertyInt(string name, Action<int> action)
        {
            lock (IntPropChangeActions)
            {
                if (!IntPropChangeActions.ContainsKey(name))
                {
                    mpv_error err = mpv_observe_property(NamedHandle, 0, name, mpv_format.MPV_FORMAT_INT64);

                    if (err < 0)
                        HandleError(err, "error observing property: " + name);
                    else
                        IntPropChangeActions[name] = new List<Action<int>>();
                }

                if (IntPropChangeActions.ContainsKey(name))
                    IntPropChangeActions[name].Add(action);
            }
        }

        public void ObservePropertyDouble(string name, Action<double> action)
        {
            lock (DoublePropChangeActions)
            {
                if (!DoublePropChangeActions.ContainsKey(name))
                {
                    mpv_error err = mpv_observe_property(NamedHandle, 0, name, mpv_format.MPV_FORMAT_DOUBLE);

                    if (err < 0)
                        HandleError(err, "error observing property: " + name);
                    else
                        DoublePropChangeActions[name] = new List<Action<double>>();
                }

                if (DoublePropChangeActions.ContainsKey(name))
                    DoublePropChangeActions[name].Add(action);
            }
        }

        public void ObservePropertyBool(string name, Action<bool> action)
        {
            lock (BoolPropChangeActions)
            {
                if (!BoolPropChangeActions.ContainsKey(name))
                {
                    mpv_error err = mpv_observe_property(NamedHandle, 0, name, mpv_format.MPV_FORMAT_FLAG);

                    if (err < 0)
                        HandleError(err, "error observing property: " + name);
                    else
                        BoolPropChangeActions[name] = new List<Action<bool>>();
                }

                if (BoolPropChangeActions.ContainsKey(name))
                    BoolPropChangeActions[name].Add(action);
            }
        }

        public void ObservePropertyString(string name, Action<string> action)
        {
            lock (StringPropChangeActions)
            {
                if (!StringPropChangeActions.ContainsKey(name))
                {
                    mpv_error err = mpv_observe_property(NamedHandle, 0, name, mpv_format.MPV_FORMAT_STRING);

                    if (err < 0)
                        HandleError(err, "error observing property: " + name);
                    else
                        StringPropChangeActions[name] = new List<Action<string>>();
                }

                if (StringPropChangeActions.ContainsKey(name))
                    StringPropChangeActions[name].Add(action);
            }
        }

        public void ObserveProperty(string name, Action action)
        {
            lock (PropChangeActions)
            {
                if (!PropChangeActions.ContainsKey(name))
                {
                    mpv_error err = mpv_observe_property(NamedHandle, 0, name, mpv_format.MPV_FORMAT_NONE);

                    if (err < 0)
                        HandleError(err, "error observing property: " + name);
                    else
                        PropChangeActions[name] = new List<Action>();
                }

                if (PropChangeActions.ContainsKey(name))
                    PropChangeActions[name].Add(action);
            }
        }

        public void HandleError(mpv_error err, string msg)
        {
            Terminal.WriteError(msg);
            Terminal.WriteError(GetError(err));
        }

        public void ShowLogo()
        {
            if (!App.ShowLogo || MainForm.Instance == null || MainForm.Instance.IsClosing ||
                MainForm.Instance.IsDisposed || !Core.Shown || Core.Handle == IntPtr.Zero)
                return;

            lock (LogoLock)
            {
                if (!App.ShowLogo || PlaylistPos != -1 || Core.Handle == IntPtr.Zero ||
                    MainForm.Instance == null || MainForm.Instance.IsClosing || MainForm.Instance.IsDisposed)
                    return;

                int w = GetPropertyInt("osd-width");
                int h = GetPropertyInt("osd-height");

                if (w < 16 || h < 16)
                {
                    try
                    {
                        Rectangle cr = MainForm.Instance.ClientRectangle;
                        w = cr.Width;
                        h = cr.Height;
                    }
                    catch { return; }
                }

                if (w < 16 || h < 16)
                    return;

                bool showSanta = DateTime.Now.Month == 12 && App.ShowSantaLogo;
                int minSide = Math.Min(w, h);
                int len = Convert.ToInt32(minSide / (showSanta ? 4.2 : 4.8));
                len = Math.Max(16, Math.Min(len, minSide - 8));

                using (Bitmap bmp = new Bitmap(len, len, PixelFormat.Format32bppPArgb))
                using (Graphics gx = Graphics.FromImage(bmp))
                using (Bitmap bmp2 = showSanta ? Properties.Resources.mpvnet_santa : Properties.Resources.mpvnet)
                {
                    gx.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    gx.Clear(Color.Transparent);
                    Rectangle rect = new Rectangle(0, 0, len, len);
                    gx.DrawImage(bmp2, rect);
                    BitmapData bd = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        int x = (w - len) / 2;
                        int y = (h - len) / 2;
                        CommandV("overlay-add", "0", $"{x}", $"{y}", "&" + bd.Scan0.ToInt64().ToString(), "0", "bgra", bd.Width.ToString(), bd.Height.ToString(), bd.Stride.ToString());
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }
                }
            }
        }

        void HideLogo()
        {
            lock (LogoLock)
                Command("overlay-remove 0");
        }

        // Auto-prefer only once per path per process (manual choice wins until quit saves watch-later).
        readonly HashSet<string> AutoSubPreferTried =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // mpv.conf 字幕语言优先级（slang）：按列表顺序依次匹配 lang/title。
        void PreferSubtitleBySlang()
        {
            try
            {
                string path = GetPropertyString("path");
                if (string.IsNullOrEmpty(path))
                    return;

                lock (AutoSubPreferLock)
                {
                    if (!AutoSubPreferTried.Add(path))
                        return;
                }

                if (SubtitleTrackUi.WatchLaterHasSid(ConfigFolder, path) ||
                    mpvnet.Remote.RemotePlaybackService.HasSavedSubtitleChoice(path))
                    return;

                string raw;
                if (!Conf.TryGetValue("slang", out raw) || string.IsNullOrWhiteSpace(raw))
                    return;

                string[] prefs = SubtitleTrackUi.ParsePreferenceList(raw);
                if (prefs.Length == 0)
                    return;

                int count = GetPropertyInt("track-list/count");
                var subs = new List<Tuple<int, string, string>>();
                for (int i = 0; i < count; i++)
                {
                    if (GetPropertyString($"track-list/{i}/type") != "sub")
                        continue;

                    int id = GetPropertyInt($"track-list/{i}/id");
                    string lang = GetPropertyString($"track-list/{i}/lang") ?? "";
                    string title = GetPropertyString($"track-list/{i}/title") ?? "";
                    subs.Add(Tuple.Create(id, lang, title));
                }

                int bestId = SubtitleTrackUi.FindSidByPreferenceOrder(prefs, subs);
                if (bestId > 0)
                    SetPropertyInt("sid", bestId);
            }
            catch { }
        }

        public bool IsImage => ImageTypes.Contains(Path.Ext());
        
        public bool IsAudio => AudioTypes.Contains(Path.Ext());

        string GetLanguage(string id) => SubtitleTrackUi.LocalizeLanguageLabel(id);

        string GetNativeLanguage(string name) => SubtitleTrackUi.LocalizeLanguageLabel(name);

        string LocalizeLanguageLabel(string raw) => SubtitleTrackUi.LocalizeLanguageLabel(raw);

        public static string GetShortcutTarget(string path)
        {
            object shell = null;
            object shortcut = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null)
                    return path;

                shell = Activator.CreateInstance(t);
                dynamic sh = shell;
                shortcut = sh.CreateShortcut(path);
                dynamic sc = shortcut;
                string target = sc.TargetPath as string;
                return string.IsNullOrEmpty(target) ? path : target;
            }
            catch
            {
                return path;
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut))
                    Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell))
                    Marshal.FinalReleaseComObject(shell);
            }
        }

        public void RaiseScaleWindow(float value) => ScaleWindow?.Invoke(value);

        public void RaiseMoveWindow(string value) => MoveWindow?.Invoke(value);
        
        public void RaiseWindowScaleNET(float value) => WindowScaleNET?.Invoke(value);
        
        public void RaiseShowMenu() => ShowMenu?.Invoke();

        public static bool IsUrlOrPipePath(string path)
        {
            if (string.IsNullOrEmpty(path) || path == "-")
                return true;

            return path.Contains("://") ||
                   path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                   path.Contains(@"\\.\pipe\");
        }

        // ponytail: MediaInfo/File.Exists on WebDAV/mapped drives can stall for minutes.
        // Never hold MediaTracksLock during that I/O — UpdateMenu runs on the UI thread and
        // waits on the same lock, which freezes the context menu and Close.
        public static bool IsRemotePath(string path)
        {
            if (IsUrlOrPipePath(path))
                return true;

            if (path.StartsWith(@"\\"))
                return true;

            try
            {
                string root = System.IO.Path.GetPathRoot(path);

                if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
                    return false;

                // GetDriveType uses the local mount table; does not contact the server.
                DriveType type = new DriveInfo(root).DriveType;
                return type == DriveType.Network || type == DriveType.NoRootDirectory;
            }
            catch
            {
                return true;
            }
        }

        readonly object ProfileNamesLock = new object();
        private string[] _ProfileNames;

        public string[] ProfileNames
        {
            get
            {
                string[] cached = _ProfileNames;
                if (cached != null)
                    return cached;

                lock (ProfileNamesLock)
                {
                    if (_ProfileNames == null)
                    {
                        string[] ignore = { "builtin-pseudo-gui", "encoding", "libmpv", "pseudo-gui", "default" };
                        string profileList = Core.GetPropertyString("profile-list");
                        var json = string.IsNullOrWhiteSpace(profileList)
                            ? null
                            : profileList.FromJson<List<Dictionary<string, object>>>();

                        if (json == null)
                            return new string[0];

                        _ProfileNames = json
                            .Where(i => i != null && i.ContainsKey("name") && i["name"] != null)
                            .Select(i => i["name"].ToString())
                            .Where(i => !ignore.Contains(i))
                            .ToArray();
                    }

                    return _ProfileNames;
                }
            }
        }
    }
}
