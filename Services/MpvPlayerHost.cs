using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Interop;

namespace ParsIptvWin.Services;

public record MpvAudioTrack(int Id, string Title, string Lang, bool Selected);

public sealed class MpvPlayerHost : HwndHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;

    private const int MPV_EVENT_NONE = 0;
    private const int MPV_EVENT_SHUTDOWN = 1;
    private const int MPV_EVENT_START_FILE = 6;
    private const int MPV_EVENT_END_FILE = 7;
    private const int MPV_EVENT_FILE_LOADED = 8;
    private const int MPV_EVENT_PLAYBACK_RESTART = 21;

    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _mpv = IntPtr.Zero;
    private CancellationTokenSource? _eventCts;
    private Task? _eventTask;
    private bool _disposed;

    public new bool IsInitialized => _mpv != IntPtr.Zero;
    public bool IsPaused { get; private set; }

    public event Action? PlaybackStarted;
    public event Action<bool>? PausedChanged;
    public event Action<string>? PlaybackError;
    public event Action<string>? EngineInitFailed;
    public event Action<int>? MouseWheelScrolled;

    #region Win32 & libmpv-2.dll P/Invoke

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr hwndParent, IntPtr hMenu, IntPtr hInst, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_create();

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_initialize(IntPtr ctx);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_set_option_string(IntPtr ctx, byte[] name, byte[] data);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_set_property_string(IntPtr ctx, byte[] name, byte[] data);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_get_property_string(IntPtr ctx, byte[] name);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mpv_free(IntPtr data);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_command(IntPtr ctx, IntPtr[] args);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    #endregion

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwnd = CreateWindowEx(
            0, "static", "",
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN,
            0, 0, 100, 100,
            hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        InitializeMpv();
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        ShutdownMpv();
        if (hwnd.Handle != IntPtr.Zero)
            DestroyWindow(hwnd.Handle);
        _hwnd = IntPtr.Zero;
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEWHEEL = 0x020A;
        if (msg == WM_MOUSEWHEEL)
        {
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (delta != 0)
            {
                MouseWheelScrolled?.Invoke(delta);
                handled = true;
                return IntPtr.Zero;
            }
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private void InitializeMpv()
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            SetDllDirectory(baseDir);

            var dllPath = Path.Combine(baseDir, "libmpv-2.dll");
            if (!File.Exists(dllPath))
            {
                EngineInitFailed?.Invoke($"فایل موتور پخش libmpv-2.dll در مسیر برنامه یافت نشد:\n{dllPath}");
                return;
            }

            _mpv = mpv_create();
            if (_mpv == IntPtr.Zero)
            {
                EngineInitFailed?.Invoke("خطا در ایجاد نمونه موتور پخش MPV.");
                return;
            }

            SetOption("wid", _hwnd.ToInt64().ToString());
            SetOption("vo", "gpu");
            SetOption("hwdec", "auto-safe");
            SetOption("ao", "wasapi");
            SetOption("keep-open", "yes");
            SetOption("idle", "yes");
            SetOption("osc", "no");
            SetOption("osd-level", "0");
            SetOption("ytdl", "no");
            SetOption("cache", "yes");
            SetOption("cache-secs", "4");
            SetOption("demuxer-max-bytes", "24MiB");
            SetOption("demuxer-readahead-secs", "5");
            SetOption("demuxer-lavf-probesize", "524288");
            SetOption("demuxer-lavf-analyzeduration", "1.2");
            SetOption("demuxer-lavf-o", "protocol_whitelist=[file,http,https,tcp,tls,crypto,data,httpproxy],allowed_extensions=ALL,http_persistent=1,http_multiple=1,live_start_index=-2,reconnect=1,reconnect_streamed=1,reconnect_delay_max=3");
            SetOption("stream-lavf-o", "protocol_whitelist=[file,http,https,tcp,tls,crypto,data,httpproxy]");
            SetOption("video-sync", "audio");
            SetOption("hr-seek", "yes");
            SetOption("network-timeout", "12");
            SetOption("hls-bitrate", "2200000");
            SetOption("volume-max", "200");
            SetOption("volume", "100");
            SetOption("alang", "fa,per,ar,en");
            SetOption("user-agent", HttpHelper.UserAgent);
            if (!string.IsNullOrWhiteSpace(ProxyManager.EffectiveMpvProxyUrl))
                SetOption("http-proxy", ProxyManager.EffectiveMpvProxyUrl);

            var initRes = mpv_initialize(_mpv);
            if (initRes < 0)
            {
                EngineInitFailed?.Invoke($"خطا در راه‌اندازی MPV (کد {initRes}).");
                mpv_terminate_destroy(_mpv);
                _mpv = IntPtr.Zero;
                return;
            }

            _eventCts = new CancellationTokenSource();
            var ct = _eventCts.Token;
            _eventTask = Task.Run(() => EventLoop(ct), ct);
        }
        catch (Exception ex)
        {
            EngineInitFailed?.Invoke($"خطا در راه‌اندازی موتور پخش MPV:\n{ex.Message}");
        }
    }

    private void EventLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _mpv != IntPtr.Zero)
        {
            try
            {
                var evPtr = mpv_wait_event(_mpv, 0.25);
                if (evPtr == IntPtr.Zero) continue;

                int eventId = Marshal.ReadInt32(evPtr, 0);
                if (eventId == MPV_EVENT_NONE) continue;
                if (eventId == MPV_EVENT_SHUTDOWN) break;

                if (eventId == MPV_EVENT_FILE_LOADED || eventId == MPV_EVENT_PLAYBACK_RESTART)
                {
                    IsPaused = GetPropertyString("pause") == "yes";
                    PlaybackStarted?.Invoke();
                }
                else if (eventId == MPV_EVENT_END_FILE)
                {
                    // Offset 16 on x64 (event_id:4, error:4, reply_userdata:8, data_ptr:8)
                    var dataPtr = Marshal.ReadIntPtr(evPtr, 16);
                    if (dataPtr != IntPtr.Zero)
                    {
                        int reason = Marshal.ReadInt32(dataPtr, 0);
                        // reason 4 = MPV_END_FILE_REASON_ERROR
                        if (reason == 4)
                            PlaybackError?.Invoke("خطا در اتصال به شبکه — اینترنت یا فیلترشکن را بررسی کنید");
                    }
                }
            }
            catch
            {
                break;
            }
        }
    }

    public void PlayUrl(string url, string? audioSlaveUrl = null, bool audioOnly = false)
    {
        if (_mpv == IntPtr.Zero) return;
        SetProperty("vid", audioOnly ? "no" : "auto");
        SetProperty("http-header-fields", url.Contains("iranseda.ir", StringComparison.OrdinalIgnoreCase) ? "Referer: https://radio.iranseda.ir/" : "");
        SetProperty("mute", CurrentVolume == 0 ? "yes" : "no");
        SetProperty("volume", CurrentVolume.ToString());
        SetProperty("pause", "no");
        IsPaused = false;

        // Clear any previous external audio track
        RunCommand("audio-remove", "all");

        var targetUrl = url;
        if (!string.IsNullOrWhiteSpace(audioSlaveUrl) &&
            url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) &&
            audioSlaveUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            // Unified single-demuxer synthetic master playlist: prevents A/V desync on demuxed HLS quality switches
            try
            {
                targetUrl = HlsVariantService.WriteSyntheticMasterPlaylist(url, audioSlaveUrl);
                SetProperty("audio-files", "");
            }
            catch
            {
                SetProperty("audio-files", audioSlaveUrl);
            }
        }
        else if (!string.IsNullOrWhiteSpace(audioSlaveUrl))
        {
            SetProperty("audio-files", audioSlaveUrl);
        }
        else
        {
            SetProperty("audio-files", "");
        }

        RunCommand("loadfile", targetUrl, "replace");
    }

    public void StopPlayback()
    {
        if (_mpv == IntPtr.Zero) return;
        RunCommand("stop");
        IsPaused = false;
    }

    public void TogglePause()
    {
        if (_mpv == IntPtr.Zero) return;
        var next = !IsPaused;
        SetProperty("pause", next ? "yes" : "no");
        IsPaused = next;
        PausedChanged?.Invoke(next);
    }

    public void SeekRelative(int seconds)
    {
        if (_mpv == IntPtr.Zero) return;
        RunCommand("seek", seconds.ToString(), "relative");
    }

    public int CurrentVolume { get; private set; } = 100;

    public int SetVolume(int volumePercent)
    {
        CurrentVolume = Math.Clamp(volumePercent, 0, 200);
        if (_mpv != IntPtr.Zero)
        {
            SetProperty("mute", CurrentVolume == 0 ? "yes" : "no");
            SetProperty("volume", CurrentVolume.ToString());
        }
        return CurrentVolume;
    }

    public int AdjustVolume(int delta)
    {
        CurrentVolume = Math.Clamp(CurrentVolume + delta, 0, 200);
        if (_mpv != IntPtr.Zero)
        {
            SetProperty("mute", CurrentVolume == 0 ? "yes" : "no");
            SetProperty("volume", CurrentVolume.ToString());
        }
        return CurrentVolume;
    }

    public void SetAudioBoost(int volumePercent, string afFilter)
    {
        CurrentVolume = Math.Clamp(volumePercent, 0, 200);
        if (_mpv == IntPtr.Zero) return;
        SetProperty("mute", CurrentVolume == 0 ? "yes" : "no");
        SetProperty("volume", CurrentVolume.ToString());
        SetProperty("af", afFilter ?? "");
    }

    public void SetAudioFilter(string afFilter)
    {
        if (_mpv == IntPtr.Zero) return;
        SetProperty("af", afFilter ?? "");
    }

    public void SetProxy(string? httpProxyUrl)
    {
        if (_mpv == IntPtr.Zero) return;
        SetProperty("http-proxy", httpProxyUrl ?? "");
    }

    public void SetAspectRatio(string? aspect)
    {
        if (_mpv == IntPtr.Zero) return;
        SetProperty("video-aspect-override", string.IsNullOrWhiteSpace(aspect) ? "-1" : aspect);
    }

    public bool TakeScreenshot(string filePath)
    {
        if (_mpv == IntPtr.Zero) return false;
        return RunCommand("screenshot-to-file", filePath, "video") >= 0;
    }

    public void SetAudioTrack(int trackId)
    {
        if (_mpv == IntPtr.Zero) return;
        SetProperty("mute", "no");
        SetProperty("aid", trackId.ToString());
    }

    public List<MpvAudioTrack> GetAudioTracks()
    {
        var list = new List<MpvAudioTrack>();
        var json = GetPropertyString("track-list");
        if (string.IsNullOrWhiteSpace(json)) return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var type = el.TryGetProperty("type", out var tEl) ? tEl.GetString() : "";
                if (!string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase)) continue;

                int id = el.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var iv) ? iv : 0;
                if (id <= 0) continue;

                var title = el.TryGetProperty("title", out var tiEl) ? (tiEl.GetString() ?? "") : "";
                var lang = el.TryGetProperty("lang", out var lEl) ? (lEl.GetString() ?? "") : "";
                var selected = el.TryGetProperty("selected", out var sEl) && sEl.ValueKind == JsonValueKind.True;

                var label = !string.IsNullOrWhiteSpace(title)
                    ? title
                    : (!string.IsNullOrWhiteSpace(lang) ? $"صدا ({lang})" : $"ترک {id}");

                list.Add(new MpvAudioTrack(id, label, lang, selected));
            }
        }
        catch { }

        return list;
    }

    public string GetCodecInfoSummary(string channelName, string boostLabel, string qualityLabel)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"شبکه: {channelName}");
        sb.AppendLine($"موتور پخش: MPV / FFmpeg (پشتیبانی کامل HLS v6 / fMP4)");
        sb.AppendLine($"تقویت صدا: {boostLabel}");
        sb.AppendLine($"کیفیت انتخابی: {qualityLabel}");
        sb.AppendLine();

        var vCodec = GetPropertyString("video-codec") ?? "—";
        var w = GetPropertyString("width") ?? "?";
        var h = GetPropertyString("height") ?? "?";
        var fps = GetPropertyString("estimated-vf-fps") ?? "—";
        var vBitrate = GetPropertyString("video-bitrate");
        var aCodec = GetPropertyString("audio-codec") ?? "—";
        var aRate = GetPropertyString("audio-params/samplerate") ?? "—";
        var aCh = GetPropertyString("audio-params/channel-count") ?? "—";

        sb.AppendLine($"کدک تصویر: {vCodec}");
        sb.AppendLine($"رزولوشن: {w} × {h}");
        sb.AppendLine($"نرخ فریم: {fps} fps");
        if (double.TryParse(vBitrate, System.Globalization.CultureInfo.InvariantCulture, out var vb) && vb > 0)
            sb.AppendLine($"بیت‌ریت تصویر: {vb / 1000.0:0} Kbps");
        sb.AppendLine();
        sb.AppendLine($"کدک صدا: {aCodec}");
        sb.AppendLine($"نمونه‌برداری: {aRate} Hz  •  کانال‌ها: {aCh}");

        return sb.ToString();
    }

    public string? GetPropertyString(string name)
    {
        if (_mpv == IntPtr.Zero) return null;
        var ptr = mpv_get_property_string(_mpv, ToUtf8(name));
        if (ptr == IntPtr.Zero) return null;
        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            mpv_free(ptr);
        }
    }

    private void SetOption(string name, string value)
    {
        if (_mpv == IntPtr.Zero) return;
        mpv_set_option_string(_mpv, ToUtf8(name), ToUtf8(value));
    }

    private void SetProperty(string name, string value)
    {
        if (_mpv == IntPtr.Zero) return;
        mpv_set_property_string(_mpv, ToUtf8(name), ToUtf8(value));
    }

    private int RunCommand(params string[] args)
    {
        if (_mpv == IntPtr.Zero) return -1;
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                var bytes = ToUtf8(args[i]);
                ptrs[i] = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, ptrs[i], bytes.Length);
            }
            ptrs[args.Length] = IntPtr.Zero;
            return mpv_command(_mpv, ptrs);
        }
        finally
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
            }
        }
    }

    private static byte[] ToUtf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

    public void ShutdownMpv()
    {
        if (_disposed) return;
        _disposed = true;
        try { _eventCts?.Cancel(); } catch { }
        try { _eventTask?.Wait(500); } catch { }
        if (_mpv != IntPtr.Zero)
        {
            var ptr = _mpv;
            _mpv = IntPtr.Zero;
            try { mpv_terminate_destroy(ptr); } catch { }
        }
    }
}
