using System;
using System.IO;

namespace CloudTunnelManager
{
    /// <summary>Where things live on each operating system.</summary>
    public static class Platform
    {
        private const string AppFolder = "CloudTunnelManager";

        public static bool IsWindows { get { return OperatingSystem.IsWindows(); } }
        public static bool IsLinux { get { return OperatingSystem.IsLinux(); } }
        public static bool IsMac { get { return OperatingSystem.IsMacOS(); } }

        public static string ExeSuffix { get { return IsWindows ? ".exe" : ""; } }

        /// <summary>The folder holding the running program.</summary>
        public static string AppDir
        {
            get
            {
                string path = Environment.ProcessPath;
                string dir = string.IsNullOrEmpty(path) ? null : Path.GetDirectoryName(path);
                return string.IsNullOrEmpty(dir) ? AppContext.BaseDirectory : dir;
            }
        }

        /// <summary>
        /// Where settings are kept. Windows: beside the .exe, so the app stays
        /// portable (falling back to %APPDATA% in a read-only folder). Linux:
        /// ~/.config/CloudTunnelManager. macOS: ~/Library/Application Support/
        /// CloudTunnelManager, because an .app bundle must not be written into.
        /// </summary>
        public static string ConfigDir
        {
            get
            {
                if (IsWindows && CanWriteTo(AppDir)) return AppDir;
                return Path.Combine(UserFolder(Environment.SpecialFolder.ApplicationData, ".config"), AppFolder);
            }
        }

        /// <summary>Per-user data the app writes itself (its own SSH known_hosts file).</summary>
        public static string DataDir
        {
            get { return Path.Combine(UserFolder(Environment.SpecialFolder.LocalApplicationData, Path.Combine(".local", "share")), AppFolder); }
        }

        /// <summary>
        /// On Linux .NET returns "" for ~/.config or ~/.local/share when the folder does
        /// not exist yet (a fresh account), which would turn every path relative. Ask it
        /// to create the folder, and fall back to the XDG default under the home folder.
        /// </summary>
        private static string UserFolder(Environment.SpecialFolder folder, string homeRelative)
        {
            string path = "";
            try { path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.Create); } catch { }
            if (string.IsNullOrEmpty(path))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home)) home = Path.GetTempPath();
                path = Path.Combine(home, homeRelative);
            }
            return path;
        }

        public static string TempDir
        {
            get { return Path.Combine(Path.GetTempPath(), AppFolder); }
        }

        private static bool CanWriteTo(string directory)
        {
            try
            {
                string probe = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
