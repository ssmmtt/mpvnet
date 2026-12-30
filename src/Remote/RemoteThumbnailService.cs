using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using static libmpv;
using static mpvnet.Global;

namespace mpvnet.Remote
{
    public sealed class RemoteThumbnailService : IDisposable
    {
        public const int DefaultMaxSize = 256;
        public const int MemoryCacheCapacity = 300;
        public const long MaxImageBytes = 25L * 1024 * 1024;
        public const long MaxDiskCacheBytes = 500L * 1024 * 1024;
        public const int MaxDiskCacheAgeDays = 365;
        public const int DiskTouchThrottleHours = 24;
        public const int StaleTempFileAgeHours = 1;
        static readonly long UnixEpochTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        public struct DiskCacheStats
        {
            public int FileCount;
            public long TotalBytes;
        }

        public struct FrameQuality
        {
            public double MeanLuma;
            public double StdLuma;
            public int DynamicRange;
            public double DarkRatio;
            public double BrightRatio;
            public double MeanChroma;
            public double Score;
            public bool IsBadFrame;
        }

        const int JpegQuality = 82;
        const int LightConcurrency = 4;
        const int MpvConcurrencySmb = 2;    // SMB LAN
        const int MpvConcurrencyRemote = 1; // WebDAV / FTP / SFTP (avoid WAN throttling & playback stutter)
        const int HeadlessTimeoutSeconds = 25;
        const int HeadlessFirstAttemptSeconds = 12;
        const int HeadlessSeekAttemptSeconds = 6;
        static readonly string[] FallbackSeekPercents = { "25", "45", "65" };

        sealed class LruMemoryCache
        {
            readonly int _capacity;
            readonly object _sync = new object();
            readonly Dictionary<string, LinkedListNode<KeyValuePair<string, BitmapSource>>> _map =
                new Dictionary<string, LinkedListNode<KeyValuePair<string, BitmapSource>>>(StringComparer.Ordinal);
            readonly LinkedList<KeyValuePair<string, BitmapSource>> _list =
                new LinkedList<KeyValuePair<string, BitmapSource>>();

            public LruMemoryCache(int capacity)
            {
                _capacity = Math.Max(16, capacity);
            }

            public bool TryGet(string key, out BitmapSource value)
            {
                value = null;
                if (string.IsNullOrEmpty(key))
                    return false;

                lock (_sync)
                {
                    LinkedListNode<KeyValuePair<string, BitmapSource>> node;
                    if (!_map.TryGetValue(key, out node))
                        return false;

                    _list.Remove(node);
                    _list.AddFirst(node);
                    value = node.Value.Value;
                    return value != null;
                }
            }

            public void Put(string key, BitmapSource value)
            {
                if (string.IsNullOrEmpty(key) || value == null)
                    return;

                lock (_sync)
                {
                    LinkedListNode<KeyValuePair<string, BitmapSource>> existing;
                    if (_map.TryGetValue(key, out existing))
                    {
                        _list.Remove(existing);
                        _map.Remove(key);
                    }

                    var node = new LinkedListNode<KeyValuePair<string, BitmapSource>>(
                        new KeyValuePair<string, BitmapSource>(key, value));
                    _list.AddFirst(node);
                    _map[key] = node;

                    while (_list.Count > _capacity)
                    {
                        LinkedListNode<KeyValuePair<string, BitmapSource>> last = _list.Last;
                        _list.RemoveLast();
                        if (last != null)
                            _map.Remove(last.Value.Key);
                    }
                }
            }

            public bool Remove(string key)
            {
                if (string.IsNullOrEmpty(key))
                    return false;

                lock (_sync)
                {
                    LinkedListNode<KeyValuePair<string, BitmapSource>> node;
                    if (!_map.TryGetValue(key, out node))
                        return false;

                    _list.Remove(node);
                    _map.Remove(key);
                    return true;
                }
            }

            public void Clear()
            {
                lock (_sync)
                {
                    _map.Clear();
                    _list.Clear();
                }
            }
        }

        sealed class ThumbnailJob
        {
            public long Generation;
            public int Index;
            public RemoteSource Source;
            public RemoteFileItem Item;
            public RemoteFileItem SidecarCover;
            public string CacheKey;
            public int PriorityTier;
            public int DistanceOrder;
            public bool BindUiOnComplete;
        }

        sealed class HeadlessMpvWorker : IDisposable
        {
            IntPtr _mpv;
            IntPtr _renderCtx;
            byte[] _renderBuffer;
            bool _disposed;

            public bool IsFaulted { get; private set; }

            public bool EnsureInitialized()
            {
                if (_disposed)
                    return false;

                if (_mpv != IntPtr.Zero && _renderCtx != IntPtr.Zero)
                    return true;

                DisposeHandles();

                IntPtr handle = IntPtr.Zero;
                IntPtr ctx = IntPtr.Zero;
                GCHandle apiTypePin = default(GCHandle);

                try
                {
                    handle = mpv_create();
                    if (handle == IntPtr.Zero)
                        return false;

                    SetOption(handle, "vo", "libmpv");
                    SetOption(handle, "ao", "null");
                    SetOption(handle, "config", "no");
                    SetOption(handle, "load-scripts", "no");
                    SetOption(handle, "load-stats-overlay", "no");
                    SetOption(handle, "load-console", "no");
                    SetOption(handle, "load-select", "no");
                    SetOption(handle, "load-auto-profiles", "no");
                    SetOption(handle, "load-commands", "no");
                    SetOption(handle, "load-positioning", "no");
                    SetOption(handle, "osc", "no");
                    SetOption(handle, "osd-level", "0");
                    SetOption(handle, "ytdl", "no");
                    SetOption(handle, "sub", "no");
                    SetOption(handle, "sid", "no");
                    SetOption(handle, "aid", "no");
                    SetOption(handle, "hwdec", "no");
                    SetOption(handle, "pause", "yes");
                    SetOption(handle, "keep-open", "yes");
                    SetOption(handle, "idle", "yes");
                    SetOption(handle, "hr-seek", "no");
                    SetOption(handle, "vd-lavc-threads", "1");
                    SetOption(handle, "cache", "no");
                    SetOption(handle, "demuxer-max-bytes", "2MiB");
                    SetOption(handle, "demuxer-max-back-bytes", "256KiB");
                    SetOption(handle, "demuxer-readahead-secs", "0.5");
                    SetOption(handle, "network-timeout", "15");
                    SetOption(handle, "stream-lavf-o", "reconnect=0");
                    SetOption(handle, "audio-display", "embedded-first");
                    SetOption(handle, "terminal", "no");
                    SetOption(handle, "msg-level", "all=no");

                    mpv_error initErr = mpv_initialize(handle);
                    if (initErr < 0)
                    {
                        mpv_terminate_destroy(handle);
                        return false;
                    }

                    byte[] apiTypeBytes = Encoding.UTF8.GetBytes(MPV_RENDER_API_TYPE_SW + "\0");
                    apiTypePin = GCHandle.Alloc(apiTypeBytes, GCHandleType.Pinned);

                    mpv_render_param[] createParams =
                    {
                        new mpv_render_param
                        {
                            type = mpv_render_param_type.MPV_RENDER_PARAM_API_TYPE,
                            data = apiTypePin.AddrOfPinnedObject()
                        },
                        new mpv_render_param
                        {
                            type = mpv_render_param_type.MPV_RENDER_PARAM_INVALID,
                            data = IntPtr.Zero
                        }
                    };

                    mpv_error createErr = mpv_render_context_create(out ctx, handle, createParams);
                    if (createErr < 0 || ctx == IntPtr.Zero)
                    {
                        mpv_terminate_destroy(handle);
                        return false;
                    }

                    _mpv = handle;
                    _renderCtx = ctx;
                    IsFaulted = false;
                    return true;
                }
                catch
                {
                    if (ctx != IntPtr.Zero)
                    {
                        try { mpv_render_context_free(ctx); } catch { }
                    }
                    if (handle != IntPtr.Zero)
                    {
                        try { mpv_terminate_destroy(handle); } catch { }
                    }
                    return false;
                }
                finally
                {
                    if (apiTypePin.IsAllocated)
                        apiTypePin.Free();
                }
            }

            struct ExtractOutcome
            {
                public BitmapSource Bitmap;
                public FrameQuality Quality;
                public bool DefinitiveNoThumb;
                public bool CanRetryFallback;
            }

            public BitmapSource ExtractFrame(string targetUrl, bool isAudio, int maxSize, TimeSpan timeout, CancellationToken ct)
            {
                bool unused;
                return ExtractFrame(targetUrl, isAudio, maxSize, timeout, ct, out unused);
            }

            public BitmapSource ExtractFrame(
                string targetUrl,
                bool isAudio,
                int maxSize,
                TimeSpan timeout,
                CancellationToken ct,
                out bool definitiveNoThumb)
            {
                definitiveNoThumb = false;
                if (string.IsNullOrWhiteSpace(targetUrl) || ct.IsCancellationRequested)
                    return null;

                if (!EnsureInitialized())
                    return null;

                if (isAudio)
                {
                    ExtractOutcome audioOut = ExtractSingleAttempt(targetUrl, "audio-display=embedded-first,start=0", true, maxSize, timeout, ct);
                    definitiveNoThumb = audioOut.DefinitiveNoThumb;
                    return audioOut.Bitmap;
                }

                Stopwatch totalSw = Stopwatch.StartNew();
                TimeSpan firstTimeout = timeout.TotalSeconds > HeadlessFirstAttemptSeconds
                    ? TimeSpan.FromSeconds(HeadlessFirstAttemptSeconds)
                    : timeout;

                ExtractOutcome first = ExtractSingleAttempt(targetUrl, "start=10%", false, maxSize, firstTimeout, ct);
                if (ct.IsCancellationRequested)
                    return first.Bitmap;

                if (first.Bitmap != null)
                {
                    if (!first.Quality.IsBadFrame)
                        return first.Bitmap;

                    // Re-use the already open handle & container index to seek past dark/white/flat frames.
                    double duration = GetDoubleProp(_mpv, "duration");
                    bool seekable = GetFlagProp(_mpv, "seekable");
                    if (!seekable || duration <= 2.0)
                        return first.Bitmap;

                    BitmapSource bestBmp = first.Bitmap;
                    double bestScore = first.Quality.Score;

                    foreach (string pct in FallbackSeekPercents)
                    {
                        if (ct.IsCancellationRequested)
                            break;

                        TimeSpan remaining = timeout - totalSw.Elapsed;
                        if (remaining.TotalMilliseconds < 1500)
                            break;

                        TimeSpan perSeek = remaining.TotalSeconds > HeadlessSeekAttemptSeconds
                            ? TimeSpan.FromSeconds(HeadlessSeekAttemptSeconds)
                            : remaining;

                        FrameQuality candQuality;
                        bool endReached;
                        BitmapSource candBmp = SeekAndRenderCandidate(pct, maxSize, perSeek, ct, out candQuality, out endReached);
                        if (candBmp != null)
                        {
                            if (candQuality.Score > bestScore)
                            {
                                bestBmp = candBmp;
                                bestScore = candQuality.Score;
                            }
                            if (!candQuality.IsBadFrame)
                                return candBmp;
                        }

                        if (endReached)
                            break;
                    }

                    return bestBmp;
                }

                if (!first.CanRetryFallback)
                {
                    definitiveNoThumb = first.DefinitiveNoThumb;
                    return null;
                }

                // If start=10% failed or timed out (e.g. tail moov / MKV Cues seek on WAN WebDAV),
                // recreate a completely fresh mpv handle and render context and retry once from start=0.
                DisposeHandles();
                if (!EnsureInitialized())
                    return null;

                ExtractOutcome retry = ExtractSingleAttempt(targetUrl, "start=0", false, maxSize, timeout, ct);
                if (retry.Bitmap != null)
                    return retry.Bitmap;

                definitiveNoThumb = retry.DefinitiveNoThumb;
                return null;
            }

            public bool ResetAfterFile(int timeoutMs = 1500)
            {
                if (_disposed || IsFaulted || _mpv == IntPtr.Zero || _renderCtx == IntPtr.Zero)
                    return false;

                try
                {
                    if (!DrainPendingEvents())
                    {
                        IsFaulted = true;
                        return false;
                    }

                    if (GetFlagProp(_mpv, "idle-active"))
                    {
                        mpv_render_context_update(_renderCtx);
                        return true;
                    }

                    if (RunCommand(_mpv, "stop") < 0)
                    {
                        IsFaulted = true;
                        return false;
                    }

                    Stopwatch sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < timeoutMs)
                    {
                        IntPtr evtPtr = mpv_wait_event(_mpv, 0.05);
                        if (evtPtr == IntPtr.Zero)
                            continue;

                        mpv_event evt = Marshal.PtrToStructure<mpv_event>(evtPtr);
                        if (evt.event_id == mpv_event_id.MPV_EVENT_SHUTDOWN)
                        {
                            IsFaulted = true;
                            return false;
                        }

                        if (evt.event_id == mpv_event_id.MPV_EVENT_END_FILE)
                        {
                            if (!DrainPendingEvents())
                            {
                                IsFaulted = true;
                                return false;
                            }
                            mpv_render_context_update(_renderCtx);
                            return true;
                        }
                    }

                    IsFaulted = true;
                    return false;
                }
                catch
                {
                    IsFaulted = true;
                    return false;
                }
            }

            bool DrainPendingEvents()
            {
                if (_mpv == IntPtr.Zero)
                    return false;

                while (true)
                {
                    IntPtr evtPtr = mpv_wait_event(_mpv, 0);
                    if (evtPtr == IntPtr.Zero)
                        break;

                    mpv_event evt = Marshal.PtrToStructure<mpv_event>(evtPtr);
                    if (evt.event_id == mpv_event_id.MPV_EVENT_NONE)
                        break;

                    if (evt.event_id == mpv_event_id.MPV_EVENT_SHUTDOWN)
                        return false;
                }

                return true;
            }

            BitmapSource SeekAndRenderCandidate(
                string percentStr,
                int maxSize,
                TimeSpan seekTimeout,
                CancellationToken ct,
                out FrameQuality quality,
                out bool endReached)
            {
                quality = new FrameQuality { IsBadFrame = true, Score = -1000.0 };
                endReached = false;

                if (_mpv == IntPtr.Zero || _renderCtx == IntPtr.Zero || ct.IsCancellationRequested)
                    return null;

                if (!DrainPendingEvents())
                {
                    IsFaulted = true;
                    endReached = true;
                    return null;
                }

                Stopwatch sw = Stopwatch.StartNew();
                mpv_error cmdErr = RunCommand(_mpv, "seek", percentStr, "absolute-percent+keyframes");
                if (cmdErr < 0)
                {
                    IsFaulted = true;
                    endReached = true;
                    return null;
                }

                bool playbackRestarted = false;
                long playbackRestartedAtMs = -1;
                int srcW = 0;
                int srcH = 0;
                bool hasUpdateFrame = false;

                while (sw.Elapsed < seekTimeout)
                {
                    if (ct.IsCancellationRequested)
                    {
                        IsFaulted = true;
                        return null;
                    }

                    IntPtr evtPtr = mpv_wait_event(_mpv, 0.05);
                    if (evtPtr != IntPtr.Zero)
                    {
                        mpv_event evt = Marshal.PtrToStructure<mpv_event>(evtPtr);
                        if (evt.event_id == mpv_event_id.MPV_EVENT_SHUTDOWN)
                        {
                            IsFaulted = true;
                            endReached = true;
                            return null;
                        }

                        if (evt.event_id == mpv_event_id.MPV_EVENT_END_FILE)
                        {
                            endReached = true;
                            return null;
                        }

                        if (evt.event_id == mpv_event_id.MPV_EVENT_VIDEO_RECONFIG)
                        {
                            QueryVideoDimensions(_mpv, out srcW, out srcH);
                        }
                        else if (evt.event_id == mpv_event_id.MPV_EVENT_PLAYBACK_RESTART)
                        {
                            playbackRestarted = true;
                            playbackRestartedAtMs = sw.ElapsedMilliseconds;
                            QueryVideoDimensions(_mpv, out srcW, out srcH);
                        }
                    }

                    if (playbackRestarted)
                    {
                        if (srcW <= 0 || srcH <= 0)
                            QueryVideoDimensions(_mpv, out srcW, out srcH);

                        ulong flags = mpv_render_context_update(_renderCtx);
                        if ((flags & MPV_RENDER_UPDATE_FRAME) != 0)
                            hasUpdateFrame = true;

                        if (srcW > 0 && srcH > 0 &&
                            (hasUpdateFrame || (playbackRestartedAtMs >= 0 && sw.ElapsedMilliseconds - playbackRestartedAtMs >= 150)))
                        {
                            return RenderToBitmap(srcW, srcH, maxSize, out quality);
                        }
                    }
                }

                IsFaulted = true;
                endReached = true;
                return null;
            }

            ExtractOutcome ExtractSingleAttempt(
                string targetUrl,
                string options,
                bool isAudio,
                int maxSize,
                TimeSpan timeout,
                CancellationToken ct)
            {
                var outcome = new ExtractOutcome();
                Stopwatch sw = Stopwatch.StartNew();

                try
                {
                    if (!DrainPendingEvents())
                    {
                        IsFaulted = true;
                        return outcome;
                    }

                    // Clear any stale frame-update flag before loading a new stream.
                    mpv_render_context_update(_renderCtx);

                    mpv_error cmdErr = RunCommand(_mpv, "loadfile", targetUrl, "replace", "-1", options);
                    if (cmdErr < 0)
                    {
                        IsFaulted = true;
                        return outcome;
                    }

                    bool fileStarted = false;
                    bool fileLoaded = false;
                    bool playbackRestarted = false;
                    long fileLoadedAtMs = -1;
                    long playbackRestartedAtMs = -1;
                    int srcW = 0;
                    int srcH = 0;
                    bool hasUpdateFrame = false;

                    while (sw.Elapsed < timeout)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            IsFaulted = true;
                            return outcome;
                        }

                        IntPtr evtPtr = mpv_wait_event(_mpv, 0.05);
                        if (evtPtr != IntPtr.Zero)
                        {
                            mpv_event evt = Marshal.PtrToStructure<mpv_event>(evtPtr);
                            if (evt.event_id == mpv_event_id.MPV_EVENT_SHUTDOWN)
                            {
                                IsFaulted = true;
                                return outcome;
                            }

                            if (evt.event_id == mpv_event_id.MPV_EVENT_START_FILE)
                            {
                                fileStarted = true;
                                continue;
                            }

                            // Ignore any stray events belonging to a prior stream before START_FILE arrives.
                            if (!fileStarted)
                                continue;

                            if (evt.event_id == mpv_event_id.MPV_EVENT_END_FILE)
                            {
                                if (!hasUpdateFrame)
                                {
                                    outcome.CanRetryFallback = !isAudio;
                                    outcome.DefinitiveNoThumb = isAudio;
                                }
                                return outcome;
                            }

                            if (evt.event_id == mpv_event_id.MPV_EVENT_FILE_LOADED)
                            {
                                fileLoaded = true;
                                fileLoadedAtMs = sw.ElapsedMilliseconds;
                                QueryVideoDimensions(_mpv, out srcW, out srcH);

                                // For audio files, check vid track explicitly before aborting so attached_pic
                                // has a brief window to emit VIDEO_RECONFIG on slower remote streams.
                                if (isAudio && (srcW <= 0 || srcH <= 0))
                                {
                                    string vid = GetStringProp(_mpv, "vid");
                                    if (string.IsNullOrEmpty(vid) || string.Equals(vid, "no", StringComparison.OrdinalIgnoreCase))
                                    {
                                        outcome.DefinitiveNoThumb = true;
                                        return outcome;
                                    }
                                }
                            }
                            else if (evt.event_id == mpv_event_id.MPV_EVENT_VIDEO_RECONFIG)
                            {
                                QueryVideoDimensions(_mpv, out srcW, out srcH);
                            }
                            else if (evt.event_id == mpv_event_id.MPV_EVENT_PLAYBACK_RESTART)
                            {
                                playbackRestarted = true;
                                playbackRestartedAtMs = sw.ElapsedMilliseconds;
                                QueryVideoDimensions(_mpv, out srcW, out srcH);
                            }
                        }

                        if (!fileStarted)
                            continue;

                        if (fileLoaded && playbackRestarted)
                        {
                            if (srcW <= 0 || srcH <= 0)
                                QueryVideoDimensions(_mpv, out srcW, out srcH);

                            ulong flags = mpv_render_context_update(_renderCtx);
                            if ((flags & MPV_RENDER_UPDATE_FRAME) != 0)
                                hasUpdateFrame = true;

                            if (srcW > 0 && srcH > 0 &&
                                (hasUpdateFrame || (playbackRestartedAtMs >= 0 && sw.ElapsedMilliseconds - playbackRestartedAtMs >= 150)))
                            {
                                FrameQuality q;
                                outcome.Bitmap = RenderToBitmap(srcW, srcH, maxSize, out q);
                                outcome.Quality = q;
                                return outcome;
                            }
                        }

                        if (isAudio && fileLoaded && (srcW <= 0 || srcH <= 0) &&
                            fileLoadedAtMs >= 0 && sw.ElapsedMilliseconds - fileLoadedAtMs > 600)
                        {
                            outcome.DefinitiveNoThumb = true;
                            return outcome;
                        }
                    }

                    IsFaulted = true;
                    outcome.CanRetryFallback = !isAudio;
                    return outcome;
                }
                catch
                {
                    IsFaulted = true;
                    return outcome;
                }
            }

            byte[] EnsureRenderBuffer(int requiredBytes)
            {
                if (_renderBuffer == null || _renderBuffer.Length < requiredBytes)
                    _renderBuffer = new byte[requiredBytes];
                return _renderBuffer;
            }

            BitmapSource RenderToBitmap(int srcW, int srcH, int maxSize, out FrameQuality quality)
            {
                quality = new FrameQuality { IsBadFrame = true, Score = -1000.0 };
                int targetW;
                int targetH;
                ComputeFitSize(srcW, srcH, maxSize, out targetW, out targetH);

                // 64-byte aligned stride for libmpv SW SIMD renderer.
                int stride = (targetW * 4 + 63) & ~63;
                byte[] pixels = EnsureRenderBuffer(stride * targetH);
                int[] sizeBox = { targetW, targetH };
                byte[] formatBytes = Encoding.UTF8.GetBytes("bgr0\0");
                // CRITICAL ABI: MPV_RENDER_PARAM_SW_STRIDE expects size_t* (pointer to stride), not raw integer.
                IntPtr[] strideBox = { new IntPtr(stride) };

                GCHandle sizePin = default(GCHandle);
                GCHandle formatPin = default(GCHandle);
                GCHandle stridePin = default(GCHandle);
                GCHandle pixelsPin = default(GCHandle);

                try
                {
                    sizePin = GCHandle.Alloc(sizeBox, GCHandleType.Pinned);
                    formatPin = GCHandle.Alloc(formatBytes, GCHandleType.Pinned);
                    stridePin = GCHandle.Alloc(strideBox, GCHandleType.Pinned);
                    pixelsPin = GCHandle.Alloc(pixels, GCHandleType.Pinned);

                    mpv_render_param[] renderParams =
                    {
                        new mpv_render_param
                        {
                            type = mpv_render_param_type.MPV_RENDER_PARAM_SW_SIZE,
                            data = sizePin.AddrOfPinnedObject()
                        },
                        new mpv_render_param
                        {
                            type = mpv_render_param_type.MPV_RENDER_PARAM_SW_FORMAT,
                            data = formatPin.AddrOfPinnedObject()
                        },
                        new mpv_render_param
                        {
                            type = mpv_render_param_type.MPV_RENDER_PARAM_SW_STRIDE,
                            data = stridePin.AddrOfPinnedObject()
                        },
                        new mpv_render_param
                        {
                            type = mpv_render_param_type.MPV_RENDER_PARAM_SW_POINTER,
                            data = pixelsPin.AddrOfPinnedObject()
                        },
                        new mpv_render_param
                        {
                            type = mpv_render_param_type.MPV_RENDER_PARAM_INVALID,
                            data = IntPtr.Zero
                        }
                    };

                    mpv_error err = mpv_render_context_render(_renderCtx, renderParams);
                    if (err < 0)
                        return null;
                }
                finally
                {
                    if (pixelsPin.IsAllocated) pixelsPin.Free();
                    if (stridePin.IsAllocated) stridePin.Free();
                    if (formatPin.IsAllocated) formatPin.Free();
                    if (sizePin.IsAllocated) sizePin.Free();
                }

                quality = EvaluateFrameQuality(pixels, targetW, targetH, stride);

                BitmapSource bmp = BitmapSource.Create(
                    targetW,
                    targetH,
                    96,
                    96,
                    PixelFormats.Bgr32,
                    null,
                    pixels,
                    stride);

                if (bmp.CanFreeze)
                    bmp.Freeze();

                return bmp;
            }

            static void SetOption(IntPtr handle, string name, string value)
            {
                mpv_set_option_string(handle, GetUtf8Bytes(name), GetUtf8Bytes(value));
            }

            static void QueryVideoDimensions(IntPtr handle, out int width, out int height)
            {
                width = GetIntProp(handle, "dwidth");
                height = GetIntProp(handle, "dheight");
                if (width <= 0 || height <= 0)
                {
                    width = GetIntProp(handle, "video-params/w");
                    height = GetIntProp(handle, "video-params/h");
                }
            }

            static int GetIntProp(IntPtr handle, string name)
            {
                long val;
                if (mpv_get_property(handle, GetUtf8Bytes(name), mpv_format.MPV_FORMAT_INT64, out val) == mpv_error.MPV_ERROR_SUCCESS)
                    return (int)Math.Max(0, Math.Min(int.MaxValue, val));
                return 0;
            }

            static double GetDoubleProp(IntPtr handle, string name)
            {
                double val;
                if (mpv_get_property(handle, GetUtf8Bytes(name), mpv_format.MPV_FORMAT_DOUBLE, out val) == mpv_error.MPV_ERROR_SUCCESS)
                    return val;
                return 0.0;
            }

            static bool GetFlagProp(IntPtr handle, string name)
            {
                int val;
                if (mpv_get_property(handle, GetUtf8Bytes(name), mpv_format.MPV_FORMAT_FLAG, out val) == mpv_error.MPV_ERROR_SUCCESS)
                    return val != 0;
                return false;
            }

            static string GetStringProp(IntPtr handle, string name)
            {
                IntPtr ptr;
                if (mpv_get_property(handle, GetUtf8Bytes(name), mpv_format.MPV_FORMAT_STRING, out ptr) == mpv_error.MPV_ERROR_SUCCESS &&
                    ptr != IntPtr.Zero)
                {
                    try { return ConvertFromUtf8(ptr); }
                    finally { mpv_free(ptr); }
                }
                return "";
            }

            static mpv_error RunCommand(IntPtr handle, params string[] args)
            {
                if (handle == IntPtr.Zero || args == null || args.Length == 0)
                    return mpv_error.MPV_ERROR_INVALID_PARAMETER;

                IntPtr[] ptrs = new IntPtr[args.Length + 1];
                GCHandle[] pins = new GCHandle[args.Length];
                GCHandle arrayPin = default(GCHandle);

                try
                {
                    for (int i = 0; i < args.Length; i++)
                    {
                        byte[] bytes = GetUtf8Bytes(args[i] ?? "");
                        pins[i] = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                        ptrs[i] = pins[i].AddrOfPinnedObject();
                    }
                    ptrs[args.Length] = IntPtr.Zero;
                    arrayPin = GCHandle.Alloc(ptrs, GCHandleType.Pinned);
                    return mpv_command(handle, arrayPin.AddrOfPinnedObject());
                }
                finally
                {
                    if (arrayPin.IsAllocated) arrayPin.Free();
                    for (int i = 0; i < pins.Length; i++)
                        if (pins[i].IsAllocated) pins[i].Free();
                }
            }

            void DisposeHandles()
            {
                // Always free render context BEFORE destroying mpv handle.
                if (_renderCtx != IntPtr.Zero)
                {
                    try { mpv_render_context_free(_renderCtx); } catch { }
                    _renderCtx = IntPtr.Zero;
                }

                if (_mpv != IntPtr.Zero)
                {
                    try { mpv_terminate_destroy(_mpv); } catch { }
                    _mpv = IntPtr.Zero;
                }

                _renderBuffer = null;
            }

            public void Dispose()
            {
                if (_disposed)
                    return;

                _disposed = true;
                DisposeHandles();
            }
        }

        const int WorkerPoolIdleDisposeMs = 10000;

        readonly Dispatcher _dispatcher;
        readonly LruMemoryCache _memoryCache = new LruMemoryCache(MemoryCacheCapacity);
        readonly ConcurrentDictionary<string, byte> _negativeCache = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        readonly SemaphoreSlim _lightGate = new SemaphoreSlim(LightConcurrency, LightConcurrency);
        readonly SemaphoreSlim _mpvFastGate = new SemaphoreSlim(MpvConcurrencySmb, MpvConcurrencySmb);
        readonly SemaphoreSlim _mpvSlowGate = new SemaphoreSlim(MpvConcurrencyRemote, MpvConcurrencyRemote);
        readonly object _workerPoolLock = new object();
        readonly Stack<HeadlessMpvWorker> _workerPool = new Stack<HeadlessMpvWorker>();
        Timer _workerIdleTimer;
        readonly object _queueLock = new object();
        readonly object _pruneLock = new object();

        List<ThumbnailJob> _pendingJobs = new List<ThumbnailJob>();
        List<ThumbnailJob> _heavyPendingJobs = new List<ThumbnailJob>();
        HashSet<string> _inFlightKeys = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> _heavyInFlightKeys = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> _sessionFailedKeys = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> _prefetchedKeys = new HashSet<string>(StringComparer.Ordinal);
        int _lastBufferStart;
        int _lastBufferEnd;
        int _lastMediaCount;
        CancellationTokenSource _sessionCts;
        long _generation;
        RemoteSource _activeSource;
        Dictionary<string, RemoteFileItem> _coverLookup = new Dictionary<string, RemoteFileItem>(StringComparer.OrdinalIgnoreCase);
        DateTime _lastPruneUtc = DateTime.MinValue;
        int _pumpActive;
        int _heavyPumpActive;
        bool _disposed;

        public string DiskCacheDirectory { get; }

        public RemoteThumbnailService(Dispatcher dispatcher, string diskCacheDirectory = null)
        {
            _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;
            DiskCacheDirectory = string.IsNullOrWhiteSpace(diskCacheDirectory)
                ? GetDefaultDiskCacheDirectory()
                : diskCacheDirectory;
        }

        public static string GetDefaultDiskCacheDirectory()
        {
            return Path.Combine(Core.ConfigFolder, "cache", "remote-thumbs");
        }

        public static string ExtractNormalizedFileName(string fullPath)
        {
            string normPath = RemoteSource.NormalizeUnixPath(fullPath);
            if (string.IsNullOrEmpty(normPath) || normPath == "/")
                return "";

            int idx = normPath.LastIndexOf('/');
            string name = idx >= 0 ? normPath.Substring(idx + 1) : normPath;
            return (name ?? "").Trim().ToLowerInvariant();
        }

        public static long? ToUtcUnixSeconds(DateTime? modifiedTime)
        {
            if (!modifiedTime.HasValue)
                return null;

            DateTime utc = modifiedTime.Value.ToUniversalTime();
            long diff = utc.Ticks - UnixEpochTicks;
            if (diff >= 0)
                return diff / TimeSpan.TicksPerSecond;

            long q = diff / TimeSpan.TicksPerSecond;
            long r = diff % TimeSpan.TicksPerSecond;
            return r == 0 ? q : q - 1;
        }

        public static string ComputeCacheKey(
            string sourceId,
            string fullPath,
            long size,
            DateTime? modifiedTime,
            RemoteFileItem sidecarCover = null)
        {
            string normPath = RemoteSource.NormalizeUnixPath(fullPath);
            string fileNameLower = ExtractNormalizedFileName(normPath);
            long? unixSec = ToUtcUnixSeconds(modifiedTime);
            bool canShare = size > 0 && unixSec.HasValue && !string.IsNullOrEmpty(fileNameLower);

            string coverNormPath = "";
            string coverNameLower = "";
            long coverSize = 0;
            long? coverSec = null;

            if (sidecarCover != null)
            {
                string rawCoverPath = string.IsNullOrWhiteSpace(sidecarCover.FullPath)
                    ? sidecarCover.Name
                    : sidecarCover.FullPath;
                coverNormPath = RemoteSource.NormalizeUnixPath(rawCoverPath);
                coverNameLower = !string.IsNullOrWhiteSpace(sidecarCover.Name)
                    ? sidecarCover.Name.Trim().ToLowerInvariant()
                    : ExtractNormalizedFileName(coverNormPath);
                coverSize = sidecarCover.Size;
                coverSec = ToUtcUnixSeconds(sidecarCover.ModifiedTime);

                if (!(coverSize > 0 && coverSec.HasValue && !string.IsNullOrEmpty(coverNameLower)))
                    canShare = false;
            }

            string raw;
            if (canShare)
            {
                raw = "v4|shared|" + fileNameLower + "|" + size + "|" + unixSec.Value;
                if (sidecarCover != null)
                    raw += "|cover|" + coverNameLower + "|" + coverSize + "|" + coverSec.Value;
            }
            else
            {
                raw = "v4|private|" + (sourceId ?? "") + "|" + normPath + "|" + size + "|" + (unixSec.HasValue ? unixSec.Value : 0L);
                if (sidecarCover != null)
                    raw += "|cover|" + coverNormPath + "|" + coverSize + "|" + (coverSec.HasValue ? coverSec.Value : 0L);
            }

            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static FrameQuality EvaluateFrameQuality(byte[] bgraPixels, int width, int height, int stride)
        {
            if (bgraPixels == null || bgraPixels.Length == 0 || width <= 0 || height <= 0 || stride < width * 4)
                return new FrameQuality { IsBadFrame = true, Score = -1000.0 };

            // Crop outer 15% on each side so corner watermarks and letterbox bars do not skew detection.
            int x0 = 0;
            int x1 = width;
            int y0 = 0;
            int y1 = height;
            if (width >= 20 && height >= 20)
            {
                int mx = (int)(width * 0.15);
                int my = (int)(height * 0.15);
                if (width - mx * 2 > 0 && height - my * 2 > 0)
                {
                    x0 = mx;
                    x1 = width - mx;
                    y0 = my;
                    y1 = height - my;
                }
            }

            int[] hist = new int[256];
            long count = 0;
            long darkCount = 0;
            long brightCount = 0;
            double sumY = 0.0;
            double sumY2 = 0.0;
            double sumChroma = 0.0;

            for (int y = y0; y < y1; y++)
            {
                int rowOffset = y * stride;
                for (int x = x0; x < x1; x++)
                {
                    int idx = rowOffset + x * 4;
                    if (idx + 2 >= bgraPixels.Length)
                        break;

                    int b = bgraPixels[idx];
                    int g = bgraPixels[idx + 1];
                    int r = bgraPixels[idx + 2];

                    int luma = (299 * r + 587 * g + 114 * b) / 1000;
                    if (luma < 0) luma = 0;
                    else if (luma > 255) luma = 255;

                    hist[luma]++;
                    sumY += luma;
                    sumY2 += luma * luma;
                    if (luma < 20) darkCount++;
                    if (luma > 235) brightCount++;

                    int maxC = r >= g ? (r >= b ? r : b) : (g >= b ? g : b);
                    int minC = r <= g ? (r <= b ? r : b) : (g <= b ? g : b);
                    sumChroma += (maxC - minC);
                    count++;
                }
            }

            if (count <= 0)
                return new FrameQuality { IsBadFrame = true, Score = -1000.0 };

            double p05Target = count * 0.05;
            double p95Target = count * 0.95;
            long cum = 0;
            int p05 = -1;
            int p95 = 255;
            for (int v = 0; v < 256; v++)
            {
                cum += hist[v];
                if (p05 < 0 && cum >= p05Target)
                    p05 = v;
                if (cum >= p95Target)
                {
                    p95 = v;
                    break;
                }
            }
            if (p05 < 0) p05 = 0;

            int dynamicRange = Math.Max(0, p95 - p05);
            double meanLuma = sumY / count;
            double variance = Math.Max(0.0, (sumY2 / count) - (meanLuma * meanLuma));
            double stdLuma = Math.Sqrt(variance);
            double darkRatio = (double)darkCount / count;
            double brightRatio = (double)brightCount / count;
            double meanChroma = sumChroma / count;

            bool isBad =
                darkRatio >= 0.88 ||
                (meanLuma < 18.0 && dynamicRange < 35) ||
                brightRatio >= 0.82 ||
                (meanLuma > 232.0 && dynamicRange < 45) ||
                (stdLuma < 14.0 && dynamicRange < 38);

            double darkPenalty = darkRatio > 0.70 ? (darkRatio - 0.70) * 160.0 : 0.0;
            double brightPenalty = brightRatio > 0.70 ? (brightRatio - 0.70) * 160.0 : 0.0;
            double score = stdLuma + 0.5 * dynamicRange + 0.25 * meanChroma - darkPenalty - brightPenalty;

            return new FrameQuality
            {
                MeanLuma = meanLuma,
                StdLuma = stdLuma,
                DynamicRange = dynamicRange,
                DarkRatio = darkRatio,
                BrightRatio = brightRatio,
                MeanChroma = meanChroma,
                Score = score,
                IsBadFrame = isBad
            };
        }

        public static void ComputePrefetchPriority(
            int index,
            int firstVisible,
            int lastVisible,
            int bufferStart,
            int bufferEnd,
            int totalCount,
            out int priorityTier,
            out int distanceOrder)
        {
            if (index >= firstVisible && index <= lastVisible)
            {
                priorityTier = 0;
                distanceOrder = index;
                return;
            }

            if (index >= bufferStart && index <= bufferEnd)
            {
                priorityTier = 1;
                distanceOrder = index;
                return;
            }

            priorityTier = 2;
            if (index > lastVisible)
            {
                distanceOrder = index - lastVisible;
            }
            else
            {
                distanceOrder = Math.Max(0, totalCount - lastVisible) + (firstVisible - index);
            }
        }

        bool ShouldBindUi(ThumbnailJob job)
        {
            if (job == null)
                return false;

            if (job.BindUiOnComplete)
                return true;

            lock (_queueLock)
                return _lastMediaCount <= MemoryCacheCapacity ||
                       (job.Index >= _lastBufferStart && job.Index <= _lastBufferEnd);
        }

        public static void ComputeFitSize(int srcW, int srcH, int maxSize, out int targetW, out int targetH)
        {
            if (maxSize < 16)
                maxSize = 16;

            if (srcW <= 0 || srcH <= 0)
            {
                targetW = Math.Max(2, maxSize);
                targetH = Math.Max(2, maxSize);
                return;
            }

            int maxEdge = Math.Max(srcW, srcH);
            double scale = maxEdge > maxSize ? (double)maxSize / maxEdge : 1.0;
            targetW = Math.Max(2, (int)Math.Round(srcW * scale));
            targetH = Math.Max(2, (int)Math.Round(srcH * scale));
        }

        static BitmapSource DetachBitmapSource(BitmapSource source)
        {
            if (source == null)
                return null;

            int w = source.PixelWidth;
            int h = source.PixelHeight;
            if (w <= 0 || h <= 0)
                return source;

            BitmapSource src = source;
            if (src.Format != PixelFormats.Bgr32 &&
                src.Format != PixelFormats.Bgra32 &&
                src.Format != PixelFormats.Pbgra32)
            {
                src = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            }

            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            src.CopyPixels(pixels, stride, 0);

            BitmapSource detached = BitmapSource.Create(
                w,
                h,
                96,
                96,
                src.Format,
                null,
                pixels,
                stride);

            if (detached.CanFreeze)
                detached.Freeze();

            return detached;
        }

        public static BitmapSource DecodeImageStream(Stream stream, int maxSize = DefaultMaxSize)
        {
            if (stream == null || !stream.CanSeek)
                return null;

            int targetMax = Math.Max(16, maxSize);
            try
            {
                stream.Position = 0;
                int origW = 0;
                int origH = 0;
                BitmapDecoder decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    origW = decoder.Frames[0].PixelWidth;
                    origH = decoder.Frames[0].PixelHeight;
                }

                stream.Position = 0;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (origW > targetMax || origH > targetMax)
                {
                    if (origW >= origH)
                        bi.DecodePixelWidth = targetMax;
                    else
                        bi.DecodePixelHeight = targetMax;
                }
                bi.StreamSource = stream;
                bi.EndInit();

                if (bi.PixelWidth > targetMax || bi.PixelHeight > targetMax)
                    return ResizeBitmapIfNeeded(bi, targetMax);

                return DetachBitmapSource(bi);
            }
            catch
            {
                return null;
            }
        }

        public static BitmapSource DecodeImageBytes(byte[] bytes, int maxSize = DefaultMaxSize)
        {
            if (bytes == null || bytes.Length == 0)
                return null;

            using (var ms = new MemoryStream(bytes, writable: false))
                return DecodeImageStream(ms, maxSize);
        }

        public static BitmapSource ResizeBitmapIfNeeded(BitmapSource source, int maxSize)
        {
            if (source == null)
                return null;

            int w = source.PixelWidth;
            int h = source.PixelHeight;
            if (w <= 0 || h <= 0)
                return source;

            int maxEdge = Math.Max(w, h);
            if (maxEdge <= maxSize)
            {
                if (source.CanFreeze && !source.IsFrozen)
                    source.Freeze();
                return source;
            }

            double scale = (double)maxSize / maxEdge;
            var transformed = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            return DetachBitmapSource(transformed);
        }

        public static string GetDiskCachePath(string cacheDir, string cacheKey)
        {
            return Path.Combine(cacheDir, cacheKey + ".jpg");
        }

        public static BitmapSource TryLoadFromDiskCache(string cacheDir, string cacheKey, int touchThrottleHours = DiskTouchThrottleHours)
        {
            if (string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrWhiteSpace(cacheKey))
                return null;

            string path = GetDiskCachePath(cacheDir, cacheKey);
            if (!File.Exists(path))
                return null;

            try
            {
                BitmapSource detached;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length == 0)
                        return null;

                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    bi.StreamSource = fs;
                    bi.EndInit();
                    detached = DetachBitmapSource(bi);
                }

                // True LRU touch with throttling so frequent hits do not thrash disk metadata.
                try
                {
                    DateTime nowUtc = DateTime.UtcNow;
                    DateTime lastWriteUtc = File.GetLastWriteTimeUtc(path);
                    if (touchThrottleHours <= 0 || (nowUtc - lastWriteUtc).TotalHours >= touchThrottleHours)
                        File.SetLastWriteTimeUtc(path, nowUtc);
                }
                catch { }

                return detached;
            }
            catch
            {
                return null;
            }
        }

        public static bool SaveToDiskCache(string cacheDir, string cacheKey, BitmapSource bitmap, int maxSize = DefaultMaxSize)
        {
            if (string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrWhiteSpace(cacheKey) || bitmap == null)
                return false;

            string targetPath = GetDiskCachePath(cacheDir, cacheKey);
            string tmpPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                Directory.CreateDirectory(cacheDir);
                BitmapSource scaled = ResizeBitmapIfNeeded(bitmap, maxSize);
                var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
                encoder.Frames.Add(BitmapFrame.Create(scaled));

                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(fs);
                }

                if (File.Exists(targetPath))
                    File.Replace(tmpPath, targetPath, null);
                else
                    File.Move(tmpPath, targetPath);

                return true;
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch { }
                return false;
            }
        }

        public static int PruneDiskCache(
            string cacheDir,
            long maxBytes = MaxDiskCacheBytes,
            int maxAgeDays = MaxDiskCacheAgeDays,
            int staleTempAgeHours = StaleTempFileAgeHours)
        {
            if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
                return 0;

            int deleted = 0;
            try
            {
                var dir = new DirectoryInfo(cacheDir);
                DateTime nowUtc = DateTime.UtcNow;

                // 1. Clean up stale temp files left by crashes or aborted writes.
                DateTime tmpCutoff = nowUtc.AddHours(-Math.Max(0, staleTempAgeHours));
                foreach (FileInfo tmp in dir.EnumerateFiles("*.tmp"))
                {
                    if (staleTempAgeHours <= 0 || tmp.LastWriteTimeUtc < tmpCutoff)
                    {
                        try
                        {
                            tmp.Delete();
                            deleted++;
                        }
                        catch { }
                    }
                }

                // 2. Remove entries older than TTL (also cleans externally deleted files & legacy v3 cache).
                List<FileInfo> files = dir.EnumerateFiles("*.jpg")
                    .OrderBy(f => f.LastWriteTimeUtc)
                    .ToList();

                var survivors = new List<FileInfo>(files.Count);
                DateTime ttlCutoff = maxAgeDays > 0 ? nowUtc.AddDays(-maxAgeDays) : DateTime.MinValue;
                long totalBytes = 0;

                foreach (FileInfo f in files)
                {
                    if (maxAgeDays > 0 && f.LastWriteTimeUtc < ttlCutoff)
                    {
                        try
                        {
                            f.Delete();
                            deleted++;
                            continue;
                        }
                        catch { }
                    }

                    survivors.Add(f);
                    totalBytes += f.Length;
                }

                // 3. Enforce disk size cap with true LRU eviction (no file-count cap).
                for (int i = 0; maxBytes > 0 && i < survivors.Count && totalBytes > maxBytes; i++)
                {
                    FileInfo victim = survivors[i];
                    long len = victim.Length;
                    try
                    {
                        victim.Delete();
                        totalBytes -= len;
                        deleted++;
                    }
                    catch { }
                }
            }
            catch { }

            return deleted;
        }

        public static DiskCacheStats GetDiskCacheStats(string cacheDir)
        {
            var stats = new DiskCacheStats();
            if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
                return stats;

            try
            {
                var dir = new DirectoryInfo(cacheDir);
                foreach (FileInfo f in dir.EnumerateFiles("*.jpg"))
                {
                    stats.FileCount++;
                    stats.TotalBytes += f.Length;
                }
            }
            catch { }

            return stats;
        }

        public static int ClearAllDiskCache(string cacheDir)
        {
            if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
                return 0;

            int deletedJpg = 0;
            try
            {
                var dir = new DirectoryInfo(cacheDir);
                foreach (FileInfo f in dir.EnumerateFiles("*.jpg"))
                {
                    try
                    {
                        f.Delete();
                        deletedJpg++;
                    }
                    catch { }
                }

                foreach (FileInfo tmp in dir.EnumerateFiles("*.tmp"))
                {
                    try { tmp.Delete(); }
                    catch { }
                }
            }
            catch { }

            return deletedJpg;
        }

        public Task<int> ClearAllCacheAsync()
        {
            CancelSession();
            _memoryCache.Clear();
            _negativeCache.Clear();
            lock (_queueLock)
            {
                _sessionFailedKeys.Clear();
                _prefetchedKeys.Clear();
            }

            string dir = DiskCacheDirectory;
            return Task.Run(() => ClearAllDiskCache(dir));
        }

        public int InvalidateItems(
            RemoteSource source,
            IReadOnlyList<RemoteFileItem> targetItems,
            IReadOnlyList<RemoteFileItem> allDirectoryItemsBeforeDelete,
            out List<RemoteFileItem> affectedSiblings)
        {
            affectedSiblings = new List<RemoteFileItem>();
            if (source == null || targetItems == null || targetItems.Count == 0)
                return 0;

            Dictionary<string, RemoteFileItem> coverLookup =
                RemoteBrowserSortHelper.BuildCoverLookup(allDirectoryItemsBeforeDelete ?? targetItems);

            var keysToRemove = new HashSet<string>(StringComparer.Ordinal);
            var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deletedImagePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (RemoteFileItem item in targetItems)
            {
                if (item == null || item.IsDirectory)
                    continue;

                if (!string.IsNullOrEmpty(item.FullPath))
                    targetPaths.Add(item.FullPath);

                if (item.IsImage && !string.IsNullOrEmpty(item.FullPath))
                    deletedImagePaths.Add(item.FullPath);

                RemoteFileItem sidecar = RemoteBrowserSortHelper.FindSidecarCover(item, coverLookup);
                keysToRemove.Add(ComputeCacheKey(source.Id, item.FullPath, item.Size, item.ModifiedTime, sidecar));
                if (sidecar != null)
                    keysToRemove.Add(ComputeCacheKey(source.Id, item.FullPath, item.Size, item.ModifiedTime, null));
            }

            if (deletedImagePaths.Count > 0 && allDirectoryItemsBeforeDelete != null)
            {
                foreach (RemoteFileItem sib in allDirectoryItemsBeforeDelete)
                {
                    if (sib == null || sib.IsDirectory || targetPaths.Contains(sib.FullPath))
                        continue;

                    if (!sib.IsVideo && !sib.IsAudio)
                        continue;

                    RemoteFileItem oldCover = RemoteBrowserSortHelper.FindSidecarCover(sib, coverLookup);
                    if (oldCover != null && deletedImagePaths.Contains(oldCover.FullPath))
                    {
                        keysToRemove.Add(ComputeCacheKey(source.Id, sib.FullPath, sib.Size, sib.ModifiedTime, oldCover));
                        affectedSiblings.Add(sib);
                    }
                }
            }

            int removedCount = 0;
            foreach (string key in keysToRemove)
            {
                bool removed = _memoryCache.Remove(key);
                byte ignored;
                _negativeCache.TryRemove(key, out ignored);
                lock (_queueLock)
                {
                    _sessionFailedKeys.Remove(key);
                    _prefetchedKeys.Remove(key);
                }

                string diskPath = GetDiskCachePath(DiskCacheDirectory, key);
                if (File.Exists(diskPath))
                {
                    try
                    {
                        File.Delete(diskPath);
                        removed = true;
                    }
                    catch { }
                }

                if (removed)
                    removedCount++;
            }

            return removedCount;
        }

        public static BitmapSource TryExtractWithHeadlessMpv(string pathOrUrl, bool isAudio, int maxSize = DefaultMaxSize)
        {
            using (var worker = new HeadlessMpvWorker())
            {
                return worker.ExtractFrame(
                    pathOrUrl,
                    isAudio,
                    maxSize,
                    TimeSpan.FromSeconds(HeadlessTimeoutSeconds),
                    CancellationToken.None);
            }
        }

        public void BeginSession(RemoteSource source, IReadOnlyList<RemoteFileItem> allItems, bool clearNegativeForDirectory = false)
        {
            if (_disposed)
                return;

            Dictionary<string, RemoteFileItem> lookup = RemoteBrowserSortHelper.BuildCoverLookup(allItems);

            if (clearNegativeForDirectory && source != null && allItems != null)
            {
                foreach (RemoteFileItem item in allItems)
                {
                    if (item == null || item.IsDirectory)
                        continue;

                    RemoteFileItem cover = RemoteBrowserSortHelper.FindSidecarCover(item, lookup);
                    byte ignored;
                    string key = ComputeCacheKey(source.Id, item.FullPath, item.Size, item.ModifiedTime, cover);
                    _negativeCache.TryRemove(key, out ignored);
                    if (cover != null)
                    {
                        string bareKey = ComputeCacheKey(source.Id, item.FullPath, item.Size, item.ModifiedTime, null);
                        _negativeCache.TryRemove(bareKey, out ignored);
                    }
                }
            }

            CancellationTokenSource oldCts;
            lock (_queueLock)
            {
                _generation++;
                oldCts = _sessionCts;
                _sessionCts = new CancellationTokenSource();
                _activeSource = source != null ? source.Clone() : null;
                _coverLookup = lookup;
                _pendingJobs.Clear();
                _heavyPendingJobs.Clear();
                _inFlightKeys.Clear();
                _heavyInFlightKeys.Clear();
                _sessionFailedKeys.Clear();
                _prefetchedKeys.Clear();
                _lastBufferStart = 0;
                _lastBufferEnd = -1;
                _lastMediaCount = 0;
            }

            SafeCancelDispose(oldCts);
            LocalStreamProxy.Instance.CancelThumbnailStreams();
            SchedulePruneIfDue();
        }

        public void CancelSession()
        {
            CancellationTokenSource oldCts;
            lock (_queueLock)
            {
                _generation++;
                oldCts = _sessionCts;
                _sessionCts = null;
                _pendingJobs.Clear();
                _heavyPendingJobs.Clear();
                _inFlightKeys.Clear();
                _heavyInFlightKeys.Clear();
                _sessionFailedKeys.Clear();
                _prefetchedKeys.Clear();
                _lastBufferStart = 0;
                _lastBufferEnd = -1;
                _lastMediaCount = 0;
            }

            SafeCancelDispose(oldCts);
            LocalStreamProxy.Instance.CancelThumbnailStreams();
            DisposePooledWorkers(synchronous: false);
        }

        public void ClearNegativeCache()
        {
            _negativeCache.Clear();
        }

        public void UpdateViewport(int firstIndex, int lastIndex, IReadOnlyList<RemoteFileItem> visibleItems)
        {
            if (_disposed || visibleItems == null || visibleItems.Count == 0)
                return;

            RemoteSource sourceSnapshot;
            long gen;
            CancellationTokenSource cts;
            Dictionary<string, RemoteFileItem> coverLookup;

            lock (_queueLock)
            {
                if (_activeSource == null || _sessionCts == null || _sessionCts.IsCancellationRequested)
                    return;

                sourceSnapshot = _activeSource;
                gen = _generation;
                cts = _sessionCts;
                coverLookup = _coverLookup;
            }

            int count = visibleItems.Count;
            if (firstIndex < 0) firstIndex = 0;
            if (lastIndex >= count) lastIndex = count - 1;
            if (lastIndex < firstIndex)
                return;

            int buffer = Math.Max(4, (lastIndex - firstIndex + 1) / 2);
            int rangeStart = Math.Max(0, firstIndex - buffer);
            int rangeEnd = Math.Min(count - 1, lastIndex + buffer);

            int mediaCount = 0;
            for (int i = 0; i < count; i++)
            {
                RemoteFileItem it = visibleItems[i];
                if (it != null && !it.IsDirectory && (it.IsImage || it.IsVideo || it.IsAudio))
                    mediaCount++;
            }

            var newJobs = new List<ThumbnailJob>();
            var allVisibleKeys = new HashSet<string>(StringComparer.Ordinal);
            var priorityByKey = new Dictionary<string, Tuple<int, int, int, bool>>(StringComparer.Ordinal);

            for (int i = 0; i < count; i++)
            {
                RemoteFileItem item = visibleItems[i];
                if (item == null || item.IsDirectory)
                    continue;

                if (!item.IsImage && !item.IsVideo && !item.IsAudio)
                    continue;

                int tier;
                int order;
                ComputePrefetchPriority(i, firstIndex, lastIndex, rangeStart, rangeEnd, count, out tier, out order);
                bool bindUi = tier <= 1 || mediaCount <= MemoryCacheCapacity;

                RemoteFileItem sidecarCover = RemoteBrowserSortHelper.FindSidecarCover(item, coverLookup);
                string key = ComputeCacheKey(sourceSnapshot.Id, item.FullPath, item.Size, item.ModifiedTime, sidecarCover);
                allVisibleKeys.Add(key);
                if (!priorityByKey.ContainsKey(key))
                    priorityByKey[key] = Tuple.Create(i, tier, order, bindUi);

                if (bindUi)
                {
                    // Fast path: memory cache hit updates immediately on UI thread.
                    BitmapSource memHit;
                    if (_memoryCache.TryGet(key, out memHit))
                    {
                        if (!ReferenceEquals(item.Thumbnail, memHit))
                            item.Thumbnail = memHit;
                        item.IsThumbnailLoading = false;
                        continue;
                    }

                    if (item.HasThumbnail)
                        continue;
                }
                else
                {
                    bool alreadyPrefetched;
                    lock (_queueLock)
                        alreadyPrefetched = _prefetchedKeys.Contains(key);

                    if (alreadyPrefetched || item.HasThumbnail)
                        continue;
                }

                bool failedThisSession;
                lock (_queueLock)
                    failedThisSession = _sessionFailedKeys.Contains(key);

                if (_negativeCache.ContainsKey(key) || failedThisSession)
                    continue;

                newJobs.Add(new ThumbnailJob
                {
                    Generation = gen,
                    Index = i,
                    Source = sourceSnapshot,
                    Item = item,
                    SidecarCover = sidecarCover,
                    CacheKey = key,
                    PriorityTier = tier,
                    DistanceOrder = order,
                    BindUiOnComplete = bindUi
                });
            }

            bool startPump = false;
            lock (_queueLock)
            {
                if (gen != _generation || _sessionCts != cts || cts.IsCancellationRequested)
                    return;

                _lastBufferStart = rangeStart;
                _lastBufferEnd = rangeEnd;
                _lastMediaCount = mediaCount;

                // Preserve off-screen background prefetch jobs; only drop items no longer in visibleItems.
                // Re-prioritize surviving heavy jobs immediately when the user scrolls or jumps.
                _heavyPendingJobs.RemoveAll(j => !allVisibleKeys.Contains(j.CacheKey));
                for (int i = 0; i < _heavyPendingJobs.Count; i++)
                {
                    ThumbnailJob hj = _heavyPendingJobs[i];
                    Tuple<int, int, int, bool> pr;
                    if (priorityByKey.TryGetValue(hj.CacheKey, out pr))
                    {
                        hj.Index = pr.Item1;
                        hj.PriorityTier = pr.Item2;
                        hj.DistanceOrder = pr.Item3;
                        hj.BindUiOnComplete = pr.Item4;
                    }
                }
                _heavyPendingJobs = _heavyPendingJobs
                    .OrderBy(j => j.PriorityTier)
                    .ThenBy(j => j.DistanceOrder)
                    .ToList();

                var heavyPendingKeys = new HashSet<string>(_heavyPendingJobs.Select(j => j.CacheKey), StringComparer.Ordinal);

                _pendingJobs = newJobs
                    .Where(j => !_inFlightKeys.Contains(j.CacheKey) &&
                                !_heavyInFlightKeys.Contains(j.CacheKey) &&
                                !heavyPendingKeys.Contains(j.CacheKey))
                    .OrderBy(j => j.PriorityTier)
                    .ThenBy(j => j.DistanceOrder)
                    .ToList();

                if (_pendingJobs.Count > 0 && Interlocked.CompareExchange(ref _pumpActive, 1, 0) == 0)
                    startPump = true;
            }

            if (startPump)
            {
                var _ = Task.Run(() => PumpQueueLoop(gen, cts.Token));
            }
        }

        async Task PumpQueueLoop(long startedGen, CancellationToken ct)
        {
            var running = new List<Task>();
            try
            {
                while (!ct.IsCancellationRequested && !_disposed)
                {
                    ThumbnailJob job = null;
                    lock (_queueLock)
                    {
                        if (startedGen != _generation || _pendingJobs.Count == 0)
                            break;

                        job = _pendingJobs[0];
                        _pendingJobs.RemoveAt(0);
                        if (_inFlightKeys.Contains(job.CacheKey))
                            continue;

                        _inFlightKeys.Add(job.CacheKey);
                    }

                    ThumbnailJob captured = job;
                    Task t = Task.Run(async () =>
                    {
                        try
                        {
                            await ProcessJobAsync(captured, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (_queueLock)
                                _inFlightKeys.Remove(captured.CacheKey);
                        }
                    });
                    running.Add(t);

                    running.RemoveAll(r => r.IsCompleted);
                    if (running.Count >= LightConcurrency)
                    {
                        await Task.WhenAny(running).ConfigureAwait(false);
                        running.RemoveAll(r => r.IsCompleted);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _pumpActive, 0);

                // Re-arm if new jobs arrived just as the loop exited.
                bool needRestart = false;
                long currentGen = 0;
                CancellationToken currentCt = CancellationToken.None;
                lock (_queueLock)
                {
                    if (!_disposed && _sessionCts != null && !_sessionCts.IsCancellationRequested && _pendingJobs.Count > 0)
                    {
                        if (Interlocked.CompareExchange(ref _pumpActive, 1, 0) == 0)
                        {
                            needRestart = true;
                            currentGen = _generation;
                            currentCt = _sessionCts.Token;
                        }
                    }
                }

                if (needRestart)
                {
                    var _ = Task.Run(() => PumpQueueLoop(currentGen, currentCt));
                }
            }
        }

        async Task ProcessJobAsync(ThumbnailJob job, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || job.Generation != Volatile.Read(ref _generation))
                return;

            try
            {
                // 1. Disk cache check under lightweight gate
                BitmapSource bmp = null;
                await _lightGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested || job.Generation != Volatile.Read(ref _generation))
                        return;

                    bool bindUi = ShouldBindUi(job);
                    if (!bindUi && File.Exists(GetDiskCachePath(DiskCacheDirectory, job.CacheKey)))
                    {
                        lock (_queueLock)
                            _prefetchedKeys.Add(job.CacheKey);
                        return;
                    }

                    bmp = TryLoadFromDiskCache(DiskCacheDirectory, job.CacheKey);
                    if (bmp != null)
                    {
                        _memoryCache.Put(job.CacheKey, bmp);
                        lock (_queueLock)
                            _prefetchedKeys.Add(job.CacheKey);
                        if (ShouldBindUi(job))
                            ApplyThumbnailToItem(job, bmp);
                        return;
                    }

                    // 2. Sidecar / folder album cover priority (zero heavy video streaming)
                    if (job.SidecarCover != null)
                    {
                        bmp = await LoadAndDecodeImageAsync(job.Source, job.SidecarCover, ct).ConfigureAwait(false);
                    }

                    // 3. Direct image decode
                    if (bmp == null && job.Item.IsImage)
                    {
                        bmp = await LoadAndDecodeImageAsync(job.Source, job.Item, ct).ConfigureAwait(false);
                    }

                    if (bmp != null)
                    {
                        bmp = ResizeBitmapIfNeeded(bmp, DefaultMaxSize);
                        _memoryCache.Put(job.CacheKey, bmp);
                        SaveToDiskCache(DiskCacheDirectory, job.CacheKey, bmp, DefaultMaxSize);
                        SchedulePruneIfDue();
                        lock (_queueLock)
                            _prefetchedKeys.Add(job.CacheKey);
                        if (ShouldBindUi(job))
                            ApplyThumbnailToItem(job, bmp);
                        return;
                    }
                }
                finally
                {
                    _lightGate.Release();
                }

                // 4. Unified headless libmpv SW renderer queue for all protocols (SMB uses direct UNC + higher concurrency)
                if ((job.Item.IsVideo || job.Item.IsAudio) && !ct.IsCancellationRequested && job.Generation == Volatile.Read(ref _generation))
                {
                    EnqueueHeavyJob(job, ct);
                }
                else if (!ct.IsCancellationRequested && job.Generation == Volatile.Read(ref _generation))
                {
                    _negativeCache[job.CacheKey] = 1;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!ct.IsCancellationRequested && job.Generation == Volatile.Read(ref _generation))
                    _negativeCache[job.CacheKey] = 1;
            }
        }

        void EnqueueHeavyJob(ThumbnailJob job, CancellationToken ct)
        {
            if (_disposed || ct.IsCancellationRequested)
                return;

            bool startHeavyPump = false;
            lock (_queueLock)
            {
                if (_disposed || job.Generation != _generation || _sessionCts == null || _sessionCts.IsCancellationRequested)
                    return;

                if (_heavyInFlightKeys.Contains(job.CacheKey) || _heavyPendingJobs.Any(j => j.CacheKey == job.CacheKey))
                    return;

                _heavyPendingJobs.Add(job);
                _heavyPendingJobs = _heavyPendingJobs
                    .OrderBy(j => j.PriorityTier)
                    .ThenBy(j => j.DistanceOrder)
                    .ToList();

                if (Interlocked.CompareExchange(ref _heavyPumpActive, 1, 0) == 0)
                    startHeavyPump = true;
            }

            if (startHeavyPump)
            {
                var _ = Task.Run(() => PumpHeavyQueueLoop(job.Generation, ct));
            }
        }

        async Task PumpHeavyQueueLoop(long startedGen, CancellationToken ct)
        {
            var running = new List<Task>();
            try
            {
                while (!ct.IsCancellationRequested && !_disposed)
                {
                    ThumbnailJob job = null;
                    int desiredConcurrency = MpvConcurrencyRemote;

                    lock (_queueLock)
                    {
                        if (startedGen != _generation || _heavyPendingJobs.Count == 0)
                            break;

                        ThumbnailJob peek = _heavyPendingJobs[0];
                        if (peek.Source != null && peek.Source.Protocol == RemoteProtocol.Smb && peek.PriorityTier <= 1)
                            desiredConcurrency = MpvConcurrencySmb;

                        if (running.Count < desiredConcurrency)
                        {
                            job = peek;
                            _heavyPendingJobs.RemoveAt(0);
                            if (_heavyInFlightKeys.Contains(job.CacheKey))
                                continue;

                            _heavyInFlightKeys.Add(job.CacheKey);
                        }
                    }

                    if (job == null)
                    {
                        await Task.WhenAny(running).ConfigureAwait(false);
                        running.RemoveAll(r => r.IsCompleted);
                        continue;
                    }

                    ThumbnailJob captured = job;
                    Task t = Task.Run(async () =>
                    {
                        try
                        {
                            await ProcessHeavyJobAsync(captured, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (_queueLock)
                                _heavyInFlightKeys.Remove(captured.CacheKey);
                        }
                    });
                    running.Add(t);
                    running.RemoveAll(r => r.IsCompleted);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _heavyPumpActive, 0);

                bool needRestart = false;
                long currentGen = 0;
                CancellationToken currentCt = CancellationToken.None;
                lock (_queueLock)
                {
                    if (!_disposed && _sessionCts != null && !_sessionCts.IsCancellationRequested && _heavyPendingJobs.Count > 0)
                    {
                        if (Interlocked.CompareExchange(ref _heavyPumpActive, 1, 0) == 0)
                        {
                            needRestart = true;
                            currentGen = _generation;
                            currentCt = _sessionCts.Token;
                        }
                    }
                }

                if (needRestart)
                {
                    var _ = Task.Run(() => PumpHeavyQueueLoop(currentGen, currentCt));
                }
            }
        }

        async Task ProcessHeavyJobAsync(ThumbnailJob job, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || job.Generation != Volatile.Read(ref _generation))
                return;

            try
            {
                Tuple<BitmapSource, bool> extracted = await ExtractViaHeadlessMpvAsync(job.Source, job.Item, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || job.Generation != Volatile.Read(ref _generation))
                    return;

                BitmapSource bmp = extracted != null ? extracted.Item1 : null;
                bool definitiveNoThumb = extracted != null && extracted.Item2;

                if (bmp != null)
                {
                    bmp = ResizeBitmapIfNeeded(bmp, DefaultMaxSize);
                    _memoryCache.Put(job.CacheKey, bmp);
                    SaveToDiskCache(DiskCacheDirectory, job.CacheKey, bmp, DefaultMaxSize);
                    SchedulePruneIfDue();
                    lock (_queueLock)
                        _prefetchedKeys.Add(job.CacheKey);
                    if (ShouldBindUi(job))
                        ApplyThumbnailToItem(job, bmp);
                }
                else if (definitiveNoThumb)
                {
                    _negativeCache[job.CacheKey] = 1;
                }
                else
                {
                    lock (_queueLock)
                        _sessionFailedKeys.Add(job.CacheKey);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!ct.IsCancellationRequested && job.Generation == Volatile.Read(ref _generation))
                {
                    lock (_queueLock)
                        _sessionFailedKeys.Add(job.CacheKey);
                }
            }
        }

        async Task<BitmapSource> LoadAndDecodeImageAsync(RemoteSource source, RemoteFileItem imageItem, CancellationToken ct)
        {
            if (imageItem.Size > MaxImageBytes)
                return null;

            if (source.Protocol == RemoteProtocol.Smb)
            {
                string unc = PrepareAndGetSmbUnc(source, imageItem.FullPath);
                if (string.IsNullOrEmpty(unc) || !File.Exists(unc))
                    return null;

                var info = new FileInfo(unc);
                if (info.Length <= 0 || info.Length > MaxImageBytes)
                    return null;

                return await Task.Run(() =>
                {
                    using (var fs = new FileStream(unc, FileMode.Open, FileAccess.Read, FileShare.Read))
                        return DecodeImageStream(fs, DefaultMaxSize);
                }, ct).ConfigureAwait(false);
            }

            using (IRemoteFileClient client = RemoteClientFactory.Create(source))
            using (RemoteStreamHandle handle = await client.OpenReadAsync(imageItem.FullPath, 0, null, ct).ConfigureAwait(false))
            {
                if (handle.Length > MaxImageBytes)
                    return null;

                using (var ms = new MemoryStream())
                {
                    byte[] buf = new byte[32 * 1024];
                    long total = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int read = await handle.Stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                        if (read <= 0)
                            break;

                        total += read;
                        if (total > MaxImageBytes)
                            return null;

                        ms.Write(buf, 0, read);
                    }

                    ms.Position = 0;
                    return DecodeImageStream(ms, DefaultMaxSize);
                }
            }
        }

        HeadlessMpvWorker AcquireWorker()
        {
            lock (_workerPoolLock)
            {
                while (_workerPool.Count > 0)
                {
                    HeadlessMpvWorker w = _workerPool.Pop();
                    if (w != null && !w.IsFaulted && !_disposed)
                        return w;
                    try { w?.Dispose(); } catch { }
                }
            }

            return new HeadlessMpvWorker();
        }

        void ReleaseOrDisposeWorker(HeadlessMpvWorker worker, bool allowReuse)
        {
            if (worker == null)
                return;

            if (allowReuse && !_disposed && !worker.IsFaulted && worker.ResetAfterFile())
            {
                lock (_workerPoolLock)
                {
                    if (!_disposed && _workerPool.Count < MpvConcurrencySmb)
                    {
                        _workerPool.Push(worker);
                        if (_workerIdleTimer == null)
                            _workerIdleTimer = new Timer(_ => DisposePooledWorkers(synchronous: true), null, WorkerPoolIdleDisposeMs, Timeout.Infinite);
                        else
                            _workerIdleTimer.Change(WorkerPoolIdleDisposeMs, Timeout.Infinite);
                        return;
                    }
                }
            }

            try { worker.Dispose(); } catch { }
        }

        void DisposePooledWorkers(bool synchronous)
        {
            List<HeadlessMpvWorker> drained = null;
            lock (_workerPoolLock)
            {
                try { _workerIdleTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                if (_workerPool.Count > 0)
                {
                    drained = new List<HeadlessMpvWorker>(_workerPool);
                    _workerPool.Clear();
                }
            }

            if (drained == null || drained.Count == 0)
                return;

            Action disposeAll = () =>
            {
                foreach (HeadlessMpvWorker w in drained)
                {
                    try { w?.Dispose(); } catch { }
                }
            };

            if (synchronous)
                disposeAll();
            else
                Task.Run(disposeAll);
        }

        async Task<Tuple<BitmapSource, bool>> ExtractViaHeadlessMpvAsync(RemoteSource source, RemoteFileItem item, CancellationToken ct)
        {
            bool isSmb = source.Protocol == RemoteProtocol.Smb;
            SemaphoreSlim gate = isSmb ? _mpvFastGate : _mpvSlowGate;

            await gate.WaitAsync(ct).ConfigureAwait(false);
            HeadlessMpvWorker worker = null;
            string targetUrl = null;
            try
            {
                if (ct.IsCancellationRequested || _disposed)
                    return Tuple.Create<BitmapSource, bool>(null, false);

                if (isSmb)
                {
                    targetUrl = PrepareAndGetSmbUnc(source, item.FullPath);
                }
                else
                {
                    targetUrl = LocalStreamProxy.Instance.Register(source, item.FullPath, item.Name, item.Size, isThumbnail: true);
                }

                if (string.IsNullOrEmpty(targetUrl))
                    return Tuple.Create<BitmapSource, bool>(null, false);

                worker = AcquireWorker();

                string capturedUrl = targetUrl;
                return await Task.Run(() =>
                {
                    using (ct.Register(() =>
                    {
                        if (!isSmb && !string.IsNullOrEmpty(capturedUrl))
                            LocalStreamProxy.Instance.CancelThumbnailUrl(capturedUrl);
                    }))
                    {
                        bool defNo;
                        BitmapSource bmp = worker.ExtractFrame(capturedUrl, item.IsAudio, DefaultMaxSize, TimeSpan.FromSeconds(HeadlessTimeoutSeconds), ct, out defNo);
                        return Tuple.Create(bmp, defNo);
                    }
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                // Cut off any trailing libmpv readahead socket immediately and remove the proxy entry
                // before stopping/returning the worker so ResetAfterFile finishes promptly with zero entry leak.
                if (!isSmb && !string.IsNullOrEmpty(targetUrl))
                    LocalStreamProxy.Instance.UnregisterThumbnailUrl(targetUrl);

                HeadlessMpvWorker toRelease = worker;
                if (ct.IsCancellationRequested || _disposed)
                {
                    gate.Release();
                    if (toRelease != null)
                    {
                        var _ = Task.Run(() =>
                        {
                            try { toRelease.Dispose(); } catch { }
                        });
                    }
                }
                else
                {
                    // Reset/return (or dispose) synchronously BEFORE releasing the gate so peak live
                    // libmpv workers never exceed the concurrency cap and reset completes before reuse.
                    ReleaseOrDisposeWorker(toRelease, allowReuse: true);
                    gate.Release();
                }
            }
        }

        static string PrepareAndGetSmbUnc(RemoteSource source, string virtualPath)
        {
            try
            {
                using (IRemoteFileClient client = RemoteClientFactory.Create(source))
                {
                    client.PrepareDirectPlay(virtualPath);
                    return client.TryGetDirectPlayPath(virtualPath);
                }
            }
            catch
            {
                return null;
            }
        }

        void ApplyThumbnailToItem(ThumbnailJob job, BitmapSource bmp)
        {
            if (bmp == null || _disposed)
                return;

            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_disposed || job.Generation != Volatile.Read(ref _generation))
                    return;

                job.Item.Thumbnail = bmp;
                job.Item.IsThumbnailLoading = false;
            }));
        }

        void SchedulePruneIfDue()
        {
            lock (_pruneLock)
            {
                if ((DateTime.UtcNow - _lastPruneUtc).TotalMinutes < 5)
                    return;
                _lastPruneUtc = DateTime.UtcNow;
            }

            string dir = DiskCacheDirectory;
            Task.Run(() => PruneDiskCache(dir, MaxDiskCacheBytes, MaxDiskCacheAgeDays, StaleTempFileAgeHours));
        }

        static void SafeCancelDispose(CancellationTokenSource cts)
        {
            if (cts == null)
                return;

            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            CancelSession();

            Timer timer;
            lock (_workerPoolLock)
            {
                timer = _workerIdleTimer;
                _workerIdleTimer = null;
            }
            try { timer?.Dispose(); } catch { }

            DisposePooledWorkers(synchronous: true);
            _memoryCache.Clear();
        }
    }
}
