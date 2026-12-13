using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Markup.Xaml;

namespace PassDpi.App;

/// <summary>XAML: <c>Text="{app:T Home.Connect}"</c>. Follows language changes; no reflection, so it survives trimming.</summary>
public sealed class TExtension : MarkupExtension
{
    public TExtension(string key) => Key = key;
    public string Key { get; set; }
    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.I.Observe(Key).ToBinding();
}

/// <summary>Tiny TR/EN string table.</summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc I { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    private event Action? LanguageChanged;

    public string Lang { get; private set; } = DetectLanguage();

    private static string DetectLanguage()
    {
        if (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr") return "tr";
        if (!OperatingSystem.IsWindows())
        {
            // Invariant-globalization builds (Linux) see no culture; POSIX locale variables, in priority order.
            foreach (var name in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
            {
                var v = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrEmpty(v)) continue;
                return v.StartsWith("tr", StringComparison.OrdinalIgnoreCase) ? "tr" : "en";
            }
        }
        return "en";
    }

    public void SetLanguage(string lang)
    {
        Lang = lang == "tr" ? "tr" : "en";
        LanguageChanged?.Invoke();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Lang)));
    }

    /// <summary>The text for <paramref name="key"/> now and after every language change.</summary>
    public IObservable<string> Observe(string key) => new KeyObservable(this, key);

    private sealed class KeyObservable(Loc loc, string key) : IObservable<string>
    {
        public IDisposable Subscribe(IObserver<string> o)
        {
            void Push() => o.OnNext(loc[key]);
            loc.LanguageChanged += Push;
            Push();
            return new Unsub(() => loc.LanguageChanged -= Push);
        }
    }

    private sealed class Unsub(Action a) : IDisposable { public void Dispose() => a(); }

    /// <summary>Texts that name the engine or the operating system have a "@linux" and a "@macos" variant.</summary>
    private static readonly string? OsSuffix =
        OperatingSystem.IsLinux() ? "@linux" : OperatingSystem.IsMacOS() ? "@macos" : null;

    public string this[string key]
    {
        get
        {
            var dict = Lang == "tr" ? Tr : En;
            if (OsSuffix != null && (dict.TryGetValue(key + OsSuffix, out var os) || En.TryGetValue(key + OsSuffix, out os))) return os;
            return dict.TryGetValue(key, out var v) ? v : En.TryGetValue(key, out var e) ? e : key;
        }
    }

    public string F(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, this[key], args);

    private static readonly Dictionary<string, string> Tr = new()
    {
        ["Tab.Home"] = "Ana",
        ["Tab.Profiles"] = "Profiller",
        ["Tab.Sites"] = "Siteler",
        ["Tab.Log"] = "Log",
        ["Tab.Settings"] = "Ayarlar",

        ["Home.Connect"] = "Bağlan",
        ["Home.Connected"] = "Bağlı",
        ["Home.Test"] = "Test et",
        ["Home.Saved"] = "Kayıtlı profil: {0}",
        ["Home.NoSaved"] = "Henüz kayıtlı profil yok. Önce Test et'e basın.",
        ["Home.Testing"] = "Test ediliyor",
        ["Home.Cancel"] = "İptal",
        ["Home.Protection"] = "Koruma",
        ["Home.Profile"] = "Profil",
        ["Home.Network"] = "Ağ",
        ["Home.Mode"] = "Mod",
        ["Home.ModeAuto"] = "Otomatik",
        ["Home.ModeManual"] = "El ile",
        ["Home.None"] = "—",
        ["Home.Hint"] = "Bağlan kayıtlı profili hemen başlatır. Test et, bu ağda en iyi çalışan profili bulur.",

        ["State.Off"] = "Kapalı",
        ["State.Starting"] = "Başlatılıyor",
        ["State.Running"] = "Çalışıyor",
        ["State.Testing"] = "Test ediliyor",
        ["State.Error"] = "Hata",

        ["Code.Disabled"] = "Koruma kapalı.",
        ["Code.EngineMissing"] = "GoodbyeDPI dosyaları eksik ya da doğrulanamadı. PassDPI'ı yeniden kurun.",
        ["Code.ProfileInvalid"] = "Seçili profil geçersiz.",
        ["Code.NoNetwork"] = "Ağ bağlantısı yok.",
        ["Code.NoBlocking"] = "Bu ağda engel bulunamadı; motor gerekmiyor.",
        ["Code.OtherEngine"] = "Bilgisayarda başka bir GoodbyeDPI çalışıyor. Onu kapatıp testi tekrar çalıştırın.",
        ["Code.Connected"] = "Kayıtlı profille bağlandı.",
        ["Code.NoSavedProfile"] = "Henüz kayıtlı profil yok. Önce Test et'e basın.",
        ["Code.Verified"] = "Bu ağ için kayıtlı profil uygulandı ve doğrulandı.",
        ["Code.Testing"] = "Profiller test ediliyor…",
        ["Code.Found"] = "En iyi profil bulundu ve uygulandı.",
        ["Code.Cancelled"] = "Test iptal edildi.",
        ["Code.AllFailed"] = "Hiçbir profil bu ağda işe yaramadı. Motor kapalı bırakıldı, bağlantınız değişmedi.",
        ["Code.TimeLimit"] = "Süre sınırı içinde çalışan profil bulunamadı. Motor kapalı bırakıldı. Ayarlar'dan Uyumluluk'u seçip tekrar deneyin.",
        ["Code.NoInternet"] = "Kontrol siteleri motor kapalıyken bile açılmıyor. İnternet bağlantınızı kontrol edin.",
        ["Code.EngineBroken"] = "GoodbyeDPI başlatılamadı (WinDivert sürücüsü yüklenemedi). Log'a bakın.",
        ["Code.TestError"] = "Test sırasında hata oluştu. Log'a bakın.",
        ["Code.Starting"] = "Motor başlatılıyor…",
        ["Code.Active"] = "Motor çalışıyor.",
        ["Code.StartFailed"] = "GoodbyeDPI başlatılamadı. Log'a bakın.",
        ["Code.CrashRestart"] = "Motor kapandı, yeniden başlatılıyor…",
        ["Code.WaitingInternet"] = "İnternet yok. PassDPI bağlantıyı kendiliğinden tekrar kontrol ediyor.",
        ["Code.KeptProfile"] = "Test sonuçlanamadı; önceki profil çalışmaya devam ediyor. Daha sonra kendiliğinden tekrar denenecek.",

        ["Progress.Baseline"] = "Motor kapalıyken bağlantı ölçülüyor (en fazla {0} sn)",
        ["Progress.Profile"] = "Profil {0}/{1} · en fazla ~{2} sn kaldı\n{3}",

        ["Svc.Connecting"] = "Servise bağlanılıyor…",
        ["Svc.NotInstalled"] = "PassDPI servisi kurulu değil.",
        ["Svc.NotInstalledHint"] = "Kurulum bir kez yönetici izni ister. GoodbyeDPI resmi GitHub sürümünden indirilir ve SHA-256 ile doğrulanır.",
        ["Svc.Install"] = "Kur",
        ["Svc.InstallFromFolder"] = "Mevcut GoodbyeDPI klasöründen kur…",
        ["Svc.Stopped"] = "PassDPI servisi çalışmıyor.",
        ["Svc.Start"] = "Servisi başlat",
        ["Svc.Reinstall"] = "Yeniden kur",
        ["Svc.Installing"] = "Kuruluyor… (yönetici onayı gerekebilir)",
        ["Svc.InstallFailed"] = "Kurulum tamamlanamadı (çıkış kodu {0}).",
        ["Svc.InstallCancelled"] = "Yönetici izni verilmedi.",
        ["Svc.StartFailed"] = "Servis başlatılamadı: {0}",
        ["Svc.PickFolderTitle"] = "GoodbyeDPI klasörünü seçin (0.2.3rc3)",
        ["Svc.Unsupported"] = "PassDPI bu işletim sisteminde henüz çalışmıyor.",
        ["Dlg.Yes"] = "Evet",
        ["Dlg.No"] = "Hayır",
        ["Dlg.Ok"] = "Tamam",

        ["Profiles.Title"] = "Hazır profiller",
        ["Profiles.Hint"] = "Otomatik mod, her ağ için test edip en iyi profili hatırlar. Bir profili el ile sabitlemek için seçip Uygula'ya basın.",
        ["Profiles.Auto"] = "Otomatik moda dön",
        ["Profiles.Apply"] = "Uygula",
        ["Profiles.Custom"] = "Özel parametreler (isteğe bağlı)",
        ["Profiles.CustomHint"] = "Yalnızca GoodbyeDPI README'deki bayraklar kabul edilir. --blacklist gibi dosya yolu alan bayraklar reddedilir.",
        ["Profiles.CustomSave"] = "Kaydet",
        ["Profiles.CustomClear"] = "Temizle",
        ["Profiles.CustomSaved"] = "Özel parametreler kaydedildi. Profil listesinde 'Custom' olarak görünür.",

        ["Sites.Title"] = "Test siteleri",
        ["Sites.Hint"] = "Engelli olduğunu düşündüğünüz siteleri ekleyin. 'Kontrol' işaretli siteler engelsiz olmalı; bağlantının gerçekten çalıştığını doğrulamak için kullanılır.",
        ["Sites.Control"] = "Kontrol",
        ["Sites.Add"] = "Ekle",
        ["Sites.Remove"] = "Sil",
        ["Sites.Defaults"] = "Varsayılanlar",
        ["Sites.Save"] = "Kaydet",
        ["Sites.Saved"] = "Site listesi kaydedildi.",
        ["Sites.Invalid"] = "Geçersiz adres. Yalnızca https:// ile alan adı kabul edilir.",
        ["Sites.Placeholder"] = "ornek.com",

        ["Log.Title"] = "Log",
        ["Log.Copy"] = "Kopyala",
        ["Log.Refresh"] = "Yenile",

        ["Settings.Language"] = "Dil",
        ["Settings.Theme"] = "Tema",
        ["Settings.Dark"] = "Koyu",
        ["Settings.Light"] = "Açık",
        ["Settings.Priority"] = "Test önceliği",
        ["Settings.PrioritySpeed"] = "Hız",
        ["Settings.PriorityCompat"] = "Uyumluluk",
        ["Settings.PriorityHint"] = "Hız: çalışan en hafif profili seçer (en fazla 30 sn). Uyumluluk: süre yettiğince bütün profilleri daha çok turla dener, en kararlı olanı seçer (en fazla 60 sn). Bir sonraki testte geçerli olur.",
        ["Settings.AutoStart"] = "Windows ile başlat",
        ["Settings.AutoStartHint"] = "Açıkken servis Windows açılışında başlar. Kapalıyken arayüzü açınca başlatılır.",
        ["Settings.Uninstall"] = "PassDPI'ı kaldır",
        ["Settings.UninstallHint"] = "Servisi, GoodbyeDPI dosyalarını, ayarları ve ağ hafızasını siler.",
        ["Settings.UninstallConfirm"] = "PassDPI tamamen kaldırılsın mı? Servis, motor dosyaları ve tüm ayarlar silinecek.",
        ["Settings.Uninstalled"] = "PassDPI kaldırıldı. Pencere kapanacak.",
        ["Settings.Version"] = "Sürüm",
        ["Settings.About"] = "PassDPI, GoodbyeDPI'ı (Apache-2.0) ve WinDivert'i kullanır. Telemetri yok. Ağ trafiği: test siteleri, motor indirmesi ve test sırasında DNS kontrolü (test sitelerinin adları Cloudflare'e, gerekirse Google'a sorulur) ile kısa hız ölçümü (Cloudflare, test başına en fazla ~20 MB).",

        ["Code.EngineMissing@linux"] = "zapret2 dosyaları eksik ya da doğrulanamadı. PassDPI'ı yeniden kurun.",
        ["Code.OtherEngine@linux"] = "Bilgisayarda başka bir zapret (nfqws) çalışıyor. Onu kapatıp testi tekrar çalıştırın.",
        ["Code.EngineBroken@linux"] = "zapret2 başlatılamadı (nftables kuralları eklenemedi ya da NFQUEUE desteği yok). Log'a bakın.",
        ["Code.StartFailed@linux"] = "zapret2 başlatılamadı. Log'a bakın.",
        ["Svc.NotInstalledHint@linux"] = "Kurulum bir kez parolanızı ister. zapret2 resmi GitHub sürümünden indirilir ve SHA-256 ile doğrulanır.",
        ["Svc.Installing@linux"] = "Kuruluyor… (parola gerekebilir)",
        ["Svc.InstallCancelled@linux"] = "Yetki verilmedi.",
        ["Profiles.CustomHint@linux"] = "Yalnızca nfqws2'nin profil filtreleri ve zapret-antidpi.lua fonksiyonlarıyla --lua-desync kabul edilir. Dosya okuyan ya da Lua kodu çalıştıran seçenekler (@dosya, --lua-init, luaexec) reddedilir.",
        ["Settings.AutoStart@linux"] = "Açılışta başlat",
        ["Settings.AutoStartHint@linux"] = "Açıkken servis bilgisayar açılınca başlar. Kapalıyken arayüzü açınca başlatılır.",
        ["Settings.UninstallHint@linux"] = "Servisi, zapret2 dosyalarını, güvenlik duvarı kurallarını, ayarları ve ağ hafızasını siler.",
        ["Settings.About@linux"] = "PassDPI, zapret2'yi (MIT) kullanır. Telemetri yok. Ağ trafiği: test siteleri, motor indirmesi ve test sırasında DNS kontrolü (test sitelerinin adları Cloudflare'e, gerekirse Google'a sorulur) ile kısa hız ölçümü (Cloudflare, test başına en fazla ~20 MB).",
        ["Code.EngineMissing@macos"] = "SpoofDPI dosyası eksik ya da doğrulanamadı. PassDPI'ı yeniden kurun.",
        ["Code.OtherEngine@macos"] = "Bilgisayarda başka bir SpoofDPI çalışıyor. Onu kapatıp testi tekrar çalıştırın.",
        ["Code.EngineBroken@macos"] = "SpoofDPI başlatılamadı (28080 portunu başka bir program kullanıyor olabilir). Log'a bakın.",
        ["Code.StartFailed@macos"] = "SpoofDPI başlatılamadı. Log'a bakın.",
        ["Svc.NotInstalledHint@macos"] = "Kurulum bir kez yönetici parolanızı ister. SpoofDPI resmi GitHub sürümünden indirilir ve SHA-256 ile doğrulanır.",
        ["Svc.Installing@macos"] = "Kuruluyor… (parola gerekebilir)",
        ["Svc.InstallCancelled@macos"] = "Yetki verilmedi.",
        ["Profiles.CustomHint@macos"] = "Yalnızca SpoofDPI'ın --desync-…, --dns-…, --tcp-timeout ve --ipv6 seçenekleri kabul edilir. Dinleme adresini, sistem ayarlarını ya da yapılandırma dosyasını değiştiren seçenekler reddedilir.",
        ["Settings.AutoStart@macos"] = "Açılışta başlat",
        ["Settings.AutoStartHint@macos"] = "Açıkken servis Mac açılınca başlar. Kapalıyken arayüzü açınca başlatılır (yönetici parolası sorulur).",
        ["Settings.UninstallHint@macos"] = "Servisi, SpoofDPI'ı, PassDPI'ın proxy ayarını, ayarları ve ağ hafızasını siler. Uygulamayı ardından Programlar klasöründen silebilirsiniz.",
        ["Settings.About@macos"] = "PassDPI, SpoofDPI'ı (Apache-2.0) kullanır. SpoofDPI sistemin proxy ayarı üzerinden çalışır: tarayıcılar gibi sistem proxy'sini kullanan uygulamalar etkilenir. Telemetri yok. Ağ trafiği: test siteleri, motor indirmesi ve test sırasında DNS kontrolü (Cloudflare, gerekirse Google) ile kısa hız ölçümü (Cloudflare, test başına en fazla ~20 MB).",

        ["Err.Busy"] = "Zaten bir test çalışıyor.",
        ["Err.Generic"] = "İşlem başarısız: {0}",
        ["Err.NotConnected"] = "Servise bağlı değil.",
    };

    private static readonly Dictionary<string, string> En = new()
    {
        ["Tab.Home"] = "Home",
        ["Tab.Profiles"] = "Profiles",
        ["Tab.Sites"] = "Sites",
        ["Tab.Log"] = "Log",
        ["Tab.Settings"] = "Settings",

        ["Home.Connect"] = "Connect",
        ["Home.Connected"] = "Connected",
        ["Home.Test"] = "Run test",
        ["Home.Saved"] = "Saved profile: {0}",
        ["Home.NoSaved"] = "No saved profile yet. Press Run test first.",
        ["Home.Testing"] = "Testing",
        ["Home.Cancel"] = "Cancel",
        ["Home.Protection"] = "Protection",
        ["Home.Profile"] = "Profile",
        ["Home.Network"] = "Network",
        ["Home.Mode"] = "Mode",
        ["Home.ModeAuto"] = "Automatic",
        ["Home.ModeManual"] = "Manual",
        ["Home.None"] = "—",
        ["Home.Hint"] = "Connect starts your saved profile right away. Run test finds the profile that works best on this network.",

        ["State.Off"] = "Off",
        ["State.Starting"] = "Starting",
        ["State.Running"] = "Running",
        ["State.Testing"] = "Testing",
        ["State.Error"] = "Error",

        ["Code.Disabled"] = "Protection is off.",
        ["Code.EngineMissing"] = "GoodbyeDPI files are missing or failed verification. Reinstall PassDPI.",
        ["Code.ProfileInvalid"] = "The selected profile is invalid.",
        ["Code.NoNetwork"] = "No network connection.",
        ["Code.NoBlocking"] = "No blocking detected on this network; the engine isn't needed.",
        ["Code.OtherEngine"] = "Another GoodbyeDPI is running on this PC. Close it and run the test again.",
        ["Code.Connected"] = "Connected with the saved profile.",
        ["Code.NoSavedProfile"] = "No saved profile yet. Press Run test first.",
        ["Code.Verified"] = "Applied and verified the profile remembered for this network.",
        ["Code.Testing"] = "Testing profiles…",
        ["Code.Found"] = "Found and applied the best profile.",
        ["Code.Cancelled"] = "Test cancelled.",
        ["Code.AllFailed"] = "No profile worked on this network. The engine was left off; your connection is unchanged.",
        ["Code.TimeLimit"] = "No working profile was found within the time limit. The engine was left off. Choose Compatibility in Settings and try again.",
        ["Code.NoInternet"] = "Control sites don't open even with the engine off. Check your Internet connection.",
        ["Code.EngineBroken"] = "GoodbyeDPI could not start (the WinDivert driver failed to load). See the log.",
        ["Code.TestError"] = "The test failed. See the log.",
        ["Code.Starting"] = "Starting the engine…",
        ["Code.Active"] = "The engine is running.",
        ["Code.StartFailed"] = "GoodbyeDPI failed to start. See the log.",
        ["Code.CrashRestart"] = "The engine exited; restarting…",
        ["Code.WaitingInternet"] = "No Internet. PassDPI keeps checking the connection by itself.",
        ["Code.KeptProfile"] = "The test was inconclusive, so the previous profile keeps running. It will be tried again automatically later.",

        ["Progress.Baseline"] = "Measuring with the engine off (up to {0} s)",
        ["Progress.Profile"] = "Profile {0}/{1} · up to ~{2} s left\n{3}",

        ["Svc.Connecting"] = "Connecting to the service…",
        ["Svc.NotInstalled"] = "The PassDPI service isn't installed.",
        ["Svc.NotInstalledHint"] = "Installing asks for administrator rights once. GoodbyeDPI is downloaded from the official GitHub release and verified with SHA-256.",
        ["Svc.Install"] = "Install",
        ["Svc.InstallFromFolder"] = "Install from an existing GoodbyeDPI folder…",
        ["Svc.Stopped"] = "The PassDPI service isn't running.",
        ["Svc.Start"] = "Start service",
        ["Svc.Reinstall"] = "Reinstall",
        ["Svc.Installing"] = "Installing… (administrator approval may be required)",
        ["Svc.InstallFailed"] = "Installation did not complete (exit code {0}).",
        ["Svc.InstallCancelled"] = "Administrator approval was not given.",
        ["Svc.StartFailed"] = "Could not start the service: {0}",
        ["Svc.PickFolderTitle"] = "Select the GoodbyeDPI folder (0.2.3rc3)",
        ["Svc.Unsupported"] = "PassDPI doesn't run on this operating system yet.",
        ["Dlg.Yes"] = "Yes",
        ["Dlg.No"] = "No",
        ["Dlg.Ok"] = "OK",

        ["Profiles.Title"] = "Built-in profiles",
        ["Profiles.Hint"] = "Automatic mode tests each network and remembers the best profile. To pin a profile manually, select it and press Apply.",
        ["Profiles.Auto"] = "Back to automatic",
        ["Profiles.Apply"] = "Apply",
        ["Profiles.Custom"] = "Custom arguments (optional)",
        ["Profiles.CustomHint"] = "Only flags from the GoodbyeDPI README are accepted. Flags that take file paths, like --blacklist, are rejected.",
        ["Profiles.CustomSave"] = "Save",
        ["Profiles.CustomClear"] = "Clear",
        ["Profiles.CustomSaved"] = "Custom arguments saved. They appear as 'Custom' in the profile list.",

        ["Sites.Title"] = "Test sites",
        ["Sites.Hint"] = "Add sites you believe are blocked. Sites marked 'Control' must be unblocked; they confirm the connection really works.",
        ["Sites.Control"] = "Control",
        ["Sites.Add"] = "Add",
        ["Sites.Remove"] = "Remove",
        ["Sites.Defaults"] = "Defaults",
        ["Sites.Save"] = "Save",
        ["Sites.Saved"] = "Site list saved.",
        ["Sites.Invalid"] = "Invalid address. Only https:// with a domain name is accepted.",
        ["Sites.Placeholder"] = "example.com",

        ["Log.Title"] = "Log",
        ["Log.Copy"] = "Copy",
        ["Log.Refresh"] = "Refresh",

        ["Settings.Language"] = "Language",
        ["Settings.Theme"] = "Theme",
        ["Settings.Dark"] = "Dark",
        ["Settings.Light"] = "Light",
        ["Settings.Priority"] = "Test priority",
        ["Settings.PrioritySpeed"] = "Speed",
        ["Settings.PriorityCompat"] = "Compatibility",
        ["Settings.PriorityHint"] = "Speed: picks the lightest profile that works (up to 30 s). Compatibility: tries every profile that fits in the time with more rounds and picks the steadiest (up to 60 s). Takes effect at the next test.",
        ["Settings.AutoStart"] = "Start with Windows",
        ["Settings.AutoStartHint"] = "When on, the service starts at boot. When off, it starts when you open the app.",
        ["Settings.Uninstall"] = "Uninstall PassDPI",
        ["Settings.UninstallHint"] = "Removes the service, the GoodbyeDPI files, settings and network memory.",
        ["Settings.UninstallConfirm"] = "Completely remove PassDPI? The service, engine files and all settings will be deleted.",
        ["Settings.Uninstalled"] = "PassDPI was removed. This window will close.",
        ["Settings.Version"] = "Version",
        ["Settings.About"] = "PassDPI uses GoodbyeDPI (Apache-2.0) and WinDivert. No telemetry. Network traffic: the test sites, the engine download and, during a test, a DNS check (asks Cloudflare, or Google if needed, for the test sites' names) and a short speed check (Cloudflare, up to ~20 MB per test).",

        ["Code.EngineMissing@linux"] = "zapret2 files are missing or failed verification. Reinstall PassDPI.",
        ["Code.OtherEngine@linux"] = "Another zapret (nfqws) is running on this computer. Close it and run the test again.",
        ["Code.EngineBroken@linux"] = "zapret2 could not start (the nftables rules couldn't be added, or NFQUEUE isn't available). See the log.",
        ["Code.StartFailed@linux"] = "zapret2 failed to start. See the log.",
        ["Svc.NotInstalledHint@linux"] = "Installing asks for your password once. zapret2 is downloaded from the official GitHub release and verified with SHA-256.",
        ["Svc.Installing@linux"] = "Installing… (your password may be required)",
        ["Svc.InstallCancelled@linux"] = "Permission was not given.",
        ["Profiles.CustomHint@linux"] = "Only nfqws2 profile filters and --lua-desync with zapret-antidpi.lua functions are accepted. Options that read files or run Lua code (@file, --lua-init, luaexec) are rejected.",
        ["Settings.AutoStart@linux"] = "Start at boot",
        ["Settings.AutoStartHint@linux"] = "When on, the service starts when the computer starts. When off, it starts when you open the app.",
        ["Settings.UninstallHint@linux"] = "Removes the service, the zapret2 files, the firewall rules, settings and network memory.",
        ["Settings.About@linux"] = "PassDPI uses zapret2 (MIT). No telemetry. Network traffic: the test sites, the engine download and, during a test, a DNS check (asks Cloudflare, or Google if needed, for the test sites' names) and a short speed check (Cloudflare, up to ~20 MB per test).",
        ["Code.EngineMissing@macos"] = "The SpoofDPI file is missing or failed verification. Reinstall PassDPI.",
        ["Code.OtherEngine@macos"] = "Another SpoofDPI is running on this Mac. Close it and run the test again.",
        ["Code.EngineBroken@macos"] = "SpoofDPI could not start (another program may be using port 28080). See the log.",
        ["Code.StartFailed@macos"] = "SpoofDPI failed to start. See the log.",
        ["Svc.NotInstalledHint@macos"] = "Installing asks for your administrator password once. SpoofDPI is downloaded from the official GitHub release and verified with SHA-256.",
        ["Svc.Installing@macos"] = "Installing… (your password may be required)",
        ["Svc.InstallCancelled@macos"] = "Permission was not given.",
        ["Profiles.CustomHint@macos"] = "Only SpoofDPI's --desync-…, --dns-…, --tcp-timeout and --ipv6 options are accepted. Options that change where it listens, system settings or its config file are rejected.",
        ["Settings.AutoStart@macos"] = "Start at boot",
        ["Settings.AutoStartHint@macos"] = "When on, the service starts when the Mac starts. When off, it starts when you open the app (asks for the administrator password).",
        ["Settings.UninstallHint@macos"] = "Removes the service, SpoofDPI, PassDPI's proxy setting, settings and network memory. You can then delete the app from Applications.",
        ["Settings.About@macos"] = "PassDPI uses SpoofDPI (Apache-2.0). SpoofDPI works through the system proxy setting: apps that use the system proxy, like browsers, are covered. No telemetry. Network traffic: the test sites, the engine download and, during a test, a DNS check (Cloudflare, or Google if needed) and a short speed check (Cloudflare, up to ~20 MB per test).",

        ["Err.Busy"] = "A test is already running.",
        ["Err.Generic"] = "Operation failed: {0}",
        ["Err.NotConnected"] = "Not connected to the service.",
    };
}
