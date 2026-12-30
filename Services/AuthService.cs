using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ParsIptvWin.Services;

public sealed record AuthSession(string Username, string DisplayName, bool IsAdmin);

public sealed class UserAccount
{
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordSaltBase64 { get; set; } = "";
    public string PasswordHashBase64 { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class AuthService
{
    private const string AdminUsername = "admin";
    private const string AdminSalt = "PARS_IPTV_ADMIN_SALT_V3_2026";
    // SHA-256 hex digest of $"{AdminSalt}:{adminPassword}" (no plaintext password stored)
    private const string AdminPasswordHashHex = "f37d0cde1210c3850438a24d85a2a085d88ee68c698f719f2b338148e2919055";

    private static readonly Regex GmailRegex = new(
        @"^[a-zA-Z0-9._%+\-]+@gmail\.com$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string UsersFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PARS-IPTV",
        "users.json"
    );

    public static bool IsValidGmail(string? email) =>
        !string.IsNullOrWhiteSpace(email) && GmailRegex.IsMatch(email.Trim());

    public static (bool Ok, AuthSession? Session, string Error) LoginAdmin(string username, string password)
    {
        var user = (username ?? "").Trim();
        if (!user.Equals(AdminUsername, StringComparison.OrdinalIgnoreCase))
            return (false, null, "نام کاربری مدیر اشتباه است.");

        var candidateBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{AdminSalt}:{password ?? ""}"));
        var expectedBytes = Convert.FromHexString(AdminPasswordHashHex);
        if (!CryptographicOperations.FixedTimeEquals(candidateBytes, expectedBytes))
            return (false, null, "رمز عبور مدیر نادرست است.");

        return (true, new AuthSession("admin", "مدیر سیستم", IsAdmin: true), "");
    }

    public static (bool Ok, AuthSession? Session, string Error) RegisterGmailUser(
        string displayName, string gmail, string password, string confirmPassword)
    {
        var cleanName = (displayName ?? "").Trim();
        var cleanEmail = (gmail ?? "").Trim().ToLowerInvariant();

        if (cleanName.Length < 2)
            return (false, null, "لطفاً نام و نام خانوادگی خود را (حداقل ۲ حرف) وارد کنید.");

        if (!IsValidGmail(cleanEmail))
            return (false, null, "لطفاً یک آدرس جیمیل معتبر وارد کنید (مثلاً name@gmail.com).");

        if (string.IsNullOrEmpty(password) || password.Length < 6)
            return (false, null, "رمز عبور باید حداقل ۶ کاراکتر باشد.");

        if (password != confirmPassword)
            return (false, null, "رمز عبور و تکرار آن یکسان نیستند.");

        var users = LoadUsers();
        if (users.Any(u => u.Email.Equals(cleanEmail, StringComparison.OrdinalIgnoreCase)))
            return (false, null, "این جیمیل قبلاً ثبت شده است. از بخش «ورود کاربر» وارد شوید.");

        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = HashPasswordPbkdf2(password, salt);

        users.Add(new UserAccount
        {
            Email = cleanEmail,
            DisplayName = cleanName,
            PasswordSaltBase64 = Convert.ToBase64String(salt),
            PasswordHashBase64 = Convert.ToBase64String(hash),
            CreatedUtc = DateTime.UtcNow
        });

        SaveUsers(users);
        return (true, new AuthSession(cleanEmail, cleanName, IsAdmin: false), "");
    }

    public static (bool Ok, AuthSession? Session, string Error) LoginGmailUser(string gmail, string password)
    {
        var cleanEmail = (gmail ?? "").Trim().ToLowerInvariant();
        if (!IsValidGmail(cleanEmail))
            return (false, null, "لطفاً یک آدرس جیمیل معتبر (@gmail.com) وارد کنید.");

        var users = LoadUsers();
        var user = users.FirstOrDefault(u => u.Email.Equals(cleanEmail, StringComparison.OrdinalIgnoreCase));
        if (user == null)
            return (false, null, "حساب کاربری با این جیمیل یافت نشد. ابتدا از بخش «ساخت حساب جیمیل» ثبت‌نام کنید.");

        try
        {
            var salt = Convert.FromBase64String(user.PasswordSaltBase64);
            var expectedHash = Convert.FromBase64String(user.PasswordHashBase64);
            var candidateHash = HashPasswordPbkdf2(password ?? "", salt);
            if (!CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash))
                return (false, null, "رمز عبور نادرست است.");
        }
        catch
        {
            return (false, null, "خطا در بررسی اطلاعات حساب کاربری.");
        }

        return (true, new AuthSession(user.Email, user.DisplayName, IsAdmin: false), "");
    }

    public static List<UserAccount> GetRegisteredUsers() => LoadUsers();

    public static bool DeleteUser(string email)
    {
        var users = LoadUsers();
        var removed = users.RemoveAll(u => u.Email.Equals(email, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed) SaveUsers(users);
        return removed;
    }

    public static AuthSession? TryRestoreRememberedSession()
    {
        var s = SettingsService.Load();
        if (string.IsNullOrWhiteSpace(s.RememberedUser)) return null;

        if (s.RememberedIsAdmin && s.RememberedUser.Equals(AdminUsername, StringComparison.OrdinalIgnoreCase))
            return new AuthSession("admin", "مدیر سیستم", IsAdmin: true);

        var users = LoadUsers();
        var u = users.FirstOrDefault(x => x.Email.Equals(s.RememberedUser, StringComparison.OrdinalIgnoreCase));
        if (u != null)
            return new AuthSession(u.Email, u.DisplayName, IsAdmin: false);

        return null;
    }

    public static void SaveRememberedSession(AuthSession? session)
    {
        var s = SettingsService.Load();
        if (session == null)
        {
            s.RememberedUser = null;
            s.RememberedDisplayName = null;
            s.RememberedIsAdmin = false;
        }
        else
        {
            s.RememberedUser = session.Username;
            s.RememberedDisplayName = session.DisplayName;
            s.RememberedIsAdmin = session.IsAdmin;
        }
        SettingsService.Save(s);
    }

    private static byte[] HashPasswordPbkdf2(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);

    private static List<UserAccount> LoadUsers()
    {
        try
        {
            if (File.Exists(UsersFilePath))
            {
                var json = File.ReadAllText(UsersFilePath, Encoding.UTF8);
                var list = JsonSerializer.Deserialize<List<UserAccount>>(json);
                if (list != null) return list;
            }
        }
        catch { }
        return new List<UserAccount>();
    }

    private static void SaveUsers(List<UserAccount> users)
    {
        try
        {
            var dir = Path.GetDirectoryName(UsersFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(users, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(UsersFilePath, json, Encoding.UTF8);
        }
        catch { }
    }
}
