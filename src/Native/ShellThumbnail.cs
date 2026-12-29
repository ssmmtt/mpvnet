using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace mpvnet
{
    public static class ShellThumbnail
    {
        const uint SIIGBF_BIGGERSIZEOK = 0x01;
        const uint SIIGBF_THUMBNAILONLY = 0x08;

        static readonly Guid IID_IShellItemImageFactory = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
        static readonly object WorkerLock = new object();
        static BlockingCollection<Action> _staQueue;
        static Thread _staThread;

        [StructLayout(LayoutKind.Sequential)]
        struct SIZE
        {
            public int cx;
            public int cy;
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
        interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(SIZE size, uint flags, out IntPtr phbm);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr hObject);

        static void EnsureStaWorker()
        {
            if (_staQueue != null)
                return;

            lock (WorkerLock)
            {
                if (_staQueue != null)
                    return;

                var queue = new BlockingCollection<Action>();
                var thread = new Thread(() =>
                {
                    foreach (Action work in queue.GetConsumingEnumerable())
                    {
                        try { work(); }
                        catch { }
                    }
                });
                thread.IsBackground = true;
                thread.Name = "mpvnet.ShellThumbnail.STA";
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();

                _staQueue = queue;
                _staThread = thread;
            }
        }

        public static BitmapSource TryExtract(string filePath, int maxSize = 256, CancellationToken ct = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(filePath) || ct.IsCancellationRequested)
                return null;

            if (maxSize < 16)
                maxSize = 16;

            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                return ExtractOnCurrentStaThread(filePath, maxSize, ct);

            EnsureStaWorker();

            var tcs = new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                _staQueue.Add(() =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }

                    try
                    {
                        tcs.TrySetResult(ExtractOnCurrentStaThread(filePath, maxSize, ct));
                    }
                    catch
                    {
                        tcs.TrySetResult(null);
                    }
                });
            }
            catch
            {
                return null;
            }

            using (ct.Register(() => tcs.TrySetResult(null)))
            {
                if (tcs.Task.Wait(TimeSpan.FromSeconds(6)))
                    return tcs.Task.Result;
            }

            return null;
        }

        static BitmapSource ExtractOnCurrentStaThread(string filePath, int maxSize, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return null;

            IShellItemImageFactory factory = null;
            IntPtr hBitmap = IntPtr.Zero;

            try
            {
                Guid iid = IID_IShellItemImageFactory;
                int hr = SHCreateItemFromParsingName(filePath, IntPtr.Zero, ref iid, out factory);
                if (hr != 0 || factory == null || ct.IsCancellationRequested)
                    return null;

                SIZE size = new SIZE { cx = maxSize, cy = maxSize };
                hr = factory.GetImage(size, SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK, out hBitmap);
                if (hr != 0 || hBitmap == IntPtr.Zero || ct.IsCancellationRequested)
                    return null;

                BitmapSource bmp = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());

                if (bmp.CanFreeze)
                    bmp.Freeze();

                return bmp;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                    DeleteObject(hBitmap);

                if (factory != null)
                {
                    try { Marshal.ReleaseComObject(factory); }
                    catch { }
                }
            }
        }
    }
}
