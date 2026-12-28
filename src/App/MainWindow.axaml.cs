using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace CloudTunnelManager
{
    public partial class MainWindow : Window
    {
        private const string AppTitle = "Cloud Tunnel Manager";
        private const string InstallUrl = "https://cloud.google.com/sdk/docs/install";

        /// <summary>One tunnel in the list: its saved settings, its controller and its row of controls.</summary>
        private sealed class TunnelRow
        {
            public TunnelProfile Profile;
            public TunnelController Controller;
            public TunnelState State = TunnelState.Disconnected;
            public string Detail;
            public bool Failed;
            /// <summary>The user pressed Connect; the first Connected after it may hide the window.</summary>
            public bool UserConnect;
            /// <summary>Port and name the running tunnel was started with (edits wait until it stops).</summary>
            public int ActivePort;
            /// <summary>Stopped because the Google sign-in expired; reconnects after Sign in again.</summary>
            public bool NeedsSignIn;
            public Border Box;
            public Ellipse Dot;
            public TextBlock Name;
            public TextBlock Route;
            public TextBlock Status;
            public Button Action;
        }

        private readonly List<TunnelRow> _rows = new List<TunnelRow>();
        /// <summary>The tunnels ask for their security codes one by one.</summary>
        private readonly CodeQueue _codes = new CodeQueue();
        private readonly WindowIcon[] _icons = new WindowIcon[4];
        private readonly DispatcherTimer _saveTimer = new DispatcherTimer();
        private readonly DispatcherTimer _portTimer = new DispatcherTimer();
        private readonly DispatcherTimer _wakeTimer = new DispatcherTimer();
        private readonly List<PosixSignalRegistration> _signals = new List<PosixSignalRegistration>();

        private AppSettings _settings;
        private TunnelRow _selected;
        private string _gcloud;
        private string _ssh;
        private bool _loading;
        private bool _closing;
        private bool _confirmedClose;
        /// <summary>Exit from the notification-area menu: really close, even with close-to-tray on.</summary>
        private bool _exitRequested;
        private bool _advancedOpen;
        private bool _signedIn;
        /// <summary>A tunnel stopped because the active account's Google sign-in expired.</summary>
        private bool _signInExpired;
        private bool _askingSignIn;
        private int _suggestedPort;
        private string _signInUrl;
        private CancellationTokenSource _login;
        private DateTime _lastTick = DateTime.UtcNow;
        private TrayIcon _tray;
        private NativeMenuItem _trayDisconnectAll;
        private NativeMenuItem _trayConnectAll;

        public MainWindow()
        {
            InitializeComponent();
            // A failure in one button's handler must not take the open tunnels down with the app.
            Dispatcher.UIThread.UnhandledException += (s, e) =>
            {
                e.Handled = true;
                try { AppendLog("Unexpected error: " + e.Exception.GetType().Name + ": " + e.Exception.Message); } catch { }
            };
            LoadIcons();
            Icon = _icons[0];
            BuildTray();

            _settings = SettingsStore.Load();
            _loading = true;
            AutoBox.IsChecked = _settings.AutoReconnect;
            TrayBox.IsChecked = _settings.CloseToTray;
            if (Platform.IsMac) TrayBox.Content = "Closing the window keeps the app running in the menu bar";
            TrayBox.IsVisible = _tray != null;
            GcloudBox.Text = _settings.GcloudPath ?? "";
            SshBox.Text = _settings.SshPath ?? "";
            KnownHostsHint.Text = "Host keys are kept in " + KnownHostsFile();
            _loading = false;

            foreach (TunnelProfile p in _settings.Tunnels) AddRow(p);
            TunnelRow first = _rows.Find(r => r.Profile.Id == _settings.SelectedId);
            Select(first ?? (_rows.Count > 0 ? _rows[0] : null));

            WireEvents();
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

            _saveTimer.Interval = TimeSpan.FromMilliseconds(700);
            _saveTimer.Tick += delegate { _saveTimer.Stop(); SaveNow(); };

            // Keeps the port hint current, e.g. when another program takes the port.
            _portTimer.Interval = TimeSpan.FromSeconds(2);
            _portTimer.Tick += delegate { UpdatePortHint(); };
            _portTimer.Start();

            // Sleep/wake has no portable event; a jump in the clock is the tell.
            _wakeTimer.Interval = TimeSpan.FromSeconds(5);
            _wakeTimer.Tick += delegate
            {
                DateTime now = DateTime.UtcNow;
                if ((now - _lastTick).TotalSeconds > 60)
                {
                    foreach (TunnelRow r in _rows) r.Controller.RestartIfConnected("The computer woke from sleep. Reopening the tunnel.");
                }
                _lastTick = now;
            };
            _wakeTimer.Start();

            UpdateOverall();
            AppDomain.CurrentDomain.ProcessExit += delegate { DisposeControllers(); };
            if (!Platform.IsWindows)
            {
                // A terminated app (SIGTERM from the desktop or a logout, Ctrl+C in a
                // terminal) must take its tunnels with it, like a closed window does.
                foreach (PosixSignal signal in new PosixSignal[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
                {
                    try
                    {
                        _signals.Add(PosixSignalRegistration.Create(signal, context =>
                        {
                            DisposeControllers();
                            context.Cancel = false;
                        }));
                    }
                    catch
                    {
                    }
                }
            }

            bool firstTime = true;
            Opened += async delegate
            {
                // Opened comes again each time the hidden window is shown; the missing-programs alert is for the start only.
                bool atStart = firstTime;
                firstTime = false;
                // Linux and macOS: a tunnel can outlive an app that was killed outright; close it first.
                string knownHosts = KnownHostsFile();
                List<string> leftovers = await Task.Run(() => LeftoverTunnels.Stop(knownHosts));
                foreach (string line in leftovers) AppendLog(line);
                await RefreshTools(atStart);
            };
        }

        // ------------------------------------------------------------------
        // Icons and notification area
        // ------------------------------------------------------------------

        private void LoadIcons()
        {
            string[] names = new string[] { "off", "busy", "good", "bad" }; // indexed by TunnelState
            for (int i = 0; i < 4; i++)
            {
                using (Stream s = AssetLoader.Open(new Uri("avares://CloudTunnelManager/assets/icon-" + names[i] + ".png")))
                {
                    _icons[i] = new WindowIcon(new Bitmap(s));
                }
            }
        }

        private void BuildTray()
        {
            try
            {
                NativeMenu menu = new NativeMenu();
                NativeMenuItem open = new NativeMenuItem("Open");
                open.Click += delegate { RestoreFromTray(); };
                _trayConnectAll = new NativeMenuItem("Connect all");
                _trayConnectAll.Click += async delegate { RestoreFromTray(); await ConnectAll(); };
                _trayDisconnectAll = new NativeMenuItem("Disconnect all");
                _trayDisconnectAll.Click += delegate { DisconnectAll(); };
                NativeMenuItem exit = new NativeMenuItem("Exit");
                exit.Click += delegate { RestoreFromTray(); _exitRequested = true; Close(); };
                menu.Items.Add(open);
                menu.Items.Add(_trayConnectAll);
                menu.Items.Add(_trayDisconnectAll);
                menu.Items.Add(new NativeMenuItemSeparator());
                menu.Items.Add(exit);

                _tray = new TrayIcon();
                _tray.Icon = _icons[0];
                _tray.ToolTipText = AppTitle;
                _tray.Menu = menu;
                _tray.Clicked += delegate { RestoreFromTray(); };
                TrayIcons icons = new TrayIcons();
                icons.Add(_tray);
                TrayIcon.SetIcons(Application.Current, icons);
            }
            catch
            {
                _tray = null; // no notification area on this desktop
            }
        }

        private void RestoreFromTray()
        {
            // Wayland lets no app raise its own window, but a newly opened one comes to the front: close and
            // open it. Not with a question on screen, which would vanish with the window.
            if (Program.OnWayland && IsVisible && !IsActive && OwnedWindows.Count == 0) Hide();
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        /// <summary>
        /// The person may not be looking at the window: hidden, minimised or, on Wayland, which does not say
        /// that a window is minimised or covered, not the active one.
        /// </summary>
        private bool OutOfSight
        {
            get { return !IsVisible || WindowState == WindowState.Minimized || (Program.OnWayland && !IsActive); }
        }

        /// <summary>Another start of the app asked this copy to show itself (see SingleInstance).</summary>
        public void BringToFront()
        {
            if (_closing) return;
            RestoreFromTray();
            // Windows may refuse the foreground to a background process; a moment on top gets past that.
            Topmost = true;
            Topmost = false;
        }

        // ------------------------------------------------------------------
        // gcloud, ssh and the Google account
        // ------------------------------------------------------------------

        /// <param name="alertIfMissing">At start-up (and on Check again): say in a window what is missing and how to get it.</param>
        private async Task RefreshTools(bool alertIfMissing = false)
        {
            string gcloudSetting = (GcloudBox.Text ?? "").Trim();
            string sshSetting = (SshBox.Text ?? "").Trim();
            ToolsHint.Text = "Looking for gcloud and ssh…";
            string gcloud = null, ssh = null, version = null, error = null;
            List<GcloudAccount> accounts = null;
            await Task.Run(() =>
            {
                gcloud = gcloudSetting.Length > 0 && File.Exists(gcloudSetting) ? gcloudSetting : ToolLocator.FindGcloud();
                ssh = sshSetting.Length > 0 && File.Exists(sshSetting) ? sshSetting : ToolLocator.FindSsh();
                if (gcloud != null)
                {
                    version = GcloudCli.Version(gcloud);
                    accounts = GcloudCli.Accounts(gcloud, out error);
                }
            });
            if (_closing) return;
            _gcloud = gcloud;
            _ssh = ssh;
            if (GcloudBox.Text == "") GcloudBox.PlaceholderText = gcloud ?? "not found";
            if (SshBox.Text == "") SshBox.PlaceholderText = ssh ?? "not found";

            List<string> parts = new List<string>();
            parts.Add(gcloud == null ? "gcloud not found" : "gcloud " + (version ?? "found"));
            parts.Add(ssh == null ? "ssh not found" : "OpenSSH found");
            ToolsHint.Text = string.Join("  ·  ", parts);
            ToolsHint.Foreground = gcloud == null || ssh == null ? Brush("BadBrush") : Brush("MutedBrush");
            InstallLink.IsVisible = gcloud == null;
            RecheckLink.IsVisible = gcloud == null || ssh == null;
            if (gcloud == null) AppendLog("gcloud was not found. Install the Google Cloud CLI, or choose the program under Advanced options.");
            if (ssh == null)
            {
                AppendLog(Platform.IsWindows
                    ? "ssh was not found. Turn on Windows' OpenSSH Client (Settings > System > Optional features), or choose ssh.exe under Advanced options."
                    : "ssh was not found. Install the OpenSSH client, or choose the program under Advanced options.");
            }
            if (error != null) AppendLog("gcloud auth list: " + error);
            ShowAccounts(accounts);
            if (alertIfMissing && (gcloud == null || ssh == null)) await AlertMissingTools(gcloud == null, ssh == null);
        }

        /// <summary>
        /// Names each missing program, where to get it, and offers the install page
        /// (gcloud) or Windows' Optional features page (ssh). Check again looks once more.
        /// </summary>
        private async Task AlertMissingTools(bool noGcloud, bool noSsh)
        {
            List<string> lines = new List<string>();
            lines.Add(noGcloud && noSsh
                ? "Two programs this app needs are missing from this computer:"
                : "A program this app needs is missing from this computer:");
            lines.Add("");
            if (noGcloud)
            {
                lines.Add("•  Google Cloud CLI (gcloud): opens the tunnel through IAP and holds your Google sign-in. "
                    + "Install it from " + InstallUrl + (Platform.IsMac ? " or with Homebrew (brew install --cask google-cloud-sdk)." : "."));
            }
            if (noSsh)
            {
                lines.Add(Platform.IsWindows
                    ? "•  OpenSSH Client (ssh): part of Windows. Turn it on in Settings > System > Optional features > Add a feature > OpenSSH Client."
                    : Platform.IsMac
                        ? "•  OpenSSH client (ssh): part of macOS, normally at /usr/bin/ssh."
                        : "•  OpenSSH client (ssh): install your distribution's openssh-client package (for example sudo apt install openssh-client).");
            }
            lines.Add("");
            lines.Add("If it is installed somewhere unusual, choose it under Advanced options. After installing, press Check again.");

            List<string> buttons = new List<string>();
            if (noGcloud) buttons.Add("Get gcloud");
            if (noSsh && Platform.IsWindows) buttons.Add("Open Optional features");
            buttons.Add("Check again");
            buttons.Add("Close");

            string chosen = buttons[await Dialogs.Choose(this, string.Join("\n", lines), buttons.ToArray())];
            if (_closing) return;
            if (chosen == "Get gcloud") OpenUrl(InstallUrl);
            else if (chosen == "Open Optional features") OpenUrl("ms-settings:optionalfeatures");
            else if (chosen == "Check again") await RefreshTools(true);
        }

        private void ShowAccounts(List<GcloudAccount> accounts)
        {
            _loading = true;
            AccountBox.Items.Clear();
            string active = null;
            if (accounts != null)
            {
                foreach (GcloudAccount a in accounts)
                {
                    AccountBox.Items.Add(a.Account);
                    if (a.Active) active = a.Account;
                }
            }
            AccountBox.SelectedItem = active;
            _signedIn = active != null;
            AccountBox.IsEnabled = _gcloud != null && AccountBox.ItemCount > 0 && _login == null;
            SignOutButton.IsEnabled = _signedIn && _login == null;
            SignInButton.IsEnabled = _gcloud != null;
            if (!_signedIn) _signInExpired = false;
            UpdateSignInButton();
            _loading = false;
            UpdateOverall();
        }

        /// <summary>Sign in… with no account, Sign in again… once its sign-in expired, otherwise Add account….</summary>
        private void UpdateSignInButton()
        {
            if (_login != null) return;
            bool again = _signedIn && _signInExpired;
            SignInButton.Content = again ? "Sign in again…" : _signedIn ? "Add account…" : "Sign in…";
            if (_signedIn && !again) SignInButton.Classes.Remove("primary"); else SignInButton.Classes.Add("primary");
        }

        private async Task ReloadAccounts()
        {
            if (_gcloud == null) return;
            string gcloud = _gcloud, error = null;
            List<GcloudAccount> accounts = await Task.Run(() => GcloudCli.Accounts(gcloud, out error));
            if (_closing) return;
            if (error != null) AppendLog("gcloud auth list: " + error);
            ShowAccounts(accounts);
        }

        /// <summary>Runs gcloud auth login. True when the sign-in finished.</summary>
        private async Task<bool> SignIn()
        {
            if (_login != null)
            {
                _login.Cancel();
                return false;
            }
            if (_gcloud == null) return false;
            // An expired sign-in renews the selected account; otherwise gcloud adds whichever account is chosen in the browser.
            string again = _signedIn && _signInExpired ? AccountBox.SelectedItem as string : null;
            _login = new CancellationTokenSource();
            CancellationToken token = _login.Token;
            SignInButton.Content = "Cancel sign-in";
            SignInButton.Classes.Remove("primary");
            AccountBox.IsEnabled = false;
            SignOutButton.IsEnabled = false;
            AppendLog("Opening the Google sign-in page in your browser (gcloud auth login" + (again != null ? " " + again : "") + ")…");

            string gcloud = _gcloud;
            CommandResult result = await Task.Run(() => GcloudCli.Login(gcloud, again, token, line =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (TunnelErrors.IsNoise(line)) return;
                    string url = GcloudCli.FindSignInUrl(line);
                    if (url != null)
                    {
                        _signInUrl = url;
                        SignInLink.IsVisible = true;
                        AppendLog("If no browser opened, use Open the sign-in page.");
                        return;
                    }
                    AppendLog(line.Trim());
                });
            }));

            _login.Dispose();
            _login = null;
            _signInUrl = null;
            SignInLink.IsVisible = false;
            if (_closing) return false;
            if (result.Ok)
            {
                AppendLog("Signed in.");
                _signInExpired = false;
            }
            else if (result.Cancelled) AppendLog("Sign-in cancelled.");
            else AppendLog("Sign-in did not finish: " + result.Reason());
            await ReloadAccounts();
            if (result.Ok) await ReconnectAfterSignIn();
            return result.Ok;
        }

        /// <summary>Tunnels that stopped for an expired sign-in connect again once the person has signed in.</summary>
        private async Task ReconnectAfterSignIn()
        {
            foreach (TunnelRow r in _rows.ToArray())
            {
                if (!r.NeedsSignIn || r.State != TunnelState.Disconnected) continue;
                r.NeedsSignIn = false;
                AppendLog("[" + r.Profile.Name + "] Connecting again after sign-in.");
                await Connect(r);
            }
        }

        /// <summary>A tunnel stopped because the Google sign-in expired: offer to sign in again straight away.</summary>
        private async Task OnSignInNeeded(bool ask)
        {
            if (!_signedIn) return; // no account at all: the button already says Sign in…
            _signInExpired = true;
            UpdateSignInButton();
            if (!ask || _askingSignIn || _login != null) return;
            string account = AccountBox.SelectedItem as string;
            _askingSignIn = true;
            try
            {
                bool yes = await Dialogs.Ask(this, "Your Google sign-in" + (account != null ? " for " + account : "") + " has expired.\n\n"
                    + "Sign in again now? Google's sign-in page opens in your browser, and the tunnel connects again afterwards.",
                    "Sign in again…", "Not now");
                if (yes && !_closing) await SignIn();
            }
            finally
            {
                _askingSignIn = false;
            }
        }

        private async Task SwitchAccount()
        {
            string account = AccountBox.SelectedItem as string;
            if (account == null || _gcloud == null) return;
            string gcloud = _gcloud;
            CommandResult r = await Task.Run(() => GcloudCli.SetAccount(gcloud, account));
            if (r.Ok) _signInExpired = false; // the expiry belonged to the previous account
            AppendLog(r.Ok ? "gcloud now uses " + account + ". Tunnels opened from now on sign in as this account." : "Could not switch account: " + r.Reason());
            await ReloadAccounts();
        }

        private async Task SignOut()
        {
            string account = AccountBox.SelectedItem as string;
            if (account == null || _gcloud == null) return;
            bool yes = await Dialogs.Ask(this, "Sign " + account + " out of gcloud on this computer?\n\nThis removes its saved "
                + "credentials (gcloud auth revoke) for every tool that uses gcloud. Open tunnels keep running until they reconnect.",
                "Sign out", "Cancel");
            if (!yes) return;
            string gcloud = _gcloud;
            CommandResult r = await Task.Run(() => GcloudCli.Revoke(gcloud, account));
            if (r.Ok) _signInExpired = false;
            AppendLog(r.Ok ? "Signed out " + account + "." : "Could not sign out: " + r.Reason());
            await ReloadAccounts();
        }

        // ------------------------------------------------------------------
        // The tunnel list
        // ------------------------------------------------------------------

        private TunnelRow AddRow(TunnelProfile profile)
        {
            TunnelRow row = new TunnelRow();
            row.Profile = profile;
            row.Controller = new TunnelController();
            row.Controller.Codes = _codes;
            row.Controller.StateChanged += (state, detail) =>
            {
                bool needsSignIn = state == TunnelState.Disconnected && row.Controller.StoppedForSignIn;
                Dispatcher.UIThread.Post(() => OnRowState(row, state, detail, needsSignIn));
            };
            row.Controller.CodeNeeded += prompt => Dispatcher.UIThread.Post(() =>
            {
                if (_closing) { prompt.Cancel(); return; }
                Dialogs.AskSecurityCode(this, row.Profile.Name, prompt, OutOfSight, row.UserConnect, OpenUrl);
            });
            row.Controller.Log += line => Dispatcher.UIThread.Post(() => AppendLog("[" + row.Profile.Name + "] " + line));

            row.Dot = new Ellipse { Width = 12, Height = 12, Fill = Brush("OffBrush"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 12, 0) };
            row.Name = new TextBlock();
            row.Name.Classes.Add("rowname");
            row.Route = new TextBlock();
            row.Route.Classes.Add("route");
            row.Status = new TextBlock { IsVisible = false, Margin = new Thickness(0, 3, 0, 0) };
            row.Status.Classes.Add("rowstatus");
            row.Action = new Button { Content = "Connect", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            row.Action.Classes.Add("rowaction");
            row.Action.Classes.Add("primary");
            row.Action.Click += async delegate { await ToggleRow(row); };

            StackPanel text = new StackPanel { Spacing = 1 };
            text.Children.Add(row.Name);
            text.Children.Add(row.Route);
            text.Children.Add(row.Status);

            Grid grid = new Grid();
            grid.ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto");
            Grid.SetColumn(row.Dot, 0);
            Grid.SetColumn(text, 1);
            Grid.SetColumn(row.Action, 2);
            grid.Children.Add(row.Dot);
            grid.Children.Add(text);
            grid.Children.Add(row.Action);

            row.Box = new Border { Child = grid };
            row.Box.Classes.Add("row");
            row.Box.PointerPressed += (s, e) => Select(row);

            _rows.Add(row);
            TunnelList.Children.Add(row.Box);
            RefreshRowText(row);
            return row;
        }

        private void RefreshRowText(TunnelRow row)
        {
            TunnelProfile p = row.Profile;
            row.Name.Text = string.IsNullOrWhiteSpace(p.Name) ? "(no name)" : p.Name;
            int port = row.State == TunnelState.Disconnected ? p.LocalPort : row.ActivePort;
            row.Route.Text = "127.0.0.1:" + port + "  →  " + (string.IsNullOrWhiteSpace(p.Instance) ? "?" : p.Instance)
                + "  →  " + (p.RemoteHost ?? "?") + ":" + p.RemotePort;
        }

        private void Select(TunnelRow row)
        {
            if (_selected != null) _selected.Box.Classes.Remove("selected");
            _selected = row;
            if (row != null) row.Box.Classes.Add("selected");
            _settings.SelectedId = row != null ? row.Profile.Id : null;
            LoadEditor();
        }

        private void LoadEditor()
        {
            _loading = true;
            TunnelRow row = _selected;
            Editor.IsVisible = row != null;
            EditorHeading.IsVisible = row != null;
            if (row != null)
            {
                TunnelProfile p = row.Profile;
                EditorHeading.Text = "Settings for " + (string.IsNullOrWhiteSpace(p.Name) ? "this tunnel" : p.Name);
                NameBox.Text = p.Name;
                ProjectBox.Text = p.Project;
                ZoneBox.Text = p.Zone;
                InstanceBox.Text = p.Instance;
                LocalPortBox.Value = p.LocalPort;
                RemoteHostBox.Text = p.RemoteHost;
                RemotePortBox.Value = p.RemotePort;
            }
            _loading = false;
            ApplyEditorEnabled();
            UpdatePortHint();
            UpdateRouteHint();
        }

        private void ApplyEditorEnabled()
        {
            bool idle = _selected != null && _selected.State == TunnelState.Disconnected;
            NameBox.IsEnabled = _selected != null;
            ProjectBox.IsEnabled = idle;
            ZoneBox.IsEnabled = idle;
            InstanceBox.IsEnabled = idle;
            LocalPortBox.IsEnabled = idle;
            RemoteHostBox.IsEnabled = idle;
            RemotePortBox.IsEnabled = idle;
            DeleteButton.IsEnabled = idle;
            CopyButton.IsEnabled = _selected != null;
        }

        /// <summary>Copies the editor into the selected tunnel; saved shortly after the last keystroke.</summary>
        private void OnEdited()
        {
            if (_loading || _selected == null) return;
            TunnelProfile p = _selected.Profile;
            p.Name = (NameBox.Text ?? "").Trim();
            if (_selected.State == TunnelState.Disconnected)
            {
                p.Project = (ProjectBox.Text ?? "").Trim();
                p.Zone = (ZoneBox.Text ?? "").Trim();
                p.Instance = (InstanceBox.Text ?? "").Trim();
                p.LocalPort = (int)(LocalPortBox.Value ?? 3307);
                p.RemoteHost = (RemoteHostBox.Text ?? "").Trim();
                p.RemotePort = (int)(RemotePortBox.Value ?? 3306);
            }
            EditorHeading.Text = "Settings for " + (string.IsNullOrWhiteSpace(p.Name) ? "this tunnel" : p.Name);
            RefreshRowText(_selected);
            UpdatePortHint();
            UpdateRouteHint();
            ScheduleSave();
        }

        private void UpdateRouteHint()
        {
            if (_selected == null) { RouteHint.Text = ""; return; }
            TunnelProfile p = _selected.Profile;
            string problem = p.Problem();
            if (problem != null)
            {
                RouteHint.Text = problem;
                RouteHint.Foreground = Brush("BadBrush");
                return;
            }
            RouteHint.Foreground = Brush("MutedBrush");
            RouteHint.Text = p.RemoteHost == "127.0.0.1" || p.RemoteHost == "localhost"
                ? "Port " + p.RemotePort + " on the bastion itself. Your database tool connects to 127.0.0.1:" + p.LocalPort + "."
                : p.RemoteHost + ":" + p.RemotePort + " as reached from the bastion. Your database tool connects to 127.0.0.1:" + p.LocalPort + ".";
        }

        private void NewTunnel()
        {
            TunnelProfile p = new TunnelProfile();
            if (_selected != null)
            {
                p.Project = _selected.Profile.Project;
                p.Zone = _selected.Profile.Zone;
                p.RemoteHost = _selected.Profile.RemoteHost;
                p.RemotePort = _selected.Profile.RemotePort;
            }
            int highest = 3306;
            foreach (TunnelRow r in _rows) highest = Math.Max(highest, r.Profile.LocalPort);
            int free = PortInspector.NextFree(highest + 1);
            p.LocalPort = free > 0 ? free : highest + 1;
            _settings.Tunnels.Add(p);
            TunnelRow row = AddRow(p);
            Select(row);
            ScheduleSave();
            NameBox.Focus();
            NameBox.SelectAll();
        }

        private async Task DeleteSelected()
        {
            TunnelRow row = _selected;
            if (row == null || row.State != TunnelState.Disconnected) return;
            bool yes = await Dialogs.Ask(this, "Delete the tunnel \"" + row.Profile.Name + "\"?", "Delete", "Keep it");
            if (!yes) return;
            int index = _rows.IndexOf(row);
            row.Controller.Dispose();
            _rows.Remove(row);
            TunnelList.Children.Remove(row.Box);
            _settings.Tunnels.Remove(row.Profile);
            Select(_rows.Count == 0 ? null : _rows[Math.Min(index, _rows.Count - 1)]);
            SaveNow();
            UpdateOverall();
        }

        private async Task CopyCommand()
        {
            if (_selected == null || Clipboard == null) return;
            string text = SshCommand.TerminalCommand(_selected.Profile, Platform.IsWindows);
            // Another program may hold the clipboard for a moment (Windows says CLIPBRD_E_CANT_OPEN).
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await Clipboard.SetTextAsync(text);
                    AppendLog("Copied: " + text);
                    return;
                }
                catch (Exception ex)
                {
                    if (attempt >= 5)
                    {
                        AppendLog("Could not copy (the clipboard is busy: " + ex.Message + "). The command is: " + text);
                        return;
                    }
                    await Task.Delay(150);
                }
            }
        }

        // ------------------------------------------------------------------
        // Connecting
        // ------------------------------------------------------------------

        private async Task ToggleRow(TunnelRow row)
        {
            Select(row);
            if (row.State != TunnelState.Disconnected)
            {
                row.Controller.Disconnect();
                return;
            }
            await Connect(row);
        }

        private async Task Connect(TunnelRow row)
        {
            TunnelProfile p = row.Profile;
            string problem = p.Problem();
            if (problem != null) { await Dialogs.Warn(this, problem); return; }
            if (_gcloud == null)
            {
                await Dialogs.Warn(this, "gcloud was not found on this computer.\n\nInstall the Google Cloud CLI, or choose the gcloud program under Advanced options.");
                return;
            }
            if (_ssh == null)
            {
                await Dialogs.Warn(this, Platform.IsWindows
                    ? "ssh was not found.\n\nTurn on Windows' OpenSSH Client (Settings > System > Optional features), or choose ssh.exe under Advanced options."
                    : "ssh was not found.\n\nInstall the OpenSSH client, or choose the ssh program under Advanced options.");
                return;
            }
            if (!_signedIn)
            {
                bool signIn = await Dialogs.Ask(this, "gcloud has no signed-in Google account on this computer. Sign in first?", "Sign in…", "Cancel");
                if (signIn) await SignIn();
                return;
            }
            TunnelRow clash = _rows.Find(r => r != row && (r.State != TunnelState.Disconnected || r.UserConnect) && r.ActivePort == p.LocalPort);
            if (clash != null)
            {
                await Dialogs.Warn(this, "Local port " + p.LocalPort + " is used by the open tunnel \"" + clash.Profile.Name + "\". Choose another port.");
                return;
            }
            if (PortInspector.IsInUse(p.LocalPort))
            {
                int port = p.LocalPort;
                string owner = await Task.Run(() => PortInspector.DescribeOwner(port));
                await Dialogs.Warn(this, "Local port " + port + " is already in use" + (owner != null ? " by " + owner : "")
                    + ".\n\nChoose another local port for this tunnel.");
                return;
            }

            SaveNow();
            TunnelOptions o = new TunnelOptions();
            o.GcloudPath = _gcloud;
            o.SshPath = _ssh;
            o.KnownHostsFile = KnownHostsFile();
            o.Profile = p.Clone(); // later edits wait for the next connect
            row.ActivePort = p.LocalPort;
            row.UserConnect = true;
            row.Failed = false;
            row.Controller.AutoReconnect = AutoBox.IsChecked == true;
            row.Controller.Connect(o);
        }

        /// <summary>Connects every tunnel that is not open yet, one after another.</summary>
        private async Task ConnectAll()
        {
            foreach (TunnelRow r in _rows.ToArray())
            {
                if (_closing) return;
                if (r.State != TunnelState.Disconnected || r.UserConnect) continue;
                await Connect(r);
                if (!_signedIn) return; // Connect already offered the sign-in; one ask is enough
            }
        }

        private void DisconnectAll()
        {
            foreach (TunnelRow r in _rows) r.Controller.Disconnect();
        }

        private void OnRowState(TunnelRow row, TunnelState state, string detail, bool needsSignIn)
        {
            if (_closing) return;
            TunnelState previous = row.State;
            bool userConnect = row.UserConnect;
            if (state != TunnelState.Disconnected) row.NeedsSignIn = false;
            else if (needsSignIn) row.NeedsSignIn = true;
            row.State = state;
            row.Detail = detail;
            row.Failed = state == TunnelState.Disconnected && !string.IsNullOrEmpty(detail);

            string light;
            string status;
            switch (state)
            {
                case TunnelState.Connecting: light = "BusyBrush"; status = detail ?? "Connecting…"; break;
                case TunnelState.Connected: light = "GoodBrush"; status = "Open on 127.0.0.1:" + row.ActivePort + "."; break;
                case TunnelState.Reconnecting: light = "BadBrush"; status = detail ?? "Reconnecting…"; break;
                default: light = row.Failed ? "BadBrush" : "OffBrush"; status = detail; break;
            }
            row.Dot.Fill = Brush(light);
            row.Status.Text = status ?? "";
            row.Status.IsVisible = !string.IsNullOrEmpty(status);
            if (row.Failed || state == TunnelState.Reconnecting) row.Status.Classes.Add("error"); else row.Status.Classes.Remove("error");

            bool idle = state == TunnelState.Disconnected;
            row.Action.Content = idle ? "Connect" : "Disconnect";
            if (idle) row.Action.Classes.Add("primary"); else row.Action.Classes.Remove("primary");
            RefreshRowText(row);
            if (row == _selected) { ApplyEditorEnabled(); UpdatePortHint(); }
            UpdateOverall();

            if (state == TunnelState.Connected || idle) row.UserConnect = false;
            // Ask only when the person just pressed Connect and can see the window; otherwise the button relabel is enough.
            if (needsSignIn) _ = OnSignInNeeded(userConnect && !OutOfSight);
        }

        /// <summary>The status band, title, window icon and tray icon summarise all tunnels.</summary>
        private void UpdateOverall()
        {
            int open = 0, busy = 0, failing = 0;
            List<string> openNames = new List<string>();
            TunnelRow lastFailed = null;
            foreach (TunnelRow r in _rows)
            {
                if (r.State == TunnelState.Connected) { open++; openNames.Add(r.Profile.Name + " on 127.0.0.1:" + r.ActivePort); }
                else if (r.State == TunnelState.Connecting) busy++;
                else if (r.State == TunnelState.Reconnecting) failing++;
                else if (r.Failed) lastFailed = r;
            }

            TunnelState overall;
            string text, detail;
            if (failing > 0)
            {
                overall = TunnelState.Reconnecting;
                text = failing == 1 ? "1 tunnel reconnecting" : failing + " tunnels reconnecting";
                detail = open > 0 ? open + " open: " + string.Join(", ", openNames) : "Waiting for the connection to come back.";
            }
            else if (busy > 0)
            {
                overall = TunnelState.Connecting;
                text = "Connecting…";
                detail = open > 0 ? string.Join(", ", openNames) : "Opening the tunnel through IAP.";
            }
            else if (open > 0)
            {
                overall = TunnelState.Connected;
                text = open == 1 ? "1 tunnel open" : open + " tunnels open";
                detail = string.Join(", ", openNames);
            }
            else
            {
                overall = TunnelState.Disconnected;
                text = "No tunnels open";
                if (_gcloud == null || _ssh == null) detail = "gcloud and ssh are needed: see below.";
                else if (!_signedIn) detail = "Sign in with your Google account, then connect a tunnel.";
                else if (lastFailed != null) detail = lastFailed.Profile.Name + " stopped: " + lastFailed.Detail;
                else detail = "Choose a tunnel and press Connect.";
            }

            string light = overall == TunnelState.Connected ? "GoodBrush" : overall == TunnelState.Connecting ? "BusyBrush"
                : overall == TunnelState.Reconnecting ? "BadBrush" : (lastFailed != null ? "BadBrush" : "OffBrush");
            string tint = overall == TunnelState.Connected ? "GoodTintBrush" : overall == TunnelState.Connecting ? "BusyTintBrush"
                : overall == TunnelState.Reconnecting ? "BadTintBrush" : "OffTintBrush";
            Header.Background = Brush(tint);
            Dot.Fill = Brush(light);
            StateText.Text = text;
            DetailText.Text = detail;
            ToolTip.SetTip(DetailText, detail);
            DisconnectAllButton.IsVisible = open + busy + failing > 0;
            int idleRows = _rows.Count - open - busy - failing;
            ConnectAllButton.IsVisible = _rows.Count > 1 && idleRows > 0;
            if (_trayConnectAll != null) _trayConnectAll.IsEnabled = idleRows > 0;

            Title = open + busy + failing == 0 ? AppTitle : text + "  —  " + AppTitle;
            Icon = _icons[(int)overall];
            if (_tray != null)
            {
                _tray.Icon = _icons[(int)overall];
                _tray.ToolTipText = open > 0 ? AppTitle + "\n" + string.Join("\n", openNames) : AppTitle + " (" + text.ToLowerInvariant() + ")";
                if (_trayDisconnectAll != null) _trayDisconnectAll.IsEnabled = open + busy + failing > 0;
            }
        }

        // ------------------------------------------------------------------
        // Ports
        // ------------------------------------------------------------------

        private int _portHintSerial;

        private async void UpdatePortHint()
        {
            if (_selected == null || _closing) return;
            TunnelRow row = _selected;
            int serial = ++_portHintSerial;
            PortSuggest.IsVisible = false;

            if (row.State != TunnelState.Disconnected)
            {
                PortHint.Text = row.State == TunnelState.Connected ? "in use by this tunnel" : "";
                PortHint.Foreground = Brush("MutedBrush");
                return;
            }
            int port = row.Profile.LocalPort;
            TunnelRow clash = _rows.Find(r => r != row && r.State != TunnelState.Disconnected && r.ActivePort == port);
            if (clash != null)
            {
                SetPortWarning("used by the open tunnel \"" + clash.Profile.Name + "\"", port);
                return;
            }
            if (!PortInspector.IsInUse(port))
            {
                TunnelRow same = _rows.Find(r => r != row && r.Profile.LocalPort == port);
                PortHint.Text = same != null ? "free now, but \"" + same.Profile.Name + "\" uses it too" : "free";
                PortHint.Foreground = Brush(same != null ? "BusyBrush" : "GoodBrush");
                return;
            }
            string owner = await Task.Run(() => PortInspector.DescribeOwner(port));
            if (serial != _portHintSerial || _closing) return;
            SetPortWarning("in use" + (owner != null ? " by " + owner : ""), port);
        }

        private void SetPortWarning(string text, int port)
        {
            PortHint.Text = text;
            PortHint.Foreground = Brush("BadBrush");
            int free = PortInspector.NextFree(port + 1);
            _suggestedPort = free;
            PortSuggest.Content = free > 0 ? "use " + free : "";
            PortSuggest.IsVisible = free > 0;
        }

        // ------------------------------------------------------------------
        // Settings
        // ------------------------------------------------------------------

        private void ScheduleSave()
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        private void SaveNow()
        {
            _saveTimer.Stop();
            _settings.AutoReconnect = AutoBox.IsChecked == true;
            _settings.CloseToTray = TrayBox.IsChecked == true;
            _settings.GcloudPath = (GcloudBox.Text ?? "").Trim();
            _settings.SshPath = (SshBox.Text ?? "").Trim();
            if (!SettingsStore.Save(_settings))
            {
                AppendLog("Could not save settings to " + SettingsStore.FilePath() + ".");
            }
        }

        private static string KnownHostsFile()
        {
            return Path.Combine(Platform.DataDir, "known_hosts");
        }

        private async Task ForgetHostKeys()
        {
            string file = KnownHostsFile();
            if (!File.Exists(file))
            {
                AppendLog("No saved host keys.");
                return;
            }
            bool yes = await Dialogs.Ask(this, "Forget the bastion host keys this app has saved?\n\nDo this only when a bastion VM was "
                + "rebuilt. The next connection accepts and saves the new key.", "Forget", "Cancel");
            if (!yes) return;
            try
            {
                File.Delete(file);
                AppendLog("Saved host keys forgotten.");
            }
            catch (Exception ex)
            {
                AppendLog("Could not remove " + file + ": " + ex.Message);
            }
        }

        private async Task<string> BrowseFor(string title)
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false
            });
            if (files == null || files.Count == 0) return null;
            return files[0].TryGetLocalPath();
        }

        // ------------------------------------------------------------------
        // Events
        // ------------------------------------------------------------------

        private void WireEvents()
        {
            SignInButton.Click += async delegate { await SignIn(); };
            SignOutButton.Click += async delegate { await SignOut(); };
            SignInLink.Click += delegate { if (_signInUrl != null) OpenUrl(_signInUrl); };
            InstallLink.Click += delegate { OpenUrl(InstallUrl); };
            RecheckLink.Click += async delegate { await RefreshTools(true); };
            AccountBox.SelectionChanged += async delegate { if (!_loading) await SwitchAccount(); };

            NewButton.Click += delegate { NewTunnel(); };
            DeleteButton.Click += async delegate { await DeleteSelected(); };
            CopyButton.Click += async delegate { await CopyCommand(); };
            DisconnectAllButton.Click += delegate { DisconnectAll(); };
            ConnectAllButton.Click += async delegate { await ConnectAll(); };

            NameBox.TextChanged += delegate { OnEdited(); };
            ProjectBox.TextChanged += delegate { OnEdited(); };
            ZoneBox.TextChanged += delegate { OnEdited(); };
            InstanceBox.TextChanged += delegate { OnEdited(); };
            RemoteHostBox.TextChanged += delegate { OnEdited(); };
            LocalPortBox.ValueChanged += delegate { OnEdited(); };
            RemotePortBox.ValueChanged += delegate { OnEdited(); };
            PortSuggest.Click += delegate { if (_suggestedPort > 0) LocalPortBox.Value = _suggestedPort; };

            AutoBox.IsCheckedChanged += delegate
            {
                if (_loading) return;
                foreach (TunnelRow r in _rows) r.Controller.AutoReconnect = AutoBox.IsChecked == true;
                ScheduleSave();
            };
            TrayBox.IsCheckedChanged += delegate { if (!_loading) ScheduleSave(); };

            AdvancedToggle.Click += delegate
            {
                _advancedOpen = !_advancedOpen;
                AdvancedPanel.IsVisible = _advancedOpen;
                AdvancedToggle.Content = _advancedOpen ? "Hide advanced options" : "Advanced options";
            };
            GcloudBox.LostFocus += async delegate { SaveNow(); await RefreshTools(); };
            SshBox.LostFocus += async delegate { SaveNow(); await RefreshTools(); };
            GcloudBrowse.Click += async delegate
            {
                string path = await BrowseFor("Choose the gcloud program");
                if (path == null) return;
                GcloudBox.Text = path;
                SaveNow();
                await RefreshTools();
            };
            SshBrowse.Click += async delegate
            {
                string path = await BrowseFor("Choose the ssh program");
                if (path == null) return;
                SshBox.Text = path;
                SaveNow();
                await RefreshTools();
            };
            ForgetHostKeysLink.Click += async delegate { await ForgetHostKeys(); };

            Closing += OnClosing;
            Closed += delegate
            {
                _closing = true;
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                _portTimer.Stop();
                _wakeTimer.Stop();
                if (_login != null) _login.Cancel();
                SaveNow();
                DisposeControllers();
                if (_tray != null) { _tray.IsVisible = false; _tray.Dispose(); }
            };
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            foreach (TunnelRow r in _rows) r.Controller.CheckNetworkNow();
        }

        private async void OnClosing(object sender, WindowClosingEventArgs e)
        {
            // The close button only hides the window when close-to-tray is on; Exit in the tray menu, log-off
            // and shutdown still close the app.
            if (!_exitRequested && !_confirmedClose && _tray != null && TrayBox.IsChecked == true
                && e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            _exitRequested = false;
            int active = _rows.FindAll(r => r.State != TunnelState.Disconnected).Count;
            if (_confirmedClose || active == 0) return;
            e.Cancel = true;
            string what = active == 1 ? "1 tunnel is open" : active + " tunnels are open";
            bool yes = await Dialogs.Ask(this, what + ". Disconnect and exit?", "Disconnect and exit", "Keep running");
            if (yes)
            {
                _confirmedClose = true;
                Close();
            }
        }

        private void DisposeControllers()
        {
            foreach (TunnelRow r in _rows.ToArray())
            {
                try { r.Controller.Dispose(); } catch { }
            }
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private void OpenUrl(string url)
        {
            try
            {
                // The default browser on every system (.NET uses xdg-open on Linux and open on macOS).
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(url);
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                AppendLog("Could not open " + url + ": " + ex.Message);
            }
        }

        private IBrush Brush(string key)
        {
            object value;
            if (Application.Current != null && Application.Current.TryFindResource(key, out value) && value is IBrush) return (IBrush)value;
            return Brushes.Gray;
        }

        private void AppendLog(string line)
        {
            if (_closing) return;
            string current = LogBox.Text ?? "";
            if (current.Length > 200000) current = current.Substring(current.Length - 100000);
            LogBox.Text = current + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line + Environment.NewLine;
            LogBox.CaretIndex = LogBox.Text.Length;
        }
    }
}
