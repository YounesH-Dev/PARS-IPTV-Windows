using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using ParsIptvWin.Services;

namespace ParsIptvWin;

public partial class App : Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        RegisterCustomUriProtocol();

        string? deepLink = e.Args.FirstOrDefault(a => a.StartsWith("parsiptv://", StringComparison.OrdinalIgnoreCase));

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
