using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PhoneCamConnect.Data;
using PhoneCamConnect.Services;

namespace PhoneCamConnect;

public partial class MainWindow : Window
{
    private readonly DiscoveryService _discovery = new();
    private readonly Database _db = new();
    private readonly ObsRelay _obs = new();
    private readonly SessionRecorder _recorder = new();
    private readonly TrayIcon _tray = new();
    private SharedMemoryOutput? _shared;
    private ControlClient? _control;
    private ControlClient? _btControl; // Out-of-band Bluetooth control & bootstrap channel
    private FfmpegDecoder? _decoder;
    private CancellationTokenSource? _cts;
    private Task? _videoTask;
    private DispatcherTimer? _telemetryTimer;

    private List<PhoneDevice> _devices = new();
    private List<SavedDevice> _savedDevices = new();
    private List<BluetoothPeer> _btPeers = new();
    private PhoneDevice? _selected;
    private BluetoothPeer? _activeBtPeer;
    private string? _lastPairedTokenForBtHandoff;
    private string? _latestBtBestIp;
    private List<Protocol.NetworkAddress> _latestBtAddresses = new();

    private WriteableBitmap? _bitmap;
    private byte[]? _uiBuffer;
    private byte[]? _latestSavedFrame;
    private int _latestSavedW;
    private int _latestSavedH;
    private readonly object _latestFrameLock = new();

    private long _activeHistoryId;
    private bool _loadingSettings = true;
    private bool _suppressCameraControlEvents;
    private bool _isStreaming;
    private bool _isBtVideoOnly;
    private bool _isBtH264;
    private bool _userRequestedStop;
    private bool _streamConfirmedByPhone;
    private bool _isClosing;
    private bool _privacyPaused;
    private bool _frozen;
    private bool _isArabic;
    private string _currentPage = "dashboard";
    private int _reconnectAttempts;
    private bool _reconnecting;

    private string L(string en, string ar) => _isArabic ? ar : en;

    // Resolution-change race guard: wait for phone ack or config frame before restarting decoder
    private (int W, int H)? _pendingDecoderSize;
    private long _pendingDecoderDeadlineMs;
    private volatile bool _waitingForConfigAfterSwitch;

    private int _framesThisSecond;
    private int _measuredFps;
    private long _bytesThisSecond;
    private double _measuredMbps;
    private DateTime _statsWindow = DateTime.UtcNow;
    private DateTime _streamStartedAt;
    private long _lastFrameTickMs;
    private long _lastKeyframeRequestMs;
    private int _activeWidth;
    private int _activeHeight;
    private int _activeFps;
    private int _activeKbps;
    private int _rotationDeg;
    private int _phoneRotationDeg;
    private volatile bool _autoRotate = true;
    private volatile bool _cachedHwDecode;
    private volatile string? _cachedFfmpegPath;
    private readonly object _decoderLock = new();
    private bool _mirror;
    private long _lastPingSentMs;
    private int _lastRttMs = -1;
    private int _lastBattery = -1;
    private double? _lastTempC;
    private bool _thermalWarning;
    private long _droppedFrames;
    private string _activeTransport = "wifi";
    private bool _phoneHasFlash = true;
    private bool _stalledShown;
    private bool _hwAccelTriedAndFailed;

    private record PendingFrame(byte[] Data, int Width, int Height);
    private PendingFrame? _pendingFrame;
    private int _uiRenderQueued;

    public MainWindow()
    {
        InitializeComponent();
        try
        {
            _db.Initialize();
            DbPathText.Text = L($"SQLite path: {_db.DatabasePath}", $"مسار قاعدة البيانات: {_db.DatabasePath}");
        }
        catch (Exception ex)
        {
            StatusText.Text = L($"Database error: {ex.Message}", $"خطأ في قاعدة البيانات: {ex.Message}");
        }

        try
        {
            _shared = new SharedMemoryOutput();
        }
        catch (Exception ex)
        {
            StatusText.Text = L($"Shared memory warning: {ex.Message}", $"تحذير الذاكرة المشتركة: {ex.Message}");
        }

        LoadPersistedSettings();
        UpdateVirtualCameraUi();
        UpdateFfmpegUi();
        UpdateBluetoothSidebarUi();

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _telemetryTimer.Tick += TelemetryTimer_Tick;
        _telemetryTimer.Start();

        _tray.IsStreamingProvider = () => _isStreaming;
        _tray.ShowRequested += () => BeginOnUi(() => { Show(); WindowState = WindowState.Normal; Activate(); });
        _tray.ToggleStreamRequested += () => BeginOnUi(async () =>
        {
            if (_isStreaming) { _userRequestedStop = true; await StopSessionAsync(true, true); }
            else { _userRequestedStop = false; await ConnectAndStartAsync(_btControl is { IsConnected: true }); }
        });
        _tray.SnapshotRequested += () => BeginOnUi(() => Snapshot_Click(this, new RoutedEventArgs()));
        _tray.ExitRequested += () => BeginOnUi(() => Close());

        Loaded += async (_, _) =>
        {
            try { _tray.Attach(this, "PhoneCam Connect"); } catch { }
            RefreshDevicesAndHistory();
            if (AutoDiscoverCheck.IsChecked == true)
                await DiscoverAsync();
        };
        Closing += MainWindow_Closing;
    }

    private void LoadPersistedSettings()
    {
        _loadingSettings = true;
        try
        {
            if (int.TryParse(_db.GetSetting("preset_index", "1"), out int idx))
                QualityBox.SelectedIndex = Math.Clamp(idx, 0, Protocol.Presets.Length - 1);
            FrontCameraBox.IsChecked = _db.GetSetting("front_camera", "0") == "1";
            FlashBox.IsChecked = _db.GetSetting("flash", "0") == "1";
            AutoRotateCheck.IsChecked = _db.GetSetting("auto_rotate", "1") == "1";
            _autoRotate = AutoRotateCheck.IsChecked == true;
            ObsRelayCheck.IsChecked = _db.GetSetting("obs_relay", "1") == "1";
            AutoDiscoverCheck.IsChecked = _db.GetSetting("auto_discover", "1") == "1";
            AutoReconnectCheck.IsChecked = _db.GetSetting("auto_reconnect", "1") == "1";
            PairingCodeCheck.IsChecked = _db.GetSetting("use_pairing_code", "1") == "1";
            HwDecodeCheck.IsChecked = false;
            _cachedHwDecode = false;
            try { _db.SetSetting("hw_decode", "0"); } catch { }
            FfmpegPathBox.Text = _db.GetSetting("ffmpeg_path", "") ?? "";
            _cachedFfmpegPath = string.IsNullOrWhiteSpace(FfmpegPathBox.Text) ? null : FfmpegPathBox.Text.Trim();
            if (int.TryParse(_db.GetSetting("rotation_deg", "0"), out int rot))
                _rotationDeg = ((rot % 360) + 360) % 360;
            _mirror = _db.GetSetting("mirror_h", "0") == "1";
            var sysDefaultLang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" ? "ar" : "en";
            _isArabic = _db.GetSetting("language", sysDefaultLang) == "ar";
            LanguageBox.SelectedIndex = _isArabic ? 1 : 0;
            ApplyLanguage();
            UpdateTransformButtons();
            _obs.Enabled = ObsRelayCheck.IsChecked == true;
        }
        catch { }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void ApplyLanguage()
    {
        Services.Localization.CurrentLanguage = _isArabic ? "ar" : "en";
        RootGrid.FlowDirection = Services.Localization.Direction;

        SubtitleText.Text = L("Windows 10 Client · v2", "عميل Windows 10 · v2");
        SidebarVcamLabel.Text = L("VIRTUAL CAMERA", "الكاميرا الافتراضية");
        SidebarOpenFilterBtn.Content = L("Open Filter Folder", "فتح مجلد الفلتر");

        LblPhone.Text = L("Phone", "الهاتف");
        LblQuality.Text = L("Quality", "الجودة");
        LblRes.Text = L("RESOLUTION", "الدقة");
        LblFps.Text = L("MEASURED FPS", "الإطارات/ث");
        LblLatency.Text = L("RTT LATENCY", "التأخير");
        LblBitrate.Text = L("BITRATE", "معدل البت");
        DiscoverButton.Content = L("Discover Wi-Fi", "بحث Wi-Fi");
        UsbButton.Content = L("USB (auto adb)", "USB (تلقائي)");
        BluetoothConnectButton.Content = L("Connect via Bluetooth (Smart Bootstrap)", "اتصال ذكي عبر البلوتوث (Bootstrap)");
        ConnectButton.Content = L("Connect + Start Streaming", "اتصال + بدء البث");
        StopButton.Content = L("Stop", "إيقاف");
        FrontCameraBox.Content = L("Front", "الأمامية");
        FlashBox.Content = L("Flash", "الفلاش");
        AutoRotateCheck.Content = L("Auto-rotate", "تدوير تلقائي");
        PrivacyOverlayText.Text = L(
            "PRIVACY PAUSED — Virtual camera shows standby",
            "إيقاف مؤقت للخصوصية — الكاميرا تعرض شاشة الانتظار");
        PairingOverlayLabel.Text = L("Approve this code on your phone", "وافق على هذا الرمز في هاتفك");

        QualityLowItem.Content = L("Low 640x480 @15", "منخفضة 640x480 @15");
        QualityStdItem.Content = L("Standard 1280x720 @30", "قياسية 1280x720 @30");
        QualityHighItem.Content = L("High 1920x1080 @30", "عالية 1920x1080 @30");
        QualitySmoothItem.Content = L("Smooth 1280x720 @60", "سلسة 1280x720 @60");

        CameraControlsExpander.Header = L("Camera Controls (Zoom / EV / WB / AF)", "تحكم الكاميرا (تقريب / تعريض / بياض / تركيز)");
        LblZoom.Text = L("Zoom", "التقريب");
        LblEv.Text = L("Exposure (EV)", "التعريض (EV)");
        WbAutoItem.Content = L("auto", "تلقائي");
        WbDaylightItem.Content = L("daylight", "ضوء النهار");
        WbCloudyItem.Content = L("cloudy", "غائم");
        WbTungstenItem.Content = L("tungsten", "إضاءة دافئة");
        WbFluorescentItem.Content = L("fluorescent", "فلورسنت");
        FocusButton.Content = L("Focus", "تركيز");
        AfLockCheck.Content = L("Lock Autofocus (AF)", "قفل التركيز التلقائي (AF)");

        DashboardHintText.Text = L(
            "Wi-Fi for everyday use · USB for lowest latency · Bluetooth for control, auto-bootstrap & fallback.",
            "Wi-Fi للاستخدام العادي · USB لأقل تأخير · Bluetooth للتحكم والتهيئة التلقائية وإنقاذ الاتصال.");
        FooterText.Text = L(
            "No cloud server and no video stored unless you press Record or Snapshot. First-time pairing requires phone approval.",
            "لا خادم إنترنت ولا حفظ للفيديو إلا عند الضغط على تسجيل أو لقطة. الاقتران يوافق عليه من الهاتف أول مرة.");

        // Devices page
        SavedPhonesTitle.Text = L("Saved Phones (SQLite)", "الهواتف المحفوظة (SQLite)");
        UseSavedBtn.Content = L("Use Selected", "استخدام المحدد");
        RevokeTokenBtn.Content = L("Revoke Token", "إلغاء الاقتران");
        ForgetDeviceBtn.Content = L("Forget", "حذف");
        ManualIpTitle.Text = L("Connect by IP (Wi-Fi / USB Tether / Hotspot)", "الاتصال عبر IP (Wi-Fi / USB / نقطة اتصال)");
        ManualIpHint.Text = L("Enter the IP address shown inside the phone app:", "أدخل عنوان IP الظاهر داخل تطبيق الهاتف:");
        SelectIpBtn.Content = L("Select IP", "اختيار IP");
        BtPeersTitle.Text = L("Bluetooth Smart Control Peers", "أجهزة البلوتوث للتحكم الذكي");
        ShowAllSppCheck.Content = L("Show all SPP", "عرض الكل (SPP)");
        ScanBtBtn.Content = L("Scan Bluetooth", "فحص البلوتوث");
        ConnectBtSelectedBtn.Content = L("Connect via BT", "اتصال بالبلوتوث");
        ProbeBtBtn.Content = L("Probe Selected (Hello)", "اختبار الجهاز (Hello)");
        OpenBtSettingsBtn.Content = L("Pair in Windows BT", "الاقتران في بلوتوث ويندوز");
        HistoryTitle.Text = L("Connection History", "سجل الاتصالات");
        RefreshHistoryBtn.Content = L("Refresh", "تحديث");

        // Settings page
        SettingsDefaultsTitle.Text = L("Streaming & Startup Defaults", "إعدادات البث والتشغيل التلقائي");
        ObsRelayCheck.Content = L(
            "Enable OBS UDP relay (udp://127.0.0.1:47813 — SPS/PPS repeated on IDR)",
            "تفعيل بث OBS عبر UDP (udp://127.0.0.1:47813 — مع إعادة SPS/PPS مع كل IDR)");
        AutoDiscoverCheck.Content = L(
            "Discover phones automatically on startup",
            "البحث التلقائي عن الهواتف عند التشغيل");
        AutoReconnectCheck.Content = L(
            "Auto-reconnect when Wi-Fi drops (uses Bluetooth backup if active)",
            "إعادة الاتصال تلقائياً عند انقطاع Wi-Fi (باستخدام البلوتوث كاحتياطي)");
        PairingCodeCheck.Content = L(
            "Require 6-digit visual pairing code on first connect",
            "طلب رمز اقتران مرئي من 6 أرقام عند أول اتصال");
        HwDecodeCheck.Content = L(
            "Experimental hardware decode (DXVA2 — turn off if colors look distorted)",
            "فك التشفير بالهاردوير تجريبياً (DXVA2 — أوقفه إذا تغيرت الألوان)");
        SettingsFfmpegTitle.Text = L("FFmpeg H.264 Decoder & Recorder", "مفكّك ومسجّل الفيديو FFmpeg H.264");
        SettingsFfmpegHint.Text = L(
            "Custom ffmpeg.exe path (optional — leave blank to auto-detect):",
            "مسار ffmpeg.exe مخصص (اختياري — اتركه فارغاً للكشف التلقائي):");
        SaveFfmpegBtn.Content = L("Save & Check", "حفظ وفحص");
        SettingsVcamTitle.Text = L("Virtual Camera (DirectShow) & Firewall", "الكاميرا الافتراضية (DirectShow) وجدار الحماية");
        RegisterVcamBtn.Content = L("Register Camera (Admin)", "تسجيل الكاميرا (مسؤول)");
        RecheckVcamBtn.Content = L("Re-check Registration", "إعادة فحص التسجيل");
        AddFirewallBtn.Content = L("Add Firewall Rules (Admin)", "إضافة قواعد جدار الحماية (مسؤول)");
        SettingsOpenFilterBtn.Content = L("Open Filter Folder", "فتح مجلد الفلتر");
        SettingsDbTitle.Text = L("Local Database & Privacy", "قاعدة البيانات المحلية والخصوصية");
        ClearHistoryBtn.Content = L("Clear Connection History", "مسح سجل الاتصالات");
        if (!string.IsNullOrEmpty(_db.DatabasePath))
            DbPathText.Text = L($"SQLite path: {_db.DatabasePath}", $"مسار قاعدة البيانات: {_db.DatabasePath}");

        if (!_isStreaming)
        {
            StatsText.Text = L("No stream yet — connect a phone to start.", "لا يوجد بث بعد — اتصل بهاتف للبدء.");
            if (!_loadingSettings)
                StatusText.Text = L("Ready.", "جاهز.");
        }
        if (_thermalWarning && _lastTempC.HasValue)
            ThermalBannerText.Text = L($"⚠ Phone hot: {_lastTempC.Value:0.0}°C", $"⚠ حرارة الهاتف مرتفعة: {_lastTempC.Value:0.0}°C");

        UpdateNavLabels();
        UpdateTransformButtons();
        UpdateMediaButtons();
        UpdateLiveBadge(_stalledShown);
        UpdatePhoneTelemetryCard();
        UpdateVirtualCameraUi();
        UpdateFfmpegUi();
        UpdateBluetoothSidebarUi();
        RefreshDevicesAndHistory();
    }

    private void LanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || !IsInitialized || LanguageBox is null) return;
        _isArabic = LanguageBox.SelectedIndex == 1;
        SaveSettingSafe("language", _isArabic ? "ar" : "en");
        ApplyLanguage();
    }

    private void UpdateTransformButtons()
    {
        int effective = EffectiveRotationDeg();
        if (RotateButton is not null)
            RotateButton.Content = _isArabic ? $"تدوير: {effective}°" : $"Rotate: {effective}°";
        if (MirrorButton is not null)
            MirrorButton.Content = _isArabic
                ? (_mirror ? "عكس: مفعّل" : "عكس: متوقف")
                : (_mirror ? "Mirror: On" : "Mirror: Off");
    }

    private void UpdateMediaButtons()
    {
        if (PrivacyButton is not null)
        {
            PrivacyButton.Content = _isArabic
                ? (_privacyPaused ? "الخصوصية: مفعّل" : "الخصوصية: متوقف")
                : (_privacyPaused ? "Privacy Pause: On" : "Privacy Pause: Off");
            PrivacyButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_privacyPaused ? "#123B36" : "#1E2A31"));
        }
        if (FreezeButton is not null)
        {
            FreezeButton.Content = _isArabic
                ? (_frozen ? "تجميد: مفعّل" : "تجميد: متوقف")
                : (_frozen ? "Freeze: On" : "Freeze: Off");
            FreezeButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_frozen ? "#123B36" : "#1E2A31"));
        }
        if (SnapshotButton is not null)
            SnapshotButton.Content = _isArabic ? "لقطة PNG" : "Snapshot PNG";
        if (RecordButton is not null)
        {
            var rec = _recorder.IsRecording;
            RecordButton.Content = _isArabic
                ? (rec ? "■ إيقاف التسجيل" : "● تسجيل MP4")
                : (rec ? "■ Stop Rec" : "● Record MP4");
            RecordButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(rec ? "#E5484D" : "#1E2A31"));
        }
    }

    private int EffectiveRotationDeg()
    {
        // Auto-rotate uses the exact CameraX sensor+display rotationDegrees from the phone
        // (no stale manual offset added on top, avoiding double-rotation like 270+270=180°!).
        if (_autoRotate) return ((_phoneRotationDeg % 360) + 360) % 360;
        return ((_rotationDeg % 360) + 360) % 360;
    }

    private void Rotate_Click(object sender, RoutedEventArgs e)
    {
        int next = (EffectiveRotationDeg() + 90) % 360;
        _rotationDeg = next;
        _autoRotate = false;
        _loadingSettings = true;
        try { AutoRotateCheck.IsChecked = false; } finally { _loadingSettings = false; }
        SaveSettingSafe("auto_rotate", "0");
        SaveSettingSafe("rotation_deg", _rotationDeg.ToString());
        UpdateTransformButtons();
    }

    private void Mirror_Click(object sender, RoutedEventArgs e)
    {
        _mirror = !_mirror;
        SaveSettingSafe("mirror_h", _mirror ? "1" : "0");
        UpdateTransformButtons();
    }

    private void Privacy_Click(object sender, RoutedEventArgs e)
    {
        _privacyPaused = !_privacyPaused;
        PrivacyOverlay.Visibility = _privacyPaused ? Visibility.Visible : Visibility.Collapsed;
        if (_privacyPaused) _shared?.Clear();
        UpdateMediaButtons();
    }

    private void Freeze_Click(object sender, RoutedEventArgs e)
    {
        _frozen = !_frozen;
        UpdateMediaButtons();
    }

    private void Snapshot_Click(object sender, RoutedEventArgs e)
    {
        byte[]? snap;
        int w, h;
        lock (_latestFrameLock)
        {
            if (_latestSavedFrame is null || _latestSavedW <= 0 || _latestSavedH <= 0)
            {
                StatusText.Text = L("No video frame available yet to capture.", "لا توجد صورة فيديو متاحة للالتقاط بعد.");
                return;
            }
            snap = (byte[])_latestSavedFrame.Clone();
            w = _latestSavedW;
            h = _latestSavedH;
        }
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PhoneCamConnect");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"PhoneCam_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            var wb = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, snap, w * 4);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(wb));
            using (var fs = File.Create(file)) enc.Save(fs);
            StatusText.Text = L($"Saved PNG snapshot: {file}", $"تم حفظ لقطة PNG: {file}");
        }
        catch (Exception ex)
        {
            StatusText.Text = L($"Snapshot failed: {ex.Message}", $"فشل حفظ اللقطة: {ex.Message}");
        }
    }

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder.IsRecording)
        {
            var saved = _recorder.OutputPath;
            _recorder.Stop();
            StatusText.Text = saved is not null
                ? L($"Recording saved: {saved}", $"تم حفظ التسجيل: {saved}")
                : L("Recording stopped.", "تم إيقاف التسجيل.");
        }
        else
        {
            if (!_isStreaming)
            {
                StatusText.Text = L("Start streaming before recording MP4.", "ابدأ البث أولاً قبل تسجيل MP4.");
                return;
            }
            try
            {
                var custom = string.IsNullOrWhiteSpace(FfmpegPathBox.Text) ? null : FfmpegPathBox.Text.Trim();
                var path = _recorder.Start(Math.Max(15, _activeFps), custom, initialConfig: _obs.CachedConfig);
                _ = SendControlCommandAsync(c => c.RequestKeyframeAsync());
                StatusText.Text = L($"Recording local MP4 (stream-copy): {path}", $"جاري التسجيل المحلي MP4 (بدون إعادة ترميز): {path}");
            }
            catch (Exception ex)
            {
                StatusText.Text = L($"Record error: {ex.Message}", $"خطأ في التسجيل: {ex.Message}");
            }
        }
        UpdateMediaButtons();
    }

    private void SaveSettingSafe(string key, string value)
    {
        if (_loadingSettings) return;
        try { _db.SetSetting(key, value); } catch { }
    }

    private void UpdateVirtualCameraUi()
    {
        var st = VirtualCameraHelper.CheckRegistration();
        string localizedSummary = _isArabic
            ? st switch
            {
                { X64Registered: true, X86Registered: true } => "مسجّلة (x64 وx86) — جاهزة في Zoom/Meet/Teams/OBS",
                { X64Registered: true } => "مسجّلة (x64 فقط) — أعد التسجيل لتطبيقات 32-بت",
                { X86Registered: true } => "مسجّلة (x86 فقط) — أعد التسجيل لتطبيقات 64-بت",
                _ => "غير مسجّلة بعد — اضغط تسجيل الكاميرا (مسؤول)"
            }
            : st.Summary;
        SidebarVcamStatus.Text = localizedSummary;
        SettingsVcamStatus.Text = localizedSummary;
        var brush = st.X64Registered
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2DD4BF"))
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8FA6AF"));
        SidebarVcamStatus.Foreground = brush;
    }

    private void UpdateBluetoothSidebarUi()
    {
        if (_btControl is { IsConnected: true })
        {
            var label = _activeBtPeer?.Name ?? L("Phone", "الهاتف");
            SidebarBtStatus.Text = L($"BT: Connected · {label}", $"البلوتوث: متصل · {label}");
            SidebarBtStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2DD4BF"));
            SidebarBtPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#123B36"));
        }
        else
        {
            SidebarBtStatus.Text = L("BT: Ready (control & bootstrap)", "البلوتوث: جاهز (تحكم وتهيئة)");
            SidebarBtStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B7C7CF"));
            SidebarBtPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E2A31"));
        }
    }

    private void UpdateFfmpegUi()
    {
        var custom = string.IsNullOrWhiteSpace(FfmpegPathBox.Text) ? null : FfmpegPathBox.Text.Trim();
        var found = FfmpegDecoder.FindFfmpeg(custom);
        if (found is not null)
        {
            FfmpegStatusText.Text = L($"Found: {found}", $"تم العثور: {found}");
            FfmpegStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2DD4BF"));
        }
        else
        {
            FfmpegStatusText.Text = L(
                "Not found. Install ffmpeg or copy ffmpeg.exe next to PhoneCamConnect.exe.",
                "غير موجود. ثبّت ffmpeg أو انسخ ffmpeg.exe بجانب PhoneCamConnect.exe.");
            FfmpegStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F29B9E"));
        }
    }

    private void UpdateNavLabels()
    {
        if (NavDashboardBtn is null || NavDevicesBtn is null || NavSettingsBtn is null) return;
        var activeBg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#123B36"));
        var activeFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2DD4BF"));
        var idleFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8FA6AF"));

        string dash = L("Dashboard", "لوحة التحكم");
        string devs = L("Devices", "الأجهزة");
        string sets = L("Settings", "الإعدادات");

        NavDashboardBtn.Background = _currentPage == "dashboard" ? activeBg : Brushes.Transparent;
        NavDashboardBtn.Foreground = _currentPage == "dashboard" ? activeFg : idleFg;
        NavDashboardBtn.Content = _currentPage == "dashboard" ? $"●  {dash}" : $"    {dash}";

        NavDevicesBtn.Background = _currentPage == "devices" ? activeBg : Brushes.Transparent;
        NavDevicesBtn.Foreground = _currentPage == "devices" ? activeFg : idleFg;
        NavDevicesBtn.Content = _currentPage == "devices" ? $"●  {devs}" : $"    {devs}";

        NavSettingsBtn.Background = _currentPage == "settings" ? activeBg : Brushes.Transparent;
        NavSettingsBtn.Foreground = _currentPage == "settings" ? activeFg : idleFg;
        NavSettingsBtn.Content = _currentPage == "settings" ? $"●  {sets}" : $"    {sets}";

        PageTitleText.Text = _currentPage switch
        {
            "devices" => L("Devices & History", "الأجهزة وسجل الاتصال"),
            "settings" => L("Settings & Diagnostics", "الإعدادات والتشخيص"),
            _ => L("Live Stream Dashboard", "لوحة البث المباشر")
        };
    }

    // Navigation
    private void SetActivePage(string page)
    {
        _currentPage = page;
        DashboardPage.Visibility = page == "dashboard" ? Visibility.Visible : Visibility.Collapsed;
        DevicesPage.Visibility = page == "devices" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;

        UpdateNavLabels();
        if (page == "devices") RefreshDevicesAndHistory();
        if (page == "settings") { UpdateVirtualCameraUi(); UpdateFfmpegUi(); }
    }

    private void NavDashboard_Click(object sender, RoutedEventArgs e) => SetActivePage("dashboard");
    private void NavDevices_Click(object sender, RoutedEventArgs e) => SetActivePage("devices");
    private void NavSettings_Click(object sender, RoutedEventArgs e) => SetActivePage("settings");

    private void RefreshDevicesAndHistory()
    {
        try
        {
            _savedDevices = _db.GetDevices();
            SavedDevicesList.Items.Clear();
            foreach (var d in _savedDevices)
            {
                var pairedLabel = d.HasToken ? L("paired", "مقترن") : L("unpaired", "غير مقترن");
                SavedDevicesList.Items.Add($"{d.Name}  ({d.LastIp})  [{pairedLabel}]");
            }

            HistoryList.Items.Clear();
            foreach (var h in _db.GetConnectionHistory(40))
            {
                var started = DateTime.TryParse(h.StartedUtc, out var dt) ? dt.ToLocalTime().ToString("MM-dd HH:mm:ss") : h.StartedUtc;
                HistoryList.Items.Add($"{started}  {h.Transport,-10}  {h.DeviceId,-18}  {h.Result}");
            }
        }
        catch { }
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeviceList.SelectedIndex >= 0 && DeviceList.SelectedIndex < _devices.Count)
            _selected = _devices[DeviceList.SelectedIndex];
    }

    private async void Discover_Click(object sender, RoutedEventArgs e) => await DiscoverAsync();

    private async Task DiscoverAsync()
    {
        DiscoverButton.IsEnabled = false;
        StatusText.Text = L("Discovering phones on LAN (4s)…", "جارٍ البحث عن الهواتف على الشبكة (4 ثوانٍ)…");
        try
        {
            _devices = await _discovery.DiscoverAsync(TimeSpan.FromSeconds(4), CancellationToken.None);
            DeviceList.Items.Clear();
            foreach (var d in _devices)
            {
                var bat = d.Battery >= 0 ? $" · {d.Battery}%" : "";
                var btTag = d.Transports.Contains("bluetooth") ? " · BT" : "";
                DeviceList.Items.Add($"{d.DeviceName} ({d.IpAddress}){bat}{btTag}");
                try { _db.UpsertDevice(d.DeviceId, d.DeviceName, d.IpAddress); } catch { }
            }
            if (_devices.Count > 0)
            {
                _selected = _devices[0];
                DeviceList.SelectedIndex = 0;
                StatusText.Text = L(
                    $"{_devices.Count} phone(s) found. Click Connect + Start Streaming.",
                    $"تم العثور على {_devices.Count} هاتف. اضغط اتصال + بدء البث.");
            }
            else
            {
                StatusText.Text = L(
                    "No phone found via UDP. Try Bluetooth Smart Bootstrap or USB (auto adb).",
                    "لم يُعثر على هاتف عبر الشبكة. جرّب الاتصال الذكي عبر البلوتوث أو USB (تلقائي).");
            }
            RefreshDevicesAndHistory();
        }
        catch (Exception ex)
        {
            StatusText.Text = L($"Discovery failed: {ex.Message}", $"فشل البحث: {ex.Message}");
        }
        finally
        {
            DiscoverButton.IsEnabled = true;
        }
    }

    private async void Usb_Click(object sender, RoutedEventArgs e)
    {
        UsbButton.IsEnabled = false;
        StatusText.Text = L("Checking USB devices and forwarding adb ports…", "جارٍ فحص أجهزة USB وتحويل منافذ adb…");
        try
        {
            var (ok, message) = await VirtualCameraHelper.ForwardUsbPortsAsync();
            if (!ok)
            {
                StatusText.Text = message;
                return;
            }
            var usbDev = new PhoneDevice("usb-phone", L("Phone (USB)", "هاتف (USB)"), "127.0.0.1",
                Protocol.ControlPort, Protocol.VideoPort, -1, new[] { "usb" });
            _devices.RemoveAll(d => d.DeviceId == "usb-phone");
            _devices.Insert(0, usbDev);
            DeviceList.Items.Clear();
            foreach (var d in _devices)
                DeviceList.Items.Add($"{d.DeviceName} ({d.IpAddress})");
            DeviceList.SelectedIndex = 0;
            _selected = usbDev;
            StatusText.Text = L($"{message} Connecting now…", $"{message} جارٍ الاتصال الآن…");
        }
        finally
        {
            UsbButton.IsEnabled = true;
        }
        await ConnectAndStartAsync();
    }

    // ---- Smart Bluetooth Bootstrap & Out-of-Band Control ----

    private async void BluetoothQuickConnect_Click(object sender, RoutedEventArgs e)
    {
        BluetoothConnectButton.IsEnabled = false;
        StatusText.Text = L(
            "Scanning paired Bluetooth devices for PhoneCam Connect…",
            "جارٍ فحص أجهزة البلوتوث المقترنة للعثور على PhoneCam Connect…");
        try
        {
            var (peers, pairedNames, err) = await BluetoothControl.FindSppPeersAsync(includeAllSpp: false);
            if (!string.IsNullOrEmpty(err))
            {
                StatusText.Text = L($"Bluetooth error: {err}", $"خطأ في البلوتوث: {err}");
                return;
            }
            if (peers.Count == 0)
            {
                // Fallback: include all SPP peers in case phone SDP attribute wasn't cached yet
                (peers, pairedNames, err) = await BluetoothControl.FindSppPeersAsync(includeAllSpp: true);
                if (!string.IsNullOrEmpty(err) || peers.Count == 0)
                {
                    var listTxt = pairedNames.Count > 0
                        ? L($" Paired in Windows: [{string.Join(", ", pairedNames)}].", $" الأجهزة المقترنة في ويندوز: [{string.Join(", ", pairedNames)}].")
                        : "";
                    StatusText.Text = L(
                        $"No PhoneCam phone found in paired Bluetooth devices.{listTxt} Click 'Pair in Windows BT' and pair your phone (e.g. HONOR X9d) first.",
                        $"لم يُعثر على هاتف PhoneCam ضمن أجهزة البلوتوث المقترنة.{listTxt} اضغط «الاقتران في بلوتوث ويندوز» واقترن بهاتفك أولاً.");
                    return;
                }
                _btPeers = peers;
                PopulateBluetoothList(peers);
                SetActivePage("devices");
                var pTxt = pairedNames.Count > 0
                    ? L($" Paired: {string.Join(", ", pairedNames)}.", $" المقترنة: {string.Join(", ", pairedNames)}.")
                    : "";
                StatusText.Text = L(
                    $"PhoneCam service not detected yet.{pTxt} Pair your phone in Windows BT Settings or select it below.",
                    $"لم يتم اكتشاف خدمة PhoneCam بعد.{pTxt} اقترن بهاتفك من إعدادات بلوتوث ويندوز أو اختره بالأسفل.");
                return;
            }
            _btPeers = peers;
            PopulateBluetoothList(peers);
            await ConnectViaBluetoothAsync(peers[0]);
        }
        finally
        {
            BluetoothConnectButton.IsEnabled = true;
        }
    }

    private async void ScanBluetooth_Click(object sender, RoutedEventArgs e)
    {
        BluetoothList.Items.Clear();
        BluetoothList.Items.Add(L("Scanning paired Bluetooth SPP devices…", "جارٍ فحص أجهزة البلوتوث المقترنة (SPP)…"));
        var includeAll = ShowAllSppCheck.IsChecked == true;
        var (peers, pairedNames, err) = await BluetoothControl.FindSppPeersAsync(includeAll);
        BluetoothList.Items.Clear();
        if (!string.IsNullOrEmpty(err))
        {
            BluetoothList.Items.Add(L($"Bluetooth unavailable: {err}", $"البلوتوث غير متاح: {err}"));
            return;
        }
        _btPeers = peers;
        if (peers.Count == 0)
        {
            BluetoothList.Items.Add(includeAll
                ? L("No paired Bluetooth SPP device found.", "لا يوجد أي جهاز بلوتوث SPP مقترن.")
                : L("No PhoneCam Connect SDP service found yet.", "لم يُعثر على خدمة PhoneCam Connect بعد."));
            if (pairedNames.Count > 0)
                BluetoothList.Items.Add(L($"Windows paired: {string.Join(", ", pairedNames)}", $"المقترنة في ويندوز: {string.Join(", ", pairedNames)}"));
            BluetoothList.Items.Add(L("→ Click 'Pair in Windows BT' if your phone isn't listed.", "→ اضغط «الاقتران في بلوتوث ويندوز» إذا لم يظهر هاتفك."));
            return;
        }
        PopulateBluetoothList(peers);
        if (pairedNames.Count > 0 && peers.All(p => !p.IsPhoneCamService))
            StatusText.Text = L(
                $"Windows paired devices: {string.Join(", ", pairedNames)}. Pair your phone running PhoneCam Connect if missing.",
                $"الأجهزة المقترنة في ويندوز: {string.Join(", ", pairedNames)}. اقترن بهاتفك إن لم يكن ظاهراً.");
    }

    private void PopulateBluetoothList(List<BluetoothPeer> peers)
    {
        BluetoothList.Items.Clear();
        foreach (var p in peers)
        {
            var tag = p.IsPhoneCamService
                ? "✓ PhoneCam"
                : (p.HasSpp ? "SPP" : L("Paired · no PhoneCam", "مقترن · بدون PhoneCam"));
            BluetoothList.Items.Add($"{p.Name}  [{tag}]");
        }
        if (peers.Count > 0) BluetoothList.SelectedIndex = 0;
    }

    private async void ProbeBluetoothSelected_Click(object sender, RoutedEventArgs e)
    {
        if (BluetoothList.SelectedIndex < 0 || BluetoothList.SelectedIndex >= _btPeers.Count)
        {
            StatusText.Text = L("Scan and select a Bluetooth device first.", "افحص البلوتوث واختر جهازاً أولاً.");
            return;
        }
        var peer = _btPeers[BluetoothList.SelectedIndex];
        StatusText.Text = L($"Probing {peer.Name} over Bluetooth RFCOMM…", $"جارٍ اختبار {peer.Name} عبر البلوتوث…");
        var res = await BluetoothControl.ProbeAsync(peer, TimeSpan.FromSeconds(6), CancellationToken.None);
        if (res.Ok)
        {
            var bat = res.Battery >= 0 ? L($" · Battery {res.Battery}%", $" · البطارية {res.Battery}%") : "";
            StatusText.Text = L(
                $"Verified PhoneCam device: {res.DeviceName}{bat}. Ready to Connect via BT!",
                $"تم التحقق من هاتف PhoneCam: {res.DeviceName}{bat}. جاهز للاتصال بالبلوتوث!");
        }
        else
        {
            StatusText.Text = L($"Probe failed for {peer.Name}: {res.Error}", $"فشل اختبار {peer.Name}: {res.Error}");
        }
    }

    private async void ConnectBluetoothSelected_Click(object sender, RoutedEventArgs e)
    {
        if (BluetoothList.SelectedIndex < 0 || BluetoothList.SelectedIndex >= _btPeers.Count)
        {
            StatusText.Text = L("Scan and select a Bluetooth device first.", "افحص البلوتوث واختر جهازاً أولاً.");
            return;
        }
        await ConnectViaBluetoothAsync(_btPeers[BluetoothList.SelectedIndex]);
    }

    private async Task ConnectViaBluetoothAsync(BluetoothPeer peer)
    {
        SetActivePage("dashboard");
        await StopSessionAsync(updateStatus: false, closeBluetooth: true);
        _userRequestedStop = false;

        StatusText.Text = L($"Connecting to {peer.Name} over Bluetooth RFCOMM…", $"جارٍ الاتصال بـ {peer.Name} عبر البلوتوث…");
        var bt = new ControlClient();
        var helloTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pairTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var netTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        string btDeviceId = $"bt-{peer.Name}";
        string btDeviceName = peer.Name;
        int ctrlPort = Protocol.ControlPort;
        int vidPort = Protocol.VideoPort;

        bt.MessageReceived += msg =>
        {
            if (!msg.TryGetProperty("type", out var tp)) return;
            var type = tp.GetString();
            switch (type)
            {
                case "hello_ack":
                    helloTcs.TrySetResult(msg);
                    break;
                case "pair_result":
                    pairTcs.TrySetResult(msg);
                    break;
                case "network_info":
                    netTcs.TrySetResult(msg);
                    HandleNetworkInfoMessage(msg);
                    break;
                case "device_status":
                    BeginOnUi(() => ApplyDeviceStatusJson(msg, allowStopIfStreamEnded: _control is not { IsConnected: true } && !_isBtVideoOnly));
                    break;
                case "bt_frame":
                    HandleBluetoothVideoFrame(msg);
                    break;
                case "pong":
                    if (msg.TryGetProperty("ts", out var tsP) && tsP.TryGetInt64(out var sentMs))
                        _lastRttMs = (int)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentMs);
                    break;
            }
        };
        bt.VideoFrameReceived += frame =>
        {
            if (!_isBtH264 || !_isStreaming || _isClosing) return;
            bool isCfg = frame.Type == Protocol.FrameTypeConfig;
            if (isCfg && H264SpsParser.TryParseResolution(frame.Payload, out int spsW, out int spsH) &&
                (spsW != _activeWidth || spsH != _activeHeight))
            {
                _activeWidth = spsW;
                _activeHeight = spsH;
                StartDecoder(spsW, spsH);
            }
            _decoder?.Feed(frame.Payload);
            _obs.Feed(frame.Type, frame.Keyframe, frame.Payload);
            _recorder.Feed(frame);
            Interlocked.Add(ref _bytesThisSecond, frame.Payload.Length);
        };
        bt.Disconnected += reason =>
        {
            helloTcs.TrySetException(new IOException(reason ?? "Bluetooth closed"));
            pairTcs.TrySetException(new IOException(reason ?? "Bluetooth closed"));
            netTcs.TrySetException(new IOException(reason ?? "Bluetooth closed"));
            BeginOnUi(() =>
            {
                if (ReferenceEquals(_btControl, bt))
                {
                    _btControl = null;
                    _activeBtPeer = null;
                    UpdateBluetoothSidebarUi();
                }
            });
        };

        try
        {
            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await bt.ConnectBluetoothAsync(peer.Id, connectCts.Token);
            _btControl = bt;
            _activeBtPeer = peer;
            UpdateBluetoothSidebarUi();

            await bt.HelloAsync();
            var helloAck = await WaitWithTimeoutAsync(helloTcs.Task, TimeSpan.FromSeconds(5), "hello_ack");
            if (helloAck.TryGetProperty("deviceId", out var idP) && idP.ValueKind == JsonValueKind.String)
                btDeviceId = idP.GetString() ?? btDeviceId;
            if (helloAck.TryGetProperty("deviceName", out var nmP) && nmP.ValueKind == JsonValueKind.String)
                btDeviceName = nmP.GetString() ?? btDeviceName;
            if (helloAck.TryGetProperty("controlPort", out var cpP) && cpP.TryGetInt32(out var cpV))
                ctrlPort = cpV;
            if (helloAck.TryGetProperty("videoPort", out var vpP) && vpP.TryGetInt32(out var vpV))
                vidPort = vpV;

            var savedToken = _db.GetPairingToken(btDeviceId);
            string? pairingCode = null;
            if (string.IsNullOrEmpty(savedToken) && PairingCodeCheck.IsChecked == true)
            {
                pairingCode = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
                PairingCodeText.Text = pairingCode;
                PairingCodeOverlay.Visibility = Visibility.Visible;
            }
            StatusText.Text = pairingCode is not null
                ? L($"Bluetooth connected to {btDeviceName}. Approve code {pairingCode} on your phone…", $"تم اتصال البلوتوث بـ {btDeviceName}. وافق على الرمز {pairingCode} في هاتفك…")
                : L($"Authenticating with {btDeviceName} over Bluetooth…", $"جارٍ التحقق من {btDeviceName} عبر البلوتوث…");

            await bt.PairAsync(savedToken, pairingCode);
            var pairRes = await WaitWithTimeoutAsync(pairTcs.Task, TimeSpan.FromSeconds(65), "pair_result");
            PairingCodeOverlay.Visibility = Visibility.Collapsed;

            bool approved = pairRes.TryGetProperty("approved", out var appP) && appP.GetBoolean();
            if (!approved)
            {
                StatusText.Text = L("Bluetooth pairing rejected on phone.", "تم رفض اقتران البلوتوث من الهاتف.");
                bt.Dispose();
                _btControl = null;
                _activeBtPeer = null;
                UpdateBluetoothSidebarUi();
                return;
            }

            if (pairRes.TryGetProperty("pairingToken", out var tokP) && tokP.ValueKind == JsonValueKind.String)
            {
                var issued = tokP.GetString();
                if (!string.IsNullOrEmpty(issued))
                {
                    savedToken = issued;
                    try { _db.SavePairingToken(btDeviceId, issued); } catch { }
                }
            }
            _lastPairedTokenForBtHandoff = savedToken;

            // Ask phone for prioritized Wi-Fi / USB-tether / Hotspot IP addresses over Bluetooth!
            await bt.GetNetworkInfoAsync();
            var netInfo = await WaitWithTimeoutAsync(netTcs.Task, TimeSpan.FromSeconds(6), "network_info");
            var candidates = BluetoothControl.ParseNetworkAddresses(netInfo);

            // Pick best reachable address (USB tethering > Hotspot > Wi-Fi > other)
            Protocol.NetworkAddress? chosen = null;
            foreach (var c in candidates)
            {
                StatusText.Text = L(
                    $"BT bootstrap: trying {c.Kind} ({c.Ip}:{ctrlPort})…",
                    $"التهيئة التلقائية بالبلوتوث: تجربة {c.Kind} ({c.Ip}:{ctrlPort})…");
                if (await ProbeTcpPortAsync(c.Ip, ctrlPort, TimeSpan.FromMilliseconds(1500)))
                {
                    chosen = c;
                    break;
                }
            }

            if (chosen is null)
            {
                // No reachable Wi-Fi / USB / Hotspot IP — start RAW BINARY H.264 over Bluetooth RFCOMM!
                // 512x288 (16:9, mod-16 aligned) @ 15 FPS ~450 kbps (~56 KB/s) with adaptive bitrate!
                var devBt = new PhoneDevice(btDeviceId, btDeviceName, "bluetooth", ctrlPort, vidPort, _lastBattery, new[] { "bluetooth" });
                _selected = devBt;
                _activeTransport = "bt-h264";
                _isBtVideoOnly = true;
                _isBtH264 = true;
                _isStreaming = true;
                _activeWidth = 512;
                _activeHeight = 288;
                _activeFps = 15;
                _activeKbps = 450;
                _streamStartedAt = DateTime.UtcNow;
                _lastFrameTickMs = Environment.TickCount64;
                _statsWindow = DateTime.UtcNow;
                _stalledShown = false;
                ConnectButton.IsEnabled = false;
                StopButton.IsEnabled = true;
                _obs.ResetCache();
                StartDecoder(512, 288);
                try { _db.UpsertDevice(devBt.DeviceId, devBt.DeviceName, "bluetooth"); } catch { }
                try { _activeHistoryId = _db.LogConnection(devBt.DeviceId, "bt-h264", "streaming"); } catch { }
                await bt.StartBtH264Async(512, 288, 15, 450);
                UpdateLiveBadge();
                UpdatePhoneTelemetryCard();
                var note = candidates.Count == 0
                    ? L("no Wi-Fi/Hotspot IP", "لا يوجد Wi-Fi أو نقطة اتصال")
                    : L($"phone IPs [{string.Join(", ", candidates.Select(c => c.Ip))}] unreachable",
                        $"عناوين الهاتف [{string.Join(", ", candidates.Select(c => c.Ip))}] غير قابلة للوصول");
                StatusText.Text = L(
                    $"● Bluetooth H.264 ({note}) — 512×288 @15 FPS adaptive. Enable Hotspot/Wi-Fi/USB for 1080p!",
                    $"● بث بلوتوث H.264 ({note}) — 512×288 @15 متكيّف. فعّل نقطة الاتصال أو Wi-Fi أو USB لجودة 1080p!");
                return;
            }

            var dev = new PhoneDevice(btDeviceId, btDeviceName, chosen.Ip, ctrlPort, vidPort, _lastBattery, new[] { chosen.Kind, "bluetooth" });
            _selected = dev;
            _activeTransport = $"bt+{chosen.Kind}";
            try { _db.UpsertDevice(dev.DeviceId, dev.DeviceName, dev.IpAddress); } catch { }
            await ConnectAndStartAsync(keepBluetoothAlive: true, transportOverride: $"bt+{chosen.Kind}");
        }
        catch (Exception ex)
        {
            PairingCodeOverlay.Visibility = Visibility.Collapsed;
            bt.Dispose();
            if (ReferenceEquals(_btControl, bt))
            {
                _btControl = null;
                _activeBtPeer = null;
                UpdateBluetoothSidebarUi();
            }
            StatusText.Text = L(
                $"Bluetooth connect failed: {BluetoothControl.FormatException(ex)}",
                $"فشل الاتصال بالبلوتوث: {BluetoothControl.FormatException(ex)}");
        }
    }

    private void HandleBluetoothVideoFrame(JsonElement msg)
    {
        if (!_isBtVideoOnly || _isClosing || _frozen) return;
        if (!msg.TryGetProperty("jpeg", out var jp) || jp.ValueKind != JsonValueKind.String) return;
        var b64 = jp.GetString();
        if (string.IsNullOrEmpty(b64)) return;

        // Decode, transform, and publish to shared memory OFF the UI thread for lowest latency!
        byte[] jpegBytes;
        try { jpegBytes = Convert.FromBase64String(b64); } catch { return; }

        Interlocked.Exchange(ref _lastFrameTickMs, Environment.TickCount64);
        Interlocked.Increment(ref _framesThisSecond);
        Interlocked.Add(ref _bytesThisSecond, jpegBytes.Length);

        try
        {
            using var ms = new MemoryStream(jpegBytes);
            var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var bgraSrc = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int w = bgraSrc.PixelWidth;
            int h = bgraSrc.PixelHeight;
            int stride = w * 4;
            var raw = new byte[stride * h];
            bgraSrc.CopyPixels(raw, stride, 0);

            var (txData, txW, txH) = ImageTransform.Apply(raw, w, h, EffectiveRotationDeg(), _mirror);
            _activeWidth = txW;
            _activeHeight = txH;

            if (!_privacyPaused)
            {
                var (shmData, shmW, shmH) = ImageTransform.FitWithinBounds(
                    txData, txW, txH, SharedMemoryOutput.MaxWidth, SharedMemoryOutput.MaxHeight);
                _shared?.WriteFrame(shmData, shmW, shmH);
            }

            lock (_latestFrameLock)
            {
                _latestSavedFrame = txData;
                _latestSavedW = txW;
                _latestSavedH = txH;
            }

            if (Interlocked.CompareExchange(ref _uiRenderQueued, 1, 0) == 0)
            {
                Interlocked.Exchange(ref _pendingFrame, new PendingFrame(txData, txW, txH));
                BeginOnUi(() =>
                {
                    try
                    {
                        var latest = Interlocked.Exchange(ref _pendingFrame, null);
                        if (latest is null || !_isBtVideoOnly || !_isStreaming || _isClosing || _frozen) return;
                        if (_bitmap is null || _bitmap.PixelWidth != latest.Width || _bitmap.PixelHeight != latest.Height)
                            _bitmap = new WriteableBitmap(latest.Width, latest.Height, 96, 96, PixelFormats.Bgra32, null);
                        _bitmap.WritePixels(new Int32Rect(0, 0, latest.Width, latest.Height), latest.Data, latest.Width * 4, 0);
                        PreviewImage.Source = _bitmap;
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _uiRenderQueued, 0);
                    }
                });
            }
        }
        catch { }
    }

    private void HandleNetworkInfoMessage(JsonElement msg)
    {
        var list = BluetoothControl.ParseNetworkAddresses(msg);
        if (list.Count > 0)
        {
            _latestBtAddresses = list;
            _latestBtBestIp = list[0].Ip;
        }
    }

    private static async Task<T> WaitWithTimeoutAsync<T>(Task<T> task, TimeSpan timeout, string label)
    {
        using var cts = new CancellationTokenSource(timeout);
        var delay = Task.Delay(Timeout.Infinite, cts.Token);
        var done = await Task.WhenAny(task, delay);
        if (done == task) return await task;
        throw new TimeoutException($"Timed out waiting for {label}");
    }

    private static async Task<bool> ProbeTcpPortAsync(string host, int port, TimeSpan timeout)
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            using var cts = new CancellationTokenSource(timeout);
            await tcp.ConnectAsync(host, port, cts.Token);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private async Task SendControlCommandAsync(Func<ControlClient, Task> action)
    {
        var primary = _control;
        if (primary is { IsConnected: true })
        {
            try { await action(primary); return; } catch { }
        }
        var backupBt = _btControl;
        if (backupBt is { IsConnected: true })
        {
            try { await action(backupBt); } catch { }
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        _userRequestedStop = false;
        _reconnectAttempts = 0;
        await ConnectAndStartAsync(keepBluetoothAlive: _btControl is { IsConnected: true });
    }

    private async Task ConnectAndStartAsync(bool keepBluetoothAlive = false, string? transportOverride = null)
    {
        if (_selected is null)
        {
            StatusText.Text = L(
                "Select a phone first (Discover Wi-Fi, Connect via Bluetooth, USB, or Devices > Manual IP).",
                "اختر هاتفاً أولاً (بحث Wi-Fi أو اتصال ذكي بالبلوتوث أو USB أو الأجهزة > IP يدوي).");
            return;
        }

        await StopSessionAsync(updateStatus: false, closeBluetooth: !keepBluetoothAlive);

        var presetIdx = Math.Clamp(QualityBox.SelectedIndex, 0, Protocol.Presets.Length - 1);
        var preset = Protocol.Presets[presetIdx];
        _activeWidth = preset.Width;
        _activeHeight = preset.Height;
        _activeFps = preset.Fps;
        _activeKbps = preset.BitrateKbps;
        _activeTransport = transportOverride ?? (_selected.IpAddress == "127.0.0.1" ? "usb" : "wifi");
        _lastRttMs = -1;
        _lastBattery = _selected.Battery;
        _lastTempC = null;
        _thermalWarning = false;
        ThermalBanner.Visibility = Visibility.Collapsed;
        _streamConfirmedByPhone = false;
        _hwAccelTriedAndFailed = false;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var selectedDev = _selected;
        ConnectButton.IsEnabled = false;
        StopButton.IsEnabled = true;

        try
        {
            var savedToken = _db.GetPairingToken(selectedDev.DeviceId) ?? _lastPairedTokenForBtHandoff;
            string? pairingCode = null;
            if (string.IsNullOrEmpty(savedToken) && PairingCodeCheck.IsChecked == true)
            {
                pairingCode = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
                PairingCodeText.Text = pairingCode;
                PairingCodeOverlay.Visibility = Visibility.Visible;
            }

            _control = new ControlClient();
            _control.MessageReceived += msg => HandleControlMessage(selectedDev, msg, ct);
            _control.Disconnected += reason =>
            {
                if (_isClosing || ct.IsCancellationRequested || _userRequestedStop) return;
                BeginOnUi(async () => await HandleUnexpectedDisconnectAsync(reason));
            };

            using var connectTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            StatusText.Text = L(
                $"Connecting to {selectedDev.DeviceName} ({selectedDev.IpAddress})…",
                $"جارٍ الاتصال بـ {selectedDev.DeviceName} ({selectedDev.IpAddress})…");
            await _control.ConnectAsync(selectedDev.IpAddress, selectedDev.ControlPort, connectTimeoutCts.Token);
            _activeHistoryId = _db.LogConnection(selectedDev.DeviceId, _activeTransport, "pairing");
            await _control.PairAsync(savedToken, pairingCode);
            StatusText.Text = pairingCode is not null
                ? L($"Keep PhoneCam Connect open on your phone and approve code {pairingCode}…", $"أبقِ PhoneCam Connect مفتوحاً في هاتفك ووافق على الرمز {pairingCode}…")
                : L($"Waiting for pairing response from {selectedDev.DeviceName}…", $"بانتظار رد الاقتران من {selectedDev.DeviceName}…");
        }
        catch (Exception ex)
        {
            await StopSessionAsync(updateStatus: false, closeBluetooth: !keepBluetoothAlive);
            StatusText.Text = L($"Connect failed: {ex.Message}", $"فشل الاتصال: {ex.Message}");
        }
    }

    private async Task HandleUnexpectedDisconnectAsync(string? reason)
    {
        if (_reconnecting || _userRequestedStop || _isClosing) return;

        bool canAutoReconnect = AutoReconnectCheck.IsChecked == true && _selected is not null && _reconnectAttempts < 5;
        if (!canAutoReconnect)
        {
            await StopSessionAsync(updateStatus: false, closeBluetooth: false);
            StatusText.Text = string.IsNullOrEmpty(reason)
                ? L("Phone disconnected.", "انقطع اتصال الهاتف.")
                : L($"Phone disconnected: {reason}", $"انقطع اتصال الهاتف: {reason}");
            return;
        }

        _reconnecting = true;
        try
        {
            await StopSessionAsync(updateStatus: false, closeBluetooth: false);
            _reconnectAttempts++;
            int delaySec = Math.Min(8, 1 << Math.Min(3, _reconnectAttempts - 1));
            var viaBt = _btControl is { IsConnected: true }
                ? L(" (BT backup active)", " (البلوتوث الاحتياطي نشط)")
                : "";
            StatusText.Text = L(
                $"Connection lost ({reason ?? "network blip"}). Reconnecting #{_reconnectAttempts} in {delaySec}s{viaBt}…",
                $"انقطع الاتصال ({reason ?? "تذبذب في الشبكة"}). إعادة المحاولة #{_reconnectAttempts} خلال {delaySec} ث{viaBt}…");
            await Task.Delay(TimeSpan.FromSeconds(delaySec));
            if (_userRequestedStop || _isClosing) return;

            // If Bluetooth backup is alive, refresh phone's IP address before reconnecting!
            if (_btControl is { IsConnected: true } && _selected is not null)
            {
                try
                {
                    await _btControl.GetNetworkInfoAsync();
                    await Task.Delay(400);
                    if (!string.IsNullOrEmpty(_latestBtBestIp))
                    {
                        foreach (var c in _latestBtAddresses)
                        {
                            if (await ProbeTcpPortAsync(c.Ip, _selected.ControlPort, TimeSpan.FromMilliseconds(1200)))
                            {
                                _selected = _selected with { IpAddress = c.Ip };
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            await ConnectAndStartAsync(keepBluetoothAlive: _btControl is { IsConnected: true }, transportOverride: _activeTransport);
        }
        finally
        {
            _reconnecting = false;
        }
    }

    private void HandleControlMessage(PhoneDevice dev, JsonElement msg, CancellationToken ct)
    {
        if (!msg.TryGetProperty("type", out var typeProp)) return;
        var type = typeProp.GetString();
        if (type == "pong" && msg.TryGetProperty("ts", out var tsProp) && tsProp.TryGetInt64(out var sentMs))
        {
            _lastRttMs = (int)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentMs);
            return;
        }
        if (type == "network_info")
        {
            HandleNetworkInfoMessage(msg);
            return;
        }

        BeginOnUi(async () =>
        {
            if (ct.IsCancellationRequested) return;
            if (type == "pair_result")
            {
                PairingCodeOverlay.Visibility = Visibility.Collapsed;
                bool ok = msg.TryGetProperty("approved", out var appProp) && appProp.GetBoolean();
                if (!ok)
                {
                    try { if (_activeHistoryId > 0) _db.UpdateConnectionResult(_activeHistoryId, "rejected", ended: true); } catch { }
                    _activeHistoryId = 0;
                    _userRequestedStop = true;
                    await StopSessionAsync(updateStatus: false, closeBluetooth: false);
                    StatusText.Text = L("Pairing rejected on phone.", "تم رفض الاقتران من الهاتف.");
                    return;
                }
                if (msg.TryGetProperty("deviceId", out var di) && di.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(di.GetString()))
                {
                    if (dev.DeviceId.StartsWith("manual-"))
                        dev = dev with { DeviceId = di.GetString()! };
                }
                if (msg.TryGetProperty("deviceName", out var dn) && dn.ValueKind == JsonValueKind.String)
                {
                    var realName = dn.GetString();
                    if (!string.IsNullOrWhiteSpace(realName))
                    {
                        var label = dev.DeviceId == "usb-phone" ? $"{realName} (USB)" : realName;
                        dev = dev with { DeviceName = label };
                        _selected = dev;
                        try { _db.UpsertDevice(dev.DeviceId, label, dev.IpAddress); } catch { }
                    }
                }
                if (msg.TryGetProperty("pairingToken", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    var tok = t.GetString();
                    if (!string.IsNullOrEmpty(tok))
                    {
                        _lastPairedTokenForBtHandoff = tok;
                        try { _db.SavePairingToken(dev.DeviceId, tok); } catch { }
                    }
                }
                _reconnectAttempts = 0;
                try { if (_activeHistoryId > 0) _db.UpdateConnectionResult(_activeHistoryId, "streaming"); } catch { }
                await StartStreamingAsync(dev, _activeWidth, _activeHeight, _activeFps, _activeKbps, ct);
            }
            else if (type == "device_status")
            {
                ApplyDeviceStatusJson(msg, allowStopIfStreamEnded: true);
            }
            else if (type == "error")
            {
                var errMsg = msg.TryGetProperty("message", out var mp) ? mp.GetString() : "error";
                StatusText.Text = L($"Phone error: {errMsg}", $"خطأ من الهاتف: {errMsg}");
            }
        });
    }

    private async void ApplyDeviceStatusJson(JsonElement msg, bool allowStopIfStreamEnded)
    {
        if (msg.TryGetProperty("battery", out var b) && b.TryGetInt32(out var bv))
            _lastBattery = bv;
        if (msg.TryGetProperty("temperatureC", out var tmp) && tmp.TryGetDouble(out var tv))
            _lastTempC = tv;
        if (msg.TryGetProperty("thermalWarning", out var tw) && (tw.ValueKind == JsonValueKind.True || tw.ValueKind == JsonValueKind.False))
            _thermalWarning = tw.GetBoolean();
        else if (_lastTempC.HasValue)
            _thermalWarning = _lastTempC.Value >= 42.0;

        ThermalBanner.Visibility = _thermalWarning ? Visibility.Visible : Visibility.Collapsed;
        if (_thermalWarning && _lastTempC.HasValue)
            ThermalBannerText.Text = L($"⚠ Phone hot: {_lastTempC.Value:0.0}°C", $"⚠ حرارة الهاتف مرتفعة: {_lastTempC.Value:0.0}°C");

        if (msg.TryGetProperty("droppedFrames", out var df) && df.TryGetInt64(out var dfv))
            _droppedFrames = dfv;

        if (msg.TryGetProperty("rotationDeg", out var rotP) && rotP.TryGetInt32(out var rv))
        {
            if (_phoneRotationDeg != rv)
            {
                _phoneRotationDeg = rv;
                UpdateTransformButtons();
            }
        }

        if (msg.TryGetProperty("hasFlash", out var hf) && (hf.ValueKind == JsonValueKind.True || hf.ValueKind == JsonValueKind.False))
        {
            _phoneHasFlash = hf.GetBoolean();
            FlashBox.IsEnabled = _phoneHasFlash;
        }

        // Sync phone-side changes (camera/flash/zoom/ev/wb/af) back to UI cleanly without echo loops
        _loadingSettings = true;
        _suppressCameraControlEvents = true;
        try
        {
            if (msg.TryGetProperty("flash", out var fl) && (fl.ValueKind == JsonValueKind.True || fl.ValueKind == JsonValueKind.False))
                FlashBox.IsChecked = fl.GetBoolean();
            if (msg.TryGetProperty("camera", out var camP) && camP.ValueKind == JsonValueKind.String)
                FrontCameraBox.IsChecked = camP.GetString() == "front";

            if (msg.TryGetProperty("minZoom", out var mnZ) && mnZ.TryGetDouble(out var minZv))
                ZoomSlider.Minimum = Math.Max(0.5, minZv);
            if (msg.TryGetProperty("maxZoom", out var mxZ) && mxZ.TryGetDouble(out var maxZv))
                ZoomSlider.Maximum = Math.Max(ZoomSlider.Minimum + 0.1, Math.Min(12.0, maxZv));
            if (msg.TryGetProperty("zoom", out var zP) && zP.TryGetDouble(out var zv))
            {
                ZoomSlider.Value = Math.Clamp(zv, ZoomSlider.Minimum, ZoomSlider.Maximum);
                ZoomValueText.Text = $"{zv:0.0}x";
            }

            if (msg.TryGetProperty("minExposureEv", out var mnE) && mnE.TryGetInt32(out var minEv))
                EvSlider.Minimum = minEv;
            if (msg.TryGetProperty("maxExposureEv", out var mxE) && mxE.TryGetInt32(out var maxEv))
                EvSlider.Maximum = Math.Max(EvSlider.Minimum, maxEv);
            if (msg.TryGetProperty("exposureEv", out var evP) && evP.TryGetInt32(out var evV))
            {
                EvSlider.Value = Math.Clamp(evV, EvSlider.Minimum, EvSlider.Maximum);
                EvValueText.Text = evV > 0 ? $"+{evV}" : evV.ToString();
            }

            if (msg.TryGetProperty("wbMode", out var wbP) && wbP.ValueKind == JsonValueKind.String)
            {
                var idx = Array.IndexOf(Protocol.WbModes, wbP.GetString());
                if (idx >= 0) WbBox.SelectedIndex = idx;
            }
            if (msg.TryGetProperty("afMode", out var afP) && afP.ValueKind == JsonValueKind.String)
                AfLockCheck.IsChecked = afP.GetString() == "locked";
        }
        finally
        {
            _suppressCameraControlEvents = false;
            _loadingSettings = false;
        }

        // Complete pending resolution change ONLY when phone confirms new geometry!
        if (_pendingDecoderSize is { } pending &&
            msg.TryGetProperty("width", out var wP) && wP.TryGetInt32(out var pw) &&
            msg.TryGetProperty("height", out var hP) && hP.TryGetInt32(out var ph) &&
            pw == pending.W && ph == pending.H)
        {
            _pendingDecoderSize = null;
            _activeWidth = pw;
            _activeHeight = ph;
            StartDecoder(pw, ph);
        }

        if (allowStopIfStreamEnded && msg.TryGetProperty("streaming", out var strProp))
        {
            if (strProp.GetBoolean())
            {
                _streamConfirmedByPhone = true;
            }
            else if (_isStreaming && _streamConfirmedByPhone)
            {
                _userRequestedStop = true;
                await StopSessionAsync(updateStatus: false, closeBluetooth: false);
                StatusText.Text = L("Stopped from phone.", "تم إيقاف البث من الهاتف.");
            }
        }
        UpdatePhoneTelemetryCard();
    }

    private async Task StartStreamingAsync(PhoneDevice dev, int w, int h, int fps, int kbps, CancellationToken ct)
    {
        if (_control is null) return;
        try
        {
            _obs.ResetCache();
            StartDecoder(w, h);
            await _control.ConfigureAsync(
                FrontCameraBox.IsChecked == true ? "front" : "back",
                w, h, fps, kbps, FlashBox.IsChecked == true);

            var receiver = new VideoReceiver();
            receiver.FrameReceived += frame =>
            {
                bool isCfg = frame.Type == Protocol.FrameTypeConfig;
                if (isCfg)
                {
                    _waitingForConfigAfterSwitch = false;
                    if (H264SpsParser.TryParseResolution(frame.Payload, out int spsW, out int spsH) &&
                        (spsW != _activeWidth || spsH != _activeHeight))
                    {
                        _pendingDecoderSize = null;
                        _activeWidth = spsW;
                        _activeHeight = spsH;
                        StartDecoder(spsW, spsH);
                    }
                    else if (_pendingDecoderSize is { } pending)
                    {
                        _pendingDecoderSize = null;
                        _activeWidth = pending.W;
                        _activeHeight = pending.H;
                        StartDecoder(pending.W, pending.H);
                    }
                }
                else if (_waitingForConfigAfterSwitch)
                {
                    // Discard stale old-resolution frames until fresh SPS/PPS arrives after switching presets!
                    return;
                }
                _decoder?.Feed(frame.Payload);
                _obs.Feed(frame.Type, frame.Keyframe, frame.Payload);
                _recorder.Feed(frame);
                Interlocked.Add(ref _bytesThisSecond, frame.Payload.Length);
            };
            receiver.Disconnected += reason =>
            {
                if (_isClosing || ct.IsCancellationRequested || _userRequestedStop) return;
                BeginOnUi(async () => await HandleUnexpectedDisconnectAsync(reason));
            };
            _videoTask = receiver.RunAsync(dev.IpAddress, dev.VideoPort, ct);
            await _control.StartStreamAsync();

            _isStreaming = true;
            _stalledShown = false;
            _streamStartedAt = DateTime.UtcNow;
            _lastFrameTickMs = Environment.TickCount64;
            _statsWindow = DateTime.UtcNow;
            UpdateLiveBadge();
            UpdatePhoneTelemetryCard();
            StatusText.Text = L(
                $"Streaming from {dev.DeviceName} ({_activeTransport.ToUpperInvariant()}). Choose 'PhoneCam Connect' in Zoom/Meet/Teams/OBS.",
                $"جارٍ البث من {dev.DeviceName} ({_activeTransport.ToUpperInvariant()}). اختر 'PhoneCam Connect' في Zoom/Meet/Teams/OBS.");
        }
        catch (Exception ex)
        {
            await StopSessionAsync(updateStatus: false, closeBluetooth: false);
            StatusText.Text = L($"Stream start error: {ex.Message}", $"خطأ في بدء البث: {ex.Message}");
        }
    }

    private void StartDecoder(int w, int h)
    {
        lock (_decoderLock)
        {
            _decoder?.Dispose();
            var customFfmpeg = _cachedFfmpegPath;
            bool tryHw = _cachedHwDecode && !_hwAccelTriedAndFailed;

            var dec = new FfmpegDecoder();
            dec.ErrorOccurred += err => BeginOnUi(() => StatusText.Text = L($"Decoder: {err}", $"مفكّك الفيديو: {err}"));
            dec.DecoderExited += failedEarly =>
            {
                if (!_isStreaming || _isClosing || _userRequestedStop) return;
                if (tryHw && failedEarly)
                {
                    _hwAccelTriedAndFailed = true;
                    BeginOnUi(() =>
                    {
                        StatusText.Text = L(
                            "DXVA2 hardware decode unavailable — falling back to CPU decoder.",
                            "فك التشفير بالهاردوير DXVA2 غير متاح — تم الرجوع للمعالج.");
                        StartDecoder(w, h);
                        _ = SendControlCommandAsync(c => c.RequestKeyframeAsync());
                    });
                }
            };
            dec.BgraFrame += (pooledBgra, width, height) =>
            {
            Interlocked.Exchange(ref _lastFrameTickMs, Environment.TickCount64);
            Interlocked.Increment(ref _framesThisSecond);

            if (_frozen) return;

            int bytes = width * height * 4;
            // Apply live rotation/mirror once on decoder thread for BOTH virtual camera & preview.
            int rot = EffectiveRotationDeg();
            byte[] txData;
            int txW, txH;
            if (rot == 0 && !_mirror)
            {
                // Avoid allocating 8.3 MB per frame on the common identity path!
                if (_uiBuffer is null || _uiBuffer.Length < bytes)
                    _uiBuffer = new byte[bytes];
                Buffer.BlockCopy(pooledBgra, 0, _uiBuffer, 0, bytes);
                txData = _uiBuffer;
                txW = width;
                txH = height;
            }
            else
            {
                (txData, txW, txH) = ImageTransform.Apply(pooledBgra, width, height, rot, _mirror);
            }

            if (!_privacyPaused)
            {
                var (shmData, shmW, shmH) = ImageTransform.FitWithinBounds(
                    txData, txW, txH, SharedMemoryOutput.MaxWidth, SharedMemoryOutput.MaxHeight);
                _shared?.WriteFrame(shmData, shmW, shmH);
            }

            // Retain latest frame safely for PNG snapshot clicks (only copy when dimensions match).
            lock (_latestFrameLock)
            {
                int need = txW * txH * 4;
                if (_latestSavedFrame is null || _latestSavedFrame.Length != need)
                    _latestSavedFrame = new byte[need];
                Buffer.BlockCopy(txData, 0, _latestSavedFrame, 0, need);
                _latestSavedW = txW;
                _latestSavedH = txH;
            }

            // Coalesce preview rendering to the latest frame only (zero UI thread backlog).
            if (Interlocked.CompareExchange(ref _uiRenderQueued, 1, 0) == 0)
            {
                int copyLen = txW * txH * 4;
                var frameCopy = System.Buffers.ArrayPool<byte>.Shared.Rent(copyLen);
                Buffer.BlockCopy(txData, 0, frameCopy, 0, copyLen);
                Interlocked.Exchange(ref _pendingFrame, new PendingFrame(frameCopy, txW, txH));

                BeginOnUi(() =>
                {
                    PendingFrame? latest = null;
                    try
                    {
                        latest = Interlocked.Exchange(ref _pendingFrame, null);
                        if (latest is null || _isClosing || !_isStreaming) return;
                        if (_bitmap is null || _bitmap.PixelWidth != latest.Width || _bitmap.PixelHeight != latest.Height)
                            _bitmap = new WriteableBitmap(latest.Width, latest.Height, 96, 96, PixelFormats.Bgra32, null);
                        _bitmap.WritePixels(new Int32Rect(0, 0, latest.Width, latest.Height), latest.Data, latest.Width * 4, 0);
                        PreviewImage.Source = _bitmap;
                    }
                    finally
                    {
                        if (latest is not null)
                            System.Buffers.ArrayPool<byte>.Shared.Return(latest.Data);
                        Interlocked.Exchange(ref _uiRenderQueued, 0);
                    }
                });
            }
        };
            dec.Start(w, h, customFfmpeg, tryHw);
            _decoder = dec;
        }
    }

    private async void LiveConfigControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsInitialized || QualityBox is null || FrontCameraBox is null || FlashBox is null)
            return;
        var idx = Math.Clamp(QualityBox.SelectedIndex, 0, Protocol.Presets.Length - 1);
        SaveSettingSafe("preset_index", idx.ToString());
        SaveSettingSafe("front_camera", FrontCameraBox.IsChecked == true ? "1" : "0");
        SaveSettingSafe("flash", FlashBox.IsChecked == true ? "1" : "0");

        if (!_isStreaming) return;

        var preset = Protocol.Presets[idx];
        bool sizeChanged = preset.Width != _activeWidth || preset.Height != _activeHeight;
        _activeFps = preset.Fps;
        _activeKbps = preset.BitrateKbps;

        if (sizeChanged)
        {
            // Defer FFmpeg decoder restart AND drop stale old-res frames until fresh SPS/PPS arrives
            _waitingForConfigAfterSwitch = true;
            _pendingDecoderSize = (preset.Width, preset.Height);
            _pendingDecoderDeadlineMs = Environment.TickCount64 + 1500;
        }

        await SendControlCommandAsync(c => c.ConfigureAsync(
            FrontCameraBox.IsChecked == true ? "front" : "back",
            preset.Width, preset.Height, preset.Fps, preset.BitrateKbps,
            FlashBox.IsChecked == true));
    }

    private async void CameraControlSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressCameraControlEvents || !IsInitialized || ZoomValueText is null || EvValueText is null) return;
        ZoomValueText.Text = $"{ZoomSlider.Value:0.0}x";
        int ev = (int)Math.Round(EvSlider.Value);
        EvValueText.Text = ev > 0 ? $"+{ev}" : ev.ToString();
        if (!_isStreaming) return;
        await SendControlCommandAsync(c => c.CameraControlAsync(
            zoom: ReferenceEquals(sender, ZoomSlider) ? ZoomSlider.Value : null,
            exposureEv: ReferenceEquals(sender, EvSlider) ? ev : null));
    }

    private async void WbBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCameraControlEvents || !IsInitialized || !_isStreaming || WbBox is null) return;
        var idx = Math.Clamp(WbBox.SelectedIndex, 0, Protocol.WbModes.Length - 1);
        await SendControlCommandAsync(c => c.CameraControlAsync(wbMode: Protocol.WbModes[idx]));
    }

    private async void AfLock_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressCameraControlEvents || !IsInitialized || !_isStreaming) return;
        var mode = AfLockCheck.IsChecked == true ? "locked" : "auto";
        await SendControlCommandAsync(c => c.CameraControlAsync(afMode: mode));
    }

    private async void Focus_Click(object sender, RoutedEventArgs e)
    {
        if (!_isStreaming) return;
        await SendControlCommandAsync(c => c.CameraControlAsync(triggerFocus: true));
    }

    private void SettingControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsInitialized || ObsRelayCheck is null || AutoDiscoverCheck is null ||
            PairingCodeCheck is null || AutoReconnectCheck is null || HwDecodeCheck is null || AutoRotateCheck is null)
            return;
        _obs.Enabled = ObsRelayCheck.IsChecked == true;
        SaveSettingSafe("obs_relay", _obs.Enabled ? "1" : "0");
        SaveSettingSafe("auto_discover", AutoDiscoverCheck.IsChecked == true ? "1" : "0");
        SaveSettingSafe("auto_reconnect", AutoReconnectCheck.IsChecked == true ? "1" : "0");
        SaveSettingSafe("use_pairing_code", PairingCodeCheck.IsChecked == true ? "1" : "0");
        _cachedHwDecode = HwDecodeCheck.IsChecked == true;
        _autoRotate = AutoRotateCheck.IsChecked == true;
        SaveSettingSafe("hw_decode", _cachedHwDecode ? "1" : "0");
        SaveSettingSafe("auto_rotate", _autoRotate ? "1" : "0");
        UpdateTransformButtons();
    }

    private void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isStreaming) return;

        // Safety fallback if phone ack for resolution change never arrived within 1.5s
        if (_pendingDecoderSize is { } pending && Environment.TickCount64 > _pendingDecoderDeadlineMs)
        {
            _pendingDecoderSize = null;
            _waitingForConfigAfterSwitch = false;
            _activeWidth = pending.W;
            _activeHeight = pending.H;
            StartDecoder(pending.W, pending.H);
        }

        var now = DateTime.UtcNow;
        var elapsedSec = (now - _statsWindow).TotalSeconds;
        if (elapsedSec >= 0.9)
        {
            var frames = Interlocked.Exchange(ref _framesThisSecond, 0);
            var bytes = Interlocked.Exchange(ref _bytesThisSecond, 0);
            _measuredFps = (int)Math.Round(frames / elapsedSec);
            _measuredMbps = (bytes * 8.0) / (elapsedSec * 1_000_000.0);
            _statsWindow = now;
        }

        var stalled = (Environment.TickCount64 - Interlocked.Read(ref _lastFrameTickMs)) > 3000;
        if (stalled)
        {
            var nowMs = Environment.TickCount64;
            if (nowMs - _lastKeyframeRequestMs > 2500)
            {
                _lastKeyframeRequestMs = nowMs;
                _ = SendControlCommandAsync(c => c.RequestKeyframeAsync());
            }
            if (!_stalledShown)
            {
                _stalledShown = true;
                StatusText.Text = L(
                    "Stream stalled — requested keyframe. Keep PhoneCam Connect open on your phone.",
                    "توقف البث مؤقتاً — تم طلب إطار مفتاحي. أبقِ PhoneCam Connect مفتوحاً في هاتفك.");
            }
        }
        else if (_stalledShown)
        {
            _stalledShown = false;
            StatusText.Text = L(
                $"Streaming from {_selected?.DeviceName ?? "phone"}.",
                $"جارٍ البث من {_selected?.DeviceName ?? "الهاتف"}.");
        }

        UpdateLiveBadge(stalled);
        MetricResolution.Text = $"{_activeWidth}x{_activeHeight}";
        MetricFps.Text = $"{_measuredFps}";
        MetricLatency.Text = _lastRttMs >= 0 ? $"{_lastRttMs} ms" : "—";
        MetricBitrate.Text = $"{_measuredMbps:0.0} Mbps";
        var latText = _lastRttMs >= 0 ? $" · {_lastRttMs} ms" : "";
        var dropText = _droppedFrames > 0 ? L($" · drop {_droppedFrames}", $" · فُقد {_droppedFrames}") : "";
        var hwText = _decoder?.UsingHardwareAccel == true ? " · DXVA2" : "";
        var fpsLbl = L("FPS", "إطار/ث");
        StatsText.Text = $"{_activeWidth}x{_activeHeight} · {_measuredFps} {fpsLbl}{latText} · {_measuredMbps:0.0} Mbps{dropText}{hwText} · OBS :{Protocol.ObsUdpPort}";

        var pingClient = (_control is { IsConnected: true }) ? _control : _btControl;
        if (pingClient is { IsConnected: true })
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (nowMs - _lastPingSentMs >= 1500)
            {
                _lastPingSentMs = nowMs;
                _ = pingClient.PingAsync(nowMs);
            }
        }
    }

    private void UpdateLiveBadge(bool stalled = false)
    {
        if (_isStreaming && _isBtVideoOnly)
        {
            var dur = DateTime.UtcNow - _streamStartedAt;
            LiveBadgeBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#173847"));
            LiveBadgeText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7CE8FF"));
            var tag = _isBtH264 ? L("● BT H.264", "● بلوتوث H.264") : L("● BT VIDEO", "● فيديو بلوتوث");
            LiveBadgeText.Text = $"{tag}  {(int)dur.TotalMinutes:00}:{dur.Seconds:00}";
        }
        else if (_isStreaming && _privacyPaused)
        {
            LiveBadgeBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#173847"));
            LiveBadgeText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7CE8FF"));
            LiveBadgeText.Text = L("⏸ PRIVACY", "⏸ خصوصية");
        }
        else if (_isStreaming && stalled)
        {
            LiveBadgeBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B45309"));
            LiveBadgeText.Foreground = Brushes.White;
            LiveBadgeText.Text = L("⚠ STALLED", "⚠ متوقف");
        }
        else if (_isStreaming)
        {
            var dur = DateTime.UtcNow - _streamStartedAt;
            LiveBadgeBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E5484D"));
            LiveBadgeText.Foreground = Brushes.White;
            LiveBadgeText.Text = $"{L("● LIVE", "● مباشر")}  {(int)dur.TotalMinutes:00}:{dur.Seconds:00}";
        }
        else
        {
            LiveBadgeBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E2A31"));
            LiveBadgeText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B7C7CF"));
            LiveBadgeText.Text = L("STANDBY", "استعداد");
        }
    }

    private void UpdatePhoneTelemetryCard()
    {
        if (_selected is null || (!_isStreaming && _control is null && _btControl is null))
        {
            PhoneCardTitle.Text = L("No phone connected", "لا يوجد هاتف متصل");
            PhoneCardMeta.Text = L("Battery: —   Temp: —   Transport: —", "البطارية: —   الحرارة: —   الاتصال: —");
            return;
        }
        PhoneCardTitle.Text = _selected.DeviceName;
        var bat = _lastBattery >= 0 ? $"{_lastBattery}%" : "—";
        var temp = _lastTempC.HasValue ? $"{_lastTempC.Value:0.0}°C" : "—";
        var btSuffix = (_btControl is { IsConnected: true } && !_activeTransport.Contains("bt", StringComparison.OrdinalIgnoreCase)) ? " + BT" : "";
        PhoneCardMeta.Text = L(
            $"Battery: {bat}   Temp: {temp}   Transport: {_activeTransport.ToUpperInvariant()}{btSuffix}",
            $"البطارية: {bat}   الحرارة: {temp}   الاتصال: {_activeTransport.ToUpperInvariant()}{btSuffix}");
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        _userRequestedStop = true;
        await StopSessionAsync(updateStatus: true, closeBluetooth: true);
    }

    private async Task StopSessionAsync(bool updateStatus, bool closeBluetooth)
    {
        _isStreaming = false;
        var wasBtVideo = _isBtVideoOnly;
        var wasBtH264 = _isBtH264;
        _isBtVideoOnly = false;
        _isBtH264 = false;
        _pendingDecoderSize = null;
        _waitingForConfigAfterSwitch = false;
        PairingCodeOverlay.Visibility = Visibility.Collapsed;

        _recorder.Stop();
        var ctrl = _control;
        _control = null;
        if (ctrl is not null)
        {
            try { if (ctrl.IsConnected) await ctrl.StopStreamAsync(); } catch { }
            ctrl.Dispose();
        }
        if (wasBtH264 && _btControl is { IsConnected: true })
        {
            try { await _btControl.StopBtH264Async(); } catch { }
        }
        else if (wasBtVideo && _btControl is { IsConnected: true })
        {
            try { await _btControl.StopBtVideoAsync(); } catch { }
        }
        else if (closeBluetooth && _btControl is { IsConnected: true })
        {
            try { await _btControl.StopStreamAsync(); } catch { }
        }

        if (closeBluetooth)
        {
            var bt = _btControl;
            _btControl = null;
            _activeBtPeer = null;
            bt?.Dispose();
            UpdateBluetoothSidebarUi();
        }

        try { _cts?.Cancel(); } catch { }
        if (_videoTask is not null)
        {
            try { await Task.WhenAny(_videoTask, Task.Delay(500)); } catch { }
            _videoTask = null;
        }
        _cts?.Dispose();
        _cts = null;

        _decoder?.Dispose();
        _decoder = null;
        _shared?.Clear();
        PreviewImage.Source = null;
        _bitmap = null;

        if (_activeHistoryId > 0)
        {
            try { _db.UpdateConnectionResult(_activeHistoryId, "stopped", ended: true); } catch { }
            _activeHistoryId = 0;
        }

        _measuredFps = 0;
        _measuredMbps = 0;
        _lastRttMs = -1;
        _droppedFrames = 0;
        _stalledShown = false;
        _privacyPaused = false;
        _frozen = false;
        _thermalWarning = false;
        PrivacyOverlay.Visibility = Visibility.Collapsed;
        ThermalBanner.Visibility = Visibility.Collapsed;
        _phoneHasFlash = true;
        FlashBox.IsEnabled = true;

        var droppedPending = Interlocked.Exchange(ref _pendingFrame, null);
        if (droppedPending is not null)
            System.Buffers.ArrayPool<byte>.Shared.Return(droppedPending.Data);

        Interlocked.Exchange(ref _uiRenderQueued, 0);
        Interlocked.Exchange(ref _framesThisSecond, 0);
        Interlocked.Exchange(ref _bytesThisSecond, 0);

        ConnectButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        UpdateLiveBadge();
        UpdateMediaButtons();
        UpdatePhoneTelemetryCard();
        MetricResolution.Text = "—";
        MetricFps.Text = "—";
        MetricLatency.Text = "—";
        MetricBitrate.Text = "—";
        StatsText.Text = L("No stream yet — connect a phone to start.", "لا يوجد بث بعد — اتصل بهاتف للبدء.");
        if (updateStatus) StatusText.Text = L("Stopped.", "تم إيقاف البث.");
    }

    // Devices page handlers
    private void UseSavedDevice_Click(object sender, RoutedEventArgs e)
    {
        if (SavedDevicesList.SelectedIndex < 0 || SavedDevicesList.SelectedIndex >= _savedDevices.Count) return;
        var s = _savedDevices[SavedDevicesList.SelectedIndex];
        _selected = new PhoneDevice(s.DeviceId, s.Name, s.LastIp, Protocol.ControlPort, Protocol.VideoPort, -1, new[] { "wifi" });
        SetActivePage("dashboard");
        StatusText.Text = L(
            $"Selected saved device {s.Name} ({s.LastIp}). Click Connect + Start Streaming.",
            $"تم اختيار الجهاز المحفوظ {s.Name} ({s.LastIp}). اضغط اتصال + بدء البث.");
    }

    private void RevokeSavedToken_Click(object sender, RoutedEventArgs e)
    {
        if (SavedDevicesList.SelectedIndex < 0 || SavedDevicesList.SelectedIndex >= _savedDevices.Count) return;
        var s = _savedDevices[SavedDevicesList.SelectedIndex];
        _db.DeletePairingToken(s.DeviceId);
        RefreshDevicesAndHistory();
        StatusText.Text = L(
            $"Cleared pairing token for {s.Name}. Next connect requires phone approval.",
            $"تم إلغاء اقتران {s.Name}. سيتطلب الاتصال القادم موافقة الهاتف.");
    }

    private void DeleteSavedDevice_Click(object sender, RoutedEventArgs e)
    {
        if (SavedDevicesList.SelectedIndex < 0 || SavedDevicesList.SelectedIndex >= _savedDevices.Count) return;
        var s = _savedDevices[SavedDevicesList.SelectedIndex];
        _db.DeleteDevice(s.DeviceId);
        RefreshDevicesAndHistory();
        StatusText.Text = L($"Removed {s.Name}.", $"تم حذف {s.Name}.");
    }

    private void ManualIp_Click(object sender, RoutedEventArgs e)
    {
        var ipText = ManualIpBox.Text.Trim();
        if (!IPAddress.TryParse(ipText, out _))
        {
            StatusText.Text = L($"Invalid IP address: {ipText}", $"عنوان IP غير صالح: {ipText}");
            return;
        }
        var id = $"manual-{ipText}";
        _selected = new PhoneDevice(id, L($"Phone ({ipText})", $"هاتف ({ipText})"), ipText, Protocol.ControlPort, Protocol.VideoPort, -1, new[] { "wifi" });
        try { _db.UpsertDevice(id, _selected.DeviceName, ipText); } catch { }
        SetActivePage("dashboard");
        StatusText.Text = L($"Selected {ipText}. Click Connect + Start Streaming.", $"تم اختيار {ipText}. اضغط اتصال + بدء البث.");
    }

    private void OpenBluetoothSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = L($"Could not open Bluetooth settings: {ex.Message}", $"تعذّر فتح إعدادات البلوتوث: {ex.Message}");
        }
    }

    private void RefreshHistory_Click(object sender, RoutedEventArgs e) => RefreshDevicesAndHistory();

    // Settings page handlers
    private void SaveFfmpegPath_Click(object sender, RoutedEventArgs e)
    {
        var trimmed = FfmpegPathBox.Text.Trim();
        _cachedFfmpegPath = string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
        SaveSettingSafe("ffmpeg_path", trimmed);
        UpdateFfmpegUi();
    }

    private void RecheckVcam_Click(object sender, RoutedEventArgs e) => UpdateVirtualCameraUi();

    private async void RegisterVcam_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = await VirtualCameraHelper.RegisterVirtualCameraElevatedAsync();
        StatusText.Text = msg;
        UpdateVirtualCameraUi();
    }

    private async void AddFirewall_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = await VirtualCameraHelper.AddFirewallRulesElevatedAsync();
        StatusText.Text = msg;
    }

    private void OpenFilterFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = VirtualCameraHelper.FindDirectShowDirectory();
        if (dir is null || !Directory.Exists(dir))
        {
            StatusText.Text = L("DirectShow folder not found beside application.", "مجلد DirectShow غير موجود بجانب التطبيق.");
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _db.ClearConnectionHistory();
            RefreshDevicesAndHistory();
            StatusText.Text = L("Connection history cleared.", "تم مسح سجل الاتصالات.");
        }
        catch (Exception ex)
        {
            StatusText.Text = L($"Failed to clear history: {ex.Message}", $"فشل مسح السجل: {ex.Message}");
        }
    }

    private void BeginOnUi(Action action)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(action);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isClosing = true;
        _userRequestedStop = true;
        _telemetryTimer?.Stop();
        _tray.Dispose();
        _recorder.Dispose();
        try { _control?.Dispose(); } catch { }
        try { _btControl?.Dispose(); } catch { }
        try { _cts?.Cancel(); } catch { }
        _decoder?.Dispose();
        _obs.Dispose();
        _shared?.Dispose();
        if (_activeHistoryId > 0)
        {
            try { _db.UpdateConnectionResult(_activeHistoryId, "closed", ended: true); } catch { }
        }
    }
}
