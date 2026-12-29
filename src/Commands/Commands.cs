
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;

using WinForms = System.Windows.Forms;

using static mpvnet.Global;

namespace mpvnet
{
    public partial class Commands
    {
        public static void Execute(string id, string[] args)
        {
            args = args ?? new string[0];

            switch (id)
            {
                case "add-speed": if (args.Length > 0) AddSpeed(args[0]); break;
                case "show-speed": ShowSpeedOsd(); break;
                case "cycle-audio": CycleAudio(); break;
                case "cycle-subtitles": CycleSubtitles(); break;
                case "load-audio": LoadAudio(); break;
                case "load-sub": LoadSubtitle(); break;
                case "move-window": if (args.Length > 0) MoveWindow(args[0]); break;
                case "open-clipboard": OpenFromClipboard(); break;
                case "open-conf-folder": ProcessHelp.ShellExecute(Core.ConfigFolder); break;
                case "open-files": OpenFiles(args); break;
                case "open-optical-media": Open_DVD_Or_BD_Folder(); break;
                case "play-pause": PlayPause(); break;
                case "playlist-add":
                    if (args.Length > 0 && int.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
                        PlaylistAdd(delta);
                    break;
                case "playlist-first": PlaylistFirst(); break;
                case "playlist-last": PlaylistLast(); break;
                case "playlist-random": PlaylistRandom(); break;
                case "quick-bookmark": QuickBookmark(); break;
                case "quit-watch-later": QuitWatchLater(); break;
                case "reg-file-assoc": if (args.Length > 0) RegisterFileAssociations(args[0]); break;
                case "scale-window":
                    if (args.Length > 0 && float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float factor))
                        ScaleWindow(factor);
                    break;
                case "select-profile": SelectProfile(); break;
                case "shell-execute": if (args.Length > 0) ProcessHelp.ShellExecute(args[0]); break;
                case "show-about": ShowDialog(typeof(AboutWindow)); break;
                case "show-audio-devices": App.ShowInfo(Core.GetPropertyOsdString("audio-device-list")); break;
                case "show-audio-tracks": ShowAudioTracks(); break;
                case "show-chapters": ShowChapters(); break;
                case "show-command-palette": ShowCommandPalette(); break;
                case "show-commands": ShowCommands(); break;
                case "show-conf-editor": ShowDialog(typeof(ConfWindow)); break;
                case "show-decoders": ShowStrings(mpvHelp.GetDecoders().Split("\r\n".ToCharArray(), StringSplitOptions.RemoveEmptyEntries)); break;
                case "show-demuxers": ShowStrings(mpvHelp.GetDemuxers().Split("\r\n".ToCharArray(), StringSplitOptions.RemoveEmptyEntries)); break;
                case "show-in-explorer": ShowInExplorer(); break;
                case "show-info": ShowInfo(); break;
                case "show-input-editor": ShowDialog(typeof(InputWindow)); break;
                case "show-keys": ShowStrings(Core.GetPropertyString("input-key-list").Split(',')); break;
                case "show-media-info": ShowMediaInfo(args); break;
                case "show-menu": ShowMenu(); break;
                case "show-playlist": ShowPlaylist(); break;
                case "show-profiles": App.ShowInfo(mpvHelp.GetProfiles()); break;
                case "show-progress": ShowProgress(); break;
                case "show-properties": ShowProperties(); break;
                case "show-protocols": ShowStrings(mpvHelp.GetProtocols().Split("\r\n".ToCharArray(), StringSplitOptions.RemoveEmptyEntries)); break;
                case "show-recent": ShowRecent(); break;
                case "show-remote-browser": RemoteBrowserWindow.ShowOrActivate(); break;
                case "show-setup-dialog": ShowSetupDialog(); break;
                case "show-subtitle-tracks": ShowSubtitleTracks(); break;
                case "show-text":
                    if (args.Length > 0)
                    {
                        int dur = args.Length > 1 && int.TryParse(args[1], out int d) ? d : 0;
                        int fs = args.Length > 2 && int.TryParse(args[2], out int f) ? f : 0;
                        ShowText(args[0], dur, fs);
                    }
                    break;
                case "window-scale":
                    if (args.Length > 0 && float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float scale))
                        WindowScale(scale);
                    break;
            }
        }

        public static void ShowInExplorer()
        {
            string path = Core.GetPropertyString("path");
            if (CorePlayer.IsUrlOrPipePath(path))
                return;

            path = Core.ConvertFilePath(path);
            try
            {
                if (File.Exists(path))
                    ProcessHelp.Execute("explorer.exe", $"/select,\"{path}\"");
                else if (Directory.Exists(path))
                    ProcessHelp.Execute("explorer.exe", $"\"{path}\"");
            }
            catch { }
        }

        public static void ShowTextWithEditor(string name, string text)
        {
            string file = Path.Combine(Path.GetTempPath(), name + ".txt");
            App.AddTempFile(file);
            File.WriteAllText(file, BR + (text ?? "").Trim() + BR);
            ProcessHelp.ShellExecute(file);
        }

        public static void ShowDialog(Type winType) => App.InvokeOnMainThread(() =>
        {
            Window win = Activator.CreateInstance(winType) as Window;
            new WindowInteropHelper(win).Owner = MainForm.Instance.Handle;
            win.ShowDialog();
        });

        public static void OpenFiles(params string[] args)
        {
            bool append = Control.ModifierKeys.HasFlag(Keys.Control);

            foreach (string arg in args)
                if (arg == "append")
                    append = true;

            App.InvokeOnMainThread(new Action(() => {
                using (var d = new OpenFileDialog() { Multiselect = true })
                    if (d.ShowDialog() == DialogResult.OK)
                        Core.LoadFiles(d.FileNames, true, append);
            }));
        }

        public static void Open_DVD_Or_BD_Folder() => App.InvokeOnMainThread(() =>
        {
            var dialog = new FolderBrowser();

            if (dialog.Show())
                Core.LoadDiskFolder(dialog.SelectedPath);
        });

        public static void PlaylistFirst()
        {
            if (Core.PlaylistPos != 0)
                Core.SetPropertyInt("playlist-pos", 0);
        }

        public static void PlaylistLast()
        {
            int count = Core.GetPropertyInt("playlist-count");

            if (Core.PlaylistPos < count - 1)
                Core.SetPropertyInt("playlist-pos", count - 1);
        }

        public static void PlayPause()
        {
            int count = Core.GetPropertyInt("playlist-count");

            if (count > 0)
                Core.Command("cycle pause");
            else
            {
                foreach (string entry in App.GetRecentFilesSnapshot())
                {
                    string path = App.GetTitleAndPath(entry).Path;
                    if (string.IsNullOrEmpty(path))
                        continue;

                    if (mpvnet.Remote.RemoteUri.IsRemoteUri(path))
                    {
                        string remoteUri = path;
                        App.RunTask(() => mpvnet.Remote.RemotePlaybackService.PlayRemoteUri(remoteUri, append: false, isResume: false));
                        break;
                    }

                    if (CorePlayer.IsRemotePath(path) || File.Exists(path))
                    {
                        Core.LoadFiles(new[] { path }, true, false);
                        break;
                    }
                }
            }
        }

        public static void QuitWatchLater()
        {
            if (RemoteBrowserWindow.IsOpen)
            {
                bool allowed = true;
                App.InvokeOnMainThread(() =>
                {
                    if (MainForm.Instance != null)
                        allowed = MainForm.Instance.ConfirmCloseIfRemoteBrowserOpen();
                });

                if (!allowed)
                    return;
            }

            string path = Core.GetPropertyString("path");
            if (!string.IsNullOrEmpty(path) && mpvnet.Remote.RemotePlaybackService.IsManagedRemotePath(path))
            {
                mpvnet.Remote.RemotePlaybackService.FlushActivePlaybackState(forceSave: true);
                Core.CommandV("quit");
                return;
            }

            Core.CommandV("quit-watch-later");
        }

        public static void ShowInfo()
        {
            if (Core.PlaylistPos == -1)
                return;

            string text;
            string path = Core.GetPropertyString("path");

            if (!CorePlayer.IsRemotePath(path) && File.Exists(path))
            {
                if (CorePlayer.AudioTypes.Contains(path.Ext()))
                {
                    text = Core.GetPropertyOsdString("filtered-metadata");
                    Core.CommandV("show-text", text, "5000");
                    return;
                }
                else if (CorePlayer.ImageTypes.Contains(path.Ext()))
                {
                    long fileSize = new FileInfo(path).Length;
                    text = "Width: " + Core.GetPropertyInt("width") + "\n" +
                           "Height: " + Core.GetPropertyInt("height") + "\n" +
                           "Size: " + Convert.ToInt32(fileSize / 1024.0) + " KB\n" +
                           "Type: " + path.Ext().ToUpper();

                    Core.CommandV("show-text", text, "5000");
                    return;
                }
                else
                {
                    Core.Command("script-message-to mpvnet show-media-info osd");
                    return;
                }
            }

            if (path.Contains("://")) path = Core.GetPropertyString("media-title");
            string videoFormat = Core.GetPropertyString("video-format").ToUpper();
            string audioCodec = Core.GetPropertyString("audio-codec-name").ToUpper();
            int width = Core.GetPropertyInt("video-params/w");
            int height = Core.GetPropertyInt("video-params/h");
            TimeSpan len = SafeTimeSpan(Core.GetPropertyDouble("duration", false));
            text = path.FileName() + "\n";
            text += FormatDuration(len) + "\n";
            text += $"{width} x {height}\n";
            text += $"{videoFormat}\n{audioCodec}";
            Core.CommandV("show-text", text, "5000");
        }

        static TimeSpan SafeTimeSpan(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
                return TimeSpan.Zero;
            if (seconds > TimeSpan.MaxValue.TotalSeconds - 1)
                return TimeSpan.Zero;
            return TimeSpan.FromSeconds(seconds);
        }

        static string FormatDuration(TimeSpan ts)
        {
            int totalHours = (int)ts.TotalHours;
            return totalHours > 0
                ? $"{totalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
                : $"{ts.Minutes:00}:{ts.Seconds:00}";
        }

        public static void ShowProgress()
        {
            TimeSpan position = SafeTimeSpan(Core.GetPropertyDouble("time-pos", false));
            TimeSpan duration = SafeTimeSpan(Core.GetPropertyDouble("duration", false));

            string text = FormatDuration(position) + " / " +
                          FormatDuration(duration) + "    " +
                          DateTime.Now.ToString("H:mm dddd d MMMM", CultureInfo.InvariantCulture);

            Core.CommandV("show-text", text, "5000");
        }

        public static void OpenFromClipboard() => App.InvokeOnMainThread(() =>
        {
            if (WinForms.Clipboard.ContainsFileDropList())
            {
                string[] files = WinForms.Clipboard.GetFileDropList().Cast<string>().ToArray();
                Core.LoadFiles(files, false, Control.ModifierKeys.HasFlag(Keys.Control));
            }
            else
            {
                string clipboard = WinForms.Clipboard.GetText();
                List<string> files = new List<string>();

                foreach (string raw in clipboard.Split("\r\n".ToCharArray(), StringSplitOptions.RemoveEmptyEntries))
                {
                    string item = raw.Trim().Trim('"');
                    if (item.Contains("://") || File.Exists(item))
                        files.Add(item);
                }

                if (files.Count == 0)
                {
                    App.ShowError("The clipboard does not contain a valid URL or file.");
                    return;
                }

                Core.LoadFiles(files.ToArray(), false, Control.ModifierKeys.HasFlag(Keys.Control));
            }
        });

        static string GetInitialDirectoryForCurrentMedia()
        {
            string path = Core.GetPropertyString("path");
            if (CorePlayer.IsUrlOrPipePath(path))
                return null;

            path = Core.ConvertFilePath(path);
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir))
                    return null;

                if (CorePlayer.IsRemotePath(path) || Directory.Exists(dir))
                    return dir;
            }
            catch { }

            return null;
        }

        public static void LoadSubtitle() => App.InvokeOnMainThread(() =>
        {
            using (var d = new OpenFileDialog())
            {
                string dir = GetInitialDirectoryForCurrentMedia();
                if (!string.IsNullOrEmpty(dir))
                    d.InitialDirectory = dir;

                d.Multiselect = true;

                if (d.ShowDialog() == DialogResult.OK)
                    foreach (string filename in d.FileNames)
                        Core.CommandV("sub-add", filename);
            }
        });

        public static void LoadAudio() => App.InvokeOnMainThread(() =>
        {
            using (var d = new OpenFileDialog())
            {
                string dir = GetInitialDirectoryForCurrentMedia();
                if (!string.IsNullOrEmpty(dir))
                    d.InitialDirectory = dir;

                d.Multiselect = true;

                if (d.ShowDialog() == DialogResult.OK)
                    foreach (string i in d.FileNames)
                        Core.CommandV("audio-add", i);
            }
        });

        static string StripTrackPrefix(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            return text.Length > 3 && text[1] == ':' && text[2] == ' ' ? text.Substring(3) : text;
        }

        public static void CycleAudio()
        {
            Core.UpdateExternalTracks();

            lock (Core.MediaTracksLock)
            {
                MediaTrack[] tracks = Core.MediaTracks.Where(track => track.Type == "a").ToArray();

                if (tracks.Length < 1)
                {
                    Core.CommandV("show-text", I18n._("No audio tracks"));
                    return;
                }

                int aid = Core.GetPropertyInt("aid");
                int curIdx = Array.FindIndex(tracks, t => t.ID == aid);
                int nextIdx = (curIdx < 0 || tracks.Length > 1) ? (curIdx + 1) % tracks.Length : curIdx;
                MediaTrack selected = tracks[nextIdx];

                if (selected.ID != aid)
                    Core.SetPropertyInt("aid", selected.ID);

                Core.CommandV("show-text", (nextIdx + 1) + "/" + tracks.Length + ": " + StripTrackPrefix(selected.Text), "5000");
            }
        }

        public static void CycleSubtitles()
        {
            Core.UpdateExternalTracks();

            lock (Core.MediaTracksLock)
            {
                MediaTrack[] tracks = Core.MediaTracks.Where(track => track.Type == "s").ToArray();

                if (tracks.Length < 1)
                {
                    Core.CommandV("show-text", I18n._("No subtitles"));
                    return;
                }

                int sid = Core.GetPropertyInt("sid");
                int curIdx = Array.FindIndex(tracks, t => t.ID == sid);

                if (curIdx == tracks.Length - 1)
                {
                    Core.CommandV("set", "sid", "no");
                    Core.CommandV("show-text", I18n._("No subtitles"));
                }
                else
                {
                    int nextIdx = curIdx + 1;
                    MediaTrack selected = tracks[nextIdx];
                    Core.SetPropertyInt("sid", selected.ID);
                    Core.CommandV("show-text", (nextIdx + 1) + "/" + tracks.Length + ": " + StripTrackPrefix(selected.Text), "5000");
                }
            }
        }

        public static void ShowCommands()
        {
            string jsonString = Core.GetPropertyString("command-list");
            var parsed = string.IsNullOrWhiteSpace(jsonString)
                ? null
                : jsonString.FromJson<List<Dictionary<string, object>>>();

            if (parsed == null)
                return;

            var jsonObject = parsed.Where(i => i != null && i.ContainsKey("name")).OrderBy(i => i["name"]);
            StringBuilder sb = new StringBuilder();

            foreach (Dictionary<string, object> dic in jsonObject)
            {
                sb.AppendLine();
                sb.AppendLine(dic["name"].ToString());

                if (dic.TryGetValue("args", out object argsObj) && argsObj is List<object> argList)
                {
                    foreach (Dictionary<string, object> i2 in argList.OfType<Dictionary<string, object>>())
                    {
                        string value = i2["name"].ToString() + " <" + i2["type"].ToString().ToLower() + ">";

                        if (i2.TryGetValue("optional", out object opt) && opt is bool isOpt && isOpt)
                            value = "[" + value + "]";

                        sb.AppendLine("    " + value);
                    }
                }
            }

            ShowTextWithEditor("command-list", sb.ToString());
        }

        public static void ScaleWindow(float factor) => Core.RaiseScaleWindow(factor);

        public static void WindowScale(float value) => Core.RaiseWindowScaleNET(value);

        static readonly object ShowTextFontLock = new object();
        static int ShowTextFontGen;
        static int? SavedOsdFontSize;

        public static void ShowText(string text, int duration = 0, int fontSize = 0)
        {
            if (string.IsNullOrEmpty(text))
                return;

            if (duration <= 0)
                duration = Core.GetPropertyInt("osd-duration");
            if (duration <= 0)
                duration = 2000;

            int gen = 0;
            bool scheduleRestore = false;

            lock (ShowTextFontLock)
            {
                if (fontSize > 0)
                {
                    int current = Core.GetPropertyInt("osd-font-size");
                    if (!SavedOsdFontSize.HasValue)
                    {
                        if (fontSize != current)
                        {
                            SavedOsdFontSize = current;
                            Core.SetPropertyInt("osd-font-size", fontSize);
                            scheduleRestore = true;
                        }
                    }
                    else
                    {
                        if (fontSize != current)
                            Core.SetPropertyInt("osd-font-size", fontSize);
                        scheduleRestore = true;
                    }

                    if (scheduleRestore)
                        gen = ++ShowTextFontGen;
                }
            }

            Core.CommandV("show-text", text, duration.ToString(CultureInfo.InvariantCulture));

            if (scheduleRestore)
            {
                int wait = duration + 300;
                int capturedGen = gen;
                App.RunTask(() =>
                {
                    Task.Delay(wait).Wait();
                    int? restoreTo = null;
                    lock (ShowTextFontLock)
                    {
                        if (capturedGen == ShowTextFontGen && SavedOsdFontSize.HasValue)
                        {
                            restoreTo = SavedOsdFontSize.Value;
                            SavedOsdFontSize = null;
                        }
                    }

                    if (restoreTo.HasValue)
                        try { Core.SetPropertyInt("osd-font-size", restoreTo.Value); } catch { }
                });
            }
        }

        public static void ShowPlaylist() => App.InvokeOnMainThread(() =>
        {
            int count = Core.GetPropertyInt("playlist-count");
            string currentPath = Core.GetPropertyString("path");
            CommandPaletteItem currentItem = null;

            if (count < 1)
                return;

            List<CommandPaletteItem> items = new List<CommandPaletteItem>();

            for (int i = 0; i < count; i++)
            {
                int index = i;
                string file = Core.GetPropertyString($"playlist/{i}/filename");
                string title = Core.GetPropertyString($"playlist/{i}/title");

                CommandPaletteItem item = new CommandPaletteItem()
                {
                    Text = title,
                    Action = () => Core.SetPropertyInt("playlist-pos", index)
                };

                if (string.IsNullOrEmpty(item.Text))
                {
                    if (mpvnet.Remote.LocalStreamProxy.TryResolveSharedDisplayName(file, out string proxyName) &&
                        !string.IsNullOrEmpty(proxyName))
                    {
                        item.Text = proxyName;
                    }
                    else
                    {
                        string name = file.FileName();
                        if (!string.IsNullOrEmpty(name) && file.Contains("://") && name.Contains("%"))
                        {
                            try { name = Uri.UnescapeDataString(name); }
                            catch { }
                        }
                        item.Text = name;
                    }
                }
                if (string.IsNullOrEmpty(item.Text))
                    item.Text = file;

                items.Add(item);

                if (currentPath.ToLowerEx() == file.ToLowerEx())
                    currentItem = item;
            }

            CommandPalette.Instance.SetItems(items);

            if (currentItem != null)
            {
                CommandPalette.Instance.MainListView.SelectedItem = currentItem;
                CommandPalette.Instance.MainListView.ScrollIntoView(
                    CommandPalette.Instance.MainListView.SelectedItem);
            }

            MainForm.Instance.ShowCommandPalette();
        });

        public static void ShowProperties() => App.InvokeOnMainThread(() =>
        {
            var props = Core.GetPropertyString("property-list").Split(',').OrderBy(prop => prop);
            List<CommandPaletteItem> items = new List<CommandPaletteItem>();

            foreach (string i in props)
            {
                string prop = i;

                CommandPaletteItem item = new CommandPaletteItem()
                {
                    Text = prop,
                    Action = () =>
                    {
                        string propValue = Core.GetPropertyString(prop);

                        if (propValue.ContainsEx("${"))
                            propValue += BR2 + Core.Expand(propValue);

                        App.ShowInfo(prop + "\n\n" + propValue);
                    }
                };

                items.Add(item);
            }

            CommandPalette.Instance.SetItems(items);
            MainForm.Instance.ShowCommandPalette();
        });

        public static void ShowRecent() => App.InvokeOnMainThread(() =>
        {
            List<CommandPaletteItem> items = new List<CommandPaletteItem>();

            foreach (string path in App.GetRecentFilesSnapshot())
            {
                var file = App.GetTitleAndPath(path);

                CommandPaletteItem item = new CommandPaletteItem()
                {
                    Text = file.Title.ShortPath(60),
                    Action = () => Core.LoadFiles(new[] { file.Path }, true, Control.ModifierKeys.HasFlag(Keys.Control))
                };

                items.Add(item);
            }

            CommandPalette.Instance.SetItems(items);
            MainForm.Instance.ShowCommandPalette();
            CommandPalette.Instance.SelectFirst();
        });

        public static void RegisterFileAssociations(string perceivedType)
        {
            string[] extensions = { };

            switch (perceivedType)
            {
                case "video": extensions = CorePlayer.VideoTypes; break;
                case "audio": extensions = CorePlayer.AudioTypes; break;
                case "image": extensions = CorePlayer.ImageTypes; break;
            }

            try
            {
                using (Process proc = new Process())
                {
                    proc.StartInfo.FileName = WinForms.Application.ExecutablePath;
                    proc.StartInfo.Arguments = "--register-file-associations " +
                        perceivedType + " " + string.Join(" ", extensions);
                    proc.StartInfo.Verb = "runas";
                    proc.StartInfo.UseShellExecute = true;
                    proc.Start();
                    proc.WaitForExit();

                    if (proc.ExitCode == 0)
                        App.ShowInfo("File associations were successfully " +
                            (perceivedType == "unreg" ? "removed" : "created") +
                            ".\n\nFile Explorer icons will refresh after process restart.");
                    else
                        App.ShowError("Error creating file associations.");
                }
            } catch { }
        }

        public static void ShowStrings(string[] strings) => App.InvokeOnMainThread(() =>
        {
            List<CommandPaletteItem> items = new List<CommandPaletteItem>();

            foreach (string i in strings)
            {
                string str = i;

                CommandPaletteItem item = new CommandPaletteItem()
                {
                    Text = str,
                    Action = () => Msg.ShowInfo(str)
                };

                items.Add(item);
            }

            CommandPalette.Instance.SetItems(items);
            MainForm.Instance.ShowCommandPalette();
            CommandPalette.Instance.SelectFirst();
        });

        public static void ShowSetupDialog() => App.InvokeOnMainThread(() =>
        {
            (string Name, string Value)[] pairs = {
                ("Register video file associations", "script-message-to mpvnet reg-file-assoc video"),
                ("Register audio file associations", "script-message-to mpvnet reg-file-assoc audio"),
                ("Register image file associations", "script-message-to mpvnet reg-file-assoc image"),
                ("Unregister file associations",     "script-message-to mpvnet reg-file-assoc unreg") };

            var list = pairs.Select(i => new CommandPaletteItem(i.Name, () => Core.Command(i.Value)));
            CommandPalette.Instance.SetItems(list);
            MainForm.Instance.ShowCommandPalette();
            CommandPalette.Instance.SelectFirst();
        });

        public static void SelectProfile() => App.InvokeOnMainThread(() =>
        {
            var items = Core.ProfileNames.Where(i => !i.StartsWith("extension."))
                                         .Select(i => new CommandPaletteItem(i, () => {
                                             Core.CommandV("show-text", i);
                                             Core.CommandV("apply-profile", i);
                                         }));

            CommandPalette.Instance.SetItems(items);
            MainForm.Instance.ShowCommandPalette();
            CommandPalette.Instance.SelectFirst();
        });

        public static void ShowChapters() => App.InvokeOnMainThread(() =>
        {
            var items = Core.GetChapters().Select(i => new CommandPaletteItem(i.Title, i.TimeDisplay, () =>
                Core.CommandV("seek", i.Time.ToString(CultureInfo.InvariantCulture), "absolute")));

            CommandPalette.Instance.SetItems(items);
            MainForm.Instance.ShowCommandPalette();
            CommandPalette.Instance.SelectFirst();
        });

        public static void ShowMenu() => Core.RaiseShowMenu();

        public static void PlaylistAdd(int value)
        {
            int pos = Core.PlaylistPos;
            int count = Core.GetPropertyInt("playlist-count");

            if (count < 2)
                return;

            pos = pos + value;

            if (pos < 0)
                pos = count - 1;

            if (pos > count - 1)
                pos = 0;

            Core.SetPropertyInt("playlist-pos", pos);
        }

        public static void PlaylistRandom()
        {
            int count = Core.GetPropertyInt("playlist-count");
            if (count < 2)
                return;

            Core.SetPropertyInt("playlist-pos", new Random().Next(count));
        }

        public static void QuickBookmark()
        {
            if (App.QuickBookmark == 0)
            {
                App.QuickBookmark = (float)Core.GetPropertyDouble("time-pos");

                if (App.QuickBookmark != 0)
                    Core.Command("show-text 'Bookmark Saved'");
            }
            else
            {
                Core.SetPropertyDouble("time-pos", App.QuickBookmark);
                App.QuickBookmark = 0;
            }
        }

        public static void MoveWindow(string direction) => Core.RaiseMoveWindow(direction);
    }
}
