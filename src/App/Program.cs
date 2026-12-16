using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace CloudTunnelManager
{
    internal static class Program
    {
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
            return AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace();
        }
    }
}
