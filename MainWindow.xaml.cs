using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ParsIptvWin.Models;
using ParsIptvWin.Services;

namespace ParsIptvWin;

public partial class MainWindow : Window
{
    private List<Channel> _allChannels = new();
    private List<Channel> _filteredChannels = new();
    private Channel? _currentChannel;
    private string _selectedGroup = "همه شبکه‌ها";

    private List<HlsQualityOption> _currentVariants = new();
    private ChannelEpg? _currentEpg;
    private readonly HlsStreamRecorder _recorder = new();

    private int _boostLevel = 0;
    private bool _isLightTheme = false;
    private int _aspectIndex = 0;
    private bool _isFullscreen = false;
    private WindowState _prevWindowState = WindowState.Normal;
    private WindowStyle _prevWindowStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _prevResizeMode = ResizeMode.CanResize;
    private DispatcherTimer? _fsHoverTimer;
    private DateTime _fsLastHoverUtc = DateTime.MinValue;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    private static readonly (string Label, string ShortLabel, int Volume, string AfFilter)[] BoostPresets =
    {
        ("خاموش — صدای عادی (۱۰۰٪)", "تقویت صدا: خاموش", 100, ""),
        ("تقویت ملایم (+۳۵٪ + شفافیت گفتار)", "تقویت صدا: +۳۵٪", 135, "lavfi=[equalizer=f=60:t=h:w=80:g=-3,equalizer=f=1000:t=q:w=1.5:g=3,equalizer=f=3000:t=q:w=1.5:g=3,alimiter=limit=0.95]"),
        ("تقویت قوی (+۷۰٪ + لیمیتر ضدخش‌خش)", "تقویت صدا: +۷۰٪", 170, "lavfi=[equalizer=f=60:t=h:w=80:g=-4,equalizer=f=1000:t=q:w=1.5:g=5,equalizer=f=3000:t=q:w=1.5:g=5,volume=4dB,alimiter=limit=0.95]"),
        ("حداکثر توان (+۱۰۰٪ برای اسپیکر ضعیف)", "تقویت صدا: +۱۰۰٪", 200, "lavfi=[equalizer=f=60:t=h:w=80:g=-5,equalizer=f=1000:t=q:w=1.5:g=6,equalizer=f=3000:t=q:w=1.5:g=6,volume=8dB,alimiter=limit=0.95]")
    };

    private static readonly (string Label, string? MpvRatio)[] AspectModes =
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
        var savedSettings = SettingsService.Load();
        ApplyTheme(savedSettings.IsLightTheme, save: false);

        MpvPlayer.EngineInitFailed += msg => Dispatcher.Invoke(() =>
            MessageBox.Show(msg, "PARS IPTV", MessageBoxButton.OK, MessageBoxImage.Error));

        MpvPlayer.PlaybackStarted += () => Dispatcher.Invoke(() =>
        {
            BtnPlayPause.Content = "⏸ توقف";
            if (_currentChannel != null)
                TxtNowMeta.Text = $"{_currentChannel.Group} • در حال پخش (MPV)";
        });

        MpvPlayer.PausedChanged += paused => Dispatcher.Invoke(() =>
        {
            BtnPlayPause.Content = paused ? "▶ پخش" : "⏸ توقف";
            if (_currentChannel != null)
                TxtNowMeta.Text = paused ? $"{_currentChannel.Group} • متوقف‌شده" : $"{_currentChannel.Group} • در حال پخش (MPV)";
        });

        MpvPlayer.PlaybackError += err => Dispatcher.Invoke(() =>
        {
            TxtNowMeta.Text = err;
        });

        _allChannels = M3uParser.LoadChannels();
        BuildCategoryButtons();
        ApplyFilter();
        _ = LoadLogosAsync();
        _ = PrefetchEpgAsync();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        StopFullscreenHoverMonitor();
        if (_recorder.IsRecording) _recorder.Stop();
        MpvPlayer.ShutdownMpv();
    }

    private void BuildCategoryButtons()
    {
        CategoryButtonsPanel.Children.Clear();
        var groups = new List<string> { "همه شبکه‌ها" };
        foreach (var g in _allChannels.Select(c => c.Group).Distinct())
        {
            if (!string.IsNullOrWhiteSpace(g) && !groups.Contains(g))
                groups.Add(g);
        }

        foreach (var grp in groups)
        {
            var btn = new Button
            {
                Content = grp,
                Tag = grp,
                Style = (Style)FindResource("CategoryChipStyle")
            };
            btn.Click += (_, _) =>
            {
                _selectedGroup = grp;
                UpdateCategoryButtonStyles();
                ApplyFilter();
            };
            CategoryButtonsPanel.Children.Add(btn);
        }
        UpdateCategoryButtonStyles();
    }

    private void UpdateCategoryButtonStyles()
    {
        foreach (var child in CategoryButtonsPanel.Children)
        {
            if (child is Button b && b.Tag is string grp)
            {
                var active = grp == _selectedGroup;
                b.Background = (Brush)FindResource(active ? "AccentSky" : "SurfaceElevated");
                b.Foreground = active ? new SolidColorBrush(Color.FromRgb(7, 16, 30)) : (Brush)FindResource("TextPrimary");
                b.BorderBrush = (Brush)FindResource(active ? "AccentSky" : "BorderSubtle");
            }
        }
    }

    private void ApplyFilter()
    {
        var q = TxtSearch.Text.Trim();
        _filteredChannels = _allChannels.Where(c =>
        {
            var okGroup = _selectedGroup == "همه شبکه‌ها" || c.Group == _selectedGroup;
            var okQuery = string.IsNullOrEmpty(q)
                || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || c.Group.Contains(q, StringComparison.OrdinalIgnoreCase)
                || c.Number.ToString() == q
                || c.NumberPersian == q;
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
                    await Dispatcher.InvokeAsync(() => ch.LogoImage = bmp);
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
                foreach (var ch in _allChannels.Where(c => c.TvgId.Equals(id, StringComparison.OrdinalIgnoreCase)))
                    ch.EpgNow = $"اکنون: {now.Title}";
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

    private void BtnClearSearch_Click(object sender, RoutedEventArgs e) => TxtSearch.Clear();

    private void ChannelListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChannelListBox.SelectedItem is Channel ch)
            PlayChannel(ch);
    }

    private void PlayChannel(Channel channel, string? overrideStreamUrl = null, string? qualityShortLabel = null, string? audioSlaveUrl = null)
    {
        if (!MpvPlayer.IsInitialized) return;
        if (_recorder.IsRecording && overrideStreamUrl == null) _recorder.Stop();

        _currentChannel = channel;
        TxtNowChannel.Text = $"{channel.NumberPersian}. {channel.Name}";
        TxtNowMeta.Text = $"{channel.Group} • در حال اتصال...";
        BtnQuality.Content = qualityShortLabel != null ? $"🎞 کیفیت: {qualityShortLabel}" : "🎞 کیفیت: خودکار";

        var urlToPlay = overrideStreamUrl ?? channel.StreamUrl;
        MpvPlayer.PlayUrl(urlToPlay, audioSlaveUrl);
        ApplyBoostPreset(_boostLevel);

        if (overrideStreamUrl == null)
        {
            _ = LoadVariantsForCurrentChannelAsync(channel);
            _ = LoadEpgForCurrentChannelAsync(channel);
        }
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
    private void BtnPlayPause_Click(object sender, RoutedEventArgs e) => MpvPlayer.TogglePause();
    private void BtnSeekBack_Click(object sender, RoutedEventArgs e) => MpvPlayer.SeekRelative(-10);
    private void BtnSeekForward_Click(object sender, RoutedEventArgs e) => MpvPlayer.SeekRelative(10);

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

    // --- Studio Audio Boost + Audio Track Picker ---
    private void ApplyBoostPreset(int level)
    {
        _boostLevel = Math.Clamp(level, 0, BoostPresets.Length - 1);
        var p = BoostPresets[_boostLevel];
        BtnBoost.Content = $"🔊 {p.ShortLabel}";
        BtnBoost.Foreground = (Brush)FindResource(_boostLevel == 0 ? "TextPrimary" : "BoostGreen");
        MpvPlayer.SetAudioBoost(p.Volume, p.AfFilter);
    }

    private void BtnBoost_Click(object sender, RoutedEventArgs e)
    {
        var items = BoostPresets.Select((p, idx) => (p.Label, idx == _boostLevel, (Action)(() => ApplyBoostPreset(idx)))).ToList();
        var tracks = MpvPlayer.GetAudioTracks();
        foreach (var tr in tracks)
        {
            var tid = tr.Id;
            var label = $"🎵 ترک صدا {M3uParser.ToPersianDigits(tid.ToString())}: {tr.Title}";
            items.Add((label, tr.Selected, () => MpvPlayer.SetAudioTrack(tid)));
        }
        ShowButtonMenuDialog("تقویت واقعی صدا و ترک صوتی", "اکولایزر + لیمیتر ضدخش‌خش FFmpeg و انتخاب ترک صوتی شبکه", items);
    }

    // --- Manual Quality Selection ---
    private void BtnQuality_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;
        var items = new List<(string Label, bool Selected, Action OnClick)>
        {
            ("خودکار (بهترین کیفیت متناسب با اینترنت)", BtnQuality.Content?.ToString()?.Contains("خودکار") == true, () => PlayChannel(_currentChannel))
        };

        foreach (var opt in _currentVariants)
        {
            var captured = opt;
            items.Add((captured.Label, BtnQuality.Content?.ToString()?.Contains(captured.ShortLabel) == true, () =>
                PlayChannel(_currentChannel, captured.Url, captured.ShortLabel, captured.AudioUrl)));
        }

        if (items.Count == 1)
        {
            MessageBox.Show("این شبکه تنها یک کیفیت ثابت پخش دارد و به صورت خودکار با بالاترین کیفیت در حال پخش است.", "انتخاب کیفیت", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ShowButtonMenuDialog("انتخاب دستی کیفیت پخش", "کیفیت دلخواه را برای این شبکه انتخاب کنید", items);
    }

    // --- Screenshot ---
    private void BtnScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (!MpvPlayer.IsInitialized || _currentChannel == null) return;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PARS-IPTV");
        Directory.CreateDirectory(dir);
        var safe = Regex.Replace(_currentChannel.Name, @"[^\p{L}\p{N}_-]+", "_").Trim('_');
        if (safe.Length > 28) safe = safe[..28];
        if (string.IsNullOrEmpty(safe)) safe = "Channel";
        var file = Path.Combine(dir, $"PARS_IPTV_{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.png");

        var ok = MpvPlayer.TakeScreenshot(file);
        if (ok)
            MessageBox.Show($"اسکرین‌شات با موفقیت ذخیره شد:\n{file}", "اسکرین‌شات", MessageBoxButton.OK, MessageBoxImage.Information);
        else
            MessageBox.Show("ابتدا پخش تصویر شبکه شروع شود، سپس اسکرین‌شات بگیرید.", "اسکرین‌شات", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // --- Video Recording ---
    private void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;
        if (_recorder.IsRecording)
        {
            _recorder.Stop();
            return;
        }

        RecBadge.Visibility = Visibility.Visible;
        BtnRecord.Content = "⏹ توقف ضبط";
        BtnRecord.Foreground = (Brush)FindResource("LiveRed");

        _recorder.Start(
            _currentChannel.StreamUrl,
            _currentChannel.Name,
            onProgress: (elapsed, bytes) => Dispatcher.Invoke(() =>
            {
                var mm = (int)elapsed.TotalMinutes;
                var ss = elapsed.Seconds;
                var mb = bytes / (1024.0 * 1024.0);
                TxtRecStatus.Text = $"● ضبط {M3uParser.ToPersianDigits($"{mm:00}:{ss:00}")} ({mb:0.1} MB)";
            }),
            onFinished: (ok, path, bytes, err) => Dispatcher.Invoke(() =>
            {
                RecBadge.Visibility = Visibility.Collapsed;
                BtnRecord.Content = "⏺ ضبط ویدیو";
                BtnRecord.Foreground = (Brush)FindResource("TextPrimary");

                if (ok)
                    MessageBox.Show($"ویدیو با موفقیت ذخیره شد:\n{path}\nحجم: {bytes / (1024.0 * 1024.0):0.2} مگابایت", "ضبط ویدیو", MessageBoxButton.OK, MessageBoxImage.Information);
                else
                    MessageBox.Show($"ضبط انجام نشد: {err ?? "خطای نامشخص"}", "ضبط ویدیو", MessageBoxButton.OK, MessageBoxImage.Warning);
            })
        );
    }

    // --- Codec / Stream Info ---
    private void BtnCodecInfo_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;
        var summary = MpvPlayer.GetCodecInfoSummary(
            _currentChannel.Name,
            BoostPresets[_boostLevel].ShortLabel,
            BtnQuality.Content?.ToString() ?? "خودکار"
        );
        MessageBox.Show(summary, "اطلاعات کدک و استریم شبکه", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // --- EPG Schedule Dialog ---
    private void BtnEpg_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;
        var win = new Window
        {
            Title = $"جدول پخش (EPG) — {_currentChannel.Name}",
            Width = 520,
            Height = 520,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = FlowDirection.RightToLeft,
            Background = (Brush)FindResource("SurfaceCard"),
            ResizeMode = ResizeMode.NoResize
        };

        var root = new DockPanel { Margin = new Thickness(16) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new TextBlock { Text = _currentChannel.Name, Foreground = (Brush)FindResource("TextPrimary"), FontSize = 16, FontWeight = FontWeights.Bold });
        header.Children.Add(new TextBlock { Text = _currentEpg?.SourceLabel ?? "منبع EPG", Foreground = (Brush)FindResource("AccentSky"), FontSize = 11, Margin = new Thickness(0, 2, 0, 0) });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var bottomPanel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var urlBox = new TextBox
        {
            Text = EpgService.GetCustomXmltvUrl() ?? "",
            Background = (Brush)FindResource("BgDark"),
            Foreground = (Brush)FindResource("TextPrimary"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var saveBtn = new Button
        {
            Content = "ذخیره لینک دلخواه XMLTV و بروزرسانی",
            Style = (Style)FindResource("PrimaryPlayButtonStyle")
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
            list.Items.Add("جدول پخش زنده برای این شبکه اکنون در دسترس نیست.");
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

    // --- Aspect & True Fullscreen ---
    private void BtnAspect_Click(object sender, RoutedEventArgs e)
    {
        _aspectIndex = (_aspectIndex + 1) % AspectModes.Length;
        var mode = AspectModes[_aspectIndex];
        BtnAspect.Content = mode.Label;
        MpvPlayer.SetAspectRatio(mode.MpvRatio);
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
            Width = 390,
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
