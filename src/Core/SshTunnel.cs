using System;
using System.Collections.Generic;
using System.Text;

namespace CloudTunnelManager
{
    /// <summary>Everything one ssh run needs.</summary>
    public sealed class TunnelOptions
    {
        public string GcloudPath;
        public string SshPath;
        public string KnownHostsFile;
        public TunnelProfile Profile;
    }

    /// <summary>
    /// Builds the ssh command line. It is what `gcloud compute ssh … --tunnel-through-iap
    /// -- -N -L …` runs under the hood, but with the system's OpenSSH on every
    /// platform: no PuTTY window on Windows, and nothing for PowerShell to eat.
    /// </summary>
    public static class SshCommand
    {
        public static string[] BuildArguments(TunnelOptions o, SshTarget target)
        {
            TunnelProfile t = o.Profile;
            List<string> args = new List<string>();
            args.Add("-N");                 // no remote command, only the forward
            args.Add("-T");                 // no terminal
            args.Add("-o"); args.Add("BatchMode=no");               // a bastion may ask for a security code (see AskPassServer)
            args.Add("-o"); args.Add("PreferredAuthentications=publickey,keyboard-interactive");
            args.Add("-o"); args.Add("ExitOnForwardFailure=yes");   // a taken port ends ssh at once
            args.Add("-o"); args.Add("ServerAliveInterval=20");     // a dead link is noticed within a minute
            args.Add("-o"); args.Add("ServerAliveCountMax=3");
            args.Add("-o"); args.Add("StrictHostKeyChecking=accept-new");
            args.Add("-o"); args.Add("UserKnownHostsFile=" + QuoteConfigValue(o.KnownHostsFile));
            args.Add("-o"); args.Add("HostKeyAlias=" + target.HostAlias);
            args.Add("-o"); args.Add("IdentitiesOnly=yes");
            args.Add("-i"); args.Add(target.KeyFile);
            args.Add("-o"); args.Add("ProxyCommand=" + ProxyCommand(o));
            args.Add("-L"); args.Add(ForwardSpec(t));
            args.Add(target.User + "@" + target.HostAlias);
            return args.ToArray();
        }

        /// <summary>127.0.0.1:3307:127.0.0.1:3306 — local side first, then where the bastion sends it.</summary>
        public static string ForwardSpec(TunnelProfile t)
        {
            return "127.0.0.1:" + t.LocalPort + ":" + t.RemoteHost.Trim() + ":" + t.RemotePort;
        }

        /// <summary>
        /// gcloud carries the SSH bytes over IAP. %p is ssh's port (22), and the
        /// command is run by the shell (Unix) or directly (Windows OpenSSH).
        /// </summary>
        public static string ProxyCommand(TunnelOptions o)
        {
            TunnelProfile t = o.Profile;
            string gcloud = o.GcloudPath.Replace("%", "%%");
            gcloud = Platform.IsWindows ? "\"" + gcloud + "\"" : "'" + gcloud.Replace("'", "'\\''") + "'";
            return gcloud + " compute start-iap-tunnel " + t.Instance.Trim() + " %p --listen-on-stdin"
                + " --project=" + t.Project.Trim() + " --zone=" + t.Zone.Trim() + " --verbosity=warning";
        }

        /// <summary>ssh splits -o values on spaces; forward slashes also work on Windows and dodge backslash escapes.</summary>
        private static string QuoteConfigValue(string path)
        {
            string p = Platform.IsWindows ? path.Replace('\\', '/') : path;
            return p.IndexOf(' ') >= 0 ? "\"" + p + "\"" : p;
        }

        /// <summary>For the activity log: the command as one line.</summary>
        public static string Describe(string program, string[] args)
        {
            StringBuilder sb = new StringBuilder(System.IO.Path.GetFileName(program));
            foreach (string a in args)
            {
                sb.Append(' ');
                sb.Append(a.IndexOf(' ') >= 0 ? "\"" + a.Replace("\"", "\\\"") + "\"" : a);
            }
            return sb.ToString();
        }

        /// <summary>
        /// The one-liner a person would type for this tunnel. On Windows the "--"
        /// is quoted, because PowerShell drops a bare "--" before gcloud sees it.
        /// </summary>
        public static string TerminalCommand(TunnelProfile t, bool windows)
        {
            return "gcloud compute ssh " + t.Instance.Trim() + " --zone=" + t.Zone.Trim() + " --tunnel-through-iap --project=" + t.Project.Trim()
                + (windows ? " '--'" : " --") + " -N -L " + t.LocalPort + ":" + t.RemoteHost.Trim() + ":" + t.RemotePort;
        }
    }

    /// <summary>A failure, put in plain words, and whether trying again could help.</summary>
    public sealed class TunnelError
    {
        public string Message;
        /// <summary>True when retrying cannot help until someone changes something.</summary>
        public bool Fatal;
        /// <summary>True when gcloud needs the person to sign in to Google (again) before anything else can work.</summary>
        public bool NeedsSignIn;
        /// <summary>True when the bastion took the SSH key but also wants a security code (two-step verification).</summary>
        public bool NeedsCode;
    }

    /// <summary>Turns ssh and gcloud output into something a person can act on.</summary>
    public static class TunnelErrors
    {
        public static TunnelError Classify(string line, int localPort)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string l = line.ToLowerInvariant();

            if (l.Contains("4033"))
                return Error(true, "IAP refused the connection (4033 not authorised). Your Google account needs the "
                    + "IAP-secured Tunnel User role (roles/iap.tunnelResourceAccessor) on the bastion or project.");
            if (l.Contains("4003") || l.Contains("failed to connect to backend"))
                return Error(false, "IAP could not reach the bastion on port 22 (4003). Is the VM running, and does its "
                    + "firewall allow 35.235.240.0/20?");
            if (l.Contains("4047") || l.Contains("4010"))
                return Error(true, "IAP could not find the bastion VM (" + TunnelErrors.Tidy(line) + ").");
            // The key is no longer in the list: it was accepted, and the second step is what is missing.
            if (l.Contains("permission denied (keyboard-interactive"))
            {
                TunnelError code = Error(true, "This bastion needs a security code (two-step verification), and ssh could not ask for it. "
                    + "Use OpenSSH 8.4 or newer.");
                code.NeedsCode = true;
                return code;
            }
            if (l.Contains("permission denied (publickey"))
                return Error(true, "The bastion refused your SSH key. With OS Login your account needs roles/compute.osLogin "
                    + "(and roles/iam.serviceAccountUser on the VM's service account).");
            if (l.Contains("unprotected private key file") || l.Contains("bad permissions"))
                return Error(true, "ssh will not use the key file because other users can read it. Limit it to your own account.");
            if (l.Contains("remote host identification has changed") || l.Contains("host key verification failed"))
                return Error(true, "The bastion's host key changed since the last connection. If the VM was rebuilt, "
                    + "use Forget saved host keys (Advanced) and connect again.");
            if (l.Contains("address already in use") || l.Contains("cannot listen to port") || l.Contains("could not request local forwarding"))
                return Error(true, "Local port " + localPort + " is already in use. Choose another port.");
            if (l.Contains("you do not currently have an active account") || l.Contains("credentialed accounts"))
                return SignInError("No Google account is signed in to gcloud. Use Sign in, then connect again.");
            if (l.Contains("reauthentication") || l.Contains("invalid_grant") || l.Contains("refreshing your current auth tokens")
                || l.Contains("refresh your current auth tokens") || l.Contains("gcloud auth login"))
                return SignInError("Your Google sign-in has expired. Use Sign in again; the tunnel reconnects afterwards.");
            if (l.Contains("was not found") && (l.Contains("instances/") || l.Contains("instance")))
                return Error(true, "gcloud cannot find that bastion VM. Check the project, zone and VM name. (" + Tidy(line) + ")");
            if (l.Contains("required 'compute.") || l.Contains("permission") && l.Contains("denied") && l.Contains("compute."))
                return Error(true, "Your Google account lacks a Compute Engine permission: " + Tidy(line));
            return null;
        }

        /// <summary>Lines gcloud prints on every run that say nothing about this one.</summary>
        public static bool IsNoise(string line)
        {
            string l = line.Trim();
            if (l.Length == 0) return true;
            if (l == "WARNING:") return true;
            if (l.IndexOf("consider installing NumPy", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (l.IndexOf("increasing_the_tcp_upload_bandwidth", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (l.StartsWith("Testing if tunnel connection works", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Python tracebacks repeat the error several times; only the first mention is worth showing.</summary>
        public static bool IsTraceback(string line)
        {
            string l = line.TrimStart();
            return l.StartsWith("Traceback (most recent call last)", StringComparison.Ordinal)
                || l.StartsWith("File \"", StringComparison.Ordinal)
                || (line.StartsWith("    ") && !l.StartsWith("-"))
                || l.StartsWith("~") || l.StartsWith("^")
                || l.StartsWith("googlecloudsdk.", StringComparison.Ordinal)
                || l.StartsWith("...<", StringComparison.Ordinal)
                || l.StartsWith(")", StringComparison.Ordinal);
        }

        public static string Tidy(string line)
        {
            string l = line.Trim();
            if (l.StartsWith("ERROR: ")) l = l.Substring(7);
            // "(gcloud.compute.ssh) Could not fetch…": the command name says nothing to the reader.
            if (l.StartsWith("(gcloud.") && l.IndexOf(") ") > 0) l = l.Substring(l.IndexOf(") ") + 2);
            l = l.Replace(": - ", ": ");
            return l.Length > 300 ? l.Substring(0, 300) + "…" : l;
        }

        private static TunnelError SignInError(string message)
        {
            TunnelError e = Error(true, message);
            e.NeedsSignIn = true;
            return e;
        }

        private static TunnelError Error(bool fatal, string message)
        {
            TunnelError e = new TunnelError();
            e.Fatal = fatal;
            e.Message = message;
            return e;
        }
    }
}
