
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
        public void MainEventLoop()
        {
            try
            {
                while (Handle != IntPtr.Zero)
                {
                    IntPtr ptr = mpv_wait_event(Handle, -1);
                    if (ptr == IntPtr.Zero)
                        return;

                    mpv_event evt = Marshal.PtrToStructure<mpv_event>(ptr);
                    if (evt.event_id == mpv_event_id.MPV_EVENT_SHUTDOWN)
                        return;
                }
            }
            finally
            {
                MainEventLoopExited.Set();
            }
        }

        public void EventLoop()
        {
            while (NamedHandle != IntPtr.Zero)
            {
                IntPtr ptr = mpv_wait_event(NamedHandle, -1);
                if (ptr == IntPtr.Zero)
                    return;

                mpv_event evt = Marshal.PtrToStructure<mpv_event>(ptr);

                try
                {
                    switch (evt.event_id)
                    {
                        case mpv_event_id.MPV_EVENT_SHUTDOWN:
                            IsQuitNeeded = false;
                            try
                            {
                                Shutdown?.Invoke();
                            }
                            finally
                            {
                                ShutdownAutoResetEvent.Set();
                            }
                            return;
                        case mpv_event_id.MPV_EVENT_LOG_MESSAGE:
                            {
                                if (evt.data == IntPtr.Zero)
                                    break;

                                var data = Marshal.PtrToStructure<mpv_event_log_message>(evt.data);

                                if (data.log_level == mpv_log_level.MPV_LOG_LEVEL_INFO)
                                {
                                    string prefix = ConvertFromUtf8(data.prefix);

                                    if (prefix == "bd")
                                        ProcessBluRayLogMessage(ConvertFromUtf8(data.text));
                                }

                                if (LogMessage != null || LogMessageAsync != null)
                                {
                                    string msg = $"[{ConvertFromUtf8(data.prefix)}] {ConvertFromUtf8(data.text)}";
                                    InvokeAsync(LogMessageAsync, data.log_level, msg);
                                    LogMessage?.Invoke(data.log_level, msg);
                                }
                            }
                            break;
                        case mpv_event_id.MPV_EVENT_CLIENT_MESSAGE:
                            {
                                if (evt.data == IntPtr.Zero)
                                    break;

                                var data = Marshal.PtrToStructure<mpv_event_client_message>(evt.data);
                                string[] args = ConvertFromUtf8Strings(data.args, data.num_args);

                                if (args.Length == 0)
                                    break;

                                App.RunTask(() => Commands.Execute(args[0], args.Skip(1).ToArray()));

                                if (args.Length > 1 && args[0] == "osc-idlescreen")
                                {
                                    if (args[1] == "no")
                                        HideLogo();
                                    else if (args[1] == "yes" && PlaylistPos == -1)
                                        ShowLogo();
                                }

                                InvokeAsync(ClientMessageAsync, args);
                                ClientMessage?.Invoke(args);
                            }
                            break;
                        case mpv_event_id.MPV_EVENT_VIDEO_RECONFIG:
                            UpdateVideoSize("dwidth", "dheight");
                            InvokeEvent(VideoReconfig, VideoReconfigAsync);
                            break;
                        case mpv_event_id.MPV_EVENT_END_FILE:
                            {
                                var data = (mpv_event_end_file)Marshal.PtrToStructure(evt.data, typeof(mpv_event_end_file));
                                var reason = (mpv_end_file_reason)data.reason;
                                InvalidateChaptersCache();
                                InvokeAsync(EndFileAsync, reason);
                                EndFile?.Invoke(reason);
                                FileEnded = true;
                            }
                            break;
                        case mpv_event_id.MPV_EVENT_FILE_LOADED:
                            {
                                if (App.AutoPlay && Paused)
                                    SetPropertyBool("pause", false);

                                App.QuickBookmark = 0;

                                HideLogo();

                                Duration = TimeSpan.FromSeconds(GetPropertyDouble("duration"));

                                // Only for later files — resetting on the first load
                                // causes a visible large→autofit resize after reveal.
                                if (App.StartSize == "video" && Core.Shown)
                                    WasInitialSizeSet = false;

                                string path = GetPropertyString("path");

                                if (!VideoTypes.Contains(path.Ext()) || AudioTypes.Contains(path.Ext()))
                                {
                                    UpdateVideoSize("width", "height");
                                    VideoSizeAutoResetEvent.Set();
                                }

                                PreferSubtitleBySlang();
                                InvalidateChaptersCache();
                                App.RunTask(new Action(() =>
                                {
                                    UpdateTracks();
                                    GetChapters();
                                }));

                                InvokeEvent(FileLoaded, FileLoadedAsync);
                            }
                            break;
                        case mpv_event_id.MPV_EVENT_PROPERTY_CHANGE:
                            {
                                if (evt.data == IntPtr.Zero)
                                    break;

                                var data = Marshal.PtrToStructure<mpv_event_property>(evt.data);
                                string propName = ConvertFromUtf8(data.name);

                                if (data.format == mpv_format.MPV_FORMAT_FLAG && data.data != IntPtr.Zero)
                                {
                                    bool value = Marshal.ReadInt32(data.data) != 0;
                                    Action<bool>[] actions = null;

                                    lock (BoolPropChangeActions)
                                    {
                                        if (BoolPropChangeActions.TryGetValue(propName, out var list))
                                            actions = list.ToArray();
                                    }

                                    if (actions != null)
                                        foreach (var action in actions)
                                            action?.Invoke(value);
                                }
                                else if (data.format == mpv_format.MPV_FORMAT_STRING && data.data != IntPtr.Zero)
                                {
                                    string value = ConvertFromUtf8(Marshal.ReadIntPtr(data.data));
                                    Action<string>[] actions = null;

                                    lock (StringPropChangeActions)
                                    {
                                        if (StringPropChangeActions.TryGetValue(propName, out var list))
                                            actions = list.ToArray();
                                    }

                                    if (actions != null)
                                        foreach (var action in actions)
                                            action?.Invoke(value);
                                }
                                else if (data.format == mpv_format.MPV_FORMAT_INT64 && data.data != IntPtr.Zero)
                                {
                                    int value = unchecked((int)Marshal.ReadInt64(data.data));
                                    Action<int>[] actions = null;

                                    lock (IntPropChangeActions)
                                    {
                                        if (IntPropChangeActions.TryGetValue(propName, out var list))
                                            actions = list.ToArray();
                                    }

                                    if (actions != null)
                                        foreach (var action in actions)
                                            action?.Invoke(value);
                                }
                                else if (data.format == mpv_format.MPV_FORMAT_NONE)
                                {
                                    Action[] actions = null;

                                    lock (PropChangeActions)
                                    {
                                        if (PropChangeActions.TryGetValue(propName, out var list))
                                            actions = list.ToArray();
                                    }

                                    if (actions != null)
                                        foreach (var action in actions)
                                            action?.Invoke();
                                }
                                else if (data.format == mpv_format.MPV_FORMAT_DOUBLE && data.data != IntPtr.Zero)
                                {
                                    double value = Marshal.PtrToStructure<double>(data.data);
                                    Action<double>[] actions = null;

                                    lock (DoublePropChangeActions)
                                    {
                                        if (DoublePropChangeActions.TryGetValue(propName, out var list))
                                            actions = list.ToArray();
                                    }

                                    if (actions != null)
                                        foreach (var action in actions)
                                            action?.Invoke(value);
                                }
                            }
                            break;
                        case mpv_event_id.MPV_EVENT_GET_PROPERTY_REPLY:
                            InvokeEvent(GetPropertyReply, GetPropertyReplyAsync);
                            break;
                        case mpv_event_id.MPV_EVENT_SET_PROPERTY_REPLY:
                            InvokeEvent(SetPropertyReply, SetPropertyReplyAsync);
                            break;
                        case mpv_event_id.MPV_EVENT_COMMAND_REPLY:
                            InvokeEvent(CommandReply, CommandReplyAsync);
                            break;
                        case mpv_event_id.MPV_EVENT_START_FILE:
                            InvokeEvent(StartFile, StartFileAsync);
                            App.RunTask(() => LoadFolder());
                            break;
                        case mpv_event_id.MPV_EVENT_AUDIO_RECONFIG:
                            InvokeEvent(AudioReconfig, AudioReconfigAsync);
                            break;
                        case mpv_event_id.MPV_EVENT_SEEK:
                            InvokeEvent(Seek, SeekAsync);
                            break;
                        case mpv_event_id.MPV_EVENT_PLAYBACK_RESTART:
                            InvokeEvent(PlaybackRestart, PlaybackRestartAsync);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    App.ShowException(ex);
                }
            }
        }

        void ProcessBluRayLogMessage(string msg)
        {
            if (string.IsNullOrEmpty(msg))
                return;

            lock (BluRayTitles)
            {
                if (msg.Contains(" 0 duration: "))
                    BluRayTitles.Clear();

                int marker = msg.IndexOf(" duration: ", StringComparison.Ordinal);
                if (marker >= 0)
                {
                    int start = marker + 11;
                    if (start + 8 <= msg.Length)
                    {
                        BluRayTitles.Add(new TimeSpan(
                            msg.Substring(start, 2).ToInt(),
                            msg.Substring(start + 3, 2).ToInt(),
                            msg.Substring(start + 6, 2).ToInt()));
                    }
                }
            }
        }

        public void SetBluRayTitle(int id)
        {
            LoadFiles(new[] { @"bd://" + id }, false, false);
        }

        void InvokeEvent(Action action, Action asyncAction)
        {
            InvokeAsync(asyncAction);
            action?.Invoke();
        }

        void InvokeEvent<T>(Action<T> action, Action<T> asyncAction, T t)
        {
            InvokeAsync(asyncAction, t);
            action?.Invoke(t);
        }

        void InvokeAsync(Action action)
        {
            if (action != null)
            {
                foreach (Action a in action.GetInvocationList())
                {
                    var a2 = a;
                    App.RunTask(a2);
                }
            }
        }

        void InvokeAsync<T>(Action<T> action, T t)
        {
            if (action != null)
            {
                foreach (Action<T> a in action.GetInvocationList())
                {
                    var a2 = a;
                    App.RunTask(() => a2.Invoke(t));
                }
            }
        }

        void InvokeAsync<T1, T2>(Action<T1, T2> action, T1 t1, T2 t2)
        {
            if (action != null)
            {
                foreach (Action<T1, T2> a in action.GetInvocationList())
                {
                    var a2 = a;
                    App.RunTask(() => a2.Invoke(t1, t2));
                }
            }
        }
    }
}
