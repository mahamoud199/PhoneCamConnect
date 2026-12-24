using System.Windows;

namespace PhoneCamConnect.Services;

/// Lightweight English / Arabic localization dictionary with RTL support.
public static class Localization
{
    public static string CurrentLanguage { get; set; } = "en";
    public static bool IsArabic => string.Equals(CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);
    public static FlowDirection Direction => IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    private static readonly Dictionary<string, (string En, string Ar)> Strings = new()
    {
        ["nav_dashboard"] = ("Dashboard", "لوحة التحكم"),
        ["nav_devices"] = ("Devices", "الأجهزة"),
        ["nav_settings"] = ("Settings", "الإعدادات"),
        ["title_dashboard"] = ("Live Stream Dashboard", "لوحة البث المباشر"),
        ["title_devices"] = ("Devices & History", "الأجهزة والسجل"),
        ["title_settings"] = ("Settings & Diagnostics", "الإعدادات والتشخيص"),
        ["vcam_label"] = ("VIRTUAL CAMERA", "الكاميرا الافتراضية"),
        ["open_filter_folder"] = ("Open Filter Folder", "فتح مجلد الفلتر"),
        ["register_vcam"] = ("Register Virtual Camera", "تسجيل الكاميرا الافتراضية"),
        ["metric_res"] = ("RESOLUTION", "الدقة"),
        ["metric_fps"] = ("MEASURED FPS", "الإطارات/ث"),
        ["metric_rtt"] = ("RTT LATENCY", "زمن الاستجابة"),
        ["metric_bitrate"] = ("BITRATE", "معدل البت"),
        ["standby"] = ("STANDBY", "استعداد"),
        ["frozen"] = ("FROZEN", "مجمّد"),
        ["privacy_on"] = ("PRIVACY", "خصوصية"),
        ["stalled"] = ("STALLED", "متوقف"),
        ["discover"] = ("Discover phones", "البحث عن هواتف"),
        ["connect_usb"] = ("Connect via USB (auto)", "اتصال USB تلقائي"),
        ["connect_start"] = ("Connect + Start Streaming", "اتصال + بدء البث"),
        ["stop"] = ("Stop", "إيقاف"),
        ["snapshot"] = ("Snapshot", "لقطة"),
        ["record"] = ("Record", "تسجيل"),
        ["stop_rec"] = ("Stop Rec", "إيقاف التسجيل"),
        ["freeze"] = ("Freeze", "تجميد"),
        ["privacy"] = ("Privacy", "خصوصية"),
        ["grid"] = ("Grid", "شبكة"),
        ["rotate"] = ("Rotate", "تدوير"),
        ["mirror"] = ("Mirror", "عكس"),
        ["tab_connect"] = ("Connect", "الاتصال"),
        ["tab_camera"] = ("Camera", "الكاميرا"),
        ["tab_adjust"] = ("Adjust", "الألوان"),
        ["tab_output"] = ("Output", "الإخراج"),
        ["front_camera"] = ("Front camera", "الكاميرا الأمامية"),
        ["flash"] = ("Flash / Torch", "الفلاش"),
        ["quality"] = ("Quality Profile", "جودة البث"),
        ["zoom"] = ("Lens Zoom", "تقريب العدسة"),
        ["exposure"] = ("Exposure (EV)", "التعريض (EV)"),
        ["wb"] = ("White Balance", "توازن البياض"),
        ["af_lock"] = ("Lock Focus", "قفل التركيز"),
        ["refocus"] = ("Auto Focus Now", "إعادة التركيز الآن"),
        ["brightness"] = ("Brightness", "السطوع"),
        ["contrast"] = ("Contrast", "التباين"),
        ["saturation"] = ("Saturation", "التشبع"),
        ["warmth"] = ("Warmth", "دفء اللون"),
        ["digital_zoom"] = ("Digital Zoom", "تكبير رقمي"),
        ["reset_adjust"] = ("Reset Adjustments", "إعادة ضبط الألوان"),
        ["fit_mode"] = ("Virtual Cam Fit", "وضع ملاءمة الكاميرا"),
        ["privacy_footer"] = ("No cloud server, no mandatory video storage. First-time pairing requires phone approval.", "لا خادم إنترنت ولا حفظ إجباري للفيديو. الاقتران يتطلب موافقة الهاتف أول مرة."),
        ["tray_show"] = ("Show PhoneCam Connect", "إظهار PhoneCam Connect"),
        ["tray_start"] = ("Connect & Start", "اتصال وبدء البث"),
        ["tray_stop"] = ("Stop Streaming", "إيقاف البث"),
        ["tray_snapshot"] = ("Take Snapshot", "التقاط صورة"),
        ["tray_exit"] = ("Exit", "خروج"),
        ["saved_phones"] = ("Saved Phones (SQLite)", "الهواتف المحفوظة (SQLite)"),
        ["manual_ip"] = ("Connect by IP (Wi-Fi / USB Tether)", "الاتصال عبر IP يدوي"),
        ["bt_peers"] = ("Bluetooth Control Peers (no video)", "أجهزة البلوتوث للتحكم فقط"),
        ["history"] = ("Connection History", "سجل الاتصالات"),
        ["custom_profiles"] = ("Custom Video Profiles", "ملفات جودة مخصصة"),
        ["status_discovering"] = ("Discovering phones on this Wi-Fi…", "جارٍ البحث عن الهواتف على الشبكة…"),
        ["status_stopped"] = ("Stopped.", "تم إيقاف البث."),
    };

    public static string T(string key) =>
        Strings.TryGetValue(key, out var pair) ? (IsArabic ? pair.Ar : pair.En) : key;

    public static string[] AllKeys => Strings.Keys.ToArray();
}
