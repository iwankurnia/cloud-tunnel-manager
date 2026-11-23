using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace CloudTunnelManager
{
    public sealed class CommandResult
    {
        public int ExitCode = -1;
        public string Output = "";
        public string Error = "";
        public bool TimedOut;
        public bool Cancelled;
        public string StartError;

        public bool Ok { get { return StartError == null && !TimedOut && !Cancelled && ExitCode == 0; } }

        /// <summary>The most useful line to show when the command failed.</summary>
        public string Reason()
        {
            if (StartError != null) return StartError;
            if (TimedOut) return "gcloud did not answer in time.";
            if (Cancelled) return "Cancelled.";
            string best = null;
            string[] lines = (Error + "\n" + Output).Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
                {
                    // gcloud puts the detail on the following lines: "Could not fetch resource:\n - The resource … was not found".
                    StringBuilder sb = new StringBuilder(line);
                    for (int j = i + 1; j < lines.Length && j <= i + 4; j++)
                    {
                        string next = lines[j].Trim();
                        if (next.Length == 0 || next.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) break;
                        sb.Append(' ').Append(next);
                    }
                    return TunnelErrors.Tidy(sb.ToString());
                }
                if (best == null && !TunnelErrors.IsNoise(line)) best = line;
            }
            return best != null ? TunnelErrors.Tidy(best) : "gcloud stopped with exit code " + ExitCode + ".";
        }
    }

    public sealed class GcloudAccount
    {
        public string Account { get; set; }
        public bool Active { get; set; }

        public override string ToString() { return Account; }
    }

    /// <summary>Who to log in as and with which key, worked out by gcloud itself.</summary>
    public sealed class SshTarget
    {
        /// <summary>For example iwan_kurnia_example_com (OS Login) or a local user name.</summary>
        public string User;
        /// <summary>gcloud's host alias for the VM, compute.&lt;instance id&gt;; also the known_hosts key.</summary>
        public string HostAlias;
        /// <summary>The OpenSSH private key gcloud made and registered (~/.ssh/google_compute_engine).</summary>
        public string KeyFile;
    }

    /// <summary>Runs gcloud without a console window and reads its answers.</summary>
    public static class GcloudCli
    {
        public static CommandResult Run(string gcloud, IList<string> args, int timeoutMs, CancellationToken cancel, Action<string> onLine)
        {
            CommandResult result = new CommandResult();
            ProcessStartInfo psi = new ProcessStartInfo(gcloud);
            foreach (string a in args) psi.ArgumentList.Add(a);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.Environment["PATH"] = ToolLocator.ChildPath(gcloud);
            // Plain text, no colour codes or progress spinners.
            psi.Environment["CLOUDSDK_CORE_DISABLE_COLOR"] = "true";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            StringBuilder output = new StringBuilder();
            StringBuilder error = new StringBuilder();
            Process p = new Process();
            p.StartInfo = psi;
            p.OutputDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                lock (output) output.AppendLine(e.Data);
            };
            p.ErrorDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                lock (error) error.AppendLine(e.Data);
                if (onLine != null) { try { onLine(e.Data); } catch { } }
            };
            try
            {
                p.Start();
            }
            catch (Exception ex)
            {
                result.StartError = "Could not run gcloud (" + gcloud + "): " + ex.Message;
                p.Dispose();
                return result;
            }

            using (p)
            {
                // Nothing is ever typed in: a question gcloud asks reads end-of-input and fails fast.
                try { p.StandardInput.Close(); } catch { }
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (!p.WaitForExit(200))
                {
                    if (cancel.IsCancellationRequested) { result.Cancelled = true; break; }
                    if (DateTime.UtcNow > deadline) { result.TimedOut = true; break; }
                }
                if (result.Cancelled || result.TimedOut)
                {
                    try { p.Kill(true); } catch { }
                    try { p.WaitForExit(3000); } catch { }
                }
                else
                {
                    p.WaitForExit(); // drains the redirected output
                    result.ExitCode = p.ExitCode;
                }
            }
            lock (output) result.Output = output.ToString();
            lock (error) result.Error = error.ToString();
            return result;
        }

        public static CommandResult Run(string gcloud, int timeoutMs, params string[] args)
        {
            return Run(gcloud, args, timeoutMs, CancellationToken.None, null);
        }

        /// <summary>For example "594.0.0", or null.</summary>
        public static string Version(string gcloud)
        {
            CommandResult r = Run(gcloud, 60000, "version", "--format=json");
            if (!r.Ok) return null;
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(r.Output))
                {
                    JsonElement v;
                    if (doc.RootElement.TryGetProperty("Google Cloud SDK", out v)) return v.GetString();
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>The accounts gcloud holds credentials for; null with an error when gcloud fails.</summary>
        public static List<GcloudAccount> Accounts(string gcloud, out string error)
        {
            error = null;
            CommandResult r = Run(gcloud, 60000, "auth", "list", "--format=json");
            if (!r.Ok)
            {
                error = r.Reason();
                return null;
            }
            return ParseAccounts(r.Output);
        }

        public static List<GcloudAccount> ParseAccounts(string json)
        {
            List<GcloudAccount> list = new List<GcloudAccount>();
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    foreach (JsonElement e in doc.RootElement.EnumerateArray())
                    {
                        JsonElement account, status;
                        if (!e.TryGetProperty("account", out account)) continue;
                        GcloudAccount a = new GcloudAccount();
                        a.Account = account.GetString();
                        a.Active = e.TryGetProperty("status", out status) && string.Equals(status.GetString(), "ACTIVE", StringComparison.OrdinalIgnoreCase);
                        if (!string.IsNullOrEmpty(a.Account)) list.Add(a);
                    }
                }
            }
            catch
            {
            }
            return list;
        }

        public static CommandResult SetAccount(string gcloud, string account)
        {
            return Run(gcloud, 60000, "config", "set", "account", account);
        }

        public static CommandResult Revoke(string gcloud, string account)
        {
            return Run(gcloud, 60000, "auth", "revoke", account);
        }

        /// <summary>
        /// gcloud auth login: opens the browser and waits for the Google sign-in
        /// to finish. Lines gcloud prints (including the sign-in address, for when
        /// no browser opens) go to onLine. With an account, gcloud signs that
        /// account in again (an expired sign-in) instead of adding a new one.
        /// </summary>
        public static CommandResult Login(string gcloud, CancellationToken cancel, Action<string> onLine)
        {
            return Login(gcloud, null, cancel, onLine);
        }

        public static CommandResult Login(string gcloud, string account, CancellationToken cancel, Action<string> onLine)
        {
            string[] args = string.IsNullOrEmpty(account)
                ? new string[] { "auth", "login" }
                : new string[] { "auth", "login", account };
            return Run(gcloud, args, 10 * 60 * 1000, cancel, onLine);
        }

        private static readonly Regex UrlPattern = new Regex(@"https://accounts\.google\.com/\S+", RegexOptions.Compiled);

        /// <summary>The Google sign-in address in one of gcloud's lines, or null.</summary>
        public static string FindSignInUrl(string line)
        {
            if (line == null) return null;
            Match m = UrlPattern.Match(line);
            return m.Success ? m.Value.TrimEnd('.', ',', ')') : null;
        }

        /// <summary>
        /// Lets gcloud do what `gcloud compute ssh` does before it connects: make
        /// the SSH key if there is none, register it (OS Login profile or instance
        /// metadata), and work out the user name. --dry-run then prints the ssh
        /// command instead of running it; the user and key are read from that.
        /// </summary>
        public static SshTarget PrepareSsh(string gcloud, TunnelProfile t, out string error)
        {
            error = null;
            CommandResult r = Run(gcloud, 120000,
                "compute", "ssh", t.Instance.Trim(),
                "--zone=" + t.Zone.Trim(),
                "--project=" + t.Project.Trim(),
                "--tunnel-through-iap",
                "--dry-run",
                "--quiet");
            if (!r.Ok)
            {
                error = r.Reason();
                return null;
            }
            SshTarget target = ParseDryRun(r.Output);
            if (target == null)
            {
                error = "Could not read the SSH user from gcloud's answer: " + LastLine(r.Output);
            }
            return target;
        }

        private static readonly Regex IdentityPattern = new Regex("\\s-i\\s+(?:\"([^\"]+)\"|(\\S+))", RegexOptions.Compiled);

        /// <summary>
        /// Reads "… -i KEY … user@compute.123" from the --dry-run line. The last
        /// word is always the target; the quoting of the ProxyCommand in between
        /// differs per system and is never needed here.
        /// </summary>
        public static SshTarget ParseDryRun(string output)
        {
            string line = LastLine(output);
            if (line == null) return null;
            int space = line.LastIndexOfAny(new char[] { ' ', '\t' });
            string last = (space >= 0 ? line.Substring(space + 1) : line).Trim().Trim('"', '\'');
            int at = last.LastIndexOf('@');
            if (at <= 0 || at == last.Length - 1) return null;

            SshTarget target = new SshTarget();
            target.User = last.Substring(0, at);
            target.HostAlias = last.Substring(at + 1);

            Match m = IdentityPattern.Match(" " + line);
            string key = m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
            if (key != null && key.EndsWith(".ppk", StringComparison.OrdinalIgnoreCase))
            {
                // PuTTY's copy (Windows); gcloud keeps the OpenSSH key beside it.
                key = key.Substring(0, key.Length - 4);
            }
            target.KeyFile = key;
            return target;
        }

        public static string DefaultKeyFile()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "google_compute_engine");
        }

        private static string LastLine(string text)
        {
            if (text == null) return null;
            string[] lines = text.Replace("\r", "").Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (lines[i].Trim().Length > 0) return lines[i].Trim();
            }
            return null;
        }
    }
}
