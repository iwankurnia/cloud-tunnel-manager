using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CloudTunnelManager
{
    public enum PromptKind
    {
        /// <summary>A code has to be typed in.</summary>
        Code,
        /// <summary>A numbered list of ways to confirm; the answer is the number.</summary>
        Choice,
        /// <summary>Something to approve on the phone first; the answer is just Enter.</summary>
        Approve,
        /// <summary>ssh wants the passphrase of the key file: not a security code, and not answered by the app.</summary>
        Passphrase
    }

    /// <summary>
    /// One question a bastion with two-step verification (OS Login's
    /// enable-oslogin-2fa) asks after it has accepted the SSH key. Answered once:
    /// by Answer or Cancel (the person), or Withdraw (the question went away).
    /// </summary>
    public sealed class SecurityPrompt
    {
        private static readonly Regex OptionPattern = new Regex(@"^\s*(\d+)\s*[:.)]\s+(\S.*)$", RegexOptions.Compiled);
        private static readonly Regex LoginPrefix = new Regex(@"^\([^()\s]+@[^()\s]+\)\s*", RegexOptions.Compiled);

        private static readonly Regex LinkPattern = new Regex(@"https://[^\s<>""']+", RegexOptions.Compiled);

        private readonly TaskCompletionSource<string> _answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        public PromptKind Kind { get; private set; }
        /// <summary>The bastion's own words, without ssh's "(user@host)" in front.</summary>
        public string Text { get; private set; }
        /// <summary>The web address in Text where the code is to be had, for example https://g.co/sc, or null.</summary>
        public string Link { get; private set; }
        /// <summary>For Choice: the number to answer with, and what it stands for.</summary>
        public List<KeyValuePair<string, string>> Options { get; private set; }
        /// <summary>True when a code was already given in this sign-in and the bastion asks again.</summary>
        public bool Again { get; internal set; }

        public bool IsOver { get { return _answer.Task.IsCompleted; } }

        /// <summary>Raised once, on any thread, when the question is over, whoever ended it.</summary>
        public event Action Closed;

        public static SecurityPrompt Parse(string text)
        {
            SecurityPrompt p = new SecurityPrompt();
            p.Options = new List<KeyValuePair<string, string>>();
            p.Text = LoginPrefix.Replace((text ?? "").Replace("\r", "").Trim(), "");
            string l = p.Text.ToLowerInvariant();
            // "…by visiting https://g.co/sc:" — the punctuation after it belongs to the sentence.
            Match link = LinkPattern.Match(p.Text);
            if (link.Success) p.Link = link.Value.TrimEnd(':', '.', ',', ';', ')');
            foreach (string line in p.Text.Split('\n'))
            {
                Match m = OptionPattern.Match(line);
                if (m.Success) p.Options.Add(new KeyValuePair<string, string>(m.Groups[1].Value, m.Groups[2].Value.Trim()));
            }

            if (l.Contains("passphrase for")) p.Kind = PromptKind.Passphrase;
            else if (p.Options.Count > 0) p.Kind = PromptKind.Choice;
            else if (l.Contains("press enter")) p.Kind = PromptKind.Approve;
            else p.Kind = PromptKind.Code;
            return p;
        }

        public void Answer(string answer) { Finish(answer ?? ""); }

        public void Cancel() { Finish(null); }

        internal void Withdraw() { Finish(null); }

        /// <summary>The answer, or null when it was cancelled, withdrawn or not given in time.</summary>
        internal string Wait(int timeoutMs, out bool timedOut)
        {
            timedOut = !_answer.Task.Wait(Math.Max(0, timeoutMs)) && _answer.TrySetResult(null);
            if (timedOut) RaiseClosed();
            return _answer.Task.Result;
        }

        private void Finish(string answer)
        {
            if (_answer.TrySetResult(answer)) RaiseClosed();
        }

        private void RaiseClosed()
        {
            Action handler = Closed;
            if (handler != null)
            {
                try { handler(); } catch { }
            }
        }
    }

    /// <summary>
    /// How ssh asks a question when it has no terminal: it starts the program named
    /// in SSH_ASKPASS with the question as its argument and reads the answer from
    /// that program's output. Here that program is this app itself, started a second
    /// time as a small helper without a window. The helper hands the question to the
    /// running app over a named pipe (private to the user, with a random name) and
    /// prints the answer. An answer is never written to disk, a command line or the log.
    /// </summary>
    public sealed class AskPassServer : IDisposable
    {
        private const string PipeVariable = "CTM_ASKPASS_PIPE";

        private readonly string _pipeName = "ctm-" + Guid.NewGuid().ToString("N");
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Func<string, string> _ask;

        /// <param name="ask">Gets ssh's question, returns the answer or null for none. Called on a background thread; may block.</param>
        public AskPassServer(Func<string, string> ask)
        {
            _ask = ask;
            CancellationToken token = _stop.Token;
            Task.Run(() => Serve(token));
        }

        /// <summary>Makes ssh send its questions here.</summary>
        public void Configure(ProcessStartInfo ssh, string helperProgram)
        {
            ssh.Environment["SSH_ASKPASS"] = helperProgram;
            ssh.Environment["SSH_ASKPASS_REQUIRE"] = "force"; // OpenSSH 8.4 and later
            ssh.Environment[PipeVariable] = _pipeName;
            // Older versions use SSH_ASKPASS only when DISPLAY is set, whatever it says.
            string display;
            if (!ssh.Environment.TryGetValue("DISPLAY", out display) || string.IsNullOrEmpty(display)) ssh.Environment["DISPLAY"] = "none:0";
        }

        public void Dispose()
        {
            try { _stop.Cancel(); } catch { }
        }

        private async Task Serve(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using (NamedPipeServerStream pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                    {
                        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                        using (BinaryReader reader = new BinaryReader(pipe, Encoding.UTF8, true))
                        using (BinaryWriter writer = new BinaryWriter(pipe, Encoding.UTF8, true))
                        {
                            string answer = _ask(reader.ReadString());
                            writer.Write(answer != null);
                            writer.Write(answer ?? "");
                            writer.Flush();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    // The helper went away (ssh was stopped): wait for the next question.
                    if (token.WaitHandle.WaitOne(200)) return;
                }
            }
        }

        /// <summary>True when this process was started by ssh to ask a question, not by a person.</summary>
        public static bool IsHelper(string[] args)
        {
            return args.Length > 0 && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PipeVariable));
        }

        /// <summary>The helper's whole life: pass the question on, print the answer. Exit code 1 means no answer.</summary>
        public static int RunHelper(string[] args)
        {
            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", Environment.GetEnvironmentVariable(PipeVariable),
                    PipeDirection.InOut, PipeOptions.CurrentUserOnly))
                {
                    pipe.Connect(5000);
                    using (BinaryReader reader = new BinaryReader(pipe, Encoding.UTF8, true))
                    using (BinaryWriter writer = new BinaryWriter(pipe, Encoding.UTF8, true))
                    {
                        writer.Write(string.Join(" ", args));
                        writer.Flush();
                        bool answered = reader.ReadBoolean();
                        string answer = reader.ReadString();
                        if (!answered) return 1;
                        byte[] bytes = Encoding.UTF8.GetBytes(answer + "\n");
                        using (Stream output = Console.OpenStandardOutput())
                        {
                            output.Write(bytes, 0, bytes.Length);
                            output.Flush();
                        }
                        return 0;
                    }
                }
            }
            catch
            {
                return 1; // the app is gone or has given up on this sign-in
            }
        }
    }
}
