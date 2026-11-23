using System;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CloudTunnelManager
{
    /// <summary>
    /// One copy of the app per user. The first copy holds a named mutex and listens
    /// on a named pipe; a later start (Start menu, shortcut, double-click) asks the
    /// first copy to come to the front, then exits.
    /// </summary>
    internal static class SingleInstance
    {
        private static Mutex _mutex;
        private static readonly string Name = "CloudTunnelManager-" + Clean(Environment.UserName);

        /// <summary>True when this is the first copy and should start the window.</summary>
        public static bool Claim()
        {
            bool created;
            try
            {
                _mutex = new Mutex(true, Name, out created);
            }
            catch
            {
                return true; // cannot tell: better two copies than none
            }
            return created;
        }

        /// <summary>Asks the running copy to show its window. True when it answered.</summary>
        public static bool ShowFirstCopy()
        {
            // The copy just started by the person may hand the foreground to the running copy.
            if (OperatingSystem.IsWindows())
            {
                try { AllowSetForegroundWindow(-1); } catch { }
            }
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    using (NamedPipeClientStream client = new NamedPipeClientStream(".", Name, PipeDirection.Out, PipeOptions.CurrentUserOnly))
                    {
                        client.Connect(500);
                        client.WriteByte(1);
                        client.Flush();
                        return true;
                    }
                }
                catch
                {
                    Thread.Sleep(300); // the first copy may still be starting
                }
            }
            return false;
        }

        /// <summary>In the first copy: runs onShow (on a background thread) each time a later start asks.</summary>
        public static void Listen(Action onShow)
        {
            Thread t = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        using (NamedPipeServerStream server = new NamedPipeServerStream(Name, PipeDirection.In, 1,
                            PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly))
                        {
                            server.WaitForConnection();
                            server.ReadByte();
                        }
                        onShow();
                    }
                    catch
                    {
                        Thread.Sleep(1000);
                    }
                }
            });
            t.IsBackground = true;
            t.Name = "Single instance";
            t.Start();
        }

        private static string Clean(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s ?? "user") sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);
    }
}
