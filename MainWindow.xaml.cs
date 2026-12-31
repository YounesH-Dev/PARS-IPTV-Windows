using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ParsIptvWin.Models;
using ParsIptvWin.Services;

namespace ParsIptvWin;

public partial class MainWindow : Window
{
    private AuthSession _session;
    private List<Channel> _allChannels = new();
    private List<Channel> _tvChannels = new();
    private List<Channel> _radioChannels = new();
    private List<Channel> _iribChannels = new();
    private List<Channel> _iribRadioChannels = new();
    private List<Channel> _filteredChannels = new();
    private Channel? _currentChannel;

    private string _activeSection = "tv";
    private string _selectedGroup = "همه";

    private List<HlsQualityOption> _currentVariants = new();
    private ChannelEpg? _currentEpg;
    private readonly HlsStreamRecorder _recorder = new();
    private readonly CancellationTokenSource _windowCts = new();

    private int _boostLevel = 0;
    private bool _isLightTheme = false;
    private int _aspectIndex = 0;
    private bool _isFullscreen = false;
    private bool _updatingVolumeSlider = false;
    private WindowState _prevWindowState = WindowState.Normal;
    private WindowStyle _prevWindowStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _prevResizeMode = ResizeMode.CanResize;
    private DispatcherTimer? _fsHoverTimer;
    private DateTime _fsLastHoverUtc = DateTime.MinValue;
    private Window? _centerRotateOverlay;

    // Radio Beat Visualizer state
    private const int BeatBarCount = 28;
    private readonly List<Border> _beatBars = new();
    private readonly double[] _beatHeights = new double[BeatBarCount];
    private readonly double[] _beatTargets = new double[BeatBarCount];
    private readonly Random _beatRng = new();
    private DispatcherTimer? _beatTimer;
    private double _beatPhase = 0.0;
    private bool _isRadioPlaying = false;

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

    private readonly string? _initialDeepLink;
    private bool _isStopped;
    private bool _suppressSelectionChanged;
    private DispatcherTimer? _osdTimer;
    private bool _isOsdVisible;
    private int _osdDurationSeconds = 5; // 5, 10, -1 (pinned/always), 0 (manual only)
    private List<string> _activeFallbackUrls = new();
    private int _activeFallbackIndex = 0;
    private long _playRequestSeq = 0;

    public MainWindow() : this(new AuthSession("guest", "کاربر", false), null) { }

    public MainWindow(AuthSession session, string? initialDeepLink = null)
    {
        _session = session;
        _initialDeepLink = initialDeepLink;
        InitializeComponent();
        LocationChanged += (_, _) => UpdateCenterRotateOverlay();
        SizeChanged += (_, _) => UpdateCenterRotateOverlay();
        StateChanged += (_, _) => UpdateCenterRotateOverlay();
        ProxyManager.Apply(ProxyManager.Current);
        UpdateProxyButtonUi();
        Closed += (_, _) => { try { _centerRotateOverlay?.Close(); } catch { } ProxyManager.Shutdown(); };
        PreviewMouseWheel += MainWindow_PreviewMouseWheel;
        MpvPlayer.MouseWheelScrolled += delta => Dispatcher.BeginInvoke(new Action(() => AdjustVolumeByWheel(delta)));
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource hs)
                hs.AddHook(MainWindowHwndHook);
        };
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var savedSettings = SettingsService.Load();
        ApplyTheme(savedSettings.IsLightTheme, save: false);
        ApplySessionPermissions();

        MpvPlayer.EngineInitFailed += msg => Dispatcher.Invoke(() =>
            MessageBox.Show(msg, "PARS IPTV", MessageBoxButton.OK, MessageBoxImage.Error));

        MpvPlayer.PlaybackStarted += () => Dispatcher.Invoke(() =>
        {
            BtnPlayPause.Content = "⏸ توقف";
            if (_currentChannel?.IsRadio == true)
            {
                _isRadioPlaying = true;
                TxtRadioLivePill.Text = "📻 پخش زنده رادیو";
            }
            if (_currentChannel != null)
            {
                TxtNowMeta.Text = $"{_currentChannel.MediaKindLabel} • {_currentChannel.Group} • در حال پخش (MPV)";
                var startedChannel = _currentChannel;
                UpdateReceiverQualityBadge(startedChannel);
                _ = Task.Delay(650).ContinueWith(_ =>
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_currentChannel == startedChannel)
                            UpdateReceiverQualityBadge(startedChannel);
                    })));
            }
        });

        MpvPlayer.PausedChanged += paused => Dispatcher.Invoke(() =>
        {
            BtnPlayPause.Content = paused ? "▶ پخش" : "⏸ توقف";
            if (_currentChannel?.IsRadio == true)
            {
                _isRadioPlaying = !paused;
                TxtRadioLivePill.Text = paused ? "⏸ پخش متوقف شد" : "📻 پخش زنده رادیو";
            }
            if (_currentChannel != null)
                TxtNowMeta.Text = paused
                    ? $"{_currentChannel.MediaKindLabel} • {_currentChannel.Group} • متوقف‌شده"
                    : $"{_currentChannel.MediaKindLabel} • {_currentChannel.Group} • در حال پخش (MPV)";
        });

        MpvPlayer.PlaybackError += err => Dispatcher.Invoke(() =>
        {
            if (_currentChannel != null && _activeFallbackIndex + 1 < _activeFallbackUrls.Count)
            {
                _activeFallbackIndex++;
                var nextUrl = _activeFallbackUrls[_activeFallbackIndex];
                TxtNowMeta.Text = $"{_currentChannel.MediaKindLabel} • {_currentChannel.Group} • تلاش با سرور جایگزین ({M3uParser.ToPersianDigits((_activeFallbackIndex + 1).ToString())})...";
                MpvPlayer.PlayUrl(nextUrl, null, audioOnly: _currentChannel.IsRadio);
                MpvPlayer.SetAudioFilter(BoostPresets[_boostLevel].AfFilter);
                MpvPlayer.SetVolume(MpvPlayer.CurrentVolume);
                return;
            }
            TxtNowMeta.Text = err;
        });

        _allChannels = M3uParser.LoadChannels();
        _tvChannels = _allChannels.Where(c => !c.IsRadio && !c.IsIrib).ToList();
        _radioChannels = _allChannels.Where(c => c.IsRadio && !c.IsIrib).ToList();
        _iribChannels = _allChannels.Where(c => c.IsIrib && !c.IsRadio).ToList();
        _iribRadioChannels = _allChannels.Where(c => c.IsIrib && c.IsRadio).ToList();

        var tvCountFa = M3uParser.ToPersianDigits(_tvChannels.Count.ToString());
        var radioCountFa = M3uParser.ToPersianDigits(_radioChannels.Count.ToString());
        var iribCountFa = M3uParser.ToPersianDigits(_iribChannels.Count.ToString());
        var iribRadioCountFa = M3uParser.ToPersianDigits(_iribRadioChannels.Count.ToString());
        var tvCatCountFa = M3uParser.ToPersianDigits(_tvChannels.Select(c => c.Group).Distinct().Count().ToString());
        var radioCatCountFa = M3uParser.ToPersianDigits(_radioChannels.Select(c => c.Group).Distinct().Count().ToString());
        var iribCatCountFa = M3uParser.ToPersianDigits(_iribChannels.Select(c => c.Group).Distinct().Count().ToString());
        var iribRadioCatCountFa = M3uParser.ToPersianDigits(_iribRadioChannels.Select(c => c.Group).Distinct().Count().ToString());

        TxtModeTvLabel.Text = $"تلویزیون ({tvCountFa})";
        TxtModeRadioLabel.Text = $"رادیو ({radioCountFa})";
        TxtModeIribLabel.Text = $"تلویزیون IRIB ({iribCountFa})";
        TxtModeIribRadioLabel.Text = $"رادیو IRIB ({iribRadioCountFa})";
        TxtWelcomeTvSub.Text = $"{tvCountFa} شبکه در {tvCatCountFa} دسته موضوعی";
        TxtWelcomeRadioSub.Text = $"{radioCountFa} ایستگاه در {radioCatCountFa} دسته موضوعی";
        TxtWelcomeIribSub.Text = $"{iribCountFa} شبکه در {iribCatCountFa} دسته موضوعی";
        TxtWelcomeIribRadioSub.Text = $"{iribRadioCountFa} ایستگاه در {iribRadioCatCountFa} دسته موضوعی";

        InitRadioBeatVisualizer();
        SelectMediaMode("tv");
        var ct = _windowCts.Token;
        _ = Task.Run(() => LoadLogosAsync(ct), ct);
        _ = Task.Run(() => PrefetchEpgAsync(ct), ct);

        if (!string.IsNullOrWhiteSpace(_initialDeepLink))
            OpenDeepLink(_initialDeepLink);
    }

    private void ApplySessionPermissions()
    {
        TxtUserBadge.Text = _session.IsAdmin ? "👑 مدیر" : $"👤 {_session.DisplayName}";
        TxtWelcomeGreeting.Text = _session.IsAdmin
            ? "خوش آمدید، مدیر سیستم"
            : $"خوش آمدید، {_session.DisplayName}";

        // Update dialog is available to all users (source URL hidden from non-admins);
        // User management is strictly visible ONLY to Admin
        BtnUpdate.Visibility = Visibility.Visible;
        BtnAdminUsers.Visibility = _session.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        try { _windowCts.Cancel(); } catch { }
        StopFullscreenHoverMonitor();
        StopOsdTimer();
        StopRadioBeatVisualizer();
        if (_recorder.IsRecording) _recorder.Stop();
        MpvPlayer.ShutdownMpv();
    }

    // --- Separate TV | Radio | IRIB TV | IRIB Radio Mode Switching ---
    private List<Channel> GetSectionPool(string section) => section switch
    {
        "radio" => _radioChannels,
        "irib" => _iribChannels,
        "irib_radio" => _iribRadioChannels,
        _ => _tvChannels
    };

    private static string GetAllLabel(string section) => section switch
    {
        "radio" => "همه رادیوها",
        "irib" => "همه شبکه‌های IRIB",
        "irib_radio" => "همه رادیوهای IRIB",
        _ => "همه شبکه‌ها"
    };

    private void BtnModeTv_Click(object sender, RoutedEventArgs e) => SelectMediaMode("tv");
    private void BtnModeRadio_Click(object sender, RoutedEventArgs e) => SelectMediaMode("radio");
    private void BtnModeIrib_Click(object sender, RoutedEventArgs e) => SelectMediaMode("irib");
    private void BtnModeIribRadio_Click(object sender, RoutedEventArgs e) => SelectMediaMode("irib_radio");

    private void BtnWelcomeTv_Click(object sender, RoutedEventArgs e)
    {
        SelectMediaMode("tv");
        if (_filteredChannels.Count > 0) ChannelListBox.ScrollIntoView(_filteredChannels[0]);
    }

    private void BtnWelcomeRadio_Click(object sender, RoutedEventArgs e)
    {
        SelectMediaMode("radio");
        if (_filteredChannels.Count > 0) ChannelListBox.ScrollIntoView(_filteredChannels[0]);
    }

    private void BtnWelcomeIrib_Click(object sender, RoutedEventArgs e)
    {
        SelectMediaMode("irib");
        if (_filteredChannels.Count > 0) ChannelListBox.ScrollIntoView(_filteredChannels[0]);
    }

    private void BtnWelcomeIribRadio_Click(object sender, RoutedEventArgs e)
    {
        SelectMediaMode("irib_radio");
        if (_filteredChannels.Count > 0) ChannelListBox.ScrollIntoView(_filteredChannels[0]);
    }

    private void SelectMediaMode(string section)
    {
        _activeSection = section;
        _selectedGroup = GetAllLabel(section);
        TxtSearchPlaceholder.Text = section switch
        {
            "radio" => "جستجوی ایستگاه رادیویی...",
            "irib" => "جستجوی شبکه IRIB...",
            "irib_radio" => "جستجوی رادیو IRIB...",
            _ => "جستجوی شبکه تلویزیونی..."
        };

        UpdateModeSwitcherStyles();
        BuildCategoryButtons();
        ApplyFilter();
    }

    private void UpdateModeSwitcherStyles()
    {
        void StyleModeBtn(Button btn, bool active)
        {
            btn.Background = (Brush)FindResource(active ? "AccentSky" : "SurfaceElevated");
            btn.Foreground = active
                ? new SolidColorBrush(Color.FromRgb(7, 16, 30))
                : (Brush)FindResource("TextPrimary");
            btn.BorderBrush = (Brush)FindResource(active ? "AccentSky" : "BorderSubtle");
        }

        StyleModeBtn(BtnModeTv, _activeSection == "tv");
        StyleModeBtn(BtnModeRadio, _activeSection == "radio");
        StyleModeBtn(BtnModeIrib, _activeSection == "irib");
        StyleModeBtn(BtnModeIribRadio, _activeSection == "irib_radio");
    }

    private void BuildCategoryButtons()
    {
        CategoryButtonsPanel.Children.Clear();
        var activePool = GetSectionPool(_activeSection);
        var allLabel = GetAllLabel(_activeSection);
        var groups = new List<string> { allLabel };

        foreach (var g in activePool.Select(c => c.Group).Distinct())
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
        var activePool = GetSectionPool(_activeSection);
        var allLabel = GetAllLabel(_activeSection);
        var q = TxtSearch.Text.Trim();

        _filteredChannels = activePool.Where(c =>
        {
            var okGroup = _selectedGroup == allLabel || c.Group == _selectedGroup;
            var okQuery = string.IsNullOrEmpty(q)
                || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || c.Group.Contains(q, StringComparison.OrdinalIgnoreCase)
                || c.Number.ToString() == q
                || c.NumberPersian == q;
            return okGroup && okQuery;
        }).ToList();

        ChannelListBox.ItemsSource = _filteredChannels;
        var unit = (_activeSection == "radio" || _activeSection == "irib_radio") ? "رادیو" : "شبکه";
        TxtChannelCount.Text = $"{M3uParser.ToPersianDigits(_filteredChannels.Count.ToString())} {unit}";
    }

    private async Task LoadLogosAsync(CancellationToken ct)
    {
        try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { return; }

        // Load active section first so visible items get logos fastest without freezing UI
        var ordered = _allChannels.ToList();
        using var gate = new SemaphoreSlim(4);
        var tasks = ordered.Select(async ch =>
        {
            if (ct.IsCancellationRequested) return;
            try { await gate.WaitAsync(ct).ConfigureAwait(false); } catch { return; }
            try
            {
                var bmp = await LogoLoaderService.LoadOrGenerateLogoAsync(ch.LogoUrl, ch.Name, ch.Group, ch.IsRadio, ct).ConfigureAwait(false);
                if (bmp != null && !ct.IsCancellationRequested)
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        ch.LogoImage = bmp;
                        if (_currentChannel == ch)
                        {
                            if (ch.IsRadio)
                                ImgRadioStageLogo.Source = bmp;
                            if (_isOsdVisible)
                                ImgOsdLogo.Source = bmp;
                        }
                    }));
                }
            }
            catch { }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task PrefetchEpgAsync(CancellationToken ct)
    {
        try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { return; }
        foreach (var id in EpgService.SupportedIds)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var epg = await EpgService.GetEpgAsync(id).ConfigureAwait(false);
                var now = epg?.CurrentProgram();
                if (now == null) continue;

                var capturedId = id;
                var title = now.Title;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    foreach (var ch in _tvChannels.Where(c => c.TvgId.Equals(capturedId, StringComparison.OrdinalIgnoreCase)))
                        ch.EpgNow = $"اکنون: {title}";
                }));
            }
            catch { }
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
        if (_suppressSelectionChanged) return;
        if (ChannelListBox.SelectedItem is Channel ch)
            PlayChannel(ch);
    }

    private void SetPlayerStageVisual(Channel channel)
    {
        WelcomeOverlay.Visibility = Visibility.Collapsed;
        SidePlayerDock.Visibility = _isFullscreen ? Visibility.Collapsed : Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateCenterRotateOverlay));
        _isStopped = false;
        if (channel.IsRadio)
        {
            // Keep MPV host 1x1 so audio streams smoothly while Radio visual stage is cleanly visible
            MpvHostBox.Width = 1;
            MpvHostBox.Height = 1;
            MpvHostBox.HorizontalAlignment = HorizontalAlignment.Left;
            MpvHostBox.VerticalAlignment = VerticalAlignment.Top;

            TxtRadioStageName.Text = channel.Name;
            TxtRadioStageGroup.Text = channel.Group;
            ImgRadioStageLogo.Source = channel.LogoImage
                ?? LogoLoaderService.CreateBrandedFallbackLogo(channel.Name, channel.Group, true);
            TxtRadioLivePill.Text = "📻 پخش زنده رادیو";
            RadioNowPlayingOverlay.Visibility = Visibility.Visible;
            StartRadioBeatVisualizer();
        }
        else
        {
            StopRadioBeatVisualizer();
            RadioNowPlayingOverlay.Visibility = Visibility.Collapsed;
            MpvHostBox.Width = double.NaN;
            MpvHostBox.Height = double.NaN;
            MpvHostBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            MpvHostBox.VerticalAlignment = VerticalAlignment.Stretch;
        }
    }

    private void PlayChannel(Channel channel, string? overrideStreamUrl = null, string? qualityShortLabel = null, string? audioSlaveUrl = null)
    {
        if (!MpvPlayer.IsInitialized) return;
        if (_recorder.IsRecording && overrideStreamUrl == null) _recorder.Stop();

        _currentChannel = channel;
        SetPlayerStageVisual(channel);

        TxtNowChannel.Text = $"{channel.NumberPersian}. {channel.Name}";
        TxtNowMeta.Text = $"{channel.MediaKindLabel} • {channel.Group} • در حال اتصال...";
        BtnQuality.Content = qualityShortLabel != null ? $"🎞 کیفیت: {qualityShortLabel}" : "🎞 کیفیت: خودکار";

        _activeFallbackUrls.Clear();
        _activeFallbackIndex = 0;
        var seq = ++_playRequestSeq;

        if (overrideStreamUrl == null && channel.IsRadio && channel.IsIrib && !string.IsNullOrWhiteSpace(channel.IransedaCh))
        {
            if (_osdDurationSeconds != 0)
                ShowReceiverInfoBar(channel);
            _ = ResolveAndPlayIransedaRadioAsync(channel, seq);
            return;
        }

        var urlToPlay = overrideStreamUrl ?? channel.StreamUrl;
        var audioToPlay = audioSlaveUrl;
        if (overrideStreamUrl == null &&
            urlToPlay.Contains("simaytv.akamaized.net/", StringComparison.OrdinalIgnoreCase) &&
            urlToPlay.EndsWith("/simayhls/index.m3u8", StringComparison.OrdinalIgnoreCase))
        {
            // Fast direct-variant bypass: skips FFmpeg's slow sequential scan of all 9 Akamai HLS v6 sub-playlists
            var baseDir = urlToPlay[..(urlToPlay.LastIndexOf('/') + 1)];
            urlToPlay = baseDir + "42/media.m3u8";
            audioToPlay = baseDir + "37/media.m3u8";
        }
        MpvPlayer.PlayUrl(urlToPlay, audioToPlay, audioOnly: channel.IsRadio);
        // Preserve user's chosen volume across channel switches (only re-apply active EQ filter)
        MpvPlayer.SetAudioFilter(BoostPresets[_boostLevel].AfFilter);
        MpvPlayer.SetVolume(MpvPlayer.CurrentVolume);
        SyncVolumeUi(MpvPlayer.CurrentVolume);

        if (overrideStreamUrl == null)
        {
            if (_osdDurationSeconds != 0)
                ShowReceiverInfoBar(channel);
            _ = LoadVariantsForCurrentChannelAsync(channel);
            _ = LoadEpgForCurrentChannelAsync(channel);
        }
    }


    private async Task ResolveAndPlayIransedaRadioAsync(Channel channel, long seq)
    {
        List<string> candidates;
        try
        {
            candidates = await Task.Run(() => IransedaResolverService.ResolveStreamCandidatesAsync(channel, _windowCts.Token)).ConfigureAwait(false);
        }
        catch
        {
            candidates = new List<string>();
        }
        if (candidates.Count == 0) candidates.Add(channel.StreamUrl);

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (seq != _playRequestSeq || _currentChannel != channel) return;
            _activeFallbackUrls = candidates;
            _activeFallbackIndex = 0;
            MpvPlayer.PlayUrl(candidates[0], null, audioOnly: true);
            MpvPlayer.SetAudioFilter(BoostPresets[_boostLevel].AfFilter);
            MpvPlayer.SetVolume(MpvPlayer.CurrentVolume);
            SyncVolumeUi(MpvPlayer.CurrentVolume);
        }));
    }

    private async Task LoadVariantsForCurrentChannelAsync(Channel channel)
    {
        if (channel.IsRadio)
        {
            _currentVariants = new List<HlsQualityOption>();
            return;
        }
        try { await Task.Delay(1500, _windowCts.Token).ConfigureAwait(false); } catch { return; }
        if (_currentChannel != channel) return;
        var variants = await HlsVariantService.FetchVariantsAsync(channel.StreamUrl).ConfigureAwait(false);
        if (_currentChannel == channel)
            _currentVariants = variants;
    }

    private async Task LoadEpgForCurrentChannelAsync(Channel channel, bool forceRefresh = false)
    {
        _currentEpg = null;
        var supported = !channel.IsRadio && EpgService.IsSupported(channel.TvgId);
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
        if (_isOsdVisible && now != null)
        {
            TxtOsdEpgNow.Text = $"اکنون ({now.TimeRange}): {now.Title}";
            TxtOsdEpgNow.Visibility = Visibility.Visible;
        }
    }


    // --- Satellite Receiver-Style Channel Info Banner (OSD) ---
    private void ShowReceiverInfoBar(Channel channel)
    {
        _isOsdVisible = true;
        TxtOsdNumber.Text = channel.NumberPersian;
        TxtOsdName.Text = channel.Name;
        TxtOsdCategory.Text = $"دسته‌بندی: {channel.Group}";
        TxtOsdSection.Text = channel.MediaKindLabel;
        TxtOsdLive.Text = channel.IsRadio ? "📻 رادیو زنده" : "● پخش زنده";
        TxtOsdTime.Text = M3uParser.ToPersianDigits(DateTime.Now.ToString("HH:mm"));
        ImgOsdLogo.Source = channel.LogoImage
            ?? LogoLoaderService.CreateBrandedFallbackLogo(channel.Name, channel.Group, channel.IsRadio);

        if (!string.IsNullOrWhiteSpace(channel.EpgNow))
        {
            TxtOsdEpgNow.Text = channel.EpgNow;
            TxtOsdEpgNow.Visibility = Visibility.Visible;
        }
        else
        {
            TxtOsdEpgNow.Text = "";
            TxtOsdEpgNow.Visibility = Visibility.Collapsed;
        }

        if (channel.IsRadio)
        {
            TxtOsdQuality.Text = "RADIO";
            OsdQualityBadge.Background = new SolidColorBrush(Color.FromRgb(124, 58, 237));
            TxtOsdCodec.Text = "AUDIO LIVE";
            OsdCodecBadge.Visibility = Visibility.Visible;
        }
        else
        {
            TxtOsdQuality.Text = "در حال تشخیص...";
            OsdQualityBadge.Background = new SolidColorBrush(Color.FromRgb(71, 85, 105));
            TxtOsdCodec.Text = "در حال اتصال...";
            OsdCodecBadge.Visibility = Visibility.Visible;
        }

        BottomDeck.Visibility = Visibility.Collapsed;
        ReceiverInfoBar.Visibility = Visibility.Visible;

        StopOsdTimer();
        if (_osdDurationSeconds > 0)
        {
            _osdTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_osdDurationSeconds) };
            _osdTimer.Tick += (_, _) => HideReceiverInfoBar(restoreControls: !_isFullscreen);
            _osdTimer.Start();
        }
    }

    private void UpdateReceiverQualityBadge(Channel channel)
    {
        if (channel.IsRadio)
        {
            TxtOsdQuality.Text = "RADIO";
            OsdQualityBadge.Background = new SolidColorBrush(Color.FromRgb(124, 58, 237));
            var aCodec = MpvPlayer.GetPropertyString("audio-codec-name") ?? MpvPlayer.GetPropertyString("audio-codec");
            TxtOsdCodec.Text = string.IsNullOrWhiteSpace(aCodec) ? "AUDIO LIVE" : aCodec.ToUpperInvariant();
            return;
        }

        var wStr = MpvPlayer.GetPropertyString("width");
        var hStr = MpvPlayer.GetPropertyString("height");
        var vCodec = MpvPlayer.GetPropertyString("video-codec-name") ?? MpvPlayer.GetPropertyString("video-codec") ?? "";
        int.TryParse(wStr, out var w);
        int.TryParse(hStr, out var h);

        if (h >= 2160)
        {
            TxtOsdQuality.Text = "4K UHD";
            OsdQualityBadge.Background = new SolidColorBrush(Color.FromRgb(147, 51, 234));
        }
        else if (h >= 1080)
        {
            TxtOsdQuality.Text = "FHD • 1080p";
            OsdQualityBadge.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
        }
        else if (h >= 720)
        {
            TxtOsdQuality.Text = "HD • 720p";
            OsdQualityBadge.Background = new SolidColorBrush(Color.FromRgb(14, 165, 233));
        }
        else if (h > 0)
        {
            TxtOsdQuality.Text = $"SD • {h}p";
            OsdQualityBadge.Background = new SolidColorBrush(Color.FromRgb(217, 119, 6));
        }
        else
        {
            TxtOsdQuality.Text = "LIVE TV";
            OsdQualityBadge.Background = new SolidColorBrush(Color.FromRgb(59, 130, 246));
        }

        var shortCodec = vCodec.Contains("h264", StringComparison.OrdinalIgnoreCase) || vCodec.Contains("avc", StringComparison.OrdinalIgnoreCase)
            ? "H.264"
            : vCodec.Contains("hevc", StringComparison.OrdinalIgnoreCase) || vCodec.Contains("h265", StringComparison.OrdinalIgnoreCase)
                ? "H.265"
                : vCodec.Length > 12 ? vCodec[..12].ToUpperInvariant() : vCodec.ToUpperInvariant();

        if (w > 0 && h > 0)
            TxtOsdCodec.Text = string.IsNullOrWhiteSpace(shortCodec) ? $"{w}×{h}" : $"{w}×{h} • {shortCodec}";
        else if (!string.IsNullOrWhiteSpace(shortCodec))
            TxtOsdCodec.Text = shortCodec;
        else
            TxtOsdCodec.Text = "HLS LIVE";
    }

    private void HideReceiverInfoBar(bool restoreControls = true)
    {
        StopOsdTimer();
        _isOsdVisible = false;
        ReceiverInfoBar.Visibility = Visibility.Collapsed;
        if (restoreControls && !_isFullscreen)
            BottomDeck.Visibility = Visibility.Visible;
    }

    private void StopOsdTimer()
    {
        if (_osdTimer != null)
        {
            _osdTimer.Stop();
            _osdTimer = null;
        }
    }

    private void BtnOsdShowControls_Click(object sender, RoutedEventArgs e)
    {
        StopOsdTimer();
        _isOsdVisible = false;
        ReceiverInfoBar.Visibility = Visibility.Collapsed;
        BottomDeck.Visibility = Visibility.Visible;
        if (_isFullscreen)
            _fsLastHoverUtc = DateTime.UtcNow;
    }

    private void BtnInfoBarMenu_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<(string Label, bool Selected, Action OnClick)>
        {
            ("📺 نمایش نوار اطلاعات شبکه همین حالا (کلید I)", _isOsdVisible, () =>
            {
                if (_currentChannel == null)
                {
                    MessageBox.Show("ابتدا یک شبکه یا رادیو را انتخاب کنید.", "نوار اطلاعات شبکه", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                ShowReceiverInfoBar(_currentChannel);
                UpdateReceiverQualityBadge(_currentChannel);
            }),
            ("⏱ نمایش خودکار ۵ ثانیه هنگام تعویض کانال", _osdDurationSeconds == 5, () =>
            {
                _osdDurationSeconds = 5;
                if (_currentChannel != null) { ShowReceiverInfoBar(_currentChannel); UpdateReceiverQualityBadge(_currentChannel); }
            }),
            ("⏱ نمایش خودکار ۱۰ ثانیه هنگام تعویض کانال", _osdDurationSeconds == 10, () =>
            {
                _osdDurationSeconds = 10;
                if (_currentChannel != null) { ShowReceiverInfoBar(_currentChannel); UpdateReceiverQualityBadge(_currentChannel); }
            }),
            ("📌 نمایش ثابت (بدون مخفی شدن خودکار)", _osdDurationSeconds == -1, () =>
            {
                _osdDurationSeconds = -1;
                if (_currentChannel != null) { ShowReceiverInfoBar(_currentChannel); UpdateReceiverQualityBadge(_currentChannel); }
            }),
            ("🚫 خاموش کردن نمایش خودکار (فقط با دکمه/کلید I)", _osdDurationSeconds == 0, () =>
            {
                _osdDurationSeconds = 0;
                HideReceiverInfoBar(restoreControls: !_isFullscreen);
            })
        };
        ShowButtonMenuDialog("منوی نوار اطلاعات رسیور (InfoBar)", "نحوه و مدت نمایش اطلاعات شبکه (لوگو، HD/SD و دسته‌بندی) را انتخاب کنید", items);
    }


    // --- Radio Animated Beat Visualizer (رقص بیت) ---
    private void InitRadioBeatVisualizer()
    {
        RadioBeatBarsPanel.Children.Clear();
        _beatBars.Clear();

        var barBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 1),
            EndPoint = new Point(0, 0)
        };
        barBrush.GradientStops.Add(new GradientStop(Color.FromRgb(56, 189, 248), 0.0));   // Sky Cyan
        barBrush.GradientStops.Add(new GradientStop(Color.FromRgb(139, 92, 246), 0.55));  // Violet
        barBrush.GradientStops.Add(new GradientStop(Color.FromRgb(236, 72, 153), 1.0));   // Pink Peak
        barBrush.Freeze();

        for (int i = 0; i < BeatBarCount; i++)
        {
            var bar = new Border
            {
                Width = 7,
                Height = 6,
                CornerRadius = new CornerRadius(3.5),
                Margin = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = barBrush
            };
            _beatBars.Add(bar);
            _beatHeights[i] = 6;
            _beatTargets[i] = 6;
            RadioBeatBarsPanel.Children.Add(bar);
        }
    }

    private void StartRadioBeatVisualizer()
    {
        _isRadioPlaying = true;
        if (_beatTimer != null) return;

        _beatTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _beatTimer.Tick += (_, _) => UpdateRadioBeatFrame();
        _beatTimer.Start();
    }

    private void StopRadioBeatVisualizer()
    {
        _isRadioPlaying = false;
        if (_beatTimer != null)
        {
            _beatTimer.Stop();
            _beatTimer = null;
        }
        for (int i = 0; i < _beatBars.Count; i++)
        {
            _beatHeights[i] = 6;
            _beatBars[i].Height = 6;
        }
        RadioLogoRing.Opacity = 1.0;
    }

    private void UpdateRadioBeatFrame()
    {
        if (RadioNowPlayingOverlay.Visibility != Visibility.Visible || _beatBars.Count == 0)
            return;

        if (!_isRadioPlaying || MpvPlayer.IsPaused)
        {
            for (int i = 0; i < _beatBars.Count; i++)
            {
                _beatHeights[i] += (6.0 - _beatHeights[i]) * 0.25;
                _beatBars[i].Height = Math.Max(6.0, _beatHeights[i]);
            }
            RadioLogoRing.Opacity = 0.72;
            return;
        }

        _beatPhase += 0.26;
        double boostEnergy = 1.0 + (_boostLevel * 0.08);
        double kickPulse = Math.Pow((Math.Sin(_beatPhase * 1.45) + 1.0) * 0.5, 2.2);
        double mid = (BeatBarCount - 1) / 2.0;

        for (int i = 0; i < BeatBarCount; i++)
        {
            double distNorm = Math.Abs(i - mid) / mid; // 0 at center (bass), 1 at edges (treble)
            double bellEnvelope = 1.0 - 0.58 * distNorm * distNorm;

            double wave1 = (Math.Sin(_beatPhase * 1.3 + i * 0.42) + 1.0) * 0.5;
            double wave2 = (Math.Cos(_beatPhase * 2.1 - i * 0.65) + 1.0) * 0.5;
            double jitter = _beatRng.NextDouble() * 0.35;

            double level = (0.38 * wave1 + 0.27 * wave2 + 0.35 * kickPulse * (1.0 - 0.4 * distNorm) + jitter) * bellEnvelope * boostEnergy;
            double target = Math.Clamp(8.0 + level * 54.0, 6.0, 66.0);

            // Fast attack, smooth musical decay
            double alpha = target > _beatHeights[i] ? 0.52 : 0.24;
            _beatHeights[i] += (target - _beatHeights[i]) * alpha;
            _beatBars[i].Height = _beatHeights[i];
        }

        // Subtle rhythmic glow pulse on the radio logo ring
        RadioLogoRing.Opacity = 0.78 + (0.22 * kickPulse);
    }

    // --- Transport, Volume, Stop & Exclusive App Deep-Link Sharing ---
    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_isStopped && _currentChannel != null)
        {
            PlayChannel(_currentChannel);
            return;
        }
        MpvPlayer.TogglePause();
    }

    private void SyncVolumeUi(int vol)
    {
        TxtVolPercent.Text = $"{M3uParser.ToPersianDigits(vol.ToString())}٪";
        if (SideVolumeSlider != null)
        {
            _updatingVolumeSlider = true;
            SideVolumeSlider.Value = Math.Clamp(vol, (int)SideVolumeSlider.Minimum, (int)SideVolumeSlider.Maximum);
            _updatingVolumeSlider = false;
        }
    }

    private void BtnVolUp_Click(object sender, RoutedEventArgs e)
    {
        var vol = MpvPlayer.AdjustVolume(+10);
        SyncVolumeUi(vol);
    }

    private void BtnVolDown_Click(object sender, RoutedEventArgs e)
    {
        var vol = MpvPlayer.AdjustVolume(-10);
        SyncVolumeUi(vol);
    }

    private void SideVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVolumeSlider || !IsLoaded) return;
        var vol = MpvPlayer.SetVolume((int)Math.Round(e.NewValue));
        TxtVolPercent.Text = $"{M3uParser.ToPersianDigits(vol.ToString())}٪";
    }

    private DateTime _lastWheelUtc = DateTime.MinValue;

    private void AdjustVolumeByWheel(int wheelDelta)
    {
        if (_currentChannel == null || wheelDelta == 0) return;
        // Deduplicate if both HwndSource hook and PreviewMouseWheel fire for the same tick
        var now = DateTime.UtcNow;
        if ((now - _lastWheelUtc).TotalMilliseconds < 25) return;
        _lastWheelUtc = now;

        int step = wheelDelta > 0 ? +5 : -5;
        var vol = MpvPlayer.AdjustVolume(step);
        SyncVolumeUi(vol);
    }

    private bool IsCursorOverPlayerStage()
    {
        if (!IsLoaded || !IsVisible) return false;
        if (!GetCursorPos(out var pt)) return false;
        try
        {
            if (_isFullscreen) return true;
            var tl = MpvHostBox.PointToScreen(new Point(0, 0));
            var br = MpvHostBox.PointToScreen(new Point(MpvHostBox.ActualWidth, MpvHostBox.ActualHeight));
            if (pt.X >= tl.X && pt.X <= br.X && pt.Y >= tl.Y && pt.Y <= br.Y) return true;
            if (SidePlayerDock.Visibility == Visibility.Visible)
            {
                var stl = SidePlayerDock.PointToScreen(new Point(0, 0));
                var sbr = SidePlayerDock.PointToScreen(new Point(SidePlayerDock.ActualWidth, SidePlayerDock.ActualHeight));
                if (pt.X >= stl.X && pt.X <= sbr.X && pt.Y >= stl.Y && pt.Y <= sbr.Y) return true;
            }
        }
        catch { }
        return false;
    }

    private IntPtr MainWindowHwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEWHEEL = 0x020A;
        if (msg == WM_MOUSEWHEEL && _currentChannel != null && IsCursorOverPlayerStage())
        {
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (delta != 0)
            {
                AdjustVolumeByWheel(delta);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void MainWindow_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_currentChannel == null) return;
        // Let sidebar channel list & category chips scroll normally when mouse is over SidebarPanel
        if (!_isFullscreen && SidebarPanel.IsMouseOver) return;
        AdjustVolumeByWheel(e.Delta);
        e.Handled = true;
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;
        _isStopped = true;
        if (_recorder.IsRecording) _recorder.Stop();
        MpvPlayer.StopPlayback();
        _isRadioPlaying = false;
        BtnPlayPause.Content = "▶ پخش";
        TxtRadioLivePill.Text = "⏹ پخش متوقف شد";
        TxtNowMeta.Text = $"{_currentChannel.MediaKindLabel} • {_currentChannel.Group} • متوقف شد";
    }

    private void BtnShareChannel_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel == null) return;
        var kind = _currentChannel.MediaSection;
        var shareUrl = $"https://younesh-dev.github.io/PARS-IPTV/open/?s={kind}&n={_currentChannel.Number}";
        try { Clipboard.SetText(shareUrl); } catch { }
        MessageBox.Show(
            $"لینک مستقیم پخش «{_currentChannel.Name}» ساخته و در حافظه کپی شد:\n\n{shareUrl}\n\nاین لینک در تلگرام، واتساپ و پیامک کاملاً قابل کلیک است و شبکه را مستقیماً داخل PARS IPTV باز می‌کند.",
            "اشتراک‌گذاری لینک مستقیم شبکه",
            MessageBoxButton.OK,
            MessageBoxImage.Information
        );
    }

    public void HandleExternalDeepLink(string? rawUri)
    {
        try
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(rawUri))
            OpenDeepLink(rawUri);
    }

    private static string NormalizeSection(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "radio" => "radio",
        "irib" => "irib",
        "irib_radio" or "irib-radio" => "irib_radio",
        _ => "tv"
    };

    private void OpenDeepLink(string rawUri)
    {
        try
        {
            if (!Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri)) return;

            string? rawSection = null;
            int num = -1;

            if (uri.Scheme.Equals("parsiptv", StringComparison.OrdinalIgnoreCase))
            {
                var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], out num))
                    rawSection = parts[0];
            }
            else if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                var query = uri.Query.TrimStart('?');
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length != 2) continue;
                    var k = Uri.UnescapeDataString(kv[0]).ToLowerInvariant();
                    var v = Uri.UnescapeDataString(kv[1]);
                    if (k is "s" or "section") rawSection = v;
                    else if (k is "n" or "num" or "number") int.TryParse(v, out num);
                }
            }

            if (string.IsNullOrWhiteSpace(rawSection) || num <= 0) return;

            var section = NormalizeSection(rawSection);
            SelectMediaMode(section);
            var pool = GetSectionPool(section);
            var target = pool.FirstOrDefault(c => c.Number == num);
            if (target != null)
            {
                _suppressSelectionChanged = true;
                ChannelListBox.SelectedItem = target;
                ChannelListBox.ScrollIntoView(target);
                _suppressSelectionChanged = false;
                PlayChannel(target);
            }
        }
        catch
        {
            // Ignore malformed URI
        }
    }
    private void BtnSeekBack_Click(object sender, RoutedEventArgs e) => MpvPlayer.SeekRelative(-10);
    private void BtnSeekForward_Click(object sender, RoutedEventArgs e) => MpvPlayer.SeekRelative(10);

    private void BtnLiveJump_Click(object sender, RoutedEventArgs e)
    {
        if (_currentChannel != null) PlayChannel(_currentChannel);
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        var pool = _filteredChannels.Count > 0 ? _filteredChannels : GetSectionPool(_activeSection);
        if (pool.Count == 0) return;
        var idx = _currentChannel != null ? pool.IndexOf(_currentChannel) : 0;
        var prev = idx > 0 ? idx - 1 : pool.Count - 1;
        _suppressSelectionChanged = true;
        ChannelListBox.SelectedItem = pool[prev];
        ChannelListBox.ScrollIntoView(pool[prev]);
        _suppressSelectionChanged = false;
        PlayChannel(pool[prev]);
    }

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        var pool = _filteredChannels.Count > 0 ? _filteredChannels : GetSectionPool(_activeSection);
        if (pool.Count == 0) return;
        var idx = _currentChannel != null ? pool.IndexOf(_currentChannel) : -1;
        var next = (idx + 1) % pool.Count;
        _suppressSelectionChanged = true;
        ChannelListBox.SelectedItem = pool[next];
        ChannelListBox.ScrollIntoView(pool[next]);
        _suppressSelectionChanged = false;
        PlayChannel(pool[next]);
    }

    // --- Studio Audio Boost + Audio Track Picker ---
    private void ApplyBoostPreset(int level)
    {
        _boostLevel = Math.Clamp(level, 0, BoostPresets.Length - 1);
        var p = BoostPresets[_boostLevel];
        BtnBoost.Content = $"🔊 {p.ShortLabel}";
        BtnBoost.Foreground = (Brush)FindResource(_boostLevel == 0 ? "TextPrimary" : "BoostGreen");
        MpvPlayer.SetAudioBoost(p.Volume, p.AfFilter);
        SyncVolumeUi(MpvPlayer.CurrentVolume);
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
        if (_currentChannel.IsRadio)
        {
            MessageBox.Show("اسکرین‌شات فقط برای شبکه‌های تلویزیونی در دسترس است.", "اسکرین‌شات", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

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

        var isRadioRec = _currentChannel.IsRadio;
        _recorder.Start(
            _currentChannel.StreamUrl,
            _currentChannel.Name,
            isRadio: isRadioRec,
            onProgress: (elapsed, bytes) => Dispatcher.Invoke(() =>
            {
                var mm = (int)elapsed.TotalMinutes;
                var ss = elapsed.Seconds;
                var mb = bytes / (1024.0 * 1024.0);
                var fmt = isRadioRec ? "MP3 " : "";
                TxtRecStatus.Text = $"● ضبط {fmt}{M3uParser.ToPersianDigits($"{mm:00}:{ss:00}")} ({mb:0.1} MB)";
            }),
            onFinished: (ok, path, bytes, err) => Dispatcher.Invoke(() =>
            {
                RecBadge.Visibility = Visibility.Collapsed;
                BtnRecord.Content = (_currentChannel?.IsRadio == true) ? "⏺ ضبط MP3" : "⏺ ضبط ویدیو";
                BtnRecord.Foreground = (Brush)FindResource("TextPrimary");

                var title = isRadioRec ? "ضبط صدای رادیو (MP3)" : "ضبط ویدیو";
                if (ok)
                {
                    var kind = isRadioRec ? "فایل صوتی MP3 با موفقیت ذخیره شد" : "ویدیو با موفقیت ذخیره شد";
                    MessageBox.Show($"{kind}:\n{path}\nحجم: {bytes / (1024.0 * 1024.0):0.2} مگابایت", title, MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show($"ضبط انجام نشد: {err ?? "خطای نامشخص"}", title, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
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
            FontFamily = (FontFamily)FindResource("FontBody"),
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
        else if (e.Key == Key.I && !TxtSearch.IsKeyboardFocused && _currentChannel != null)
        {
            if (_isOsdVisible)
                BtnOsdShowControls_Click(this, new RoutedEventArgs());
            else
            {
                ShowReceiverInfoBar(_currentChannel);
                UpdateReceiverQualityBadge(_currentChannel);
            }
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
            HideReceiverInfoBar(restoreControls: false);
            BottomDeck.Visibility = Visibility.Collapsed;
            SidePlayerDock.Visibility = Visibility.Collapsed;

            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;

            BtnFullscreen.Content = "🗗 خروج از تمام‌صفحه (Esc)";
            _isFullscreen = true;
            UpdateCenterRotateOverlay();
            StartFullscreenHoverMonitor();
        }
        else
        {
            StopFullscreenHoverMonitor();

            SidebarColumn.Width = new GridLength(350);
            SidebarPanel.Visibility = Visibility.Visible;
            TopBar.Visibility = Visibility.Visible;
            HideReceiverInfoBar(restoreControls: false);
            BottomDeck.Visibility = Visibility.Visible;
            SidePlayerDock.Visibility = _currentChannel != null ? Visibility.Visible : Visibility.Collapsed;

            ResizeMode = _prevResizeMode;
            WindowStyle = _prevWindowStyle;
            WindowState = _prevWindowState;

            BtnFullscreen.Content = "🗖 تمام‌صفحه (F11)";
            _isFullscreen = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateCenterRotateOverlay));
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
            if (source?.CompositionTarget == null) return;
            double dpiX = source.CompositionTarget.TransformToDevice.M11;
            double dpiY = source.CompositionTarget.TransformToDevice.M22;

            Point winTopLeftPx;
            Point winBottomRightPx;
            try
            {
                winTopLeftPx = PointToScreen(new Point(0, 0));
                winBottomRightPx = PointToScreen(new Point(ActualWidth, ActualHeight));
            }
            catch { return; }

            bool hudShowing = BottomDeck.Visibility == Visibility.Visible || SidePlayerDock.Visibility == Visibility.Visible;
            double bottomZonePx = hudShowing
                ? Math.Max(BottomDeck.ActualHeight * dpiY + 12 * dpiY, 130 * dpiY)
                : 26 * dpiY;
            double leftZonePx = hudShowing
                ? Math.Max(SidePlayerDock.ActualWidth * dpiX + 20 * dpiX, 86 * dpiX)
                : 24 * dpiX;

            bool insideWindow = pt.X >= winTopLeftPx.X && pt.X <= winBottomRightPx.X
                             && pt.Y >= winTopLeftPx.Y && pt.Y <= winBottomRightPx.Y;
            bool nearBottom = insideWindow && pt.Y >= winBottomRightPx.Y - bottomZonePx;
            bool nearLeftDock = insideWindow && pt.X <= winTopLeftPx.X + leftZonePx;

            if (nearBottom || nearLeftDock)
            {
                _fsLastHoverUtc = DateTime.UtcNow;
                if (!_isOsdVisible && BottomDeck.Visibility != Visibility.Visible)
                    BottomDeck.Visibility = Visibility.Visible;
                if (_currentChannel != null && SidePlayerDock.Visibility != Visibility.Visible)
                    SidePlayerDock.Visibility = Visibility.Visible;
            }
            else if (hudShowing && (DateTime.UtcNow - _fsLastHoverUtc).TotalSeconds >= 1.8)
            {
                BottomDeck.Visibility = Visibility.Collapsed;
                SidePlayerDock.Visibility = Visibility.Collapsed;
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
        App.ApplyThemeResources(isLight);
        BtnTheme.Content = isLight ? "🌙 تم شب" : "☀️ تم روز";

        if (save)
        {
            var s = SettingsService.Load();
            s.IsLightTheme = isLight;
            SettingsService.Save(s);
        }
    }

    // --- Lock / Switch Account ---
    private void BtnLock_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullscreen) ToggleFullscreen();
        if (_recorder.IsRecording) _recorder.Stop();
        StopRadioBeatVisualizer();
        MpvPlayer.StopPlayback();
        AuthService.SaveRememberedSession(null);

        Hide();
        var login = new LoginWindow();
        if (login.ShowDialog() == true && login.AuthenticatedSession != null)
        {
            _session = login.AuthenticatedSession;
            ApplySessionPermissions();
            Show();
            Activate();
        }
        else
        {
            Application.Current.Shutdown();
        }
    }

    // --- Admin-Only Registered Gmail Users Manager ---
    private void BtnAdminUsers_Click(object sender, RoutedEventArgs e)
    {
        if (!_session.IsAdmin) return;

        var win = new Window
        {
            Title = "مدیریت کاربران ثبت‌نام‌شده (جیمیل)",
            Width = 480,
            Height = 440,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = FlowDirection.RightToLeft,
            FontFamily = (FontFamily)FindResource("FontBody"),
            Background = (Brush)FindResource("SurfaceCard"),
            ResizeMode = ResizeMode.NoResize
        };

        var root = new DockPanel { Margin = new Thickness(16) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = "👥 کاربران دارای حساب جیمیل",
            Foreground = (Brush)FindResource("TextPrimary"),
            FontSize = 15,
            FontWeight = FontWeights.Bold
        });
        header.Children.Add(new TextBlock
        {
            Text = "فقط مدیر سیستم به مدیریت کاربران و مشاهده آدرس منبع به‌روزرسانی دسترسی دارد.",
            Foreground = (Brush)FindResource("TextSecondary"),
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0)
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var btnDelete = new Button
        {
            Content = "🗑 حذف کاربر انتخاب‌شده",
            Style = (Style)FindResource("ActionButtonStyle"),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var btnClose = new Button
        {
            Content = "بستن",
            Style = (Style)FindResource("PrimaryPlayButtonStyle")
        };
        btnClose.Click += (_, _) => win.Close();
        btnRow.Children.Add(btnDelete);
        btnRow.Children.Add(btnClose);
        DockPanel.SetDock(btnRow, Dock.Bottom);
        root.Children.Add(btnRow);

        var list = new ListBox
        {
            Background = (Brush)FindResource("BgDark"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            Foreground = (Brush)FindResource("TextPrimary"),
            FontSize = 12.5
        };

        void RefreshUsers()
        {
            list.Items.Clear();
            var users = AuthService.GetRegisteredUsers();
            if (users.Count == 0)
            {
                list.Items.Add("هنوز کاربری با جیمیل ثبت‌نام نکرده است.");
                btnDelete.IsEnabled = false;
                return;
            }
            btnDelete.IsEnabled = true;
            foreach (var u in users)
            {
                list.Items.Add(new ListBoxItem
                {
                    Content = $"{u.DisplayName}  —  {u.Email}",
                    Tag = u.Email,
                    Foreground = (Brush)FindResource("TextPrimary"),
                    Padding = new Thickness(8, 6, 8, 6)
                });
            }
        }

        btnDelete.Click += (_, _) =>
        {
            if (list.SelectedItem is ListBoxItem item && item.Tag is string email)
            {
                if (MessageBox.Show($"حساب کاربری {email} حذف شود؟", "حذف کاربر", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    AuthService.DeleteUser(email);
                    RefreshUsers();
                }
            }
        };

        RefreshUsers();
        root.Children.Add(list);
        win.Content = root;
        win.ShowDialog();
    }

    // --- In-App Update (Available to all users; source site URL visible ONLY to Admin) ---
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
            FontFamily = (FontFamily)FindResource("FontBody"),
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
            Text = "در حال اتصال به سرور و بررسی آخرین نسخه...",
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

        // Update source URL button is strictly visible ONLY to Admin
        if (_session.IsAdmin)
        {
            var btnOpenSource = new Button
            {
                Content = "🌐 باز کردن صفحه منبع به‌روزرسانی (ویژه مدیر)",
                Style = (Style)FindResource("ActionButtonStyle"),
                Height = 38,
                Margin = new Thickness(0, 0, 0, 8)
            };
            btnOpenSource.Click += (_, _) => UpdateService.LaunchUrl(UpdateService.ReleasesPageUrl);
            panel.Children.Add(btnOpenSource);
        }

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
                    catch
                    {
                        statusTxt.Text = "خطا در دانلود نسخه جدید. لطفاً اتصال اینترنت را بررسی کنید.";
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
            FontFamily = (FontFamily)FindResource("FontBody"),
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
            var action = opt.OnClick;
            btn.Click += (_, _) =>
            {
                action();
                win.Close();
            };
            panel.Children.Add(btn);
        }

        var cancel = new Button { Content = "بستن", Style = (Style)FindResource("ActionButtonStyle"), Height = 36, Margin = new Thickness(0, 4, 0, 0) };
        cancel.Click += (_, _) => win.Close();
        panel.Children.Add(cancel);

        win.Content = panel;
        win.ShowDialog();
    }

    private void EnsureCenterRotateOverlay()
    {
        if (_centerRotateOverlay != null) return;

        var iconPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M16.48,2.52c3.27,1.55 5.61,4.72 5.97,8.48h1.5C23.44,4.84 18.29,0 12,0l-0.66,0.03 3.81,3.81 1.33,-1.32zM10.23,1.75c-0.59,-0.59 -1.54,-0.59 -2.12,0L1.75,8.11c-0.59,0.59 -0.59,1.54 0,2.12l12.02,12.02c0.59,0.59 1.54,0.59 2.12,0l6.36,-6.36c0.59,-0.59 0.59,-1.54 0,-2.12L10.23,1.75zM14.83,21.19L2.81,9.17l6.36,-6.36 12.02,12.02 -6.36,6.36zM7.52,21.48C4.25,19.94 1.91,16.76 1.55,13H0.05C0.56,19.16 5.71,24 12,24l0.66,-0.03 -3.81,-3.81 -1.33,1.32z"),
            Fill = Brushes.White,
            Width = 28,
            Height = 28,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var btn = new Button
        {
            Content = iconPath,
            Width = 56,
            Height = 56,
            Cursor = Cursors.Hand,
            ToolTip = "تمام‌صفحه / چرخش تصویر",
            Background = new SolidColorBrush(Color.FromArgb(185, 15, 23, 42)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, 56, 189, 248)),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(12)
        };
        var borderTemplate = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(28));
        borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        borderFactory.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        borderFactory.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenter);
        borderTemplate.VisualTree = borderFactory;
        btn.Template = borderTemplate;

        btn.Click += (_, _) => ToggleFullscreen();

        _centerRotateOverlay = new Window
        {
            Width = 60,
            Height = 60,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Owner = this,
            Content = btn
        };
    }

    private void UpdateCenterRotateOverlay()
    {
        bool shouldShow = IsLoaded
            && IsVisible
            && WindowState != WindowState.Minimized
            && !_isFullscreen
            && _currentChannel != null
            && !_currentChannel.IsRadio
            && WelcomeOverlay.Visibility != Visibility.Visible
            && MpvHostBox.ActualWidth > 40
            && MpvHostBox.ActualHeight > 40;

        if (!shouldShow)
        {
            try { _centerRotateOverlay?.Hide(); } catch { }
            return;
        }

        try
        {
            EnsureCenterRotateOverlay();
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null || _centerRotateOverlay == null) return;
            double dpiX = source.CompositionTarget.TransformToDevice.M11;
            double dpiY = source.CompositionTarget.TransformToDevice.M22;
            var topLeftPx = MpvHostBox.PointToScreen(new Point(0, 0));
            _centerRotateOverlay.Left = (topLeftPx.X / dpiX) + (MpvHostBox.ActualWidth / 2.0) - (_centerRotateOverlay.Width / 2.0);
            _centerRotateOverlay.Top = (topLeftPx.Y / dpiY) + (MpvHostBox.ActualHeight / 2.0) - (_centerRotateOverlay.Height / 2.0);
            if (!_centerRotateOverlay.IsVisible)
                _centerRotateOverlay.Show();
        }
        catch { }
    }

    private void UpdateProxyButtonUi()
    {
        if (BtnProxy == null) return;
        var cfg = ProxyManager.Current;
        if (cfg.IsValid)
        {
            var tag = cfg.IsSocks5 ? "SOCKS5" : "HTTP";
            BtnProxy.Content = $"🌐 پراکسی ({tag})";
            BtnProxy.Foreground = (Brush)FindResource("AccentSky");
        }
        else
        {
            BtnProxy.Content = "🌐 پراکسی";
            BtnProxy.ClearValue(ForegroundProperty);
        }
    }

    private void BtnProxy_Click(object sender, RoutedEventArgs e)
    {
        var cfg = ProxyManager.Current;

        var win = new Window
        {
            Title = "تنظیمات پراکسی (SOCKS5 / HTTP) — PARS IPTV",
            Width = 430,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            FlowDirection = FlowDirection.RightToLeft,
            FontFamily = (FontFamily)FindResource("FontBody"),
            Background = (Brush)FindResource("SurfaceCard"),
            ResizeMode = ResizeMode.NoResize
        };

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "🌐 تنظیمات پراکسی شبکه",
            FontFamily = (FontFamily)FindResource("FontHeading"),
            Foreground = (Brush)FindResource("TextPrimary"),
            FontSize = 16,
            FontWeight = FontWeights.Bold
        });
        root.Children.Add(new TextBlock
        {
            Text = "پشتیبانی کامل از SOCKS5 و HTTP برای پخش زنده MPV، کیفیت‌ها، EPG و آپدیت برنامه",
            Foreground = (Brush)FindResource("TextSecondary"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 14)
        });

        var chkEnable = new CheckBox
        {
            Content = "فعال‌سازی پراکسی",
            IsChecked = cfg.Enabled,
            Foreground = (Brush)FindResource("TextPrimary"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        };
        root.Children.Add(chkEnable);

        root.Children.Add(new TextBlock { Text = "نوع پراکسی:", Foreground = (Brush)FindResource("TextSecondary"), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) });
        var cmbType = new ComboBox
        {
            Height = 36,
            Margin = new Thickness(0, 0, 0, 10),
            FlowDirection = FlowDirection.LeftToRight
        };
        cmbType.Items.Add("SOCKS5");
        cmbType.Items.Add("HTTP");
        cmbType.SelectedIndex = cfg.IsSocks5 ? 0 : 1;
        root.Children.Add(cmbType);

        var hostPortGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        hostPortGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        hostPortGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        hostPortGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var hostPanel = new StackPanel();
        hostPanel.Children.Add(new TextBlock { Text = "آدرس سرور (Host / IP):", Foreground = (Brush)FindResource("TextSecondary"), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) });
        var txtHost = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(cfg.Host) ? "127.0.0.1" : cfg.Host,
            Height = 36,
            Padding = new Thickness(8, 6, 8, 6),
            FlowDirection = FlowDirection.LeftToRight,
            Background = (Brush)FindResource("BgDark"),
            Foreground = (Brush)FindResource("TextPrimary"),
            BorderBrush = (Brush)FindResource("BorderSubtle")
        };
        hostPanel.Children.Add(txtHost);
        Grid.SetColumn(hostPanel, 0);
        hostPortGrid.Children.Add(hostPanel);

        var portPanel = new StackPanel();
        portPanel.Children.Add(new TextBlock { Text = "پورت (Port):", Foreground = (Brush)FindResource("TextSecondary"), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) });
        var txtPort = new TextBox
        {
            Text = cfg.Port > 0 ? cfg.Port.ToString() : "10808",
            Height = 36,
            Padding = new Thickness(8, 6, 8, 6),
            FlowDirection = FlowDirection.LeftToRight,
            Background = (Brush)FindResource("BgDark"),
            Foreground = (Brush)FindResource("TextPrimary"),
            BorderBrush = (Brush)FindResource("BorderSubtle")
        };
        portPanel.Children.Add(txtPort);
        Grid.SetColumn(portPanel, 2);
        hostPortGrid.Children.Add(portPanel);
        root.Children.Add(hostPortGrid);

        root.Children.Add(new TextBlock { Text = "نام کاربری (اختیاری):", Foreground = (Brush)FindResource("TextSecondary"), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) });
        var txtUser = new TextBox
        {
            Text = cfg.Username ?? "",
            Height = 34,
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 10),
            FlowDirection = FlowDirection.LeftToRight,
            Background = (Brush)FindResource("BgDark"),
            Foreground = (Brush)FindResource("TextPrimary"),
            BorderBrush = (Brush)FindResource("BorderSubtle")
        };
        root.Children.Add(txtUser);

        root.Children.Add(new TextBlock { Text = "رمز عبور (اختیاری):", Foreground = (Brush)FindResource("TextSecondary"), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) });
        var txtPass = new PasswordBox
        {
            Password = cfg.Password ?? "",
            Height = 34,
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 12),
            FlowDirection = FlowDirection.LeftToRight,
            Background = (Brush)FindResource("BgDark"),
            Foreground = (Brush)FindResource("TextPrimary"),
            BorderBrush = (Brush)FindResource("BorderSubtle")
        };
        root.Children.Add(txtPass);

        var txtStatus = new TextBlock
        {
            Text = "",
            Foreground = (Brush)FindResource("AccentSky"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        root.Children.Add(txtStatus);

        ProxyConfig BuildDraft()
        {
            int.TryParse(txtPort.Text.Trim(), out int portVal);
            return new ProxyConfig
            {
                Enabled = chkEnable.IsChecked == true,
                Type = cmbType.SelectedIndex == 1 ? "http" : "socks5",
                Host = txtHost.Text.Trim(),
                Port = portVal,
                Username = txtUser.Text.Trim(),
                Password = txtPass.Password
            };
        }

        var btnRow = new Grid();
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var btnTest = new Button
        {
            Content = "🔍 تست اتصال",
            Style = (Style)FindResource("ActionButtonStyle"),
            Height = 38
        };
        btnTest.Click += async (_, _) =>
        {
            var draft = BuildDraft();
            draft.Enabled = true;
            btnTest.IsEnabled = false;
            txtStatus.Foreground = (Brush)FindResource("AccentSky");
            txtStatus.Text = "در حال تست اتصال به پراکسی...";
            var (ok, msg) = await ProxyManager.TestProxyAsync(draft);
            txtStatus.Foreground = ok ? Brushes.LimeGreen : (Brush)FindResource("LiveRed");
            txtStatus.Text = (ok ? "✓ " : "✕ ") + msg;
            btnTest.IsEnabled = true;
        };
        Grid.SetColumn(btnTest, 0);
        btnRow.Children.Add(btnTest);

        var btnSave = new Button
        {
            Content = "💾 ذخیره و اعمال",
            Style = (Style)FindResource("PrimaryPlayButtonStyle"),
            Height = 38
        };
        btnSave.Click += (_, _) =>
        {
            var draft = BuildDraft();
            if (draft.Enabled && !draft.IsValid)
            {
                txtStatus.Foreground = (Brush)FindResource("LiveRed");
                txtStatus.Text = "✕ لطفاً آدرس سرور و پورت معتبر (۱ تا ۶۵۵۳۵) وارد کنید.";
                return;
            }
            ProxyManager.SaveAndApply(draft);
            MpvPlayer.SetProxy(ProxyManager.EffectiveMpvProxyUrl);
            UpdateProxyButtonUi();
            if (_currentChannel != null && !_isStopped)
                PlayChannel(_currentChannel);
            win.Close();
        };
        Grid.SetColumn(btnSave, 2);
        btnRow.Children.Add(btnSave);
        root.Children.Add(btnRow);

        var btnCancel = new Button
        {
            Content = "بستن",
            Style = (Style)FindResource("ActionButtonStyle"),
            Height = 34,
            Margin = new Thickness(0, 8, 0, 0)
        };
        btnCancel.Click += (_, _) => win.Close();
        root.Children.Add(btnCancel);

        win.Content = root;
        win.ShowDialog();
    }
}
