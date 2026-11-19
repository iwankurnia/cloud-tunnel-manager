using System;
using System.Collections.Generic;
using System.IO;

namespace CloudTunnelManager
{
    /// <summary>
    /// Finds the two programs the app drives: Google's gcloud and the system's
    /// OpenSSH client. Apps started from a desktop (above all on macOS) do not
    /// get the terminal's PATH, so the usual install folders are searched too.
    /// </summary>
    public static class ToolLocator
    {
        /// <summary>
        /// Test aid: CTM_SKIP_TOOL_SEARCH=1 makes both searches come back empty, so the
        /// "missing programs" alert can be seen on a computer that has them.
        /// </summary>
        private static bool SearchDisabled
        {
            get { return Environment.GetEnvironmentVariable("CTM_SKIP_TOOL_SEARCH") == "1"; }
        }

        public static string FindGcloud()
        {
            if (SearchDisabled) return null;
            List<string> candidates = new List<string>();
            if (Platform.IsWindows)
            {
                AddFromPath(candidates, "gcloud.cmd");
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                foreach (string root in new string[] { local, pf, pf86 })
                {
                    if (string.IsNullOrEmpty(root)) continue;
                    candidates.Add(Path.Combine(root, "Google", "Cloud SDK", "google-cloud-sdk", "bin", "gcloud.cmd"));
                }
            }
            else
            {
                AddFromPath(candidates, "gcloud");
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                candidates.Add("/opt/homebrew/bin/gcloud");
                candidates.Add("/usr/local/bin/gcloud");
                candidates.Add("/opt/homebrew/share/google-cloud-sdk/bin/gcloud");
                candidates.Add("/opt/homebrew/Caskroom/google-cloud-sdk/latest/google-cloud-sdk/bin/gcloud");
                candidates.Add("/usr/local/Caskroom/google-cloud-sdk/latest/google-cloud-sdk/bin/gcloud");
                candidates.Add(Path.Combine(home, "google-cloud-sdk", "bin", "gcloud"));
                candidates.Add("/usr/bin/gcloud");
                candidates.Add("/usr/lib/google-cloud-sdk/bin/gcloud");
                candidates.Add("/snap/bin/gcloud");
            }
            return First(candidates);
        }

        public static string FindSsh()
        {
            if (SearchDisabled) return null;
            List<string> candidates = new List<string>();
            if (Platform.IsWindows)
            {
                // The OpenSSH client that ships with Windows 10 and 11.
                string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                candidates.Add(Path.Combine(windir, "System32", "OpenSSH", "ssh.exe"));
                AddFromPath(candidates, "ssh.exe");
            }
            else
            {
                candidates.Add("/usr/bin/ssh");
                AddFromPath(candidates, "ssh");
                candidates.Add("/usr/local/bin/ssh");
                candidates.Add("/opt/homebrew/bin/ssh");
            }
            return First(candidates);
        }

        /// <summary>
        /// The PATH handed to gcloud and ssh: the app's own, plus gcloud's folder
        /// and the usual tool folders, so gcloud finds Python and ssh finds gcloud.
        /// </summary>
        public static string ChildPath(string gcloudPath)
        {
            List<string> parts = new List<string>();
            if (!string.IsNullOrEmpty(gcloudPath))
            {
                string dir = Path.GetDirectoryName(gcloudPath);
                if (!string.IsNullOrEmpty(dir)) parts.Add(dir);
            }
            string current = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string p in current.Split(Path.PathSeparator))
            {
                if (p.Length > 0 && !parts.Contains(p)) parts.Add(p);
            }
            if (!Platform.IsWindows)
            {
                foreach (string p in new string[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin" })
                {
                    if (!parts.Contains(p)) parts.Add(p);
                }
            }
            return string.Join(Path.PathSeparator.ToString(), parts);
        }

        private static void AddFromPath(List<string> list, string name)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in path.Split(Path.PathSeparator))
            {
                if (dir.Trim().Length == 0) continue;
                try { list.Add(Path.Combine(dir.Trim().Trim('"'), name)); } catch { }
            }
        }

        private static string First(List<string> candidates)
        {
            foreach (string c in candidates)
            {
                try
                {
                    if (File.Exists(c)) return Path.GetFullPath(c);
                }
                catch
                {
                }
            }
            return null;
        }
    }
}
