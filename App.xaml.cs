using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using ParsIptvWin.Services;

namespace ParsIptvWin;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "PARS_IPTV_SINGLE_INSTANCE_V6";
    private const string DeepLinkPipeName = "PARS_IPTV_DEEPLINK_PIPE";

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _pipeCts;

    private static bool IsSupportedDeepLink(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg)) return false;
        return arg.StartsWith("parsiptv://", StringComparison.OrdinalIgnoreCase)
            || arg.Contains("younesh-dev.github.io/PARS-IPTV/open", StringComparison.OrdinalIgnoreCase);
    }

    private void Application_Startup(object sender, StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        RegisterCustomUriProtocol();

        string? deepLink = e.Args.FirstOrDefault(IsSupportedDeepLink);

        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            TryForwardDeepLinkToRunningInstance(deepLink ?? "ACTIVATE");
            Shutdown();
            return;
        }

        StartDeepLinkPipeServer();

        var saved = SettingsService.Load();
        ApplyThemeResources(saved.IsLightTheme);

        var session = AuthService.TryRestoreRememberedSession();
        if (session == null)
        {
            var login = new LoginWindow();
            if (login.ShowDialog() != true || login.AuthenticatedSession == null)
            {
                Shutdown();
                return;
            }
            session = login.AuthenticatedSession;
        }

        var mainWin = new MainWindow(session, deepLink);
        MainWindow = mainWin;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        mainWin.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _pipeCts?.Cancel(); } catch { }
        try { _instanceMutex?.ReleaseMutex(); _instanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }

    private static void TryForwardDeepLinkToRunningInstance(string payload)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", DeepLinkPipeName, PipeDirection.Out);
            client.Connect(1500);
            var bytes = Encoding.UTF8.GetBytes(payload);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch
        {
            // Running instance may be closing or busy
        }
    }

    private void StartDeepLinkPipeServer()
    {
        _pipeCts = new CancellationTokenSource();
        var ct = _pipeCts.Token;
        Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(DeepLinkPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var msg = (await reader.ReadToEndAsync(ct)).Trim();
                    if (!string.IsNullOrWhiteSpace(msg))
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (MainWindow is MainWindow mw)
                                mw.HandleExternalDeepLink(msg == "ACTIVATE" ? null : msg);
                        }));
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(250, ct);
                }
            }
        }, ct);
    }

    private static void RegisterCustomUriProtocol()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return;

            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\parsiptv");
            key.SetValue("", "URL:PARS IPTV Protocol");
            key.SetValue("URL Protocol", "");

            using var iconKey = key.CreateSubKey("DefaultIcon");
            iconKey.SetValue("", $"\"{exePath}\",0");

            using var cmdKey = key.CreateSubKey(@"shell\open\command");
            cmdKey.SetValue("", $"\"{exePath}\" \"%1\"");
        }
        catch
        {
            // Ignore registry permission errors
        }
    }

    public static void ApplyThemeResources(bool isLight)
    {
        var res = Current.Resources;
        void SetBrush(string key, string hex) =>
            res[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

        if (isLight)
        {
            SetBrush("BgDark", "#F1F5F9");
            SetBrush("SurfaceCard", "#FFFFFF");
            SetBrush("SurfaceElevated", "#E2E8F0");
            SetBrush("BorderSubtle", "#CBD5E1");
            SetBrush("ChannelSelectedBg", "#DBEAFE");
            SetBrush("ChannelNumBg", "#E0F2FE");
            SetBrush("LogoPlaceholderBg", "#E2E8F0");
            SetBrush("ScrollThumbBrush", "#94A3B8");
            SetBrush("TextPrimary", "#0F172A");
            SetBrush("TextSecondary", "#475569");
            SetBrush("AccentSky", "#0284C7");
        }
        else
        {
            SetBrush("BgDark", "#070B14");
            SetBrush("SurfaceCard", "#101726");
            SetBrush("SurfaceElevated", "#182338");
            SetBrush("BorderSubtle", "#243450");
            SetBrush("ChannelSelectedBg", "#1E3554");
            SetBrush("ChannelNumBg", "#0B1220");
            SetBrush("LogoPlaceholderBg", "#1E293B");
            SetBrush("ScrollThumbBrush", "#334155");
            SetBrush("TextPrimary", "#F8FAFC");
            SetBrush("TextSecondary", "#94A3B8");
            SetBrush("AccentSky", "#38BDF8");
        }
    }
}
