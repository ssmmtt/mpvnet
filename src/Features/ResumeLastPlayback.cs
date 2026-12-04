
using System;
using System.IO;

using static mpvnet.Global;

namespace mpvnet
{
    /// <summary>When started with no file, open the most recent media from settings.</summary>
    public static class ResumeLastPlayback
    {
        public static void MaybeStart()
        {
            if (!App.ResumeLast)
                return;

            var timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (s, ev) =>
            {
                timer.Stop();
                timer.Dispose();

                MainForm form = MainForm.Instance;
                if (form == null || form.IsClosing || form.IsDisposed || Core.Handle == IntPtr.Zero)
                    return;

                App.RunTask(() =>
                {
                    MainForm currentForm = MainForm.Instance;
                    if (currentForm == null || currentForm.IsClosing || currentForm.IsDisposed || Core.Handle == IntPtr.Zero)
                        return;

                    if (!string.IsNullOrEmpty(Core.GetPropertyString("path")))
                        return;
                    if (Core.GetPropertyInt("playlist-count") > 0)
                        return;

                    string target = FindFirstValidRecent();
                    if (string.IsNullOrEmpty(target))
                        return;

                    Core.CommandV("loadfile", target, "replace");
                    Core.CommandV("show-text", I18n._("Resuming last playback"));
                });
            };
            timer.Start();
        }

        static string FindFirstValidRecent()
        {
            foreach (string entry in App.GetRecentFilesSnapshot())
            {
                string path = App.GetTitleAndPath(entry).Path;
                if (string.IsNullOrEmpty(path))
                    continue;

                if (CorePlayer.IsRemotePath(path) || File.Exists(path))
                    return path;
            }

            return null;
        }
    }
}
