using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace CodexBar.Windows;

public partial class App : Application
{
    private const string InstanceName = "Quo.Windows.SingleInstance";
    private Mutex? instanceMutex;
    private AppController? controller;
    private CancellationTokenSource? pipeCancellation;

    protected override void OnStartup(StartupEventArgs e)
    {
        this.instanceMutex = new Mutex(true, InstanceName, out var isFirst);
        if (!isFirst)
        {
            // A second launch asks the running instance to show Settings, like reopening the Mac app.
            SignalRunningInstance();
            this.Shutdown();
            return;
        }
        base.OnStartup(e);
#pragma warning disable WPF0001
        this.ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        this.SyncToolTipTheme();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) =>
            this.Dispatcher.BeginInvoke(this.SyncToolTipTheme);
        this.DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception);
            args.Handled = true;
        };
        this.controller = new AppController(this.Dispatcher);
        this.controller.Start();
        this.ListenForSecondInstance();
        var settingsArgument = Array.Find(e.Args, argument => argument.StartsWith("--settings", StringComparison.OrdinalIgnoreCase));
        if (settingsArgument != null)
        {
            var pane = settingsArgument.Contains('=') ? settingsArgument[(settingsArgument.IndexOf('=') + 1)..] : null;
            this.controller.OpenSettings(pane);
        }
        if (Array.Exists(e.Args, argument => argument.Equals("--menu", StringComparison.OrdinalIgnoreCase)))
        {
            this.controller.Store.Changed += OpenOnce;
            void OpenOnce()
            {
                if (this.controller.Store.LastRefresh == null)
                {
                    return;
                }
                this.controller.Store.Changed -= OpenOnce;
                this.Dispatcher.BeginInvoke(this.controller.OpenMenuFromCommandLine);
            }
        }
    }

    private void SyncToolTipTheme()
    {
        var dark = Platform.Palette.Current.IsDark;
        this.Resources["QuoToolTipBg"] = new System.Windows.Media.SolidColorBrush(
            dark ? System.Windows.Media.Color.FromArgb(0xF2, 0x20, 0x22, 0x26) : System.Windows.Media.Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF));
        this.Resources["QuoToolTipFg"] = new System.Windows.Media.SolidColorBrush(
            dark ? System.Windows.Media.Color.FromRgb(0xF5, 0xF5, 0xF7) : System.Windows.Media.Color.FromRgb(0x1F, 0x23, 0x28));
        this.Resources["QuoToolTipBorder"] = new System.Windows.Media.SolidColorBrush(
            dark ? System.Windows.Media.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : System.Windows.Media.Color.FromArgb(0x20, 0x00, 0x00, 0x00));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        this.pipeCancellation?.Cancel();
        this.controller?.Dispose();
        this.instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static string PipeName => $"{InstanceName}.{Environment.UserName}";

    private static void SignalRunningInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client);
            writer.WriteLine("settings");
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException)
        {
        }
    }

    private void ListenForSecondInstance()
    {
        this.pipeCancellation = new CancellationTokenSource();
        var token = this.pipeCancellation.Token;
        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server);
                    var command = await reader.ReadLineAsync(token);
                    if (command == "settings")
                    {
                        await this.Dispatcher.InvokeAsync(() => this.controller?.OpenSettings());
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException)
                {
                }
            }
        }, token);
    }

    public static void Log(Exception error)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Directory);
            File.AppendAllText(
                Path.Combine(AppSettings.Directory, "windows.log"),
                $"{DateTimeOffset.Now:O} {error}\n");
        }
        catch (IOException)
        {
        }
    }
}
