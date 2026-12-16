using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace FakeSsh
{
    /// <summary>
    /// Stands in for ssh in the tests. Reads the -L forward from its arguments
    /// and behaves as FAKESSH_MODE says:
    ///   listen            listen on the local port until killed (a working tunnel)
    ///   die:MS            listen, then drop the link after MS milliseconds
    ///   die-once:MS       as die:MS on the first run only (FAKESSH_STATE marks it), then listen
    ///   4033              print gcloud's IAP "not authorized" error and exit 255
    ///   publickey         print ssh's key refusal and exit 255
    ///   4003              print IAP's "failed to connect to backend" and exit 255
    ///   2fa               ask for a way to confirm and a code through SSH_ASKPASS, as a bastion with
    ///                     two-step verification does; 123456 opens the tunnel, three wrong codes refuse
    ///   2fa-silent        refuse at the second step without asking (an ssh that ignores SSH_ASKPASS)
    ///   2fa-hangup        ask, then lose the connection whatever the answer
    ///   passphrase        ask for the key file's passphrase
    ///   hang              never listen, never exit
    /// It also writes its arguments, one per line, to FAKESSH_ARGS if set.
    /// </summary>
    internal static class Program
    {
        /// <summary>As ssh does: the question is the one argument, the answer is the first line printed; "" when there is none.</summary>
        private static string Ask(string question)
        {
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("SSH_ASKPASS"));
            psi.ArgumentList.Add(question);
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
            {
                string answer = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode == 0 ? answer.Split('\n')[0].TrimEnd('\r') : "";
            }
        }

        private static int Main(string[] args)
        {
            string argsFile = Environment.GetEnvironmentVariable("FAKESSH_ARGS");
            if (!string.IsNullOrEmpty(argsFile))
            {
                try { System.IO.File.WriteAllLines(argsFile, args); } catch { }
            }

            int port = 0;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "-L")
                {
                    string[] parts = args[i + 1].Split(':');
                    port = int.Parse(parts.Length == 4 ? parts[1] : parts[0]);
                }
            }

            string mode = Environment.GetEnvironmentVariable("FAKESSH_MODE") ?? "listen";
            if (mode == "4033")
            {
                Console.Error.WriteLine("ERROR: [0] Error during local connection to [stdin]: Error while connecting [4033: 'not authorized'].");
                Console.Error.WriteLine("Traceback (most recent call last):");
                Console.Error.WriteLine("  File \"iap_tunnel.py\", line 805, in RunReceiveLocalData");
                Console.Error.WriteLine("Connection closed by UNKNOWN port 65535");
                return 255;
            }
            if (mode == "publickey")
            {
                Console.Error.WriteLine("someone@compute.123: Permission denied (publickey).");
                return 255;
            }
            if (mode == "4003")
            {
                Console.Error.WriteLine("ERROR: [0] Error during local connection to [stdin]: Error while connecting [4003: 'failed to connect to backend'].");
                Console.Error.WriteLine("Connection closed by UNKNOWN port 65535");
                return 255;
            }
            if (mode == "passphrase")
            {
                Ask("Enter passphrase for key '/k/google_compute_engine': ");
                Console.Error.WriteLine("someone@compute.123: Permission denied (publickey).");
                return 255;
            }
            if (mode == "2fa-hangup")
            {
                Ask("(someone@compute.123) Enter your one-time password: ");
                Console.Error.WriteLine("Connection closed by UNKNOWN port 65535");
                return 255;
            }
            if (mode.StartsWith("2fa"))
            {
                bool accepted = false;
                if (mode == "2fa" && Ask("(someone@compute.123) Please choose from the available authentication methods: \n1: Google phone prompt\n"
                    + "2: Security code from Google Authenticator application\n\nEnter the number for the authentication method to use: ") == "2")
                {
                    for (int i = 0; i < 3 && !accepted; i++) accepted = Ask("(someone@compute.123) Enter your security code by visiting https://g.co/sc: ") == "123456";
                }
                if (!accepted)
                {
                    Console.Error.WriteLine("someone@compute.123: Permission denied (keyboard-interactive).");
                    return 255;
                }
            }
            if (mode == "hang")
            {
                Thread.Sleep(Timeout.Infinite);
                return 0;
            }

            TcpListener listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
            }
            catch (SocketException)
            {
                Console.Error.WriteLine("bind [127.0.0.1]:" + port + ": Address already in use");
                Console.Error.WriteLine("channel_setup_fwd_listener_tcpip: cannot listen to port: " + port);
                Console.Error.WriteLine("Could not request local forwarding.");
                return 255;
            }
            Thread accept = new Thread(() =>
            {
                try
                {
                    while (true) { TcpClient c = listener.AcceptTcpClient(); c.Close(); }
                }
                catch
                {
                }
            });
            accept.IsBackground = true;
            accept.Start();

            if (mode.StartsWith("die-once:"))
            {
                // Drops the link the first time only (FAKESSH_STATE remembers), then stays up.
                string state = Environment.GetEnvironmentVariable("FAKESSH_STATE");
                if (!System.IO.File.Exists(state))
                {
                    System.IO.File.WriteAllText(state, "died");
                    mode = "die:" + mode.Substring(9);
                }
            }
            if (mode.StartsWith("die:"))
            {
                Thread.Sleep(int.Parse(mode.Substring(4)));
                Console.Error.WriteLine("client_loop: send disconnect: Connection reset");
                return 255;
            }
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
    }
}
