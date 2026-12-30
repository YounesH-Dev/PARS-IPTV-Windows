using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ParsIptvWin.Services;

namespace ParsIptvWin;

public partial class LoginWindow : Window
{
    private int _activeTab = 0; // 0 = User Login, 1 = Register, 2 = Admin Login

    public AuthSession? AuthenticatedSession { get; private set; }

    public LoginWindow()
    {
        InitializeComponent();
        SwitchTab(0);
    }

    private void SwitchTab(int tab)
    {
        _activeTab = tab;
        HideError();

        PanelUserLogin.Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelUserRegister.Visibility = tab == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelAdminLogin.Visibility = tab == 2 ? Visibility.Visible : Visibility.Collapsed;

        StyleTabButton(TabUserLogin, tab == 0);
        StyleTabButton(TabUserRegister, tab == 1);
        StyleTabButton(TabAdminLogin, tab == 2);

        if (tab == 0) TxtLoginEmail.Focus();
        else if (tab == 1) TxtRegName.Focus();
        else PwdAdminPassword.Focus();
    }

    private void StyleTabButton(Button btn, bool active)
    {
        btn.Background = (Brush)FindResource(active ? "AccentSky" : "SurfaceElevated");
        btn.Foreground = active
            ? new SolidColorBrush(Color.FromRgb(7, 16, 30))
            : (Brush)FindResource("TextPrimary");
        btn.BorderBrush = (Brush)FindResource(active ? "AccentSky" : "BorderSubtle");
    }

    private void ShowError(string msg)
    {
        TxtError.Text = msg;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
        TxtError.Text = "";
    }

    private void TabUserLogin_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
    private void TabUserRegister_Click(object sender, RoutedEventArgs e) => SwitchTab(1);
    private void TabAdminLogin_Click(object sender, RoutedEventArgs e) => SwitchTab(2);

    private void BtnUserLogin_Click(object sender, RoutedEventArgs e)
    {
        var (ok, session, err) = AuthService.LoginGmailUser(TxtLoginEmail.Text, PwdLoginPassword.Password);
        if (!ok || session == null)
        {
            ShowError(err);
            return;
        }
        AuthService.SaveRememberedSession(ChkRememberUser.IsChecked == true ? session : null);
        AuthenticatedSession = session;
        DialogResult = true;
        Close();
    }

    private void BtnUserRegister_Click(object sender, RoutedEventArgs e)
    {
        var (ok, session, err) = AuthService.RegisterGmailUser(
            TxtRegName.Text,
            TxtRegEmail.Text,
            PwdRegPassword.Password,
            PwdRegConfirm.Password);

        if (!ok || session == null)
        {
            ShowError(err);
            return;
        }
        AuthService.SaveRememberedSession(null);
        AuthenticatedSession = session;
        DialogResult = true;
        Close();
    }

    private void BtnAdminLogin_Click(object sender, RoutedEventArgs e)
    {
        var (ok, session, err) = AuthService.LoginAdmin(TxtAdminUser.Text, PwdAdminPassword.Password);
        if (!ok || session == null)
        {
            ShowError(err);
            return;
        }
        AuthService.SaveRememberedSession(ChkRememberAdmin.IsChecked == true ? session : null);
        AuthenticatedSession = session;
        DialogResult = true;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (_activeTab == 0) BtnUserLogin_Click(this, new RoutedEventArgs());
        else if (_activeTab == 1) BtnUserRegister_Click(this, new RoutedEventArgs());
        else BtnAdminLogin_Click(this, new RoutedEventArgs());
    }
}
