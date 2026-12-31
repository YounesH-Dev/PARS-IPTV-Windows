using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ParsIptvWin.Models;

public class Channel : INotifyPropertyChanged
{
    public int Number { get; set; }
    public string NumberPersian { get; set; } = "";
    public string Name { get; set; } = "";
    public string TvgId { get; set; } = "";
    public string LogoUrl { get; set; } = "";
    public string Group { get; set; } = "سایر";
    public bool IsRadio { get; set; }
    public bool IsIrib { get; set; }
    public string StreamUrl { get; set; } = "";
    public string IransedaCh { get; set; } = "";

    public string MediaSection => (IsRadio && IsIrib) ? "irib_radio" : (IsRadio ? "radio" : (IsIrib ? "irib" : "tv"));
    public string MediaKindLabel => (IsRadio && IsIrib) ? "رادیو IRIB حکومت ملایان" : (IsRadio ? "رادیو" : (IsIrib ? "IRIB حکومت ملایان" : "تلویزیون"));

    public string Initials
    {
        get
        {
            var trimmed = (Name ?? "").Trim();
            if (trimmed.Length == 0) return IsRadio ? "FM" : "TV";
            var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return $"{parts[0][0]}{parts[1][0]}";
            return trimmed.Length >= 2 ? trimmed[..2] : trimmed;
        }
    }

    private BitmapSource? _logoImage;
    public BitmapSource? LogoImage
    {
        get => _logoImage;
        set
        {
            _logoImage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLogo));
        }
    }

    public bool HasLogo => _logoImage != null;

    private string _epgNow = "";
    public string EpgNow
    {
        get => _epgNow;
        set
        {
            if (_epgNow == value) return;
            _epgNow = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasEpgNow));
        }
    }

    public bool HasEpgNow => !string.IsNullOrWhiteSpace(_epgNow);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
