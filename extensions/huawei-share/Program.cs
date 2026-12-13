using System;
using System.IO;
using System.Threading;
using System.Windows;
using MonitorPlugin;

namespace HuaweiSharePlugin
{
    internal static class Program
    {
        internal const string PluginId = "monitor.huawei-share";
        internal const string ReadingId = "share";
        internal static string DataDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskMonitor", "HuaweiShare");

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == Protocol.PollArgument)
            {
                Protocol.Write(Console.OpenStandardOutput(), new Report
                {
                    Readings = new[]
                    {
                        new Reading
                        {
                            Id = ReadingId, Label = "华为分享", Value = "未开启",
                            IconOnly = true, Symbol = ShareSymbol.Layers,
                        },
                    },
                });
                return 0;
            }

            int owner = 0;
            bool settings = args.Length == 1 && args[0] == Protocol.OpenArgument;
            bool panel = args.Length == 2 && (args[0] == Protocol.PanelArgument || args[0] == Protocol.ConfigureArgument)
                && int.TryParse(args[1], out owner) && owner > 0;
            if (!settings && !panel) return 2;
            var request = new PanelRequest
            {
                Action = settings ? "settings" : args[0] == Protocol.ConfigureArgument ? "configure" : "discover",
                OwnerPid = owner,
            };
            using (var instance = new Mutex(true, @"Local\DeskMonitor.HuaweiShare.Window", out bool created))
            {
                if (!created)
                {
                    try { PanelChannel.SendAsync(PluginId, request).GetAwaiter().GetResult(); return 0; }
                    catch (Exception) { return 1; }
                }
                var app = new ShareApp();
                app.InitializeComponent();
                var window = new ShareWindow();
                using (var commands = new PanelServer(PluginId, action =>
                    app.Dispatcher.BeginInvoke(new Action(() => window.ApplyPanelRequest(action)))))
                {
                    app.Dispatcher.BeginInvoke(new Action(() => window.ApplyPanelRequest(request)));
                    return app.Run();
                }
            }
        }
    }
}
