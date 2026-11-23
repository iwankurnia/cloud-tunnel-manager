using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CloudTunnelManager.Tests
{
    /// <summary>
    /// Console test runner (no test framework, so it runs the same on every OS).
    /// Uses fakessh, a stand-in for ssh that sits beside this program.
    ///   TunnelTests           unit and controller tests
    ///   TunnelTests --live    also runs the real gcloud + ssh against the staging bastion
    /// </summary>
    internal static class TunnelTests
    {
        private static int _passed, _failed;

        private static int Main(string[] args)
        {
            Parsing();
            Arguments();
            Classification();
            Profiles();
            Controller();
            if (Array.IndexOf(args, "--live") >= 0) Live();

            Console.WriteLine();
            Console.WriteLine(_failed == 0 ? "All " + _passed + " checks passed." : _failed + " of " + (_passed + _failed) + " checks FAILED.");
            return _failed == 0 ? 0 : 1;
        }

        private static void Check(string name, bool ok, string detail = null)
        {
            if (ok) _passed++; else _failed++;
            Console.WriteLine((ok ? "  pass  " : "  FAIL  ") + name + (ok || detail == null ? "" : "   (" + detail + ")"));
        }

        // ------------------------------------------------------------------

        private static void Parsing()
        {
            Console.WriteLine("Reading gcloud's answers");

            // Captured from gcloud 594 on Windows (PuTTY form, nested quotes in the ProxyCommand).
            string windows = "\"C:\\Users\\a\\AppData\\Local\\Google\\Cloud SDK\\google-cloud-sdk\\bin\\sdk\\putty.exe\" -t -i C:\\Users\\a\\.ssh\\google_compute_engine.ppk "
                + "-proxycmd \"\"C:\\\\Users\\\\a\\\\AppData\\\\Local\\\\Google\\\\Cloud SDK\\\\google-cloud-sdk\\\\bin\\\\..\\\\platform\\\\bundledpython\\\\python.exe\" \"-S\" "
                + "compute start-iap-tunnel \"hms-id-db-bastion-stg\" %port --listen-on-stdin \"--project=hms-tpa-system\" \"--zone=asia-southeast2-a\" \"--verbosity=warning\"\" "
                + "iwan_kurnia_healthmetrics_com@compute.2752386192159001369";
            SshTarget w = GcloudCli.ParseDryRun("Updating project ssh metadata...\r\n" + windows + "\r\n");
            Check("Windows dry-run: user", w != null && w.User == "iwan_kurnia_healthmetrics_com", w == null ? "null" : w.User);
            Check("Windows dry-run: host alias", w != null && w.HostAlias == "compute.2752386192159001369", w == null ? "null" : w.HostAlias);
            Check("Windows dry-run: OpenSSH key beside the .ppk", w != null && w.KeyFile == "C:\\Users\\a\\.ssh\\google_compute_engine", w == null ? "null" : w.KeyFile);

            string linux = "/usr/bin/ssh -t -i /home/alice/.ssh/google_compute_engine -o CheckHostIP=no -o HashKnownHosts=no "
                + "-o HostKeyAlias=compute.42 -o IdentitiesOnly=yes -o StrictHostKeyChecking=no "
                + "-o UserKnownHostsFile=/home/alice/.ssh/google_compute_known_hosts "
                + "-o ProxyCommand='/usr/lib/google-cloud-sdk/platform/bundledpythonunix/bin/python3 -S /usr/lib/google-cloud-sdk/lib/gcloud.py "
                + "compute start-iap-tunnel bastion %p --listen-on-stdin --project=p --zone=z --verbosity=warning' -o ProxyUseFdpass=no alice@compute.42";
            SshTarget l = GcloudCli.ParseDryRun(linux + "\n");
            Check("Linux dry-run: user and host", l != null && l.User == "alice" && l.HostAlias == "compute.42");
            Check("Linux dry-run: key", l != null && l.KeyFile == "/home/alice/.ssh/google_compute_engine", l == null ? "null" : l.KeyFile);
            Check("Dry-run without a target is rejected", GcloudCli.ParseDryRun("nothing useful here") == null);
            Check("Empty dry-run is rejected", GcloudCli.ParseDryRun("") == null);

            List<GcloudAccount> accounts = GcloudCli.ParseAccounts("[{\"account\":\"a@example.com\",\"status\":\"ACTIVE\"},{\"account\":\"b@example.com\",\"status\":\"\"}]");
            Check("Accounts: two read, first active", accounts.Count == 2 && accounts[0].Active && !accounts[1].Active);
            Check("Accounts: none signed in", GcloudCli.ParseAccounts("[]").Count == 0);

            Check("Sign-in address found in gcloud's text",
                GcloudCli.FindSignInUrl("    https://accounts.google.com/o/oauth2/auth?response_type=code&client_id=1") == "https://accounts.google.com/o/oauth2/auth?response_type=code&client_id=1");
        }

        private static TunnelProfile Staging()
        {
            TunnelProfile t = KnownTunnels.Defaults()[0];
            return t;
        }

        private static void Arguments()
        {
            Console.WriteLine("Building the ssh command");
            TunnelOptions o = new TunnelOptions();
            o.GcloudPath = Platform.IsWindows ? @"C:\Program Files\Google Cloud SDK\bin\gcloud.cmd" : "/opt/google cloud/bin/gcloud";
            o.SshPath = "ssh";
            o.KnownHostsFile = Platform.IsWindows ? @"C:\Users\A B\AppData\Local\CloudTunnelManager\known_hosts" : "/home/a b/.local/share/CloudTunnelManager/known_hosts";
            o.Profile = Staging();
            SshTarget target = new SshTarget { User = "iwan", HostAlias = "compute.1", KeyFile = "/k/google_compute_engine" };
            string[] a = SshCommand.BuildArguments(o, target);
            string all = string.Join(" | ", a);

            Check("No remote command, no terminal (-N -T)", a[0] == "-N" && a[1] == "-T");
            Check("Forward is 127.0.0.1:3307 → 127.0.0.1:3306", IndexAfter(a, "-L") == "127.0.0.1:3307:127.0.0.1:3306", IndexAfter(a, "-L"));
            Check("Target last: user@compute.id", a[a.Length - 1] == "iwan@compute.1");
            Check("Never waits for typed input", all.Contains("BatchMode=yes"));
            Check("A taken port ends ssh", all.Contains("ExitOnForwardFailure=yes"));
            Check("Keep-alives on", all.Contains("ServerAliveInterval=20"));
            Check("Host key kept under the VM's alias", all.Contains("HostKeyAlias=compute.1"));
            string known = Array.Find(a, x => x.StartsWith("UserKnownHostsFile="));
            Check("known_hosts path with a space is quoted", known != null && known.Contains("\"") && !known.Contains("\\"), known);
            string proxy = Array.Find(a, x => x.StartsWith("ProxyCommand="));
            Check("ProxyCommand runs start-iap-tunnel on %p over stdin",
                proxy != null && proxy.Contains(" compute start-iap-tunnel hms-id-db-bastion-stg %p --listen-on-stdin --project=hms-tpa-system --zone=asia-southeast2-a"), proxy);
            Check("ProxyCommand quotes a gcloud path with spaces",
                proxy != null && (Platform.IsWindows ? proxy.Contains("\"C:\\Program Files\\Google Cloud SDK\\bin\\gcloud.cmd\"") : proxy.Contains("'/opt/google cloud/bin/gcloud'")), proxy);

            string kh = "/home/a/.local/share/CloudTunnelManager/known_hosts";
            Check("Leftover check: our ssh is recognised",
                LeftoverTunnels.IsOurSsh("/usr/bin/ssh -N -T -o UserKnownHostsFile=" + kh + " -L 127.0.0.1:3307:127.0.0.1:3306 u@compute.1", kh));
            Check("Leftover check: our ssh with a quoted path (macOS) is recognised",
                LeftoverTunnels.IsOurSsh("/usr/bin/ssh -N -o UserKnownHostsFile=\"/Users/a/Library/Application Support/CloudTunnelManager/known_hosts\" u@h",
                    "/Users/a/Library/Application Support/CloudTunnelManager/known_hosts"));
            Check("Leftover check: someone else's ssh is left alone", !LeftoverTunnels.IsOurSsh("/usr/bin/ssh -N -L 3307:db:3306 me@jump", kh));
            Check("Leftover check: a non-ssh program is left alone", !LeftoverTunnels.IsOurSsh("/usr/bin/vim UserKnownHostsFile=" + kh, kh));

            TunnelProfile t = Staging();
            Check("Copy command for PowerShell quotes the --",
                SshCommand.TerminalCommand(t, true) == "gcloud compute ssh hms-id-db-bastion-stg --zone=asia-southeast2-a --tunnel-through-iap --project=hms-tpa-system '--' -N -L 3307:127.0.0.1:3306",
                SshCommand.TerminalCommand(t, true));
            Check("Copy command for bash keeps a bare --", SshCommand.TerminalCommand(t, false).Contains(" -- -N -L 3307:127.0.0.1:3306"));
        }

        private static string IndexAfter(string[] a, string flag)
        {
            int i = Array.IndexOf(a, flag);
            return i >= 0 && i < a.Length - 1 ? a[i + 1] : null;
        }

        private static void Classification()
        {
            Console.WriteLine("Putting failures in plain words");
            TunnelError e = TunnelErrors.Classify("ERROR: [0] Error during local connection to [stdin]: Error while connecting [4033: 'not authorized'].", 3307);
            Check("4033 is fatal and names the IAP role", e != null && e.Fatal && e.Message.Contains("roles/iap.tunnelResourceAccessor"));
            e = TunnelErrors.Classify("x@compute.1: Permission denied (publickey).", 3307);
            Check("Key refused is fatal and names OS Login", e != null && e.Fatal && e.Message.Contains("roles/compute.osLogin"));
            e = TunnelErrors.Classify("Error while connecting [4003: 'failed to connect to backend'].", 3307);
            Check("4003 is retried", e != null && !e.Fatal);
            e = TunnelErrors.Classify("bind [127.0.0.1]:3307: Address already in use", 3307);
            Check("Taken port is fatal", e != null && e.Fatal && e.Message.Contains("3307"));
            e = TunnelErrors.Classify("ERROR: (gcloud.compute.ssh) You do not currently have an active account selected.", 3307);
            Check("Not signed in is fatal", e != null && e.Fatal && e.Message.Contains("Sign in"));
            Check("Not signed in needs a sign-in, not a sign-in again", e != null && e.NeedsSignIn && !e.Message.Contains("Sign in again"));
            e = TunnelErrors.Classify("ERROR: (gcloud.compute.ssh) There was a problem refreshing your current auth tokens: Reauthentication failed.", 3307);
            Check("Expired sign-in is fatal", e != null && e.Fatal && e.Message.Contains("Sign in"));
            Check("Expired sign-in asks to sign in again", e != null && e.NeedsSignIn && e.Message.Contains("Sign in again"));
            e = TunnelErrors.Classify("There was a problem refreshing your current auth tokens: Reauthentication failed. cannot prompt during non-interactive execution. Please run:", 3307);
            Check("Non-interactive reauthentication asks to sign in again", e != null && e.Fatal && e.NeedsSignIn && e.Message.Contains("Sign in again"));
            e = TunnelErrors.Classify("bind [127.0.0.1]:3307: Address already in use", 3307);
            Check("Other errors do not ask for a sign-in", e != null && !e.NeedsSignIn);
            e = TunnelErrors.Classify("ERROR: (gcloud.compute.ssh) Could not fetch resource:\n - The resource 'projects/p/zones/z/instances/x' was not found", 3307);
            Check("Missing VM is fatal", e != null && e.Fatal && e.Message.Contains("cannot find that bastion"));
            CommandResult missing = new CommandResult();
            missing.ExitCode = 1;
            missing.Error = "ERROR: (gcloud.compute.ssh) Could not fetch resource:\r\n - The resource 'projects/p/zones/z/instances/hms-id-db-bastion' was not found\r\n\r\n";
            string reason = missing.Reason();
            Check("gcloud's error keeps its detail line", reason.Contains("was not found"), reason);
            e = TunnelErrors.Classify(reason, 3308);
            Check("…so a missing VM from the dry-run stops instead of retrying", e != null && e.Fatal, reason);
            Check("An ordinary line is not an error", TunnelErrors.Classify("Authenticated to compute.1 via proxy", 3307) == null);
            Check("NumPy advice is noise", TunnelErrors.IsNoise("To increase the performance of the tunnel, consider installing NumPy. For instructions,"));
            Check("Traceback lines are skipped", TunnelErrors.IsTraceback("  File \"C:\\x\\iap_tunnel.py\", line 805, in RunReceiveLocalData"));
        }

        private static void Profiles()
        {
            Console.WriteLine("Saved tunnels");
            List<TunnelProfile> d = KnownTunnels.Defaults();
            Check("Two starting tunnels, staging 3307 and production 3308",
                d.Count == 2 && d[0].Instance == "hms-id-db-bastion-stg" && d[0].LocalPort == 3307 && d[1].Instance == "hms-id-db-bastion-prd" && d[1].LocalPort == 3308);
            Check("Starting tunnels are valid", d[0].Problem() == null && d[1].Problem() == null);
            TunnelProfile bad = Staging();
            bad.Instance = "bastion; rm -rf";
            Check("Shell characters in a name are refused", bad.Problem() != null);
            bad = Staging();
            bad.LocalPort = 0;
            Check("Port 0 is refused", bad.Problem() != null);
            // On a fresh Linux account ~/.local/share does not exist yet; the paths must still be absolute.
            Check("Data folder is an absolute path", Path.IsPathRooted(Platform.DataDir), Platform.DataDir);
            Check("Settings folder is an absolute path", Path.IsPathRooted(Platform.ConfigDir), Platform.ConfigDir);
        }

        // ------------------------------------------------------------------

        private sealed class Run : IDisposable
        {
            public readonly TunnelController Controller = new TunnelController();
            public readonly List<string> States = new List<string>();
            public readonly List<string> Lines = new List<string>();
            public string LastDetail;

            public Run()
            {
                Controller.StateChanged += (s, d) => { lock (States) { States.Add(s.ToString()); LastDetail = d; } };
                Controller.Log += l => { lock (Lines) Lines.Add(l); };
                Controller.BackoffMs = new int[] { 300, 300 };
                Controller.ReadyPollMs = 100;
                Controller.ProbeHost = "127.0.0.1"; // keep the tests off the internet
                Controller.ProbePort = 1;
                Controller.Prepare = o => Tuple.Create(new SshTarget { User = "tester", HostAlias = "compute.1", KeyFile = KeyFile }, (string)null);
            }

            public bool WaitFor(TunnelState state, int ms)
            {
                DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
                while (DateTime.UtcNow < end)
                {
                    if (Controller.State == state) return true;
                    Thread.Sleep(50);
                }
                return Controller.State == state;
            }

            public bool Saw(string state)
            {
                lock (States) return States.Contains(state);
            }

            public void Dispose() { Controller.Dispose(); }
        }

        private static string KeyFile;
        private static string FakeSsh;

        private static TunnelOptions Options(int port)
        {
            TunnelOptions o = new TunnelOptions();
            o.GcloudPath = "gcloud";
            o.SshPath = FakeSsh;
            o.KnownHostsFile = Path.Combine(Path.GetTempPath(), "ctm-tests", "known_hosts");
            o.Profile = Staging();
            o.Profile.LocalPort = port;
            return o;
        }

        private static void Controller()
        {
            Console.WriteLine("Running tunnels (fakessh)");
            FakeSsh = Path.Combine(AppContext.BaseDirectory, "fakessh" + Platform.ExeSuffix);
            if (!File.Exists(FakeSsh))
            {
                Check("fakessh beside the tests", false, FakeSsh);
                return;
            }
            string dir = Path.Combine(Path.GetTempPath(), "ctm-tests");
            Directory.CreateDirectory(dir);
            KeyFile = Path.Combine(dir, "google_compute_engine");
            File.WriteAllText(KeyFile, "not a real key");

            int port = PortInspector.NextFree(47310);

            Environment.SetEnvironmentVariable("FAKESSH_MODE", "listen");
            Environment.SetEnvironmentVariable("FAKESSH_ARGS", Path.Combine(dir, "args.txt"));
            using (Run r = new Run())
            {
                r.Controller.Connect(Options(port));
                bool up = r.WaitFor(TunnelState.Connected, 15000);
                Check("Working tunnel reaches Connected", up, r.LastDetail);
                Check("Local port is listening", PortInspector.IsInUse(port));
                string[] args = File.Exists(Path.Combine(dir, "args.txt")) ? File.ReadAllLines(Path.Combine(dir, "args.txt")) : new string[0];
                Check("ssh received the forward and the target", Array.IndexOf(args, "127.0.0.1:" + port + ":127.0.0.1:3306") >= 0 && args.Length > 0 && args[args.Length - 1] == "tester@compute.1");
                r.Controller.Disconnect();
                Check("Disconnect reports Disconnected", r.Controller.State == TunnelState.Disconnected);
                Thread.Sleep(1500);
                Check("Disconnect frees the port", !PortInspector.IsInUse(port));
            }
            Environment.SetEnvironmentVariable("FAKESSH_ARGS", null);

            Environment.SetEnvironmentVariable("FAKESSH_MODE", "4033");
            using (Run r = new Run())
            {
                r.Controller.Connect(Options(port));
                bool stopped = WaitForDetail(r, 10000);
                Thread.Sleep(1200);
                Check("IAP 4033 stops without retrying", stopped && r.Controller.State == TunnelState.Disconnected && !r.Saw("Reconnecting"), string.Join(",", r.States));
                Check("IAP 4033 names the missing role", r.LastDetail != null && r.LastDetail.Contains("roles/iap.tunnelResourceAccessor"), r.LastDetail);
                Check("Traceback kept out of the log", !r.Lines.Exists(x => x.Contains("Traceback")));
            }

            Environment.SetEnvironmentVariable("FAKESSH_MODE", "publickey");
            using (Run r = new Run())
            {
                r.Controller.Connect(Options(port));
                WaitForDetail(r, 10000);
                Check("Key refused stops and names OS Login", r.Controller.State == TunnelState.Disconnected && r.LastDetail != null && r.LastDetail.Contains("roles/compute.osLogin"), r.LastDetail);
            }

            Environment.SetEnvironmentVariable("FAKESSH_MODE", "4003");
            using (Run r = new Run())
            {
                r.Controller.Connect(Options(port));
                bool retrying = r.WaitFor(TunnelState.Reconnecting, 10000);
                Check("IAP 4003 (VM unreachable) is retried", retrying, r.LastDetail);
                r.Controller.Disconnect();
            }

            string stateFile = Path.Combine(dir, "die-once.state");
            if (File.Exists(stateFile)) File.Delete(stateFile);
            Environment.SetEnvironmentVariable("FAKESSH_MODE", "die-once:1500");
            Environment.SetEnvironmentVariable("FAKESSH_STATE", stateFile);
            using (Run r = new Run())
            {
                r.Controller.Connect(Options(port));
                bool up = r.WaitFor(TunnelState.Connected, 15000);
                bool dropped = r.WaitFor(TunnelState.Reconnecting, 10000);
                bool back = r.WaitFor(TunnelState.Connected, 15000);
                Check("Dropped link: Connected → Reconnecting → Connected", up && dropped && back, string.Join(",", r.States));
                Check("Reconnect reused the prepared login (one gcloud run)", r.Lines.FindAll(x => x.StartsWith("> gcloud compute ssh")).Count == 1);
                r.Controller.Disconnect();
            }
            Environment.SetEnvironmentVariable("FAKESSH_STATE", null);

            Environment.SetEnvironmentVariable("FAKESSH_MODE", "listen");
            TcpListener holder = new TcpListener(IPAddress.Loopback, port);
            holder.Start();
            using (Run r = new Run())
            {
                r.Controller.Connect(Options(port));
                Check("Taken port refused before ssh starts", r.Controller.State == TunnelState.Disconnected && r.LastDetail != null && r.LastDetail.Contains("already in use"), r.LastDetail);
                Check("ssh was not started for a taken port", !r.Lines.Exists(x => x.StartsWith("> fakessh")));
            }
            holder.Stop();

            using (Run r = new Run())
            {
                r.Controller.Prepare = o => Tuple.Create<SshTarget, string>(null, "ERROR: (gcloud.compute.ssh) You do not currently have an active account selected.");
                r.Controller.Connect(Options(port));
                WaitForDetail(r, 5000);
                Check("Not signed in: stops and asks to sign in", r.Controller.State == TunnelState.Disconnected && r.LastDetail != null && r.LastDetail.Contains("Sign in"), r.LastDetail);
                Check("Not signed in: controller reports a sign-in stop", r.Controller.StoppedForSignIn);
            }

            using (Run r = new Run())
            {
                r.Controller.Prepare = o => Tuple.Create<SshTarget, string>(null, "ERROR: (gcloud.compute.ssh) There was a problem refreshing your current auth tokens: Reauthentication failed. cannot prompt during non-interactive execution.");
                r.Controller.Connect(Options(port));
                WaitForDetail(r, 5000);
                Check("Expired sign-in: stops without retrying", r.Controller.State == TunnelState.Disconnected && r.LastDetail != null && r.LastDetail.Contains("Sign in again"), r.LastDetail);
                Check("Expired sign-in: controller reports a sign-in stop", r.Controller.StoppedForSignIn);
                r.Controller.Prepare = o => Tuple.Create<SshTarget, string>(null, "ERROR: (gcloud.compute.ssh) Could not fetch resource: - The resource 'projects/p/zones/z/instances/x' was not found");
                r.LastDetail = null;
                r.Controller.Connect(Options(port));
                WaitForDetail(r, 5000);
                Check("A later non-sign-in stop clears the sign-in flag", r.Controller.State == TunnelState.Disconnected && !r.Controller.StoppedForSignIn, r.LastDetail);
            }

            Environment.SetEnvironmentVariable("FAKESSH_MODE", "hang");
            using (Run r = new Run())
            {
                r.Controller.ReadyTimeoutMs = 1500;
                r.Controller.AutoReconnect = false;
                r.Controller.Connect(Options(port));
                WaitForDetail(r, 8000);
                Check("Tunnel that never opens times out", r.Controller.State == TunnelState.Disconnected && r.LastDetail != null && r.LastDetail.Contains("did not open"), r.LastDetail);
            }
            Thread.Sleep(500);
            Check("No fakessh left running", Process.GetProcessesByName("fakessh").Length == 0);
            Environment.SetEnvironmentVariable("FAKESSH_MODE", null);
        }

        /// <summary>Waits until the controller has stopped with a reason.</summary>
        private static bool WaitForDetail(Run r, int ms)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < end)
            {
                if (r.Controller.State == TunnelState.Disconnected && r.LastDetail != null) return true;
                Thread.Sleep(50);
            }
            return false;
        }

        // ------------------------------------------------------------------

        private static void Live()
        {
            Console.WriteLine("Live: real gcloud and ssh against the staging bastion");
            string gcloud = ToolLocator.FindGcloud();
            string ssh = ToolLocator.FindSsh();
            Check("gcloud found", gcloud != null, "not found");
            Check("ssh found", ssh != null, "not found");
            if (gcloud == null || ssh == null) return;

            TunnelOptions o = new TunnelOptions();
            o.GcloudPath = gcloud;
            o.SshPath = ssh;
            o.KnownHostsFile = Path.Combine(Path.GetTempPath(), "ctm-tests", "live_known_hosts");
            o.Profile = Staging();
            o.Profile.LocalPort = PortInspector.NextFree(47400);

            using (TunnelController c = new TunnelController())
            {
                string detail = null;
                c.StateChanged += (s, d) => { detail = d; Console.WriteLine("        state " + s + (d != null ? ": " + d : "")); };
                c.Log += l => Console.WriteLine("        | " + l);
                c.Connect(o);
                DateTime end = DateTime.UtcNow.AddSeconds(120);
                while (DateTime.UtcNow < end && c.State != TunnelState.Connected && !(c.State == TunnelState.Disconnected && detail != null)) Thread.Sleep(200);
                Check("Live run ends Connected, or stopped with a reason", c.State == TunnelState.Connected || detail != null, c.State.ToString());
                c.Disconnect();
            }
        }
    }
}
