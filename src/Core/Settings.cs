using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace CloudTunnelManager
{
    /// <summary>One saved tunnel: local port → bastion VM (over IAP) → host:port seen from the bastion.</summary>
    public class TunnelProfile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Project { get; set; }
        public string Zone { get; set; }
        /// <summary>The bastion VM gcloud connects to through IAP.</summary>
        public string Instance { get; set; }
        public int LocalPort { get; set; }
        /// <summary>Where the bastion forwards to; 127.0.0.1 means the bastion itself.</summary>
        public string RemoteHost { get; set; }
        public int RemotePort { get; set; }

        public TunnelProfile()
        {
            Id = Guid.NewGuid().ToString("N");
            Name = "New tunnel";
            Zone = "asia-southeast2-a";
            LocalPort = 3307;
            RemoteHost = "127.0.0.1";
            RemotePort = 3306;
        }

        public TunnelProfile Clone()
        {
            TunnelProfile c = (TunnelProfile)MemberwiseClone();
            return c;
        }

        /// <summary>Null when the tunnel can be started, otherwise what is missing.</summary>
        public string Problem()
        {
            if (Blank(Project)) return "Enter the Google Cloud project.";
            if (Blank(Zone)) return "Enter the zone of the bastion VM.";
            if (Blank(Instance)) return "Enter the name of the bastion VM.";
            if (Blank(RemoteHost)) return "Enter the host to forward to (127.0.0.1 is the bastion itself).";
            if (Bad(Project) || Bad(Zone) || Bad(Instance) || Bad(RemoteHost))
                return "Project, zone, VM and host take no spaces, quotes or colons.";
            if (LocalPort < 1 || LocalPort > 65535) return "The local port must be between 1 and 65535.";
            if (RemotePort < 1 || RemotePort > 65535) return "The forwarded port must be between 1 and 65535.";
            return null;
        }

        private static bool Blank(string s) { return string.IsNullOrWhiteSpace(s); }

        private static bool Bad(string s)
        {
            return s.Trim().IndexOfAny(new char[] { ' ', '\t', '"', '\'', ':', '%', '&', '|', '<', '>', '^', '`', '$', ';' }) >= 0;
        }

        public override string ToString() { return Name; }
    }

    public class AppSettings
    {
        /// <summary>Empty means "find it".</summary>
        public string GcloudPath { get; set; }
        public string SshPath { get; set; }
        public bool AutoReconnect { get; set; }
        /// <summary>The window's close button keeps the app running in the notification area.</summary>
        public bool CloseToTray { get; set; }
        public string SelectedId { get; set; }
        public List<TunnelProfile> Tunnels { get; set; }

        public AppSettings()
        {
            AutoReconnect = true;
            CloseToTray = true;
            Tunnels = new List<TunnelProfile>();
        }
    }

    /// <summary>Saved tunnels, as a small JSON file in Platform.ConfigDir (beside the .exe on Windows).</summary>
    public static class SettingsStore
    {
        private const string FileName = "CloudTunnelManager.settings.json";

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };

        public static string FilePath()
        {
            return Path.Combine(Platform.ConfigDir, FileName);
        }

        public static AppSettings Load()
        {
            AppSettings settings = null;
            bool existed = false;
            try
            {
                string path = FilePath();
                if (File.Exists(path))
                {
                    existed = true;
                    settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path, Encoding.UTF8), Json);
                }
            }
            catch
            {
                // A damaged settings file must never stop the app from opening.
            }

            if (settings == null) settings = new AppSettings();
            if (settings.Tunnels == null) settings.Tunnels = new List<TunnelProfile>();
            settings.Tunnels.RemoveAll(t => t == null);
            HashSet<string> ids = new HashSet<string>();
            foreach (TunnelProfile t in settings.Tunnels)
            {
                if (string.IsNullOrWhiteSpace(t.Id) || !ids.Add(t.Id)) { t.Id = Guid.NewGuid().ToString("N"); ids.Add(t.Id); }
                if (string.IsNullOrWhiteSpace(t.Name)) t.Name = t.Instance ?? "Tunnel";
                if (t.LocalPort < 1 || t.LocalPort > 65535) t.LocalPort = 3307;
                if (t.RemotePort < 1 || t.RemotePort > 65535) t.RemotePort = 3306;
                if (string.IsNullOrWhiteSpace(t.RemoteHost)) t.RemoteHost = "127.0.0.1";
            }
            if (!existed && settings.Tunnels.Count == 0) settings.Tunnels.AddRange(KnownTunnels.Defaults());
            return settings;
        }

        public static bool Save(AppSettings settings)
        {
            try
            {
                string path = FilePath();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string temp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json), new UTF8Encoding(false));
                File.Move(temp, path, true);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>What a first run starts with: examples, to be edited in the app. No real names here; this repository is public.</summary>
    public static class KnownTunnels
    {
        public static List<TunnelProfile> Defaults()
        {
            List<TunnelProfile> list = new List<TunnelProfile>();
            list.Add(Make("Staging DB", "example-project", "asia-southeast2-a", "bastion-staging", 3307));
            // 3308, not 3307, so staging and production can be open at the same time.
            list.Add(Make("Production DB", "example-project", "asia-southeast2-a", "bastion-production", 3308));
            return list;
        }

        private static TunnelProfile Make(string name, string project, string zone, string instance, int localPort)
        {
            TunnelProfile t = new TunnelProfile();
            t.Name = name;
            t.Project = project;
            t.Zone = zone;
            t.Instance = instance;
            t.LocalPort = localPort;
            t.RemoteHost = "127.0.0.1";
            t.RemotePort = 3306;
            return t;
        }
    }
}
