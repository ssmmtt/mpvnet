
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using mpvnet.Remote;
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

                    if (RemoteUri.IsRemoteUri(target))
                    {
                        RemotePlaybackService.PlayRemoteUri(target, append: false, isResume: true);
                        return;
                    }

                    Core.CommandV("loadfile", target, "replace");
                    Core.CommandV("show-text", I18n._("Resuming last playback"));
                });
            };
            timer.Start();
        }

        public static string ResolveRecentTarget(
            IEnumerable<string> recentEntries,
            Func<string, bool> remoteSourceExists,
            Func<string, bool> localFileExists)
        {
            if (recentEntries == null)
                return null;

            foreach (string entry in recentEntries)
            {
                string path = App.GetTitleAndPath(entry).Path;
                if (string.IsNullOrEmpty(path))
                    continue;

                if (RemoteUri.IsRemoteUri(path))
                {
                    if (RemoteUri.TryParse(path, out string sourceId, out _) &&
                        remoteSourceExists != null &&
                        remoteSourceExists(sourceId))
                        return path;

                    // Do not fall through to older history entries when the latest remote source was deleted.
                    return null;
                }

                if (CorePlayer.IsRemotePath(path) || (localFileExists != null && localFileExists(path)))
                    return path;
            }

            return null;
        }

        static string FindFirstValidRecent()
        {
            var sourceIds = new HashSet<string>(
                RemoteSourceStore.Load()
                    .Where(s => s != null && !string.IsNullOrWhiteSpace(s.Id))
                    .Select(s => s.Id),
                StringComparer.OrdinalIgnoreCase);

            return ResolveRecentTarget(
                App.GetRecentFilesSnapshot(),
                id => sourceIds.Contains(id),
                File.Exists);
        }
    }
}
