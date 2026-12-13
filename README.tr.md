<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="branding/logo/export/png/passdpi-horizontal-reversed.png">
    <img src="branding/logo/export/png/passdpi-horizontal.png" alt="PassDPI" width="360">
  </picture>
</p>

# PassDPI

[English](README.md) · **Türkçe**

Servis sağlayıcıların uyguladığı **DPI tabanlı site engellerini** aşan, **Windows, Linux ve
macOS** için hafif bir araç. Her sistemde denenmiş bir motor kullanır: Windows'ta
[GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI), Linux'ta
[zapret2](https://github.com/bol-van/zapret2), macOS'ta [SpoofDPI](https://github.com/xvzc/SpoofDPI).
**Test et**'e basınca PassDPI bağlantınızda profilleri test eder, diğer siteleri bozmadan çalışanı
seçer ve her ağ için hatırlar. Sonrasında **Bağlan**, test yapmadan kayıtlı profili hemen başlatır.

- Kurulumda bir kez yönetici izni ister, sonra bir daha sormaz.
- Motoru küçük bir arka plan servisi (Windows servisi, systemd ya da launchd) çalıştırır. Boştayken
  CPU kullanımı ~%0'dır (olay tabanlı, polling yok).
- Küçük bir pencereden oluşur, sistem tepsisi simgesi yoktur. Pencereyi kapatınca uygulama
  tamamen kapanır.
- Ağ başına hafıza: Wi-Fi değişince doğru profil otomatik uygulanır ve hızlıca doğrulanır.
- Türkçe ve İngilizce, koyu ve açık tema.
- Telemetri yok. Yaptığı bütün bağlantılar [Ağ trafiği](#ağ-trafiği) bölümünde listelenmiştir.

> **Yasal uyarı:** PassDPI bir VPN değildir ve kimliğinizi gizlemez. Bulunduğunuz yerde yasalara
> uygun kullanmak sizin sorumluluğunuzdadır. Kullanmadan önce
> [yasal sorumluluk reddini](DISCLAIMER.md#türkçe) okuyun.

## Nasıl çalışır

Aşağıdaki şema Windows içindir. Linux ve macOS da kendi motoru ve servisiyle aynı şekilde çalışır;
ayrıntılar aşağıdaki [Linux](#linux) ve [macOS](#macos) bölümlerinde.

```
PassDPI.exe (arayüz, standart kullanıcı)  ──named pipe──►  PassDPI servisi (LocalSystem)
                                                              ├─ goodbyedpi.exe'yi çalıştırır (+ WinDivert sürücüsü)
                                                              ├─ profil testi (HTTPS denemeleri)
                                                              └─ ağ izleyici (NetworkChange olayları)
```

**Otomatik test.** PassDPI önce motor kapalıyken test sitelerini ölçer. Kontrol siteleri
açılmıyorsa sorun DPI değil internet bağlantısıdır. Her şey zaten açılıyorsa engel yoktur.
Aksi halde 10 temel modu **en hafiften en ağıra** dener: GoodbyeDPI'ı başlat → hazır olana kadar
yokla → bütün test sitelerine aynı anda, birkaç tur HTTPS bağlantısı aç → durdur. Motor kapalı
ölçümü 5 dakika boyunca tekrar kullanılır.

- **Sıralama:** Motor kapalıyken açılan siteleri bozan profil, bozmayana karşı kaybeder. Sonra
  engelli sitelerin açılma oranına, o da eşitse belirgin biçimde daha az yavaşlatana bakılır.
- **Hız** önceliği (varsayılan, en fazla 30 sn), her siteyi açan ve hiçbirini bozmayan ilk profilde
  durur. O profil motor kapalıya göre %20'den fazla yavaş görünüyorsa en fazla iki aday daha dener.
  **Uyumluluk** önceliği (en fazla 60 sn), süre yettiğince bütün profilleri daha çok turla dener ve
  daha kararlı olanı tercih eder. Süre dolarsa o ana kadarki en iyi sonuç kullanılır.
- **DNS yönlendirmesi** yalnızca DNS zehirlenmesi tespit edilirse eklenir. Bunun için normal DNS
  cevapları, DNS-over-HTTPS cevaplarıyla karşılaştırılır. Cloudflare'in düz DNS cevapları temizse
  Cloudflare, değilse 1253 portunda Yandex kullanılır (GoodbyeDPI'ın `2_any_country_dnsredir.cmd`
  dosyasındaki gibi). Kontrol karar veremezse ve hâlâ engelli site varsa yönlendirme en son denenir.
- **QUIC engeli (`-q`)** yalnızca açılan ve HTTP/3 desteklediğini bildiren bir site QUIC ile yanıt
  vermezken bir kontrol sitesi yanıt veriyorsa eklenir.

Bir sitenin "açıldı" sayılması için TLS el sıkışmasının o alan adına ait geçerli bir sertifikayla
tamamlanması ve yanıtın gelmeye başlaması gerekir. Bu yüzden ISS uyarı sayfaları başarısız sayılır.
Hiçbir profil işe yaramazsa motor **kapalı** bırakılır ve bağlantınız olduğu gibi kalır.

**Modlar ne yapar?** (GoodbyeDPI 0.2.3rc3 README'si ve kaynak kodundan.) Bütün modlar, 80/443
portuna giden ACK bayraklı paketleri kullanıcı modunda işler; indirme sırasında gönderilen boş
ACK'ler de buna dahildir. `--max-payload` yalnızca büyük veri paketlerinin çoğunu atlar. Test sırasıyla:

| Modlar | Buna ek olarak |
|---|---|
| Hafif (`--native-frag` / `--reverse-frag`) | TLS ClientHello'yu böler; sahte paket göndermez |
| `-4` | Yüklenen bütün veriyi de işler (`--max-payload` yok) |
| `-5`, `-6`, `-7`, `-8` | Bazı siteleri bozabilen sahte paketler gönderir |
| `-3`, `-2`, `-1` | `-4` gibidir, ayrıca TCP penceresini küçültür; bu, bağlantı kurmayı yavaşlatır |
| `-9` | `-8` artı QUIC engeli; yalnızca QUIC engeli gerekiyorsa kullanılır |

**Ağ hafızası.** Sonuçlar ağ başına saklanır. Bilinen bir ağda önce kayıtlı profil uygulanır ve bir
kez, başarısız olursa bir kez daha kontrol edilir. Tam test ancak ikisi de başarısız olursa çalışır.
Ağ anahtarı; Wi-Fi adı (SSID), ağ geçidi IP'si ve ağ geçidi MAC adresinin tuzlanmış SHA-256
özetidir. SSID'ler hiçbir zaman düz metin olarak saklanmaz, bu veriler bilgisayarınızdan çıkmaz.

**Otomatik kurtarma.** İnternet kesintisi profil arızası sayılmaz: kayıtlı profil çalışmaya devam eder
ve 5 sn sonra, ardından giderek seyrekleşerek (en geç dakikada bir) yeniden kontrol edilir. Motor
çökerse ya da başlatılamazsa PassDPI denemeyi bırakmaz, aralık en fazla bir dakikaya çıkar. Sonuçsuz
kalan bir testten sonra, testten önce çalışan profil yeniden başlatılır. Hiçbir profil işe yaramazsa
motor kapalı kalır; PassDPI 1, 5 ve 15 dakika sonra, ardından 30 dakikada bir yeniden dener. Otomatik
denemelerde hız ölçümü yapılmaz; her şey yolundayken yeniden deneme zamanlayıcısı çalışmaz.

### Ağ trafiği

PassDPI yalnızca şunlara bağlanır:

- **Test siteleriniz:** testlerde ve kayıtlı profil kontrol edilirken (HTTPS, gerekirse bir QUIC paketi).
- **GitHub:** motoru indirmek için bir kez.
- **Cloudflare DNS** (`1.1.1.1`), test sırasında: DNS zehirlenmesini tespit etmek için *test
  sitelerinizin adları* DNS-over-HTTPS ve düz DNS ile sorulur. Cloudflare'in DNS-over-HTTPS'i yanıt
  vermezse bunun yerine **Google**'a (`8.8.8.8`) sorulur.
- **`speed.cloudflare.com`**, test sırasında: hız karşılaştırması için en fazla 4 × 5 MB'lık kısa
  indirmeler. Sunucu reddederse (örneğin HTTP 429) PassDPI, sunucunun belirttiği süre dolana kadar
  yeni indirme yapmaz.

DNS yönlendiren bir profil açıkken DNS sorgularınız o DNS sağlayıcısına gider.

## Kurulum

1. [Releases](../../releases) sayfasından `PassDPI-<sürüm>-win-x64.exe` dosyasını indirin. Tek bir
   dosyadır; servis bu dosyanın içine gömülüdür.
2. Dosyayı çalıştırıp **Kur**'a tıklayın. Windows bir kez yönetici onayı ister.
   - Kurulum PassDPI'ı `C:\Program Files\PassDPI` klasörüne kopyalar.
   - GoodbyeDPI `0.2.3rc3` sürümünü resmi GitHub release'inden indirir ve SHA-256 ile doğrular.
     İsterseniz **Mevcut GoodbyeDPI klasöründen kur** seçeneğini kullanabilirsiniz. Yalnızca bu
     sürüm kabul edilir ve dosyalar korumalı klasöre kopyalanır.
   - `PassDPI` servisini kaydedip başlatır.
3. Bir kez **Test et**'e basın. Bundan sonra **Bağlan**, tekrar test yapmadan kayıtlı profili başlatır.

Sonraki seferlerde PassDPI'ı Başlat menüsünden açabilirsiniz.

### "Windows bilgisayarınızı korudu" (SmartScreen)

PassDPI ücretli bir kod imzalama sertifikasıyla imzalı değildir. SmartScreen de henüz az kişinin
indirdiği yeni dosyalar için uyarı verir. Bu uyarı zararlı bir şey bulunduğu anlamına gelmez. Her yeni
sürüm indirme geçmişi olmadan başladığı için uyarı güncellemeden sonra yeniden çıkabilir.

1. Önce indirdiğiniz dosyayı doğrulayın (aşağıdaki *İndirmeyi doğrulama* bölümüne bakın).
2. Mavi pencerede **Ek bilgi**'ye tıklayın. Dosya adı ve *Yayımcı: Bilinmeyen yayımcı* görünür.
3. Dosya adının bu deponun Releases sayfasından indirdiğiniz dosya olduğunu kontrol edin, sonra
   **Yine de çalıştır**'a tıklayın.

SmartScreen'i ya da antivirüsünüzü kapatmanız gerekmez, kapatmayın da. Bazı antivirüs programları
GoodbyeDPI ve WinDivert'i ağ paketlerini yakaladıkları için "riskware" ya da "hacktool" olarak
işaretler; bu tür araçlar için beklenen bir durumdur. İndirilen bir derlemeye güvenmek istemezseniz
kaynak koddan kendiniz derleyin.

### İndirmeyi doğrulama

Her sürüm, dosyaların SHA-256 değerlerini `SHA256SUMS.txt` içinde listeler (ayrıca her dosyanın
yanında bir `.sha256` dosyası vardır). Kendi kopyanızla karşılaştırın:

```powershell
Get-FileHash .\PassDPI-0.3.0-win-x64.exe -Algorithm SHA256
```

Linux ya da macOS'ta: `shasum -a 256 PassDPI-*` (ya da `sha256sum`).

Sürüm dosyalarının bir de **derleme kaynağı kaydı** (build provenance attestation) vardır: o dosyanın
bu deponun kaynak kodundan, belirli bir commit'te GitHub Actions tarafından derlendiğini gösteren
herkese açık, imzalı (Sigstore) bir kayıt. [GitHub CLI](https://cli.github.com) ile kontrol
edebilirsiniz:

```powershell
gh attestation verify .\PassDPI-0.3.0-win-x64.exe -R hexolight/passdpi
```

Dosyanın hangi iş akışı ve commit'ten geldiğini yazar; dosya değiştirilmişse ya da başka bir yerde
derlenmişse hata verir.

### Linux

Linux'ta PassDPI, GoodbyeDPI yerine [zapret2](https://github.com/bol-van/zapret2) (`nfqws2`)
kullanır. systemd, nftables (`nft` komutu) ve polkit (`pkexec`) gerekir. x86-64 ve ARM64 desteklenir.

1. `PassDPI-<sürüm>-linux-x64` (ya da `-linux-arm64`) dosyasını indirin, çalıştırılabilir yapıp açın:
   `chmod +x PassDPI-*-linux-x64 && ./PassDPI-*-linux-x64`
2. **Kur**'a tıklayın. Masaüstünüz bir kez parolanızı sorar (polkit).
   - PassDPI `/opt/passdpi` klasörüne kopyalanır (sahibi root).
   - zapret2 `1.0.8` resmi GitHub release'inden indirilir. Arşiv ve içinden alınan her dosya
     (`nfqws2`, `zapret-lib.lua`, `zapret-antidpi.lua`) sabit SHA-256 değerleriyle doğrulanır ve
     `/opt/passdpi/engine` klasörüne konur.
   - `passdpi.service` systemd birimi kaydedilip başlatılır, menüye kısayol eklenir. Bir polkit kuralı
     **yalnızca sizin** bu tek servisi parolasız başlatıp durdurmanıza izin verir.
3. Windows'taki gibi **Test et**'e basın.

Motor çalışırken PassDPI kendi nftables tablosunu (`inet passdpi`) ekler. Bu tablo her HTTP/HTTPS
bağlantısının yalnızca ilk paketlerini nfqws2'ye gönderir; DNS ve QUIC eklentileri için DNS'i
yönlendirir ya da QUIC'i reddeder. Motor durunca tablo silinir; başka hiçbir güvenlik duvarı kuralına
dokunulmaz. NAT ağıyla çalışan sanal makinelerde atlatma genellikle işe yaramaz; köprü (bridged) ağ
kullanın.

### macOS

macOS'ta PassDPI, GoodbyeDPI yerine [SpoofDPI](https://github.com/xvzc/SpoofDPI) kullanır. macOS 12
ya da üstü gerekir; Apple silicon ve Intel desteklenir.

1. `PassDPI-<sürüm>-macos-arm64.zip` (Apple silicon) ya da `-macos-x64.zip` (Intel) dosyasını indirin,
   açın ve **PassDPI.app**'i *Uygulamalar* klasörüne taşıyın.
2. İlk açılışta macOS uygulamanın tanımlanmamış bir geliştiriciden geldiğini söyler; çünkü PassDPI
   Apple tarafından onaylanmış (notarize) değildir, yalnızca ad-hoc imzalıdır. Uygulamaya sağ tıklayın →
   **Aç** → **Aç**. macOS 15 ve sonrasında: uygulamayı bir kez açmayı deneyin, sonra *Sistem Ayarları →
   Gizlilik ve Güvenlik* → **Yine de Aç**. Bunu yalnızca bir kez yaparsınız.
3. **Kur**'a tıklayın. macOS bir kez yönetici parolanızı sorar.
   - Servis `/Library/Application Support/PassDPI` klasörüne kopyalanır (sahibi root) ve
     `com.hexolight.passdpi` adlı launchd servisi olarak kaydedilir.
   - Mac'inizin işlemcisine uygun SpoofDPI `1.8.1` resmi GitHub release'inden indirilir. Arşiv ve
     `spoofdpi` dosyası sabit SHA-256 değerleriyle doğrulanır.
4. Windows'taki gibi **Test et**'e basın.

SpoofDPI `127.0.0.1:28080` üzerinde çalışan yerel bir proxy'dir. Çalışırken sistemin otomatik proxy
ayarını (PAC dosyası) kendisine yönlendirir, dururken bu ayarı yeniden kapatır. Bunu yapamadan
kapanırsa PassDPI o tek ayarı kendisi kapatır; başka bir adrese işaret eden proxy ayarlarına asla
dokunulmaz. Proxy ayarı üzerinden çalıştığı için tarayıcılar gibi sistem proxy'sini kullanan
uygulamalar etkilenir; bu ayarı yok sayan uygulamalar etkilenmez. macOS'ta QUIC eklentisi yoktur:
proxy üzerinden giden bağlantılar her zaman TCP'dir.

**Açılışta başlat** kapalıyken uygulamayı açtığınızda servis yönetici parolası sorularak başlatılır.
PassDPI'ı kaldırmak için önce uygulamadaki **Kaldır**'ı kullanın, sonra PassDPI.app'i silin.

### Ayarlar

- **Windows ile başlat.** Servisin başlangıç türünü Otomatik ve El ile arasında değiştirir.
  El ile modunda uygulamayı açtığınızda servis yönetici izni istemeden başlar. Servisi yalnızca
  kurulumu yapan kullanıcı başlatabilir.
- **Test önceliği.** Hız ya da Uyumluluk; yukarıdaki *Otomatik test* bölümüne bakın. Bir sonraki
  testten itibaren geçerli olur.
- **El ile mod.** *Profiller* sekmesinden herhangi bir hazır profili sabitleyebilir ya da otomatik
  moda dönebilirsiniz.
- **Özel parametreler.** İsteğe bağlıdır. Yalnızca GoodbyeDPI README'sinde belgelenmiş bayraklar,
  doğrulanmış değerlerle kabul edilir. `--blacklist` gibi dosya yolu alan bayraklar reddedilir.
- **Test siteleri.** Düzenlenebilir. En az bir tane engelsiz *Kontrol* sitesi bırakın.
- **Kaldır.** Servisi, motor dosyalarını, ayarları ve ağ hafızasını siler.

## Güvenlik modeli

Servis LocalSystem olarak çalıştığı için standart bir kullanıcının kötüye kullanabileceği hiçbir
açık bırakmayacak şekilde tasarlandı:

- Çalıştırılabilir dosyalar `C:\Program Files\PassDPI` klasöründedir; bu klasöre yalnızca
  Administrators ve SYSTEM yazabilir. Veriler, kullanıcı erişimi olmayan korumalı ACL'li
  `C:\ProgramData\PassDPI` klasöründedir. Bu ACL'ler gevşetilirse servis onları onarır.
- Motor dosyaları kurulumda **ve her başlatmadan önce** sabitlenmiş SHA-256 değerleriyle doğrulanır.
- Kontrol pipe'ının DACL'i yalnızca kurulumu yapan kullanıcıya (ve SYSTEM'e) izin verir. Ağ
  oturumları reddedilir. Arayüz, pipe sunucusunun gerçekten PassDPI servis süreci olduğunu kontrol
  eder. İstekler sabit bir komut kümesinden oluşur (`StartTest`, `Apply`, `Stop`, `SetAutoStart`,
  `SetTestSites`, `SetCustomArgs`, `Uninstall`, …). Servis dosya yolu ya da komut satırı kabul
  etmez ve mesaj boyutu 64 KB ile sınırlıdır.
- GoodbyeDPI bir Windows job object içinde çalışır. Servis kapanırsa motor da onunla birlikte
  kapanır ve normal ağ bağlantısı geri gelir.
- PassDPI; Defender'a, güvenlik duvarı kurallarına, sistem DNS ayarlarına ya da başka herhangi bir
  sistem ayarına dokunmaz.

Linux'ta aynı kurallar Linux araçlarıyla uygulanır:

- Servis systemd altında root olarak çalışır. `/opt/passdpi` ve `/var/lib/passdpi` root'a aittir ve
  başkası yazamaz (veri klasörü `0700`). Motor dosyalarına giden yoldaki herhangi bir klasöre root
  dışında biri yazabiliyorsa motor başlamaz.
- Kontrol kanalı, yalnızca root'un yazabildiği `/run/passdpi` içindeki bir Unix soketidir. Servis her
  istemcinin kimliğini çekirdekten (`SO_PEERCRED`) okur ve yalnızca kurulumu yapan kullanıcıyı ve
  root'u kabul eder. Uygulama da karşı tarafın root olduğunu ve `passdpi.service` ana süreci olduğunu
  kontrol eder.
- nfqws2 başladıktan sonra root yetkisini bırakır (kendi korumalı alanı). Özel argümanlarda yalnızca
  profil filtreleri ve zapret-antidpi.lua fonksiyonlarına `--lua-desync` çağrıları kabul edilir. Dosya
  okuyan (`@dosya`, `--hostlist=`), Lua çalıştıran (`--lua-init`, `luaexec`) ya da nfqws2'nin çalışma
  biçimini değiştiren her şey reddedilir.
- Güvenlik duvarı değişiklikleri yalnızca PassDPI'ın kendi `inet passdpi` nftables tablosuyla sınırlıdır.

macOS'ta:

- Servis launchd altında root olarak çalışır. `/Library/Application Support/PassDPI` root'a aittir ve
  başkası yazamaz (veri klasörü `0700`). Motor dosyalarına giden yoldaki herhangi bir klasöre root
  dışında biri yazabiliyorsa motor başlamaz.
- Kontrol kanalı, yalnızca root'un yazabildiği `/Library/Application Support/PassDPI/run` içindeki bir
  Unix soketidir (`/var/run` değil; macOS'ta o klasöre grup da yazabilir). Servis her istemcinin
  kimliğini çekirdekten (`LOCAL_PEERCRED`) okur ve yalnızca kurulumu yapan kullanıcıyı ve root'u kabul
  eder. Uygulama da karşı tarafın root ve launchd servisinin süreci olduğunu kontrol eder.
- Yönetici yetkisi macOS'un kendi parola penceresiyle istenir (`osascript … with administrator
  privileges`). Her argüman AppleScript tarafından tırnaklanır ve yetkili süreç root'un kendi `HOME`
  klasörüyle çalışır; kullanıcının klasörlerinden hiçbir şey yüklemez.
- SpoofDPI `--clean` ile (hiçbir yapılandırma dosyası okunmadan) başlatılır ve yalnızca `127.0.0.1`
  üzerinde dinler. Özel argümanlarda yalnızca `--desync-…`, `--dns-…`, `--tcp-timeout` ve `--ipv6`
  seçenekleri kabul edilir; dinleme adresini, yapılandırdığı ayarları ya da okuduğu dosyayı
  değiştiren her şey reddedilir.
- PassDPI'ın değiştirdiği tek sistem ayarı yukarıda anlatılan otomatik proxy adresidir; o da yalnızca
  motor çalışırken.

## Derleme

Gereksinimler: Windows 10/11 x64 ve .NET 8 SDK (daha yeni SDK'lar da çalışır).

```powershell
dotnet build PassDpi.sln -c Release
dotnet test tests/PassDpi.Tests -c Release
powershell -File build/publish.ps1   # → artifacts/PassDPI-<sürüm>-win-x64.exe
```

Servis ve Avalonia uygulaması trimmed, self-contained ve tek dosya olarak yayınlanır; servis
uygulamanın içine gömülür. Kurulum, servisi `C:\Program Files\PassDPI` klasörüne çıkarır.

## Lisans

PassDPI MIT lisanslıdır (bkz. `LICENSE`). GoodbyeDPI Apache-2.0, WinDivert ise LGPLv3/GPLv2
lisanslıdır. İkisi de kurulum sırasında indirilir ve bu deponun parçası değildir. Ayrıntılar için
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md) dosyasına bakın.

PassDPI'ın GoodbyeDPI, WinDivert, zapret2 ya da SpoofDPI projeleriyle bir bağlantısı yoktur. Engel
aşma araçlarını kullanmadan önce ülkenizdeki yasaları kontrol edin; ayrıntılar için
[yasal sorumluluk reddine](DISCLAIMER.md#türkçe) bakın.
