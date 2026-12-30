using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using ParsIptvWin.Models;
using ParsIptvWin.Services;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace ParsIptvWin;

public partial class MainWindow : Window
{
    private const string GroupAll = "همه شبکه‌ها";

    private LibVLC? _libVlc;
    private VlcMediaPlayer? _mediaPlayer;
    private readonly HlsStreamRecorder _recorder = new();

    private List<Channel> _allChannels = new();
    private List<Channel> _filteredChannels = new();
    private Channel? _currentChannel;
    private ChannelEpg? _currentEpg;
    private List<HlsQualityOption> _currentVariants = new();

    private string _selectedGroup = GroupAll;
    private readonly List<(string Group, Button Btn)> _categoryButtons = new();

    private int _boostLevel = 0;
    private Equalizer? _activeEqualizer;
    private bool _isLightTheme = false; // 0=OFF, 1=+4dB, 2=+8dB, 3=+12dB, 4=+15dB
    private int _aspectIndex = 0;
    private bool _isFullscreen = false;
    private ResizeMode _prevResizeMode = ResizeMode.CanResize;
    private DispatcherTimer? _fsHoverTimer;
    private DateTime _fsLastHoverUtc = DateTime.MinValue;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);
    private WindowState _prevWindowState;
    private WindowStyle _prevWindowStyle;

    private static readonly (string Label, string ShortLabel, int Volume, float PreampDb, float SubCut, float VoiceLift)[] BoostPresets =
    {
        ("خاموش (عادی ۱۰۰٪)", "تقویت صدا: خاموش", 100, 0f, 0f, 0f),
        ("ملایم (+۴ dB)", "تقویت: +۴dB", 125, 3.5f, -1.0f, 1.0f),
        ("متوسط (+۸ dB)", "تقویت: +۸dB", 150, 7.0f, -2.0f, 1.8f),
        ("قوی (+۱۲ dB)", "تقویت: +۱۲dB", 175, 10.0f, -3.0f, 2.4f),
        ("حداکثر تمیز (+۱۵ dB)", "تقویت: +۱۵dB", 200, 12.0f, -4.0f, 3.0f)
    };

    private static readonly (string Label, string? VlcRatio)[] AspectModes =
    {
        ("⛶ متناسب", null),
        ("⛶ ۱۶:۹", "16:9"),
        ("⛶ ۴:۳", "4:3"),
        ("⛶ ۲۱:۹", "21:9")
    };

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var libvlcDir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
            if (File.Exists(Path.Combine(libvlcDir, "libvlc.dll")))
                Core.Initialize(libvlcDir);
            else if (File.Exists(Path.Combine(AppContext.BaseDirectory, "libvlc.dll")))
                Core.Initialize(AppContext.BaseDirectory);
            else
                Core.Initialize();
            var savedSettings = SettingsService.Load();
            ApplyTheme(savedSettings.IsLightTheme, save: false);

            _libVlc = new LibVLC(
                "--network-caching=2000",
                "--live-caching=1500",
                "--http-reconnect",
                "--aout=mmdevice,directsound",
                "--audio-track=0",
                $"--http-user-agent={HttpHelper.UserAgent}"
            );
            _mediaPlayer = new VlcMediaPlayer(_libVlc);
            VideoView.MediaPlayer = _mediaPlayer;

            _mediaPlayer.ESAdded += (_, args) =>
            {
                if (args.Type == TrackType.Audio)
                    Dispatcher.InvokeAsync(EnsureAudioTrackActive);
            };
            _mediaPlayer.Playing += (_, _) => Dispatcher.Invoke(() =>
            {
                BtnPlayPause.Content = "⏸ توقف";
                if (_currentChannel != null)
                    TxtNowMeta.Text = $"{_currentChannel.Group} • در حال پخش";
                EnsureAudioTrackActive();
            });
            _mediaPlayer.Paused += (_, _) => Dispatcher.Invoke(() =>
            {
                BtnPlayPause.Content = "▶ پخش";
                if (_currentChannel != null)
                    TxtNowMeta.Text = $"{_currentChannel.Group} • متوقف‌شده";
            });
            _mediaPlayer.Buffering += (_, args) => Dispatcher.Invoke(() =>
            {
                if (_currentChannel != null && args.Cache < 100f)
                    TxtNowMeta.Text = $"{_currentChannel.Group} • در حال بافر ({M3uParser.ToPersianDigits(((int)args.Cache).ToString())}٪)";
            });
            _mediaPlayer.EncounteredError += (_, _) => Dispatcher.Invoke(() =>
            {
                TxtNowMeta.Text = "خطا در اتصال به شبکه — اتصال اینترنت یا فیلترشکن را بررسی کنید";
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"خطا در راه‌اندازی موتور پخش LibVLC:\n{ex.Message}", "PARS IPTV", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        _allChannels = M3uParser.LoadChannels();
        BuildCategoryButtons();
        ApplyFilter();
        _ = LoadLogosAsync();
        _ = PrefetchEpgAsync();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_recorder.IsRecording) _recorder.Stop();
        try
        {
            _mediaPlayer?.Stop();
            _mediaPlayer?.Dispose();
            _libVlc?.Dispose();
        }
        catch { }
    }

    private void BuildCategoryButtons()
    {
        CategoryButtonsPanel.Children.Clear();
        _categoryButtons.Clear();

        var groups = new List<string> { GroupAll };
        foreach (var ch in _allChannels)
        {
            if (!groups.Contains(ch.Group)) groups.Add(ch.Group);
        }

        foreach (var g in groups)
        {
            var btn = new Button
            {
                Content = g,
                Style = (Style)FindResource("ActionButtonStyle"),
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(12, 5, 12, 5)
            };
            btn.Click += (_, _) =>
            {
                _selectedGroup = g;
                UpdateCategoryStyles();
                ApplyFilter();
            };
            CategoryButtonsPanel.Children.Add(btn);
            _categoryButtons.Add((g, btn));
        }

        UpdateCategoryStyles();
    }

    private void UpdateCategoryStyles()
    {
        var activeBg = (Brush)FindResource("AccentSky");
        var activeFg = new SolidColorBrush(Color.FromRgb(7, 11, 20));
        var idleBg = (Brush)FindResource("SurfaceElevated");
        var idleFg = (Brush)FindResource("TextPrimary");

        foreach (var (group, btn) in _categoryButtons)
        {
            var selected = group == _selectedGroup;
            btn.Background = selected ? activeBg : idleBg;
            btn.Foreground = selected ? activeFg : idleFg;
        }
    }

    private void ApplyFilter()
    {
        var query = TxtSearch.Text.Trim();
        _filteredChannels = _allChannels.Where(ch =>
        {
            var okGroup = _selectedGroup == GroupAll || ch.Group == _selectedGroup;
            var okQuery = string.IsNullOrEmpty(query) ||
                          ch.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                          ch.Group.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                          ch.TvgId.Contains(query, StringComparison.OrdinalIgnoreCase);
            return okGroup && okQuery;
        }).ToList();

        ChannelListBox.ItemsSource = _filteredChannels;
        TxtChannelCount.Text = $"{M3uParser.ToPersianDigits(_filteredChannels.Count.ToString())} شبکه";
    }

    private async Task LoadLogosAsync()
    {
        using var gate = new SemaphoreSlim(6);
        var tasks = _allChannels.Select(async ch =>
        {
            if (string.IsNullOrWhiteSpace(ch.LogoUrl)) return;
            await gate.WaitAsync();
            try
            {
                var bmp = await LogoLoaderService.LoadLogoAsync(ch.LogoUrl);
                if (bmp != null)
                {
                    await Dispatcher.InvokeAsync(() => ch.LogoImage = bmp);
                }
            }
            catch { }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    private async Task PrefetchEpgAsync()
    {
        foreach (var id in EpgService.SupportedIds)
        {
            var epg = await EpgService.GetEpgAsync(id);
            var now = epg?.CurrentProgram();
            if (now == null) continue;

            await Dispatcher.InvokeAsync(() =>
            {
                var ch = _allChannels.FirstOrDefault(c => c.TvgId.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (ch != null) ch.EpgNow = $"● {now.Title}";
            });
        }
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var empty = string.IsNullOrEmpty(TxtSearch.Text);
        TxtSearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BtnClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        ApplyFilter();
    }

    private void BtnClearSearch_Click(object sender, RoutedEventArgs e)
    {
        TxtSearch.Clear();
    }

    private void ChannelListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChannelListBox.SelectedItem is Channel ch)
        {
            PlayChannel(ch);
        }
    }

    private void PlayChannel(Channel channel, string? overrideStreamUrl = null, string? qualityShortLabel = null, string? audioSlaveUrl = null)
    {
        if (_libVlc == null || _mediaPlayer == null) return;
        if (_recorder.IsRecording && overrideStreamUrl == null) _recorder.Stop();

        _currentChannel = channel;
        TxtNowChannel.Text = $"{channel.NumberPersian}. {channel.Name}";
        TxtNowMeta.Text = $"{channel.Group} • در حال اتصال...";
        BtnQuality.Content = qualityShortLabel != null ? $"🎞 کیفیت: {qualityShortLabel}" : "🎞 کیفیت: خودکار";

        var urlToPlay = overrideStreamUrl ?? channel.StreamUrl;
        using var media = new Media(_libVlc, new Uri(urlToPlay));
        media.AddOption(":audio-track=0");
        if (!string.IsNullOrWhiteSpace(audioSlaveUrl))
            media.AddOption($":input-slave={audioSlaveUrl}");

        _mediaPlayer.Mute = false;
        _mediaPlayer.Play(media);
        ApplyBoostPreset(_boostLevel);
        _ = EnsureAudioAfterDelayAsync(channel);

        if (overrideStreamUrl == null)
        {
            _ = LoadVariantsForCurrentChannelAsync(channel);
            _ = LoadEpgForCurrentChannelAsync(channel);
        }
    }

    private async Task EnsureAudioAfterDelayAsync(Channel expectedChannel)
    {
        foreach (var delayMs in new[] { 1200, 3000 })
        {
            await Task.Delay(delayMs);
            if (_currentChannel != expectedChannel) return;
            await Dispatcher.InvokeAsync(EnsureAudioTrackActive);
        }
    }

    private void EnsureAudioTrackActive()
    {
        if (_mediaPlayer == null) return;
        try
        {
            if (_mediaPlayer.Mute) _mediaPlayer.Mute = false;
            var targetVol = BoostPresets[_boostLevel].Volume;
            if (_mediaPlayer.Volume <= 0) _mediaPlayer.Volume = targetVol;

            var tracks = _mediaPlayer.AudioTrackDescription;
            if (tracks == null || tracks.Length == 0) return;

            var validTracks = tracks.Where(t => t.Id != -1).ToList();
            if (validTracks.Count == 0) return;

            if (_mediaPlayer.AudioTrack == -1 || !validTracks.Any(t => t.Id == _mediaPlayer.AudioTrack))
            {
                _mediaPlayer.SetAudioTrack(validTracks[0].Id);
            }
        }
        catch { }
    }

    private async Task LoadVariantsForCurrentChannelAsync(Channel channel)
    {
        _currentVariants = await HlsVariantService.FetchVariantsAsync(channel.StreamUrl);
    }

    private async Task LoadEpgForCurrentChannelAsync(Channel channel, bool forceRefresh = false)
    {
        _currentEpg = null;
        var supported = EpgService.IsSupported(channel.TvgId);
        BtnEpg.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        EpgBanner.Visibility = Visibility.Collapsed;
        if (!supported) return;

        var epg = await EpgService.GetEpgAsync(channel.TvgId, forceRefresh);
        if (_currentChannel?.TvgId != channel.TvgId) return;
        _currentEpg = epg;

        var now = epg?.CurrentProgram();
        var next = epg?.NextProgram();
        if (now == null && next == null)
        {
            EpgBanner.Visibility = Visibility.Collapsed;
            return;
        }

        TxtEpgNow.Text = now != null ? $"اکنون ({now.TimeRange}): {now.Title}" : "برنامه فعلی ثبت نشده است";
        TxtEpgNext.Text = next != null ? $"بعدی ({next.TimeRange}): {next.Title}" : "";
        TxtEpgNext.Visibility = next != null ? Visibility.Visible : Visibility.Collapsed;
        EpgBanner.Visibility = Visibility.Visible;
    }

    // --- Transport Controls ---
    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null) return;
        if (_mediaPlayer.IsPlaying) _mediaPlayer.Pause();
        else _mediaPlayer.Play();
    }

    private void BtnSeekBack_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null) return;
        _mediaPlayer.Time = Math.Max(0, _mediaPlayer.Time - 10_000);
    }

    private void BtnSeekForward_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null) return;
        _mediaPlayer.Time = _mediaPlayer.Time + 10_000;
    }

    private void BtnLiveJump_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel != null) PlayChannel(_currentChannel);
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_allChannels.Count == 0) return;
        var idx = _currentChannel != null ? _allChannels.IndexOf(_currentChannel) : 0;
        var prev = idx > 0 ? idx - 1 : _allChannels.Count - 1;
        ChannelListBox.SelectedItem = _allChannels[prev];
        PlayChannel(_allChannels[prev]);
    }

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_allChannels.Count == 0) return;
        var idx = _currentChannel != null ? _allChannels.IndexOf(_currentChannel) : -1;
        var next = (idx + 1) % _allChannels.Count;
        ChannelListBox.SelectedItem = _allChannels[next];
        PlayChannel(_allChannels[next]);
    }

    // --- Clean Audio Boost ---
    private void ApplyBoostPreset(int level)
    {
        _boostLevel = Math.Clamp(level, 0, BoostPresets.Length - 1);
        var p = BoostPresets[_boostLevel];
        BtnBoost.Content = $"🔊 {p.ShortLabel}";
        BtnBoost.Foreground = (Brush)FindResource(_boostLevel == 0 ? "TextPrimary" : "BoostGreen");

        if (_mediaPlayer == null) return;
        _mediaPlayer.Volume = p.Volume;

        if (_boostLevel == 0)
        {
            _mediaPlayer.UnsetEqualizer();
            _activeEqualizer?.Dispose();
            _activeEqualizer = null;
        }
        else
        {
            _activeEqualizer?.Dispose();
            _activeEqualizer = new Equalizer();
            _activeEqualizer.SetPreamp(p.PreampDb);
            _activeEqualizer.SetAmp(p.SubCut, 0);    // 60Hz sub-bass cut to prevent laptop speaker rattle
            _activeEqualizer.SetAmp(p.VoiceLift, 4); // 1kHz speech clarity
            _activeEqualizer.SetAmp(p.VoiceLift, 5); // 3kHz speech presence
            _mediaPlayer.SetEqualizer(_activeEqualizer);
        }
    }

    private void BtnBoost_Click(object sender, RoutedEventArgs e)
    {
        var items = BoostPresets.Select((p, idx) => (p.Label, idx == _boostLevel, (Action)(() => ApplyBoostPreset(idx)))).ToList();
        if (_mediaPlayer != null)
        {
            try
            {
                var tracks = _mediaPlayer.AudioTrackDescription?.Where(t => t.Id != -1).ToList();
                if (tracks != null && tracks.Count > 0)
                {
                    foreach (var tr in tracks)
                    {
                        var tid = tr.Id;
                        var label = $"🎵 ترک صدا: {tr.Name}";
                        items.Add((label, _mediaPlayer.AudioTrack == tid, () =>
                        {
                            _mediaPlayer.Mute = false;
                            _mediaPlayer.SetAudioTrack(tid);
                        }));
                    }
                }
            }
            catch { }
        }
        ShowButtonMenuDialog("تقویت واقعی صدا و ترک صوتی", "اکولایزر شفافیت گفتار + انتخاب ترک صوتی شبکه", items);
    }

    // --- Manual Quality Selection ---
    private void BtnQuality_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;
        var items = new List<(string Label, bool Selected, Action OnClick)>
        {
            ("خودکار (پیش‌فرض شبکه)", BtnQuality.Content?.ToString()?.Contains("خودکار") == true, () => PlayChannel(_currentChannel))
        };

        foreach (var v in _currentVariants)
        {
            var variant = v;
            items.Add((variant.Label, BtnQuality.Content?.ToString()?.Contains(variant.ShortLabel) == true,
                () => PlayChannel(_currentChannel, variant.Url, variant.ShortLabel)));
        }

        var subtitle = _currentVariants.Count == 0
            ? "این شبکه فقط با یک کیفیت پخش می‌شود"
            : "کیفیت موردنظر را برای پخش دستی انتخاب کنید";

        ShowButtonMenuDialog("انتخاب دستی کیفیت پخش", subtitle, items);
    }

    // --- Screenshot ---
    private void BtnScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null || _currentChannel == null) return;

        var picsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "PARS-IPTV"
        );
        Directory.CreateDirectory(picsDir);

        var safe = Regex.Replace(_currentChannel.Name, @"[^\p{L}\p{N}_-]+", "_").Trim('_');
        if (safe.Length > 24) safe = safe[..24];
        var file = Path.Combine(picsDir, $"PARS_IPTV_{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.png");

        var ok = _mediaPlayer.TakeSnapshot(0, file, 0, 0);
        TxtNowMeta.Text = ok
            ? $"اسکرین‌شات ذخیره شد: Pictures\\PARS-IPTV\\{Path.GetFileName(file)}"
            : "فریم تصویر برای اسکرین‌شات هنوز آماده نیست";
    }

    // --- Live Video Recording ---
    private void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;

        if (_recorder.IsRecording)
        {
            _recorder.Stop();
            return;
        }

        BtnRecord.Content = "⏹ توقف ضبط";
        BtnRecord.Foreground = (Brush)FindResource("LiveRed");
        RecBadge.Visibility = Visibility.Visible;
        TxtRecStatus.Text = "● ضبط ۰۰:۰۰";

        _recorder.Start(
            _currentChannel.StreamUrl,
            _currentChannel.Name,
            onProgress: (elapsed, bytes) => Dispatcher.Invoke(() =>
            {
                var mb = bytes / (1024.0 * 1024.0);
                TxtRecStatus.Text = $"● ضبط {M3uParser.ToPersianDigits(elapsed.ToString(@"mm\:ss"))} ({mb:0.0} MB)";
            }),
            onFinished: (ok, path, bytes, err) => Dispatcher.Invoke(() =>
            {
                BtnRecord.Content = "⏺ ضبط ویدیو";
                BtnRecord.Foreground = (Brush)FindResource("TextPrimary");
                RecBadge.Visibility = Visibility.Collapsed;
                TxtNowMeta.Text = ok
                    ? $"ویدیو ذخیره شد: Videos\\PARS-IPTV\\{Path.GetFileName(path)}"
                    : $"ضبط انجام نشد: {err}";
            })
        );
    }

    // --- Codec Info Dialog ---
    private void BtnCodecInfo_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null || _currentChannel == null) return;
        var tracks = _mediaPlayer.Media?.Tracks ?? Array.Empty<MediaTrack>();
        var vTrack = tracks.FirstOrDefault(t => t.TrackType == TrackType.Video);
        var aTrack = tracks.FirstOrDefault(t => t.TrackType == TrackType.Audio);

        string FourCc(uint c) => c == 0 ? "نامشخص" : Encoding.ASCII.GetString(BitConverter.GetBytes(c)).Trim('\0');

        var res = vTrack.TrackType == TrackType.Video && vTrack.Data.Video.Width > 0
            ? $"{vTrack.Data.Video.Width} × {vTrack.Data.Video.Height}"
            : "نامشخص";
        var fps = vTrack.TrackType == TrackType.Video && vTrack.Data.Video.FrameRateDen > 0
            ? $"{(double)vTrack.Data.Video.FrameRateNum / vTrack.Data.Video.FrameRateDen:0.00} fps"
            : "نامشخص";
        var vCodec = vTrack.TrackType == TrackType.Video ? FourCc(vTrack.Codec) : "نامشخص";
        var vBitrate = vTrack.Bitrate > 0 ? $"{vTrack.Bitrate / 1000} Kbps" : "متغیر (HLS)";
        var aCodec = aTrack.TrackType == TrackType.Audio ? FourCc(aTrack.Codec) : "نامشخص";
        var aSpec = aTrack.TrackType == TrackType.Audio && aTrack.Data.Audio.Rate > 0
            ? $"{aTrack.Data.Audio.Channels} کانال • {aTrack.Data.Audio.Rate} Hz"
            : "نامشخص";

        var info =
            $"شبکه: {_currentChannel.Name}\n" +
            $"رزولوشن تصویر: {res}\n" +
            $"کدک ویدیو: {vCodec}\n" +
            $"نرخ فریم (FPS): {fps}\n" +
            $"بیت‌ریت ویدیو: {vBitrate}\n" +
            $"کدک صدا: {aCodec}\n" +
            $"مشخصات صدا: {aSpec}\n" +
            $"تقویت صدا: {BoostPresets[_boostLevel].Label}\n" +
            $"موتور پخش: LibVLC 3.0.21";

        MessageBox.Show(info, "اطلاعات کدک و استریم — PARS IPTV", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // --- EPG Dialog ---
    private void BtnEpg_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;
        var win = new Window
        {
            Title = $"جدول پخش {_currentChannel.Name}",
            Width = 480,
            Height = 520,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = FlowDirection.RightToLeft,
            Background = (Brush)FindResource("SurfaceCard"),
            ResizeMode = ResizeMode.NoResize
        };

        var root = new DockPanel { Margin = new Thickness(16) };

        var header = new TextBlock
        {
            Text = $"منبع EPG: {_currentEpg?.SourceLabel ?? "در دسترس نیست"}",
            Foreground = (Brush)FindResource("TextSecondary"),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 10)
        };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var bottomPanel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var urlBox = new TextBox
        {
            Text = EpgService.GetCustomXmltvUrl(),
            Background = (Brush)FindResource("BgDark"),
            Foreground = (Brush)FindResource("TextPrimary"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            Padding = new Thickness(8, 6, 8, 6),
            ToolTip = "لینک دلخواه XMLTV (.xml یا .xml.gz)"
        };
        var saveBtn = new Button
        {
            Content = "ذخیره لینک XMLTV و به‌روزرسانی EPG",
            Style = (Style)FindResource("PrimaryPlayButtonStyle"),
            Margin = new Thickness(0, 8, 0, 0)
        };
        saveBtn.Click += async (_, _) =>
        {
            EpgService.SetCustomXmltvUrl(urlBox.Text);
            await LoadEpgForCurrentChannelAsync(_currentChannel, forceRefresh: true);
            win.Close();
        };
        bottomPanel.Children.Add(new TextBlock { Text = "لینک دلخواه XMLTV (اختیاری):", Foreground = (Brush)FindResource("TextSecondary"), FontSize = 11, Margin = new Thickness(0, 0, 0, 4) });
        bottomPanel.Children.Add(urlBox);
        bottomPanel.Children.Add(saveBtn);
        DockPanel.SetDock(bottomPanel, Dock.Bottom);
        root.Children.Add(bottomPanel);

        var list = new ListBox
        {
            Background = (Brush)FindResource("BgDark"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            Foreground = (Brush)FindResource("TextPrimary")
        };

        var programs = _currentEpg?.Programs ?? new List<EpgProgram>();
        if (programs.Count == 0)
        {
            list.Items.Add("جدول پخش زنده برای این شبکه اکنون در دسترس نیست.");
        }
        else
        {
            var now = DateTimeOffset.Now;
            foreach (var p in programs)
            {
                var tag = p.IsNow(now) ? "  [اکنون]" : "";
                list.Items.Add($"{p.TimeRange}  —  {p.Title}{tag}");
            }
        }
        root.Children.Add(list);

        win.Content = root;
        win.ShowDialog();
    }

    // --- Aspect & Fullscreen ---
    private void BtnAspect_Click(object sender, RoutedEventArgs e)
    {
        _aspectIndex = (_aspectIndex + 1) % AspectModes.Length;
        var mode = AspectModes[_aspectIndex];
        BtnAspect.Content = mode.Label;
        if (_mediaPlayer != null) _mediaPlayer.AspectRatio = mode.VlcRatio;
    }

    private void BtnFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isFullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Space && !TxtSearch.IsKeyboardFocused)
        {
            BtnPlayPause_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Right && !TxtSearch.IsKeyboardFocused && _isFullscreen)
        {
            BtnSeekForward_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Left && !TxtSearch.IsKeyboardFocused && _isFullscreen)
        {
            BtnSeekBack_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _prevWindowState = WindowState;
            _prevWindowStyle = WindowStyle;
            _prevResizeMode = ResizeMode;

            SidebarColumn.Width = new GridLength(0);
            SidebarPanel.Visibility = Visibility.Collapsed;
            TopBar.Visibility = Visibility.Collapsed;
            BottomDeck.Visibility = Visibility.Collapsed;

            // Classic WPF sequence so fullscreen covers the Windows Taskbar 100% edge-to-edge
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;

            BtnFullscreen.Content = "🗗 خروج از تمام‌صفحه (Esc)";
            _isFullscreen = true;
            StartFullscreenHoverMonitor();
        }
        else
        {
            StopFullscreenHoverMonitor();

            SidebarColumn.Width = new GridLength(340);
            SidebarPanel.Visibility = Visibility.Visible;
            TopBar.Visibility = Visibility.Visible;
            BottomDeck.Visibility = Visibility.Visible;

            ResizeMode = _prevResizeMode;
            WindowStyle = _prevWindowStyle;
            WindowState = _prevWindowState;

            BtnFullscreen.Content = "🗖 تمام‌صفحه (F11)";
            _isFullscreen = false;
        }
    }

    private void StartFullscreenHoverMonitor()
    {
        StopFullscreenHoverMonitor();
        _fsLastHoverUtc = DateTime.MinValue;
        _fsHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _fsHoverTimer.Tick += (_, _) =>
        {
            if (!_isFullscreen) return;
            if (!GetCursorPos(out var pt)) return;

            var source = PresentationSource.FromVisual(this);
            double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            double screenBottomPx = (Top + ActualHeight) * dpiY;
            double triggerZonePx = BottomDeck.Visibility == Visibility.Visible ? 150 * dpiY : 36 * dpiY;

            if (pt.Y >= screenBottomPx - triggerZonePx)
            {
                _fsLastHoverUtc = DateTime.UtcNow;
                if (BottomDeck.Visibility != Visibility.Visible)
                    BottomDeck.Visibility = Visibility.Visible;
            }
            else if (BottomDeck.Visibility == Visibility.Visible && (DateTime.UtcNow - _fsLastHoverUtc).TotalSeconds >= 2.2)
            {
                BottomDeck.Visibility = Visibility.Collapsed;
            }
        };
        _fsHoverTimer.Start();
    }

    private void StopFullscreenHoverMonitor()
    {
        if (_fsHoverTimer != null)
        {
            _fsHoverTimer.Stop();
            _fsHoverTimer = null;
        }
    }

    // --- Day / Night Theme ---
    private void BtnTheme_Click(object sender, RoutedEventArgs e) => ApplyTheme(!_isLightTheme, save: true);

    private void ApplyTheme(bool isLight, bool save = true)
    {
        _isLightTheme = isLight;
        var res = Application.Current.Resources;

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
            BtnTheme.Content = "🌙 تم شب";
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
            BtnTheme.Content = "☀️ تم روز";
        }

        if (save)
            SettingsService.Save(new AppSettings { IsLightTheme = isLight });
    }

    // --- In-App Update ---
    private void BtnUpdate_Click(object sender, RoutedEventArgs e)
    {
        var curVer = UpdateService.GetCurrentVersion();
        var win = new Window
        {
            Title = "به‌روزرسانی PARS IPTV",
            Width = 430,
            SizeToContent = SizeToContent.Height,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = FlowDirection.RightToLeft,
            Background = (Brush)FindResource("SurfaceCard"),
            ResizeMode = ResizeMode.NoResize
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = "بررسی به‌روزرسانی برنامه",
            Foreground = (Brush)FindResource("TextPrimary"),
            FontSize = 15,
            FontWeight = FontWeights.Bold
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"نسخه فعلی نصب‌شده: {M3uParser.ToPersianDigits($"{curVer.Major}.{curVer.Minor}.{curVer.Build}")}",
            Foreground = (Brush)FindResource("TextSecondary"),
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 10)
        });

        var statusTxt = new TextBlock
        {
            Text = "در حال اتصال به گیت‌هاب و بررسی آخرین نسخه...",
            Foreground = (Brush)FindResource("AccentSky"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        panel.Children.Add(statusTxt);

        var progressBar = new ProgressBar
        {
            Height = 10,
            Minimum = 0,
            Maximum = 100,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 12)
        };
        panel.Children.Add(progressBar);

        var btnInstall = new Button
        {
            Content = "⬇ دانلود و نصب خودکار نسخه جدید",
            Style = (Style)FindResource("PrimaryPlayButtonStyle"),
            Height = 40,
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed
        };
        panel.Children.Add(btnInstall);

        var btnOpenGitHub = new Button
        {
            Content = "🌐 باز کردن صفحه انتشار گیت‌هاب",
            Style = (Style)FindResource("ActionButtonStyle"),
            Height = 38,
            Margin = new Thickness(0, 0, 0, 8)
        };
        btnOpenGitHub.Click += (_, _) => UpdateService.LaunchUrl(UpdateService.ReleasesPageUrl);
        panel.Children.Add(btnOpenGitHub);

        var btnClose = new Button
        {
            Content = "بستن",
            Style = (Style)FindResource("ActionButtonStyle"),
            Height = 36
        };
        btnClose.Click += (_, _) => win.Close();
        panel.Children.Add(btnClose);

        win.Content = panel;
        win.Loaded += async (_, _) =>
        {
            var res = await UpdateService.CheckForUpdatesAsync();
            statusTxt.Text = res.Message;
            if (res.HasUpdate && !string.IsNullOrWhiteSpace(res.SetupDownloadUrl))
            {
                btnInstall.Visibility = Visibility.Visible;
                btnInstall.Click += async (_, _) =>
                {
                    btnInstall.IsEnabled = false;
                    progressBar.Visibility = Visibility.Visible;
                    statusTxt.Text = "در حال دانلود فایل نصاب نسخه جدید...";
                    try
                    {
                        var prog = new Progress<int>(p =>
                        {
                            progressBar.Value = p;
                            statusTxt.Text = $"در حال دانلود نسخه جدید: {M3uParser.ToPersianDigits(p.ToString())}٪";
                        });
                        var setupPath = await UpdateService.DownloadInstallerAsync(res.SetupDownloadUrl, prog);
                        statusTxt.Text = "دانلود کامل شد! در حال اجرای نصاب...";
                        Process.Start(new ProcessStartInfo(setupPath) { UseShellExecute = true });
                        Application.Current.Shutdown();
                    }
                    catch (Exception ex)
                    {
                        statusTxt.Text = $"خطا در دانلود: {ex.Message}";
                        btnInstall.IsEnabled = true;
                    }
                };
            }
        };

        win.ShowDialog();
    }

    // --- Reusable Disciplined Button Menu Dialog ---
    private void ShowButtonMenuDialog(string title, string subtitle, List<(string Label, bool Selected, Action OnClick)> options)
    {
        var win = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = FlowDirection.RightToLeft,
            Background = (Brush)FindResource("SurfaceCard"),
            ResizeMode = ResizeMode.NoResize
        };

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = title, Foreground = (Brush)FindResource("TextPrimary"), FontSize = 15, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = subtitle, Foreground = (Brush)FindResource("TextSecondary"), FontSize = 11, Margin = new Thickness(0, 4, 0, 12), TextWrapping = TextWrapping.Wrap });

        foreach (var opt in options)
        {
            var btn = new Button
            {
                Content = opt.Label,
                Style = (Style)FindResource(opt.Selected ? "PrimaryPlayButtonStyle" : "ActionButtonStyle"),
                Margin = new Thickness(0, 0, 0, 8),
                Height = 40
            };
            btn.Click += (_, _) =>
            {
                opt.OnClick();
                win.Close();
            };
            panel.Children.Add(btn);
        }

        win.Content = panel;
        win.ShowDialog();
    }
}
