using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace CloudTunnelManager
{
    /// <summary>
    /// On Linux and macOS a tunnel can outlive the app when the app is killed
    /// outright (kill -9, a crash): ssh keeps running and keeps the local port.
    /// (Windows needs none of this: the job object ends the children.) At start-up
    /// the app finds such ssh processes by the one thing only its own tunnels
    /// carry, its private known_hosts file on the command line, and stops them.
    /// </summary>
    public static class LeftoverTunnels
    {
        /// <summary>Stops leftover tunnels and returns a line per process stopped.</summary>
        public static List<string> Stop(string knownHostsFile)
        {
            List<string> stopped = new List<string>();
            if (Platform.IsWindows || string.IsNullOrEmpty(knownHostsFile)) return stopped;

            string listing = Run("ps", "-eo", "pid=,ppid=,args=");
            if (listing == null) return stopped;

            // pid → (parent pid, command line)
            Dictionary<int, Tuple<int, string>> table = new Dictionary<int, Tuple<int, string>>();
            foreach (string raw in listing.Split('\n'))
            {
                string[] parts = raw.Trim().Split(new char[] { ' ' }, 3, StringSplitOptions.RemoveEmptyEntries);
                int pid, ppid;
                if (parts.Length < 3 || !int.TryParse(parts[0], out pid) || !int.TryParse(parts[1], out ppid)) continue;
                table[pid] = Tuple.Create(ppid, parts[2]);
            }

            int self = Environment.ProcessId;
            foreach (KeyValuePair<int, Tuple<int, string>> entry in table)
            {
                int pid = entry.Key;
                string args = entry.Value.Item2;
                if (pid == self) continue;
                if (!IsOurSsh(args, knownHostsFile)) continue;

                // A tunnel whose parent is a running copy of this app belongs to that copy: leave it.
                Tuple<int, string> parent;
                if (table.TryGetValue(entry.Value.Item1, out parent) && parent.Item2.IndexOf("CloudTunnelManager", StringComparison.Ordinal) >= 0
                    && !IsOurSsh(parent.Item2, knownHostsFile))
                {
                    continue;
                }

                string forward = Between(args, " -L ", " ");
                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        p.Kill(true);
                        p.WaitForExit(3000);
                    }
                    stopped.Add("Closed a tunnel left over from an earlier run (ssh PID " + pid + (forward != null ? ", " + forward : "") + ").");
                }
                catch
                {
                    // Gone already, or not ours to stop.
                }
            }
            return stopped;
        }

        /// <summary>An ssh command line carrying this app's known_hosts file (quoted when the path has a space).</summary>
        public static bool IsOurSsh(string args, string knownHostsFile)
        {
            if (!(args.StartsWith("ssh ", StringComparison.Ordinal) || args.Contains("/ssh "))) return false;
            return args.IndexOf("UserKnownHostsFile=" + knownHostsFile, StringComparison.Ordinal) >= 0
                || args.IndexOf("UserKnownHostsFile=\"" + knownHostsFile, StringComparison.Ordinal) >= 0;
        }

        private static string Between(string text, string start, string end)
        {
            int a = text.IndexOf(start, StringComparison.Ordinal);
            if (a < 0) return null;
            a += start.Length;
            int b = text.IndexOf(end, a, StringComparison.Ordinal);
            return b < 0 ? text.Substring(a) : text.Substring(a, b - a);
        }

        private static string Run(string program, params string[] args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(program);
                foreach (string a in args) psi.ArgumentList.Add(a);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    return output;
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
