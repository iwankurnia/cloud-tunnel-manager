using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CloudTunnelManager
{
    public enum TunnelState
    {
        Disconnected,
        Connecting,
        Connected,
        Reconnecting
    }

    /// <summary>
    /// Owns one tunnel: asks gcloud to prepare the SSH login, runs ssh with the
    /// IAP proxy command and the -L forward, watches it, and brings it back when
    /// it dies or the network drops, until Disconnect is called. Failures that a
    /// retry cannot fix (IAP refuses, key refused, port taken, signed out) stop
    /// it with the reason instead of retrying for ever.
    ///
    /// Drop detection never opens a connection through the tunnel (a half-open
    /// MySQL handshake counts against max_connect_errors). It watches the ssh
    /// process (ssh's own keep-alives end it on a dead link) and the
    /// reachability of Google's IAP tunnel endpoint.
    /// </summary>
    public sealed class TunnelController : IDisposable
    {
        /// <summary>Raised on a background thread. Handlers must not block.</summary>
        public event Action<TunnelState, string> StateChanged;

        /// <summary>Raised on a background thread. Handlers must not block.</summary>
        public event Action<string> Log;

        /// <summary>
        /// The bastion wants a security code (two-step verification). Raised on a background
        /// thread; handlers must not block, and answer later with Answer or Cancel.
        /// </summary>
        public event Action<SecurityPrompt> CodeNeeded;

        // Tunables. Public so the tests can shorten them.
        public bool AutoReconnect = true;
        public string ProbeHost = "tunnel.cloudproxy.app";
        public int ProbePort = 443;
        public int ProbeIntervalMs = 10000;
        public int ProbeRetryMs = 3000;
        public int ProbeTimeoutMs = 4000;
        public int ProbeFailuresBeforeDrop = 2;
        public int WaitForNetworkMs = 5000;
        public int ReadyPollMs = 400;
        public int ReadyTimeoutMs = 90000;
        /// <summary>For all questions of one sign-in together. sshd hangs up after 120 s (LoginGraceTime), and ssh does not notice while it asks.</summary>
        public int CodeTimeoutMs = 110000;
        /// <summary>The program ssh starts to ask a question: this one (see AskPassServer).</summary>
        public string AskPassProgram = Environment.ProcessPath;
        /// <summary>Shared between tunnels, so that only one asks for a security code at a time.</summary>
        public CodeQueue Codes = new CodeQueue();
        public int[] BackoffMs = new int[] { 2000, 5000, 10000, 20000, 30000 };

        /// <summary>Works out the SSH user and key; gcloud by default, replaced in the tests.</summary>
        public Func<TunnelOptions, Tuple<SshTarget, string>> Prepare = DefaultPrepare;

        private readonly object _sync = new object();
        private readonly Timer _retryTimer;
        private readonly Timer _probeTimer;
        private readonly Timer _readyTimer;
        private readonly ChildProcessJob _job = new ChildProcessJob();

        private TunnelOptions _options;
        private SshTarget _target;
        private Process _process;
        private int _generation;
        private bool _desired;
        private bool _disposed;
        private bool _preparing;
        private TunnelState _state = TunnelState.Disconnected;
        private int _attempt;
        private int _probeFailures;
        private bool _probeBaseline;
        private bool _probeDisabled;
        private bool _waitingForNetwork;
        private DateTime _startedAt;
        private string _lastError;
        private TunnelError _diagnosis;
        private string _lastFailure;
        private bool _stoppedForSignIn;
        private AskPassServer _askPass;
        private SecurityPrompt _prompt;
        private bool _codeAsked;
        private bool _codeGiven;
        private DateTime _codeDeadline;
        /// <summary>This bastion asked for a code before, so a new sign-in waits for its turn before it starts.</summary>
        private bool _codeExpected;
        private bool _waitingForTurn;

        public TunnelController()
        {
            _retryTimer = new Timer(RetryTick, null, Timeout.Infinite, Timeout.Infinite);
            _probeTimer = new Timer(ProbeTick, null, Timeout.Infinite, Timeout.Infinite);
            _readyTimer = new Timer(ReadyTick, null, Timeout.Infinite, Timeout.Infinite);
        }

        public TunnelState State
        {
            get { lock (_sync) { return _state; } }
        }

        /// <summary>True when the last stop was because gcloud needs the person to sign in to Google again.</summary>
        public bool StoppedForSignIn
        {
            get { lock (_sync) { return _stoppedForSignIn; } }
        }

        public static Tuple<SshTarget, string> DefaultPrepare(TunnelOptions o)
        {
            string error;
            SshTarget target = GcloudCli.PrepareSsh(o.GcloudPath, o.Profile, out error);
            if (target != null && (string.IsNullOrEmpty(target.KeyFile) || !File.Exists(target.KeyFile)))
            {
                target.KeyFile = GcloudCli.DefaultKeyFile();
            }
            return Tuple.Create(target, error);
        }

        // ------------------------------------------------------------------
        // Commands
        // ------------------------------------------------------------------

        public void Connect(TunnelOptions options)
        {
            lock (_sync)
            {
                if (_disposed || _desired) return;
                if (_options == null || _options.Profile.Instance != options.Profile.Instance) _codeExpected = false;
                _options = options;
                _target = null;
                _desired = true;
                _attempt = 0;
                _probeFailures = 0;
                _probeBaseline = false;
                _probeDisabled = false;
                _waitingForNetwork = false;
                _lastFailure = null;
                _stoppedForSignIn = false;
                BeginLocked();
            }
        }

        public void Disconnect()
        {
            bool wasActive;
            Process stopped;
            lock (_sync)
            {
                wasActive = _desired || _state != TunnelState.Disconnected;
                _desired = false;
                StopTimersLocked();
                stopped = KillProcessLocked();
                LeaveQueueLocked();
            }
            // Wait for ssh to be gone, outside the lock, so the local port is free when
            // Disconnect returns (on Linux a quick reconnect would otherwise find it taken).
            WaitGone(stopped);
            lock (_sync)
            {
                if (wasActive && !_desired && _state != TunnelState.Disconnected)
                {
                    EmitLog("Disconnected.");
                    SetState(TunnelState.Disconnected, null);
                }
            }
        }

        private static void WaitGone(Process p)
        {
            if (p == null) return;
            try { p.WaitForExit(3000); } catch { }
        }

        /// <summary>Restart a healthy tunnel, e.g. after the computer wakes from sleep.</summary>
        public void RestartIfConnected(string reason)
        {
            lock (_sync)
            {
                if (!_desired || !AutoReconnect || _state != TunnelState.Connected) return;
                EmitLog(reason);
                StopTimersLocked();
                KillProcessLocked();
                _attempt = 0;
                _waitingForNetwork = false;
                SetState(TunnelState.Reconnecting, reason);
                Arm(_retryTimer, 1000);
            }
        }

        /// <summary>Ask for an early network check, e.g. when the OS reports a network change.</summary>
        public void CheckNetworkNow()
        {
            lock (_sync)
            {
                if (!_desired || !AutoReconnect || _probeDisabled || _state != TunnelState.Connected) return;
                Arm(_probeTimer, 500);
            }
        }

        public void Dispose()
        {
            Disconnect();
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _retryTimer.Dispose();
            _probeTimer.Dispose();
            _readyTimer.Dispose();
            _job.Dispose();
        }

        // ------------------------------------------------------------------
        // Start: prepare with gcloud (once per Connect), then ssh
        // ------------------------------------------------------------------

        private void BeginLocked()
        {
            int port = _options.Profile.LocalPort;
            if (PortInspector.IsInUse(port))
            {
                // (Naming the owner runs ss/lsof, which must not happen under the lock;
                // the window names it in its own port hint.)
                FailLocked("Local port " + port + " is already in use by another program. Choose another port.");
                return;
            }
            if (_target != null)
            {
                StartProcessLocked();
                return;
            }

            _generation++;
            int gen = _generation;
            _preparing = true;
            SetState(_attempt == 0 ? TunnelState.Connecting : TunnelState.Reconnecting,
                "Checking your Google sign-in and SSH key with gcloud…");
            EmitLog("> gcloud compute ssh " + _options.Profile.Instance + " --zone=" + _options.Profile.Zone + " --project="
                + _options.Profile.Project + " --tunnel-through-iap --dry-run");
            TunnelOptions options = _options;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Tuple<SshTarget, string> result;
                try { result = Prepare(options); }
                catch (Exception ex) { result = Tuple.Create<SshTarget, string>(null, ex.Message); }

                lock (_sync)
                {
                    _preparing = false;
                    if (!_desired || gen != _generation) return;
                    if (result.Item1 == null)
                    {
                        string why = result.Item2 ?? "gcloud could not prepare the SSH login.";
                        EmitLog(why);
                        TunnelError e = TunnelErrors.Classify(why, options.Profile.LocalPort);
                        if ((e != null && e.Fatal) || !AutoReconnect)
                        {
                            FailLocked(e != null ? e.Message : why, e != null && e.NeedsSignIn);
                            return;
                        }
                        _lastFailure = e != null ? e.Message : why;
                        ScheduleRetryLocked(_lastFailure);
                        return;
                    }
                    _target = result.Item1;
                    EmitLog("SSH login: " + _target.User + "@" + _target.HostAlias + ", key " + _target.KeyFile);
                    if (!File.Exists(_target.KeyFile))
                    {
                        FailLocked("gcloud did not leave an SSH key at " + _target.KeyFile + ".");
                        return;
                    }
                    StartProcessLocked();
                }
            });
        }

        private void StartProcessLocked()
        {
            if (_codeExpected && !Codes.TryEnter(this, OnTurn))
            {
                WaitForTurnLocked();
                return;
            }
            _generation++;
            int gen = _generation;
            _lastError = null;
            _diagnosis = null;
            _codeAsked = false;
            _codeGiven = false;

            try { Directory.CreateDirectory(Path.GetDirectoryName(_options.KnownHostsFile)); } catch { }

            string[] args = SshCommand.BuildArguments(_options, _target);
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = _options.SshPath;
            foreach (string a in args) psi.ArgumentList.Add(a);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.Environment["PATH"] = ToolLocator.ChildPath(_options.GcloudPath);
            psi.Environment["CLOUDSDK_CORE_DISABLE_COLOR"] = "true";
            _askPass = new AskPassServer(text => OnQuestion(gen, text));
            _askPass.Configure(psi, AskPassProgram);

            Process p = new Process();
            p.StartInfo = psi;
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += (s, e) => OnLine(gen, e.Data);
            p.ErrorDataReceived += (s, e) => OnLine(gen, e.Data);
            p.Exited += (s, e) => OnExited(p, gen);

            EmitLog("> " + SshCommand.Describe(_options.SshPath, args));
            try
            {
                p.Start();
            }
            catch (Exception ex)
            {
                if (!(ex is Win32Exception) && !(ex is InvalidOperationException)) throw;
                p.Dispose();
                FailLocked("Could not start ssh (" + _options.SshPath + "): " + ex.Message);
                return;
            }

            _job.Add(p);
            _process = p;
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _startedAt = DateTime.UtcNow;

            if (_attempt == 0)
            {
                SetState(TunnelState.Connecting, "Opening the tunnel through IAP…");
            }
            else
            {
                SetState(TunnelState.Reconnecting, "Opening the tunnel again (attempt " + _attempt + ")…"
                    + (_lastFailure != null ? " Last result: " + _lastFailure : ""));
            }
            Arm(_readyTimer, ReadyPollMs);
        }

        /// <summary>
        /// Stops the current process on purpose; its exit will be ignored. Only signals:
        /// nothing here may block while the lock is held. Returns the process so a caller
        /// can wait for it outside the lock.
        /// </summary>
        private Process KillProcessLocked()
        {
            _generation++;
            EndQuestionsLocked();
            Process p = _process;
            _process = null;
            if (p == null) return null;
            try
            {
                if (!p.HasExited) p.Kill(true);
            }
            catch
            {
                // Already gone.
            }
            return p;
        }

        private void WaitForTurnLocked()
        {
            _waitingForTurn = true;
            EmitLog("Waiting: another tunnel is asking for its security code first.");
            SetState(_attempt == 0 ? TunnelState.Connecting : TunnelState.Reconnecting, "Waiting for its turn to ask for a security code…");
        }

        /// <summary>The tunnel before this one is done asking: start the sign-in afresh, with the bastion's full two minutes.</summary>
        private void OnTurn()
        {
            lock (_sync)
            {
                if (!_desired || !_waitingForTurn)
                {
                    Codes.Leave(this);
                    return;
                }
                _waitingForTurn = false;
                BeginLocked();
            }
        }

        private void LeaveQueueLocked()
        {
            _waitingForTurn = false;
            Codes.Leave(this);
        }

        /// <summary>No more questions for this ssh run; one still on screen is withdrawn.</summary>
        private void EndQuestionsLocked()
        {
            if (_askPass != null) _askPass.Dispose();
            _askPass = null;
            SecurityPrompt open = _prompt;
            _prompt = null;
            if (open != null) open.Withdraw();
        }

        /// <summary>
        /// ssh asks something. Blocks (on the pipe's own thread) until the person has
        /// answered; null when there is no answer. The answer itself is never logged.
        /// </summary>
        private string OnQuestion(int gen, string text)
        {
            SecurityPrompt prompt = SecurityPrompt.Parse(text);
            Action<SecurityPrompt> handler = CodeNeeded;
            int timeLeft;
            lock (_sync)
            {
                if (!_desired || gen != _generation) return null;
                if (prompt.Kind == PromptKind.Passphrase)
                {
                    FailLocked("The SSH key " + _target.KeyFile + " has a passphrase, which this app cannot enter. "
                        + "Remove it (ssh-keygen -p), or add the key to your SSH agent.");
                    return null;
                }
                _codeExpected = true;
                if (!Codes.TryEnter(this, OnTurn))
                {
                    Arm(_readyTimer, Timeout.Infinite);
                    KillProcessLocked();
                    WaitForTurnLocked();
                    return null;
                }
                if (!_codeAsked) _codeDeadline = DateTime.UtcNow.AddMilliseconds(CodeTimeoutMs);
                _codeAsked = true;
                prompt.Again = _codeGiven;
                _prompt = prompt;
                Arm(_readyTimer, Timeout.Infinite); // waiting for a person is not a tunnel that fails to open
                EmitLog((prompt.Again ? "The bastion asks again: " : "The bastion asks for a security code: ") + prompt.Text.Split('\n')[0].Trim());
                SetState(_state, "Waiting for your security code…");
                timeLeft = (int)(_codeDeadline - DateTime.UtcNow).TotalMilliseconds;
            }

            if (handler == null) prompt.Cancel();
            else { try { handler(prompt); } catch { prompt.Cancel(); } }

            bool timedOut;
            string answer = prompt.Wait(timeLeft, out timedOut);

            lock (_sync)
            {
                if (_prompt == prompt) _prompt = null;
                if (!_desired || gen != _generation) return null; // disconnected meanwhile
                if (answer == null)
                {
                    // Trying again by itself would only send one more question (or phone prompt) to nobody.
                    FailLocked(timedOut
                        ? "This bastion needs a security code, and none was given in time. Connect again when you have it to hand."
                        : "This bastion needs a security code to sign in. Connect again when you have it to hand.");
                    return null;
                }
                if (prompt.Kind != PromptKind.Choice) _codeGiven = true;
                SetState(_state, prompt.Kind == PromptKind.Choice ? "Asking the bastion for a security code…" : "Checking your security code…");
                _startedAt = DateTime.UtcNow;
                Arm(_readyTimer, ReadyPollMs);
                return answer;
            }
        }

        private void OnLine(int gen, string line)
        {
            if (line == null) return;
            lock (_sync)
            {
                if (TunnelErrors.IsNoise(line) || TunnelErrors.IsTraceback(line)) return;
                EmitLog(line.TrimEnd());
                if (gen != _generation) return;
                _lastError = TunnelErrors.Tidy(line);
                TunnelError e = TunnelErrors.Classify(line, _options.Profile.LocalPort);
                if (e != null && (_diagnosis == null || (e.Fatal && !_diagnosis.Fatal))) _diagnosis = e;
            }
        }

        private void OnExited(Process p, int gen)
        {
            // WaitForExit() without a timeout also drains the redirected output.
            int code = -1;
            try { p.WaitForExit(); } catch { }
            try { code = p.ExitCode; } catch { }
            try { p.Dispose(); } catch { }

            lock (_sync)
            {
                if (gen != _generation) return; // stopped on purpose
                _process = null;
                EndQuestionsLocked();
                if (!_desired) return;

                if (_diagnosis != null && _diagnosis.Fatal)
                {
                    EmitLog("ssh stopped (exit code " + code + ").");
                    FailLocked(_diagnosis.NeedsCode && _codeAsked
                        ? "The bastion did not accept the security code. Connect again and use a new code."
                        : _diagnosis.Message, _diagnosis.NeedsSignIn);
                    return;
                }
                if (_codeAsked)
                {
                    FailLocked("The bastion ended the sign-in before the tunnel was open. Connect again and use a new security code.");
                    return;
                }

                string why = _diagnosis != null
                    ? _diagnosis.Message
                    : "The tunnel closed (exit code " + code + ")" + (_lastError != null ? ": " + _lastError.TrimEnd('.', ' ') + "." : ".");
                EmitLog(why);
                _lastFailure = why;
                if (!AutoReconnect)
                {
                    FailLocked(why);
                    return;
                }
                ScheduleRetryLocked(why);
            }
        }

        private void FailLocked(string why)
        {
            FailLocked(why, false);
        }

        private void FailLocked(string why, bool needsSignIn)
        {
            _desired = false;
            _stoppedForSignIn = needsSignIn;
            StopTimersLocked();
            KillProcessLocked();
            LeaveQueueLocked();
            EmitLog("Stopped: " + why);
            SetState(TunnelState.Disconnected, why);
        }

        private void MarkConnectedLocked()
        {
            if (_state != TunnelState.Connecting && _state != TunnelState.Reconnecting) return;
            bool wasReconnect = _state == TunnelState.Reconnecting;
            _attempt = 0;
            _probeFailures = 0;
            _waitingForNetwork = false;
            _lastFailure = null;
            _codeAsked = false; // a later drop is an ordinary one and may reconnect
            LeaveQueueLocked();
            Arm(_readyTimer, Timeout.Infinite);
            EmitLog(wasReconnect ? "Reconnected." : "Tunnel open on 127.0.0.1:" + _options.Profile.LocalPort + ".");
            SetState(TunnelState.Connected, null);
            if (AutoReconnect && !_probeDisabled) Arm(_probeTimer, 1000);
        }

        private void ScheduleRetryLocked(string why)
        {
            Arm(_probeTimer, Timeout.Infinite);
            Arm(_readyTimer, Timeout.Infinite);
            LeaveQueueLocked();
            int delay = BackoffMs[Math.Min(_attempt, BackoffMs.Length - 1)];
            _attempt++;
            string wait = delay >= 1000 ? (delay / 1000) + " s" : delay + " ms";
            SetState(TunnelState.Reconnecting, why + " Trying again in " + wait + " (attempt " + _attempt + ").");
            Arm(_retryTimer, delay);
        }

        // ------------------------------------------------------------------
        // Timers
        // ------------------------------------------------------------------

        /// <summary>ssh -N prints nothing when it works; the local port starting to listen is the sign.</summary>
        private void ReadyTick(object unused)
        {
            int gen;
            int port;
            lock (_sync)
            {
                if (!_desired || _process == null) return;
                if (_state != TunnelState.Connecting && _state != TunnelState.Reconnecting) return;
                gen = _generation;
                port = _options.Profile.LocalPort;
            }

            bool listening = PortInspector.IsInUse(port);

            lock (_sync)
            {
                if (!_desired || _process == null || gen != _generation) return;
                if (_state != TunnelState.Connecting && _state != TunnelState.Reconnecting) return;
                bool alive;
                try { alive = !_process.HasExited; } catch { alive = false; }
                if (!alive) return; // OnExited reports it
                if (listening)
                {
                    MarkConnectedLocked();
                    return;
                }
                if ((DateTime.UtcNow - _startedAt).TotalMilliseconds > ReadyTimeoutMs)
                {
                    string why = "The tunnel did not open within " + (ReadyTimeoutMs / 1000) + " s.";
                    EmitLog(why);
                    KillProcessLocked();
                    _lastFailure = why;
                    if (AutoReconnect && !_codeAsked) ScheduleRetryLocked(why); else FailLocked(why);
                    return;
                }
                Arm(_readyTimer, ReadyPollMs);
            }
        }

        private void RetryTick(object unused)
        {
            bool probeFirst;
            int gen;
            lock (_sync)
            {
                if (!_desired || _state != TunnelState.Reconnecting || _process != null || _preparing) return;
                probeFirst = _probeBaseline && !_probeDisabled;
                gen = _generation;
            }

            bool networkUp = !probeFirst || TcpProbe(ProbeHost, ProbePort, ProbeTimeoutMs);

            lock (_sync)
            {
                if (!_desired || _state != TunnelState.Reconnecting || _process != null || _preparing || gen != _generation) return;
                if (!networkUp)
                {
                    if (!_waitingForNetwork)
                    {
                        _waitingForNetwork = true;
                        EmitLog("No network. Waiting for it to come back.");
                        SetState(TunnelState.Reconnecting, "No network. Waiting for it to come back…");
                    }
                    Arm(_retryTimer, WaitForNetworkMs);
                    return;
                }
                if (_waitingForNetwork)
                {
                    _waitingForNetwork = false;
                    EmitLog("Network is back.");
                }
                BeginLocked();
            }
        }

        private void ProbeTick(object unused)
        {
            int gen;
            lock (_sync)
            {
                if (!_desired || !AutoReconnect || _probeDisabled || _state != TunnelState.Connected) return;
                gen = _generation;
            }

            bool ok = TcpProbe(ProbeHost, ProbePort, ProbeTimeoutMs);

            lock (_sync)
            {
                if (!_desired || _state != TunnelState.Connected || gen != _generation) return;
                if (ok)
                {
                    _probeBaseline = true;
                    _probeFailures = 0;
                    Arm(_probeTimer, ProbeIntervalMs);
                    return;
                }

                _probeFailures++;
                if (_probeFailures < ProbeFailuresBeforeDrop)
                {
                    Arm(_probeTimer, ProbeRetryMs);
                    return;
                }

                if (!_probeBaseline)
                {
                    _probeDisabled = true;
                    EmitLog("Cannot reach " + ProbeHost + " directly, so network monitoring is off for this tunnel. "
                        + "ssh's own keep-alives still notice a dead link.");
                    return;
                }

                EmitLog("Network connection lost (" + ProbeHost + " unreachable). Closing the tunnel until it is back.");
                KillProcessLocked();
                _attempt = 0;
                _probeFailures = 0;
                _waitingForNetwork = true;
                SetState(TunnelState.Reconnecting, "Network connection lost. Waiting for it to come back…");
                Arm(_retryTimer, WaitForNetworkMs);
            }
        }

        private void StopTimersLocked()
        {
            Arm(_retryTimer, Timeout.Infinite);
            Arm(_probeTimer, Timeout.Infinite);
            Arm(_readyTimer, Timeout.Infinite);
        }

        private void Arm(Timer timer, int dueMs)
        {
            if (_disposed) return;
            try { timer.Change(dueMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }

        private static bool TcpProbe(string host, int port, int timeoutMs)
        {
            try
            {
                using (TcpClient client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    client.EndConnect(ar);
                    return client.Connected;
                }
            }
            catch
            {
                return false;
            }
        }

        // ------------------------------------------------------------------
        // Events
        // ------------------------------------------------------------------

        private void SetState(TunnelState state, string detail)
        {
            _state = state;
            Action<TunnelState, string> handler = StateChanged;
            if (handler != null)
            {
                try { handler(state, detail); } catch { }
            }
        }

        private void EmitLog(string line)
        {
            Action<string> handler = Log;
            if (handler != null)
            {
                try { handler(line); } catch { }
            }
        }
    }
}
