using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ParsIptvWin.Models;

public class Channel : INotifyPropertyChanged
{
    public int Number { get; init; }
    public string NumberPersian { get; init; } = "";
    public string TvgId { get; init; } = "";
    public string Name { get; init; } = "";
    public string LogoUrl { get; init; } = "";
    public string Group { get; init; } = "";
    public string StreamUrl { get; init; } = "";

    private string _epgNow = "";
    public string EpgNow
    {
        get => _epgNow;
        set
        {
            if (_epgNow != value)
            {
                _epgNow = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasEpgNow));
            }
        }
    }

    public bool HasEpgNow => !string.IsNullOrWhiteSpace(_epgNow);

    private BitmapImage? _logoImage;
    public BitmapImage? LogoImage
    {
        get => _logoImage;
        set
        {
            if (_logoImage != value)
            {
                _logoImage = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
