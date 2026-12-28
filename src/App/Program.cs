using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace CloudTunnelManager
{
    internal static class Program
    {
        /// <summary>The name of the installed .desktop file: how a Wayland desktop finds the app's icon and name.</summary>
        private const string DesktopId = "cloud-tunnel-manager";

        /// <summary>
        /// The windows are native Wayland ones. There an app cannot raise itself, stay on
        /// top or learn that it was minimised, so the main window goes about those differently.
        /// </summary>
        public static bool OnWayland { get; private set; }

        [STAThread]
        public static int Main(string[] args)
        {
            // ssh started this copy to ask for a security code: pass the question to the running app, no window.
            if (AskPassServer.IsHelper(args)) return AskPassServer.RunHelper(args);

            // Opening the app again (Start menu, shortcut) brings the running copy forward instead of starting a second one.
            if (!SingleInstance.Claim())
            {
                SingleInstance.ShowFirstCopy();
                return 0;
            }
            SingleInstance.Listen(() => Dispatcher.UIThread.Post(() =>
            {
                IClassicDesktopStyleApplicationLifetime desktop = Application.Current != null
                    ? Application.Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime : null;
                MainWindow window = desktop != null ? desktop.MainWindow as MainWindow : null;
                if (window != null) window.BringToFront();
            }));
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        public static AppBuilder BuildAvaloniaApp()
        {
            AppBuilder builder = AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace();
            // Linux: native Wayland where the desktop has it, X11 otherwise. CTM_USE_X11=1 keeps to X11 (XWayland).
            if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("CTM_USE_X11") != "1")
            {
                Action x11 = builder.WindowingSubsystemInitializer;
                OnWayland = true;
                builder = builder
                    .UseWindowingSubsystem(() => { OnWayland = false; x11(); })
                    .UseWaylandWithFallback()
                    .With(new WaylandPlatformOptions { AppId = DesktopId });
            }
            return builder;
        }
    }
}
