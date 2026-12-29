
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using static libmpv;
using static mpvnet.Global;

namespace mpvnet.Remote
{
    /// <summary>
    /// Bridges remote browser items and mpvnet-remote:// URIs to CorePlayer playback,
    /// handling credential-free recent entries, app-level progress persistence,
    /// SMB pre-authentication, and async sibling/subtitle enrichment.
    /// </summary>
    public static class RemotePlaybackService
    {
        const int SampleIntervalMs = 1000;
        const int ThrottleFlushSeconds = 10;
        const double MinResumeSeconds = 1.0;

        sealed class PendingSubEntry
        {
            public string Url;
            public string Title;
        }

        sealed class RemoteRuntimeEntry
        {
            public string SourceId;
            public string SourceName;
            public string RemotePath;
            public string FileName;
            public string RuntimePath;
            public bool IsDirectPlay;
            public bool HasSavedSubtitleChoice;
            public string SavedSid;
            public string SavedExternalSubtitleName;
            public volatile bool PendingExternalSubtitleRestore;
            public double InitialPositionSeconds;
        }

        static readonly ConcurrentDictionary<string, List<PendingSubEntry>> PendingSubtitles =
            new ConcurrentDictionary<string, List<PendingSubEntry>>(StringComparer.OrdinalIgnoreCase);

        static readonly ConcurrentDictionary<string, RemoteRuntimeEntry> RuntimeEntries =
            new ConcurrentDictionary<string, RemoteRuntimeEntry>(StringComparer.OrdinalIgnoreCase);

        static readonly object StateLock = new object();
        static readonly object EnrichLock = new object();

        static int _hooked;
        static long _playbackGeneration;
        static CancellationTokenSource _enrichCts;
        static string _lastLoadedKey;
        static string _pendingLoadedKey;
        static TaskCompletionSource<bool> _fileLoadedTcs;
        static Timer _sampleTimer;
        static int _sampleBusy;

        static RemoteRuntimeEntry _activeEntry;
        static bool _playbackReadyForSave;
        static double _snapshotPos;
        static string _snapshotAid = "";
        static string _snapshotSid = "";
        static string _snapshotExtSub = "";
        static bool _snapshotDirty;
        static DateTime _lastFlushUtc = DateTime.MinValue;

        public static void EnsureInitialized()
        {
            if (Interlocked.Exchange(ref _hooked, 1) == 0)
            {
                Core.FileLoaded += OnCoreFileLoaded;
                Core.EndFile += OnCoreEndFile;
                Core.Seek += OnCoreSeek;
                Core.Pause += OnCorePause;
                Core.PlaybackRestart += OnCorePlaybackRestart;
                Core.Shutdown += OnCoreShutdown;
                _sampleTimer = new Timer(OnSampleTimerTick, null, SampleIntervalMs, SampleIntervalMs);
            }
        }

        public static string NormalizeRuntimeKey(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "";

            if (path.Contains("://"))
                return path;

            string normalized = path.Replace('/', '\\');
            try
            {
                if (Path.IsPathRooted(normalized))
                    normalized = Path.GetFullPath(normalized);
            }
            catch { }

            return normalized;
        }

        public static bool StateHasSubtitleChoice(RemotePlaybackState state)
        {
            if (state == null)
                return false;

            if (!string.IsNullOrWhiteSpace(state.ExternalSubtitleName))
                return true;

            string sid = (state.Sid ?? "").Trim();
            return sid.Length > 0 && !string.Equals(sid, "auto", StringComparison.OrdinalIgnoreCase);
        }

        public static void RegisterRuntimeEntry(
            string runtimePath,
            string sourceId,
            string sourceName,
            string remotePath,
            string fileName,
            bool isDirectPlay,
            RemotePlaybackState savedState = null)
        {
            string key = NormalizeRuntimeKey(runtimePath);
            if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(sourceId))
                return;

            string normRemote = RemoteSource.NormalizeUnixPath(remotePath);
            string safeName = string.IsNullOrWhiteSpace(fileName) ? RemoteUri.GetFileName(normRemote) : fileName;

            bool pendingExtRestore = savedState != null &&
                                     !string.IsNullOrWhiteSpace(savedState.ExternalSubtitleName) &&
                                     !string.Equals((savedState.Sid ?? "").Trim(), "no", StringComparison.OrdinalIgnoreCase);

            RuntimeEntries[key] = new RemoteRuntimeEntry
            {
                SourceId = sourceId.Trim(),
                SourceName = sourceName ?? "",
                RemotePath = normRemote,
                FileName = safeName ?? "",
                RuntimePath = key,
                IsDirectPlay = isDirectPlay,
                HasSavedSubtitleChoice = StateHasSubtitleChoice(savedState),
                SavedSid = savedState?.Sid ?? "",
                SavedExternalSubtitleName = savedState?.ExternalSubtitleName ?? "",
                PendingExternalSubtitleRestore = pendingExtRestore,
                InitialPositionSeconds = savedState != null ? savedState.PositionSeconds : 0
            };
        }

        public static bool ShouldPreservePendingExternalSubtitle(bool pendingRestore, string currentSid, string currentExternalSubName)
        {
            if (!pendingRestore)
                return false;

            if (!string.IsNullOrWhiteSpace(currentExternalSubName))
                return false;

            if (string.Equals((currentSid ?? "").Trim(), "no", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        public static bool ShouldApplyEnrichment(
            long capturedGeneration,
            long currentGeneration,
            bool isCancelled,
            string targetKey,
            string currentPlayingKey)
        {
            if (isCancelled || capturedGeneration != currentGeneration)
                return false;

            string normTarget = NormalizeRuntimeKey(targetKey);
            string normCurrent = NormalizeRuntimeKey(currentPlayingKey);
            return !string.IsNullOrEmpty(normTarget) &&
                   string.Equals(normTarget, normCurrent, StringComparison.OrdinalIgnoreCase);
        }

        public static List<RemoteFileItem> SelectSubtitlesToAttach(
            RemoteFileItem videoItem,
            IReadOnlyList<RemoteFileItem> directoryItems,
            bool autoLoadAllSubtitles,
            string savedExternalSubtitleName)
        {
            if (autoLoadAllSubtitles)
                return FindMatchingSubtitles(videoItem, directoryItems);

            if (string.IsNullOrWhiteSpace(savedExternalSubtitleName) || directoryItems == null)
                return new List<RemoteFileItem>();

            string targetName = savedExternalSubtitleName.Trim();
            var matched = FindMatchingSubtitles(videoItem, directoryItems);
            var exact = matched
                .Where(i => i != null && !i.IsDirectory && string.Equals(i.Name, targetName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (exact.Count > 0)
                return exact;

            // Fallback: match by exact subtitle filename in the same directory even if naming heuristic differed.
            foreach (RemoteFileItem item in directoryItems)
            {
                if (item != null && !item.IsDirectory && item.IsSubtitle &&
                    string.Equals(item.Name, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    exact.Add(item);
                    break;
                }
            }

            return exact;
        }

        public static bool IsManagedRemotePath(string path)
        {
            string key = NormalizeRuntimeKey(path);
            return !string.IsNullOrEmpty(key) && RuntimeEntries.ContainsKey(key);
        }

        public static bool TryBuildRecentEntry(string path, out string recentEntry)
        {
            recentEntry = null;
            string key = NormalizeRuntimeKey(path);
            if (string.IsNullOrEmpty(key))
                return false;

            if (!RuntimeEntries.TryGetValue(key, out RemoteRuntimeEntry entry) || entry == null)
                return false;

            recentEntry = RemoteUri.BuildRecentEntry(entry.SourceId, entry.RemotePath, entry.FileName);
            return true;
        }

        public static bool HasSavedSubtitleChoice(string path)
        {
            string key = NormalizeRuntimeKey(path);
            if (string.IsNullOrEmpty(key))
                return false;

            return RuntimeEntries.TryGetValue(key, out RemoteRuntimeEntry entry) &&
                   entry != null &&
                   entry.HasSavedSubtitleChoice;
        }

        public static string BuildLoadFileOptions(string displayName, bool includeForceMediaTitle, RemotePlaybackState state)
        {
            var opts = new List<string>();

            if (includeForceMediaTitle)
            {
                string title = string.IsNullOrWhiteSpace(displayName) ? "Remote Media" : displayName;
                int byteLen = Encoding.UTF8.GetByteCount(title);
                opts.Add($"force-media-title=%{byteLen}%{title}");
            }

            // Suppress libmpv watch_later files for managed remote playback;
            // progress is persisted by RemotePlaybackStateStore under (sourceId, remotePath).
            opts.Add("save-position-on-quit=no");

            if (state != null)
            {
                if (!double.IsNaN(state.PositionSeconds) &&
                    !double.IsInfinity(state.PositionSeconds) &&
                    state.PositionSeconds > MinResumeSeconds)
                {
                    opts.Add("start=" + state.PositionSeconds.ToString("0.###", CultureInfo.InvariantCulture));
                }

                if (IsSafeTrackOptionValue(state.Aid))
                    opts.Add("aid=" + state.Aid.Trim());

                // When an external subtitle name is recorded, defer subtitle selection until
                // the external subtitle track is attached (numeric sid can shift across loads).
                if (string.IsNullOrWhiteSpace(state.ExternalSubtitleName) && IsSafeTrackOptionValue(state.Sid))
                    opts.Add("sid=" + state.Sid.Trim());
            }

            return string.Join(",", opts);
        }

        static bool IsSafeTrackOptionValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string v = value.Trim();
            if (string.Equals(v, "no", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(v, "auto", StringComparison.OrdinalIgnoreCase))
                return true;

            int num;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out num) && num > 0;
        }

        static long AdvancePlaybackGeneration(out CancellationToken ct)
        {
            lock (EnrichLock)
            {
                if (_enrichCts != null)
                {
                    try { _enrichCts.Cancel(); } catch { }
                    try { _enrichCts.Dispose(); } catch { }
                }

                if (_fileLoadedTcs != null)
                {
                    _fileLoadedTcs.TrySetResult(false);
                    _fileLoadedTcs = null;
                }

                _pendingLoadedKey = null;
                _lastLoadedKey = null;
                _enrichCts = new CancellationTokenSource();
                ct = _enrichCts.Token;
                return Interlocked.Increment(ref _playbackGeneration);
            }
        }

        static void CancelEnrichment()
        {
            lock (EnrichLock)
            {
                Interlocked.Increment(ref _playbackGeneration);
                if (_enrichCts != null)
                {
                    try { _enrichCts.Cancel(); } catch { }
                    try { _enrichCts.Dispose(); } catch { }
                    _enrichCts = null;
                }

                if (_fileLoadedTcs != null)
                {
                    _fileLoadedTcs.TrySetResult(false);
                    _fileLoadedTcs = null;
                }

                _pendingLoadedKey = null;
                _lastLoadedKey = null;
            }
        }

        static async Task<bool> WaitForFileLoadedAsync(string targetKey, long generation, CancellationToken ct, int timeoutMs = 15000)
        {
            TaskCompletionSource<bool> tcs;

            lock (EnrichLock)
            {
                if (ct.IsCancellationRequested || generation != Volatile.Read(ref _playbackGeneration))
                    return false;

                if (string.Equals(_lastLoadedKey, targetKey, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (_fileLoadedTcs != null)
                    _fileLoadedTcs.TrySetResult(false);

                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingLoadedKey = targetKey;
                _fileLoadedTcs = tcs;
            }

            using (ct.Register(() => tcs.TrySetResult(false)))
            using (CancellationTokenSource delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                Task completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, delayCts.Token)).ConfigureAwait(false);
                delayCts.Cancel();

                if (completed != tcs.Task)
                    return false;

                bool ok = await tcs.Task.ConfigureAwait(false);
                if (!ok)
                    return false;
            }

            string currentKey = Core.Handle != IntPtr.Zero ? NormalizeRuntimeKey(Core.GetPropertyString("path")) : "";
            return ShouldApplyEnrichment(generation, Volatile.Read(ref _playbackGeneration), ct.IsCancellationRequested, targetKey, currentKey);
        }

        public static void PlayItem(
            RemoteSource source,
            RemoteFileItem target,
            IReadOnlyList<RemoteFileItem> directoryItems,
            bool append,
            bool autoLoadFolder,
            bool autoLoadSubtitles)
        {
            if (source == null || target == null || target.IsDirectory)
                return;

            EnsureInitialized();

            if (!append)
            {
                FlushActivePlaybackState();
                CancellationToken _;
                AdvancePlaybackGeneration(out _);
            }

            string directPath;
            using (IRemoteFileClient client = RemoteClientFactory.Create(source))
            {
                client.PrepareDirectPlay(target.FullPath);
                directPath = client.TryGetDirectPlayPath(target.FullPath);
            }

            bool isDirect = !string.IsNullOrEmpty(directPath);
            RemotePlaybackState savedState = RemotePlaybackStateStore.Get(source.Id, target.FullPath);
            string targetRuntimePath;

            if (!isDirect)
            {
                string proxyUrl = LocalStreamProxy.Instance.Register(source, target.FullPath, target.Name, target.Size);
                RegisterMatchingSubtitles(source, target, proxyUrl, directoryItems, autoLoadSubtitles);
                LoadManagedMedia(source, target.FullPath, target.Name, target.Size, null, proxyUrl, append ? "append-play" : "replace", savedState, out targetRuntimePath);
            }
            else
            {
                LoadManagedMedia(source, target.FullPath, target.Name, target.Size, directPath, null, append ? "append-play" : "replace", savedState, out targetRuntimePath);
            }

            if (append || !autoLoadFolder || directoryItems == null)
                return;

            List<RemoteFileItem> mediaList = directoryItems
                .Where(i => i != null && !i.IsDirectory && i.IsMedia)
                .ToList();

            if (mediaList.Count <= 1)
                return;

            int index = mediaList.FindIndex(i => string.Equals(i.FullPath, target.FullPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                mediaList.RemoveAt(index);

            using (IRemoteFileClient client = isDirect ? RemoteClientFactory.Create(source) : null)
            {
                foreach (RemoteFileItem sibling in mediaList)
                {
                    RemotePlaybackState siblingState = RemotePlaybackStateStore.Get(source.Id, sibling.FullPath);
                    string siblingRuntime;

                    if (isDirect)
                    {
                        string siblingDirect = client.TryGetDirectPlayPath(sibling.FullPath);
                        if (string.IsNullOrEmpty(siblingDirect))
                            continue;

                        LoadManagedMedia(source, sibling.FullPath, sibling.Name, sibling.Size, siblingDirect, null, "append", siblingState, out siblingRuntime);
                    }
                    else
                    {
                        string siblingUrl = LocalStreamProxy.Instance.Register(source, sibling.FullPath, sibling.Name, sibling.Size);
                        RegisterMatchingSubtitles(source, sibling, siblingUrl, directoryItems, autoLoadSubtitles);
                        LoadManagedMedia(source, sibling.FullPath, sibling.Name, sibling.Size, null, siblingUrl, "append", siblingState, out siblingRuntime);
                    }
                }
            }

            if (index > 0)
                Core.CommandV("playlist-move", "0", (index + 1).ToString(CultureInfo.InvariantCulture));
        }

        public static bool PlayRemoteUri(string remoteUri, bool append, bool isResume, bool showOsdErrors = true)
        {
            EnsureInitialized();

            string sourceId;
            string remotePath;
            if (!RemoteUri.TryParse(remoteUri, out sourceId, out remotePath))
            {
                if (!isResume && showOsdErrors)
                    ShowOsdSafe(I18n._("Remote source not found"));
                return false;
            }

            List<RemoteSource> sources = RemoteSourceStore.Load();
            RemoteSource source = sources.FirstOrDefault(s =>
                s != null && string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase));

            if (source == null)
            {
                if (!isResume && showOsdErrors)
                    ShowOsdSafe(I18n._("Remote source not found"));
                return false;
            }

            CancellationToken ct = CancellationToken.None;
            long gen = 0;

            if (!append)
            {
                FlushActivePlaybackState();
                gen = AdvancePlaybackGeneration(out ct);
            }

            string fileName = RemoteUri.GetFileName(remotePath);
            string directPath = null;

            try
            {
                using (IRemoteFileClient client = RemoteClientFactory.Create(source))
                {
                    client.PrepareDirectPlay(remotePath);
                    directPath = client.TryGetDirectPlayPath(remotePath);
                }
            }
            catch (Exception ex)
            {
                Terminal.WriteError("Remote playback failed: " + ex);
                if (showOsdErrors)
                    ShowOsdSafe(I18n._("Remote playback failed:") + " " + ex.Message);
                return false;
            }

            bool isDirect = !string.IsNullOrEmpty(directPath);
            RemotePlaybackState savedState = RemotePlaybackStateStore.Get(source.Id, remotePath);
            string targetRuntimePath;

            try
            {
                string preRegisteredProxy = isDirect ? null : LocalStreamProxy.Instance.Register(source, remotePath, fileName, -1);
                LoadManagedMedia(
                    source,
                    remotePath,
                    fileName,
                    -1,
                    directPath,
                    preRegisteredProxy,
                    append ? "append-play" : "replace",
                    savedState,
                    out targetRuntimePath);
            }
            catch (Exception ex)
            {
                Terminal.WriteError("Remote playback failed: " + ex);
                if (showOsdErrors)
                    ShowOsdSafe(I18n._("Remote playback failed:") + " " + ex.Message);
                return false;
            }

            if (isResume)
                ShowOsdSafe(I18n._("Resuming last playback"));

            if (!append)
                StartAsyncEnrichment(source.Clone(), remotePath, fileName, targetRuntimePath, isDirect, savedState, gen, ct);
            else if (!isDirect && (App.Settings.RemoteAutoLoadSubtitles || !string.IsNullOrWhiteSpace(savedState?.ExternalSubtitleName)))
                StartAsyncSubtitlePreloadForAppended(source.Clone(), remotePath, fileName, targetRuntimePath, savedState);

            return true;
        }

        static void StartAsyncSubtitlePreloadForAppended(
            RemoteSource source,
            string remotePath,
            string fileName,
            string targetRuntimePath,
            RemotePlaybackState savedState)
        {
            string targetKey = NormalizeRuntimeKey(targetRuntimePath);

            Task.Run(async () =>
            {
                try
                {
                    IReadOnlyList<RemoteFileItem> items;
                    using (IRemoteFileClient client = RemoteClientFactory.Create(source))
                    {
                        string parentDir = client.GetParentPath(remotePath);
                        items = await client.ListDirectoryAsync(parentDir, CancellationToken.None).ConfigureAwait(false);
                    }

                    if (items == null || items.Count == 0)
                        return;

                    var targetItem = new RemoteFileItem
                    {
                        Name = fileName,
                        FullPath = remotePath,
                        IsDirectory = false
                    };

                    List<RemoteFileItem> selected = SelectSubtitlesToAttach(
                        targetItem,
                        items,
                        App.Settings.RemoteAutoLoadSubtitles,
                        savedState?.ExternalSubtitleName);

                    if (selected.Count == 0)
                        return;

                    var pending = new List<PendingSubEntry>(selected.Count);
                    foreach (RemoteFileItem sub in selected)
                    {
                        string subUrl = LocalStreamProxy.Instance.Register(source, sub.FullPath, sub.Name, sub.Size);
                        pending.Add(new PendingSubEntry { Url = subUrl, Title = sub.Name });
                    }

                    PendingSubtitles[targetRuntimePath] = pending;

                    bool alreadyLoaded;
                    lock (EnrichLock)
                    {
                        alreadyLoaded = string.Equals(_lastLoadedKey, targetKey, StringComparison.OrdinalIgnoreCase);
                    }

                    if (alreadyLoaded && IsCurrentPlayingKey(targetKey))
                    {
                        string savedExtName = savedState?.ExternalSubtitleName ?? "";
                        bool explicitlyOff = string.Equals((savedState?.Sid ?? "").Trim(), "no", StringComparison.OrdinalIgnoreCase);

                        foreach (PendingSubEntry sub in pending)
                        {
                            if (!IsCurrentPlayingKey(targetKey))
                                return;

                            bool isSavedTarget = !explicitlyOff &&
                                                 !string.IsNullOrWhiteSpace(savedExtName) &&
                                                 string.Equals(sub.Title, savedExtName, StringComparison.OrdinalIgnoreCase);

                            int existingId = FindExistingSubtitleTrackId(sub.Title, sub.Url);
                            if (existingId > 0)
                            {
                                if (isSavedTarget)
                                    Core.SetPropertyInt("sid", existingId);
                            }
                            else
                            {
                                Core.CommandV("sub-add", sub.Url, isSavedTarget ? "select" : "auto", sub.Title);
                            }
                        }

                        if (explicitlyOff && IsCurrentPlayingKey(targetKey))
                            Core.SetPropertyString("sid", "no");

                        if (RuntimeEntries.TryGetValue(targetKey, out RemoteRuntimeEntry entry) && entry != null)
                            entry.PendingExternalSubtitleRestore = false;
                    }
                }
                catch (Exception ex)
                {
                    Terminal.WriteError("Remote appended subtitle preload failed: " + ex.Message);
                }
            });
        }

        static void StartAsyncEnrichment(
            RemoteSource source,
            string remotePath,
            string fileName,
            string targetRuntimePath,
            bool isDirect,
            RemotePlaybackState savedState,
            long generation,
            CancellationToken ct)
        {
            bool wantFolder = App.Settings.RemoteAutoLoadFolder;
            bool wantSubs = App.Settings.RemoteAutoLoadSubtitles || !string.IsNullOrWhiteSpace(savedState?.ExternalSubtitleName);
            string targetKey = NormalizeRuntimeKey(targetRuntimePath);

            if (!wantFolder && !wantSubs)
            {
                if (RuntimeEntries.TryGetValue(targetKey, out RemoteRuntimeEntry entry) && entry != null)
                    entry.PendingExternalSubtitleRestore = false;
                return;
            }

            Task.Run(async () =>
            {
                try
                {
                    IReadOnlyList<RemoteFileItem> items;
                    using (IRemoteFileClient client = RemoteClientFactory.Create(source))
                    {
                        string parentDir = client.GetParentPath(remotePath);
                        items = await client.ListDirectoryAsync(parentDir, ct).ConfigureAwait(false);
                    }

                    if (ct.IsCancellationRequested || generation != Volatile.Read(ref _playbackGeneration))
                        return;

                    if (items == null || items.Count == 0)
                        return;

                    // Wait until libmpv fires FILE_LOADED for this target so fast LAN directory listings
                    // do not drop subtitles or abort enrichment before `path` settles.
                    bool loaded = await WaitForFileLoadedAsync(targetKey, generation, ct).ConfigureAwait(false);
                    if (!loaded)
                        return;

                    string currentKey = Core.Handle != IntPtr.Zero ? NormalizeRuntimeKey(Core.GetPropertyString("path")) : "";
                    if (!ShouldApplyEnrichment(generation, Volatile.Read(ref _playbackGeneration), ct.IsCancellationRequested, targetKey, currentKey))
                        return;

                    var targetItem = new RemoteFileItem
                    {
                        Name = fileName,
                        FullPath = remotePath,
                        IsDirectory = false
                    };

                    if (wantSubs)
                        ApplyEnrichedSubtitles(source, targetItem, targetRuntimePath, targetKey, isDirect, savedState, items, generation, ct);

                    if (wantFolder)
                        ApplyEnrichedPlaylist(source, targetItem, targetKey, isDirect, items, generation, ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Terminal.WriteError("Remote background enrichment failed: " + ex.Message);
                }
                finally
                {
                    if (RuntimeEntries.TryGetValue(targetKey, out RemoteRuntimeEntry entry) && entry != null)
                        entry.PendingExternalSubtitleRestore = false;
                }
            });
        }

        static void ApplyEnrichedSubtitles(
            RemoteSource source,
            RemoteFileItem targetItem,
            string targetRuntimePath,
            string targetKey,
            bool isDirect,
            RemotePlaybackState savedState,
            IReadOnlyList<RemoteFileItem> items,
            long generation,
            CancellationToken ct)
        {
            string savedExtName = savedState?.ExternalSubtitleName ?? "";
            List<RemoteFileItem> matched = SelectSubtitlesToAttach(
                targetItem,
                items,
                App.Settings.RemoteAutoLoadSubtitles,
                savedExtName);

            if (matched.Count == 0)
                return;

            bool explicitlyOff = string.Equals((savedState?.Sid ?? "").Trim(), "no", StringComparison.OrdinalIgnoreCase);

            var pending = new List<PendingSubEntry>(matched.Count);
            using (IRemoteFileClient client = isDirect ? RemoteClientFactory.Create(source) : null)
            {
                foreach (RemoteFileItem sub in matched)
                {
                    string currentKey = Core.Handle != IntPtr.Zero ? NormalizeRuntimeKey(Core.GetPropertyString("path")) : "";
                    if (!ShouldApplyEnrichment(generation, Volatile.Read(ref _playbackGeneration), ct.IsCancellationRequested, targetKey, currentKey))
                        return;

                    bool isSavedTarget = !explicitlyOff &&
                                         !string.IsNullOrWhiteSpace(savedExtName) &&
                                         string.Equals(sub.Name, savedExtName, StringComparison.OrdinalIgnoreCase);

                    if (isDirect)
                    {
                        string subDirectPath = client.TryGetDirectPlayPath(sub.FullPath);
                        if (string.IsNullOrEmpty(subDirectPath))
                            continue;

                        int existingId = FindExistingSubtitleTrackId(sub.Name, subDirectPath);
                        if (existingId > 0)
                        {
                            if (isSavedTarget)
                                Core.SetPropertyInt("sid", existingId);
                        }
                        else
                        {
                            Core.CommandV("sub-add", subDirectPath, isSavedTarget ? "select" : "auto", sub.Name);
                        }
                    }
                    else
                    {
                        string subUrl = LocalStreamProxy.Instance.Register(source, sub.FullPath, sub.Name, sub.Size);
                        pending.Add(new PendingSubEntry { Url = subUrl, Title = sub.Name });

                        int existingId = FindExistingSubtitleTrackId(sub.Name, subUrl);
                        if (existingId > 0)
                        {
                            if (isSavedTarget)
                                Core.SetPropertyInt("sid", existingId);
                        }
                        else
                        {
                            Core.CommandV("sub-add", subUrl, isSavedTarget ? "select" : "auto", sub.Name);
                        }
                    }
                }
            }

            if (!isDirect && pending.Count > 0)
                PendingSubtitles[targetRuntimePath] = pending;

            string finalKey = Core.Handle != IntPtr.Zero ? NormalizeRuntimeKey(Core.GetPropertyString("path")) : "";
            if (explicitlyOff && ShouldApplyEnrichment(generation, Volatile.Read(ref _playbackGeneration), ct.IsCancellationRequested, targetKey, finalKey))
                Core.SetPropertyString("sid", "no");
        }

        static void ApplyEnrichedPlaylist(
            RemoteSource source,
            RemoteFileItem targetItem,
            string targetKey,
            bool isDirect,
            IReadOnlyList<RemoteFileItem> items,
            long generation,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested || generation != Volatile.Read(ref _playbackGeneration))
                return;

            if (Core.GetPropertyInt("playlist-count") != 1)
                return;

            string firstItem = NormalizeRuntimeKey(Core.GetPropertyString("playlist/0/filename"));
            if (!string.Equals(firstItem, targetKey, StringComparison.OrdinalIgnoreCase))
                return;

            List<RemoteFileItem> mediaList = items
                .Where(i => i != null && !i.IsDirectory && i.IsMedia)
                .OrderBy(i => i.Name ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (mediaList.Count <= 1)
                return;

            int index = mediaList.FindIndex(i => string.Equals(i.FullPath, targetItem.FullPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                mediaList.RemoveAt(index);
            else
                return;

            bool autoSubs = App.Settings.RemoteAutoLoadSubtitles;

            using (IRemoteFileClient client = isDirect ? RemoteClientFactory.Create(source) : null)
            {
                foreach (RemoteFileItem sibling in mediaList)
                {
                    if (ct.IsCancellationRequested || generation != Volatile.Read(ref _playbackGeneration))
                        return;

                    RemotePlaybackState siblingState = RemotePlaybackStateStore.Get(source.Id, sibling.FullPath);
                    string siblingRuntime;

                    if (isDirect)
                    {
                        string siblingDirect = client.TryGetDirectPlayPath(sibling.FullPath);
                        if (string.IsNullOrEmpty(siblingDirect))
                            continue;

                        LoadManagedMedia(source, sibling.FullPath, sibling.Name, sibling.Size, siblingDirect, null, "append", siblingState, out siblingRuntime);
                    }
                    else
                    {
                        string siblingUrl = LocalStreamProxy.Instance.Register(source, sibling.FullPath, sibling.Name, sibling.Size);
                        RegisterMatchingSubtitles(source, sibling, siblingUrl, items, autoSubs);
                        LoadManagedMedia(source, sibling.FullPath, sibling.Name, sibling.Size, null, siblingUrl, "append", siblingState, out siblingRuntime);
                    }
                }
            }

            if (index > 0 && !ct.IsCancellationRequested && generation == Volatile.Read(ref _playbackGeneration))
                Core.CommandV("playlist-move", "0", (index + 1).ToString(CultureInfo.InvariantCulture));
        }

        static bool IsCurrentPlayingKey(string expectedKey)
        {
            if (string.IsNullOrEmpty(expectedKey) || Core.Handle == IntPtr.Zero)
                return false;

            string currentKey = NormalizeRuntimeKey(Core.GetPropertyString("path"));
            return string.Equals(currentKey, expectedKey, StringComparison.OrdinalIgnoreCase);
        }

        static int FindExistingSubtitleTrackId(string title, string externalPath)
        {
            try
            {
                string normExtPath = NormalizeRuntimeKey(externalPath);
                int count = Core.GetPropertyInt("track-list/count");
                for (int i = 0; i < count; i++)
                {
                    if (!string.Equals(Core.GetPropertyString($"track-list/{i}/type"), "sub", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!Core.GetPropertyBool($"track-list/{i}/external"))
                        continue;

                    string tTitle = Core.GetPropertyString($"track-list/{i}/title") ?? "";
                    string tFile = NormalizeRuntimeKey(Core.GetPropertyString($"track-list/{i}/external-filename") ?? "");

                    if ((!string.IsNullOrWhiteSpace(title) && string.Equals(tTitle, title, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(normExtPath) && string.Equals(tFile, normExtPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Core.GetPropertyInt($"track-list/{i}/id");
                    }
                }
            }
            catch { }

            return 0;
        }

        static void LoadManagedMedia(
            RemoteSource source,
            string remotePath,
            string fileName,
            long knownSize,
            string directPath,
            string preRegisteredProxyUrl,
            string flags,
            RemotePlaybackState savedState,
            out string runtimePath)
        {
            bool isDirect = !string.IsNullOrEmpty(directPath);
            runtimePath = isDirect
                ? directPath
                : (string.IsNullOrEmpty(preRegisteredProxyUrl)
                    ? LocalStreamProxy.Instance.Register(source, remotePath, fileName, knownSize)
                    : preRegisteredProxyUrl);

            // Register before invoking loadfile so FileLoaded sees the logical identity immediately.
            RegisterRuntimeEntry(runtimePath, source.Id, source.DisplayName, remotePath, fileName, isDirect, savedState);

            string options = BuildLoadFileOptions(fileName, includeForceMediaTitle: !isDirect, state: savedState);
            Core.CommandV("loadfile", runtimePath, flags, "-1", options);

            if (!isDirect)
            {
                string title = string.IsNullOrWhiteSpace(fileName) ? "Remote Media" : fileName;
                int count = Core.GetPropertyInt("playlist-count");
                if (count > 0)
                {
                    int entryIdx = count - 1;
                    if (string.Equals(Core.GetPropertyString($"playlist/{entryIdx}/filename"), runtimePath, StringComparison.OrdinalIgnoreCase))
                        Core.SetPropertyString($"playlist/{entryIdx}/title", title);
                }
            }
        }

        public static void LoadSubtitleItem(RemoteSource source, RemoteFileItem subtitleItem)
        {
            if (source == null || subtitleItem == null || subtitleItem.IsDirectory)
                return;

            using (IRemoteFileClient client = RemoteClientFactory.Create(source))
            {
                client.PrepareDirectPlay(subtitleItem.FullPath);
                string directPath = client.TryGetDirectPlayPath(subtitleItem.FullPath);
                if (!string.IsNullOrEmpty(directPath))
                {
                    Core.CommandV("sub-add", directPath, "select", subtitleItem.Name);
                    return;
                }
            }

            string proxyUrl = LocalStreamProxy.Instance.Register(source, subtitleItem.FullPath, subtitleItem.Name, subtitleItem.Size);
            Core.CommandV("sub-add", proxyUrl, "select", subtitleItem.Name);
        }

        public static List<RemoteFileItem> FindMatchingSubtitles(RemoteFileItem videoItem, IReadOnlyList<RemoteFileItem> directoryItems)
        {
            var matched = new List<RemoteFileItem>();
            if (videoItem == null || videoItem.IsDirectory || directoryItems == null)
                return matched;

            string stem = Path.GetFileNameWithoutExtension(videoItem.Name ?? "");
            if (string.IsNullOrEmpty(stem))
                return matched;

            foreach (RemoteFileItem item in directoryItems)
            {
                if (item == null || item.IsDirectory || !item.IsSubtitle)
                    continue;

                string subStem = Path.GetFileNameWithoutExtension(item.Name ?? "");
                if (string.IsNullOrEmpty(subStem))
                    continue;

                if (string.Equals(subStem, stem, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(item);
                    continue;
                }

                if (subStem.Length > stem.Length &&
                    subStem.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
                {
                    char sep = subStem[stem.Length];
                    if (sep == '.' || sep == '_' || sep == '-' || sep == ' ')
                        matched.Add(item);
                }
            }

            return matched;
        }

        static void RegisterMatchingSubtitles(
            RemoteSource source,
            RemoteFileItem mediaItem,
            string mediaProxyUrl,
            IReadOnlyList<RemoteFileItem> directoryItems,
            bool enabled)
        {
            if (!enabled)
            {
                PendingSubtitles.TryRemove(mediaProxyUrl, out _);
                return;
            }

            List<RemoteFileItem> matched = FindMatchingSubtitles(mediaItem, directoryItems);
            if (matched.Count == 0)
            {
                PendingSubtitles.TryRemove(mediaProxyUrl, out _);
                return;
            }

            var list = new List<PendingSubEntry>(matched.Count);
            foreach (RemoteFileItem sub in matched)
            {
                string subUrl = LocalStreamProxy.Instance.Register(source, sub.FullPath, sub.Name, sub.Size);
                list.Add(new PendingSubEntry { Url = subUrl, Title = sub.Name });
            }

            PendingSubtitles[mediaProxyUrl] = list;
        }

        static void OnCoreFileLoaded()
        {
            try
            {
                string currentPath = Core.GetPropertyString("path");
                if (string.IsNullOrEmpty(currentPath))
                    return;

                string currentKey = NormalizeRuntimeKey(currentPath);

                lock (EnrichLock)
                {
                    _lastLoadedKey = currentKey;
                    if (_fileLoadedTcs != null && string.Equals(_pendingLoadedKey, currentKey, StringComparison.OrdinalIgnoreCase))
                    {
                        _fileLoadedTcs.TrySetResult(true);
                        _fileLoadedTcs = null;
                        _pendingLoadedKey = null;
                    }
                }

                RemoteRuntimeEntry nextEntry = null;
                RuntimeEntries.TryGetValue(currentKey, out nextEntry);

                RemotePlaybackState prevToFlush = null;
                lock (StateLock)
                {
                    if (_activeEntry != null &&
                        (nextEntry == null || !string.Equals(_activeEntry.RuntimePath, nextEntry.RuntimePath, StringComparison.OrdinalIgnoreCase)))
                    {
                        prevToFlush = BuildPendingFlushUnlocked();
                    }

                    _activeEntry = nextEntry;
                    _playbackReadyForSave = false;
                    _snapshotDirty = false;
                    if (nextEntry != null)
                    {
                        _snapshotPos = nextEntry.InitialPositionSeconds;
                        _snapshotAid = "";
                        _snapshotSid = nextEntry.SavedSid ?? "";
                        _snapshotExtSub = nextEntry.SavedExternalSubtitleName ?? "";
                    }
                    else
                    {
                        _snapshotPos = 0;
                        _snapshotAid = "";
                        _snapshotSid = "";
                        _snapshotExtSub = "";
                    }
                }

                if (prevToFlush != null && App.SavePositionOnQuit)
                    SafeUpsertState(prevToFlush);

                if (PendingSubtitles.TryGetValue(currentPath, out List<PendingSubEntry> subs) && subs != null && subs.Count > 0)
                {
                    bool explicitlyOff = nextEntry != null &&
                                         string.Equals((nextEntry.SavedSid ?? "").Trim(), "no", StringComparison.OrdinalIgnoreCase);
                    string savedExt = nextEntry?.SavedExternalSubtitleName ?? "";

                    foreach (PendingSubEntry sub in subs)
                    {
                        bool isSaved = !explicitlyOff &&
                                       !string.IsNullOrWhiteSpace(savedExt) &&
                                       string.Equals(sub.Title, savedExt, StringComparison.OrdinalIgnoreCase);

                        int existingId = FindExistingSubtitleTrackId(sub.Title, sub.Url);
                        if (existingId > 0)
                        {
                            if (isSaved)
                                Core.SetPropertyInt("sid", existingId);
                        }
                        else
                        {
                            Core.CommandV("sub-add", sub.Url, isSaved ? "select" : "auto", sub.Title);
                        }
                    }

                    if (explicitlyOff)
                        Core.SetPropertyString("sid", "no");

                    if (nextEntry != null)
                        nextEntry.PendingExternalSubtitleRestore = false;
                }
                else if (nextEntry != null && nextEntry.IsDirectPlay && !string.IsNullOrWhiteSpace(nextEntry.SavedExternalSubtitleName))
                {
                    int existingId = FindExistingSubtitleTrackId(nextEntry.SavedExternalSubtitleName, null);
                    if (existingId > 0)
                    {
                        Core.SetPropertyInt("sid", existingId);
                        nextEntry.PendingExternalSubtitleRestore = false;
                    }
                }
            }
            catch { }
        }

        static void OnCorePlaybackRestart()
        {
            lock (StateLock)
            {
                if (_activeEntry != null)
                    _playbackReadyForSave = true;
            }
        }

        static void OnCoreSeek()
        {
            try
            {
                CaptureActiveSnapshot(markReady: true);
                FlushSnapshotIfDue(force: true);
            }
            catch { }
        }

        static void OnCorePause()
        {
            try
            {
                if (Core.Paused)
                {
                    CaptureActiveSnapshot(markReady: false);
                    FlushSnapshotIfDue(force: true);
                }
            }
            catch { }
        }

        static void OnCoreEndFile(mpv_end_file_reason reason)
        {
            try
            {
                RemoteRuntimeEntry endedEntry;
                RemotePlaybackState stateToSave = null;

                lock (StateLock)
                {
                    endedEntry = _activeEntry;
                    if (endedEntry != null && reason != mpv_end_file_reason.MPV_END_FILE_REASON_EOF)
                        stateToSave = BuildPendingFlushUnlocked();

                    _activeEntry = null;
                    _playbackReadyForSave = false;
                    _snapshotDirty = false;
                }

                if (endedEntry != null)
                {
                    lock (EnrichLock)
                    {
                        if (string.Equals(_lastLoadedKey, endedEntry.RuntimePath, StringComparison.OrdinalIgnoreCase))
                            _lastLoadedKey = null;

                        if (_fileLoadedTcs != null && string.Equals(_pendingLoadedKey, endedEntry.RuntimePath, StringComparison.OrdinalIgnoreCase))
                        {
                            _fileLoadedTcs.TrySetResult(false);
                            _fileLoadedTcs = null;
                            _pendingLoadedKey = null;
                        }
                    }
                }

                if (endedEntry == null || !App.SavePositionOnQuit)
                    return;

                if (reason == mpv_end_file_reason.MPV_END_FILE_REASON_EOF)
                    RemotePlaybackStateStore.ClearPosition(endedEntry.SourceId, endedEntry.RemotePath);
                else if (stateToSave != null)
                    SafeUpsertState(stateToSave);
            }
            catch { }
        }

        static void OnCoreShutdown()
        {
            try
            {
                CancelEnrichment();
                FlushActivePlaybackState();

                Timer timer = Interlocked.Exchange(ref _sampleTimer, null);
                if (timer != null)
                    timer.Dispose();
            }
            catch { }
        }

        static void OnSampleTimerTick(object state)
        {
            if (Interlocked.Exchange(ref _sampleBusy, 1) != 0)
                return;

            try
            {
                CaptureActiveSnapshot(markReady: false);
                FlushSnapshotIfDue(force: false);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _sampleBusy, 0);
            }
        }

        public static void FlushActivePlaybackState(bool forceSave = false)
        {
            try
            {
                if (!forceSave && !App.SavePositionOnQuit)
                    return;

                CaptureActiveSnapshot(markReady: false);
                FlushSnapshotIfDue(force: true, ignoreGlobalDisable: forceSave);
            }
            catch { }
        }

        static void CaptureActiveSnapshot(bool markReady)
        {
            if (Core.Handle == IntPtr.Zero)
                return;

            RemoteRuntimeEntry entry;
            lock (StateLock)
            {
                entry = _activeEntry;
            }

            if (entry == null)
                return;

            string livePath = NormalizeRuntimeKey(Core.GetPropertyString("path"));
            if (!string.Equals(livePath, entry.RuntimePath, StringComparison.OrdinalIgnoreCase))
                return;

            double pos = Core.GetPropertyDouble("time-pos", false);
            string aid = Core.GetPropertyString("aid") ?? "";
            string sid = Core.GetPropertyString("sid") ?? "";
            string extSubName = GetSelectedExternalSubtitleName();

            lock (StateLock)
            {
                if (_activeEntry == null || !string.Equals(_activeEntry.RuntimePath, entry.RuntimePath, StringComparison.OrdinalIgnoreCase))
                    return;

                if (markReady || (!double.IsNaN(pos) && !double.IsInfinity(pos) && pos >= MinResumeSeconds))
                    _playbackReadyForSave = true;

                if (!double.IsNaN(pos) && !double.IsInfinity(pos) && pos >= 0)
                {
                    if (_playbackReadyForSave || pos >= MinResumeSeconds || _activeEntry.InitialPositionSeconds <= MinResumeSeconds)
                        _snapshotPos = pos;
                }

                if (!string.IsNullOrWhiteSpace(aid))
                    _snapshotAid = aid.Trim();

                if (!string.IsNullOrWhiteSpace(sid))
                {
                    if (ShouldPreservePendingExternalSubtitle(_activeEntry.PendingExternalSubtitleRestore, sid, extSubName))
                    {
                        // Keep saved external subtitle name intact until async enrichment completes
                        // or the user explicitly turns subtitles off / selects another external subtitle.
                        if (!string.IsNullOrWhiteSpace(_activeEntry.SavedExternalSubtitleName))
                            _snapshotExtSub = _activeEntry.SavedExternalSubtitleName;
                    }
                    else
                    {
                        _activeEntry.PendingExternalSubtitleRestore = false;
                        _snapshotSid = sid.Trim();
                        _snapshotExtSub = string.Equals(_snapshotSid, "no", StringComparison.OrdinalIgnoreCase)
                            ? ""
                            : (extSubName ?? "");
                    }
                }

                _snapshotDirty = true;
            }
        }

        static void FlushSnapshotIfDue(bool force, bool ignoreGlobalDisable = false)
        {
            if (!ignoreGlobalDisable && !App.SavePositionOnQuit)
                return;

            RemotePlaybackState stateToSave = null;
            DateTime now = DateTime.UtcNow;

            lock (StateLock)
            {
                if (_activeEntry == null || !_snapshotDirty)
                    return;

                if (!force && (now - _lastFlushUtc).TotalSeconds < ThrottleFlushSeconds)
                    return;

                stateToSave = BuildPendingFlushUnlocked();
                if (stateToSave != null)
                {
                    _snapshotDirty = false;
                    _lastFlushUtc = now;
                }
            }

            if (stateToSave != null)
                SafeUpsertState(stateToSave);
        }

        static RemotePlaybackState BuildPendingFlushUnlocked()
        {
            if (_activeEntry == null || !_snapshotDirty)
                return null;

            double pos = _snapshotPos;
            if (double.IsNaN(pos) || double.IsInfinity(pos) || pos < 0)
                pos = 0;

            if (!_playbackReadyForSave && _activeEntry.InitialPositionSeconds > MinResumeSeconds && pos < MinResumeSeconds)
                pos = _activeEntry.InitialPositionSeconds;

            return new RemotePlaybackState
            {
                SourceId = _activeEntry.SourceId,
                RemotePath = _activeEntry.RemotePath,
                PositionSeconds = pos,
                Aid = _snapshotAid ?? "",
                Sid = _snapshotSid ?? "",
                ExternalSubtitleName = _snapshotExtSub ?? "",
                LastUpdatedUtcTicks = DateTime.UtcNow.Ticks
            };
        }

        static void SafeUpsertState(RemotePlaybackState state)
        {
            try
            {
                RemotePlaybackStateStore.Upsert(state);
            }
            catch (Exception ex)
            {
                Terminal.WriteError("Failed to save remote playback state: " + ex.Message);
            }
        }

        static string GetSelectedExternalSubtitleName()
        {
            try
            {
                int count = Core.GetPropertyInt("track-list/count");
                for (int i = 0; i < count; i++)
                {
                    if (!string.Equals(Core.GetPropertyString($"track-list/{i}/type"), "sub", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!Core.GetPropertyBool($"track-list/{i}/selected"))
                        continue;

                    if (!Core.GetPropertyBool($"track-list/{i}/external"))
                        return "";

                    string title = Core.GetPropertyString($"track-list/{i}/title");
                    if (!string.IsNullOrWhiteSpace(title))
                        return title.Trim();

                    string extFile = Core.GetPropertyString($"track-list/{i}/external-filename");
                    if (!string.IsNullOrWhiteSpace(extFile))
                    {
                        string name = extFile.Replace('\\', '/');
                        int slash = name.LastIndexOf('/');
                        if (slash >= 0)
                            name = name.Substring(slash + 1);
                        try { name = Uri.UnescapeDataString(name); } catch { }
                        return name.Trim();
                    }

                    return "";
                }
            }
            catch { }

            return "";
        }

        static void ShowOsdSafe(string text)
        {
            try
            {
                if (Core.Handle != IntPtr.Zero && !string.IsNullOrEmpty(text))
                    Core.CommandV("show-text", text);
            }
            catch { }
        }
    }
}
