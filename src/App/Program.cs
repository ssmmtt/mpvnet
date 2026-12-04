
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace mpvnet
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool consoleAttached = false;

            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                if (App.IsTerminalAttached)
                    consoleAttached = Native.AttachConsole(-1 /*ATTACH_PARENT_PROCESS*/);

                string[] args = Environment.GetCommandLineArgs().Skip(1).ToArray();

                if (args.Length > 0 && args[0] == "--register-file-associations")
                {
                    if (args.Length >= 2)
                        FileAssociation.Register(args[1], args.Skip(2).ToArray());
                    return;
                }

                App.Init();

                using (Mutex mutex = new Mutex(true, StringHelp.GetMD5Hash(App.ConfPath), out bool isFirst))
                {
                    if (Control.ModifierKeys.HasFlag(Keys.Shift))
                        App.ProcessInstance = "multi";

                    if ((App.ProcessInstance == "single" || App.ProcessInstance == "queue") && !isFirst)
                    {
                        if (ForwardToExistingInstance(args))
                            return;
                    }

                    using (MainForm form = new MainForm())
                    {
                        if (!form.InitFailed)
                            Application.Run(form);
                    }
                }
            }
            catch (Exception ex)
            {
                Msg.ShowException(ex);
            }
            finally
            {
                if (consoleAttached)
                    Native.FreeConsole();
            }
        }

        static bool ForwardToExistingInstance(string[] args)
        {
            List<string> args2 = new List<string>();
            args2.Add(App.ProcessInstance);

            foreach (string arg in args)
            {
                if (arg == "--queue")
                    args2[0] = "queue";
                else if (arg.StartsWith("--command="))
                {
                    args2[0] = "command";
                    args2.Add(arg.Substring(10));
                }
                else if (!arg.StartsWith("--"))
                {
                    if (arg == "-" || arg.Contains("://") || arg.Contains(":\\") || arg.StartsWith("\\\\"))
                        args2.Add(arg);
                    else if (!arg.StartsWith("-") && (File.Exists(arg) || Directory.Exists(arg)))
                        args2.Add(Path.GetFullPath(arg));
                }
            }

            int currentPid;
            string currentProcessName;
            using (Process current = Process.GetCurrentProcess())
            {
                currentPid = current.Id;
                currentProcessName = current.ProcessName;
            }

            for (int i = 0; i < 20; i++)
            {
                Process[] procs = Process.GetProcessesByName(currentProcessName);
                try
                {
                    foreach (Process proc in procs)
                    {
                        if (proc.Id == currentPid)
                            continue;

                        IntPtr hwnd = proc.MainWindowHandle;
                        if (hwnd != IntPtr.Zero)
                        {
                            Native.AllowSetForegroundWindow(proc.Id);
                            var data = new Native.COPYDATASTRUCT();
                            data.lpData = string.Join("\n", args2.ToArray());
                            data.cbData = (data.lpData.Length + 1) * 2;
                            Native.SendMessage(hwnd, 0x004A /*WM_COPYDATA*/, IntPtr.Zero, ref data);
                            return true;
                        }
                    }
                }
                finally
                {
                    foreach (Process proc in procs)
                        proc.Dispose();
                }

                Thread.Sleep(50);
            }

            return true;
        }
    }
}
