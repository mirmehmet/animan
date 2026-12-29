# AniMan performans ölçümleri

Windows x64, PowerShell 7.2+ ve repodaki .NET SDK ile proje kökünde çalıştırın.
Ölçüm boyunca aynı ekran ölçeğini ve güç modunu kullanın. Aynı anda derleme veya test çalıştırmayın.

```powershell
./tools/Performance/Run.ps1 -Sizes 5000,1000,500,100
```

Kısa bir kontrol için `./tools/Performance/Run.ps1 -Sizes 100 -Trials 1` yeterlidir.
`-UiOnly` veri işlemlerini atlar ve yalnızca 16 arayüz ölçümünü çalıştırır.
`-NoBuild` yalnızca güncel bir Performance derlemesi varsa kullanılmalıdır.
Çıktılar `.audit/performance/<kimlik>/` altındadır. Başarılı ölçümün ardından geçici
veritabanları ve kapaklar temizlenir. İncelemek için `-KeepFixtures` ekleyin.
Aşağıdaki örnek son koşuyu karşılaştırır. Negatif süre farkı hızlanmayı gösterir.

```powershell
$run = Get-ChildItem .audit/performance -Directory |
    Where-Object { Test-Path (Join-Path $_.FullName 'medians.csv') } |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
./tools/Performance/Compare.ps1 -Directory $run.FullName |
    Where-Object Scenario -like '5000/*' | Format-Table
```

## Yöntem

- Performance yapılandırması optimizasyon açık derlenir. Ölçüm kodu Debug veya Release derlemesine girmez.
  WPF ana penceresi ekran dışında açılır. Her koşunun ayrı bir GUID ile oluşturulan sentetik profili vardır.
  Yalnızca bu yapılandırmada HTTP istemcilerine sabit bir sezon yanıtı verilir. Canlı servis süreleri ölçülmez.
- 100, 500, 1.000, 5.000 serinin yarısı anime, yarısı mangadır. Her seride 50 ilerleme kaydı vardır.
  Her kapak aynı deterministik 300×400 JPEG verisini kendi dosyasından okur. Böylece dosya yoluna göre
  tutulan kapak önbelleği gerçek bir kütüphane gibi ayrı nesneler oluşturur.
  Tema ve demografi alanları boş JSON dizileridir. Profil, eski kayıtların tek seferlik onarımı
  tamamlanmış bir kurulumu temsil eder. Günlükte hata veya eksik metadata tamamlama işlemi
  görülürse ölçüm durdurulur.
- Her boyut için önce bir kez veri hazırlanır. Ardından üç tur yapılır. Her turda arayüz ve veri işleri
  ayrı yeni süreçlerde ve sırayla çalışır. Aynı boyuta ait profil turlar arasında korunur.
- `process` yeni süreçten itibaren geçen süredir. `window` ana pencerenin Loaded olayını,
  `startup` Dashboard verileri ve ilk WPF işlemlerinin tamamlanmasını bekler. İki süre toplanmaz.
- `first` aynı süreçteki ilk çağrı, `repeat` ikinci çağrıdır. Uygulama ve EF önbellekleri ile JIT farkı
  sonuçlara dahildir. Windows dosya önbelleği temizlenmez. Bu ölçüm soğuk disk testi değildir.
- Sayfa sırası Anime, İstatistikler, Manga, 2.000 bölümlük manga detayı ve Dashboard şeklindedir.
  Detayda 2.000 bölümden yalnızca seçili sayfadaki 100 satırın oluşturulduğu denetlenir.
  Aynı sıra iki kez çalışır. Detay sayfası her ziyarette yeniden oluşturulur. `dashboardReturn`
  başlangıçtan sonraki dönüşleri ölçer. Sayfa hazır olma ölçütü yükleme komutunun bitmesi ve WPF
  Dispatcher kuyruğunun ContextIdle önceliğine ulaşmasıdır. Ekrana fiziksel kare sunumu ölçülmez.
  `First8` aynı başlangıçtan ilk sekiz kartın kapakları hazır olana kadar ölçülür.
  `covers.csv` tüm kapaklar dolunca veya sayı 100 ms arayla üç kez sabit kalınca alınır.
- Veri sürecinde `overview` iki kütüphanenin özetlerini, `full` ilerlemeleriyle beraber tüm kayıtları,
  `export` dosyayı yazma ve doğrulamayı ölçer. Bu üç işlem aynı sırayla tekrarlanır.
  `import/empty` her turda boş, migration uygulanmış ayrı bir SQLite veritabanına Merge ile yüklemedir.
  Süreye veritabanı hazırlığı ve son sayım dahil değildir. Seri, bölüm ve manga ilerleme adetleri doğrulanır.

## Sonuçları okuma

`samples.csv` ham verileri, `medians.csv` her senaryonun sütun bazında medyanlarını içerir.
`environment.json` ortam ve derleme bilgilerini, `display.txt` pencere boyutu ve DPI ölçeğini gösterir.
`ElapsedMs` duvar saati süresi, `CpuMs` süreçteki tüm iş parçacıklarının toplam CPU süresidir.
CPU süresi paralel çalışmada geçen süreyi aşabilir. Çok kısa işlemlerde Windows sayaçları sıfır gösterebilir.
`WorkingMiB` örnek anındaki çalışma kümesi, `PeakMiB` o ana kadarki süreç tepesidir.
Sayfa başına ayrılan bellek miktarı değildir. Arka plandaki kapak yüklemeleri sayfa süresinden sonra devam edebilir.

`baseline.csv` 22. adımdaki üçer turun medyanlarını saklar. Tek makinedeki bu sonuçlar
otomatik kabul eşiği değildir. Karşılaştırmadan önce ortamı, ekran ölçeğini ve senaryoları eşleştirin.

## 22. adım referansı

30 Aralık 2026 yerel saatle Windows 10.0.26300.0, .NET SDK 10.0.404, AMD64 Family 23 Model 96,
12 mantıksal işlemci, 1280×720 DIP, %100 ölçek. Temel commit f55c47c. Ölçüm sırası 5.000, 1.000, 500, 100.
Aşağıdaki değerler üç turun medyanıdır. Süreler saniye, bellek MiB cinsindendir.

| Seri | Dashboard hazır | Anime ilk / tekrar | Manga ilk / tekrar | İstatistik ilk | UI tepe | Yedek yazma ve doğrulama | Boş kütüphaneye yükleme |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | 3,80 | 0,79 / 0,07 | 0,72 / 0,13 | 0,75 | 256,0 | 0,47 | 1,96 |
| 500 | 3,05 | 3,14 / 0,18 | 2,93 / 0,19 | 1,06 | 351,8 | 0,76 | 6,93 |
| 1.000 | 3,06 | 3,77 / 0,24 | 2,65 / 0,23 | 0,84 | 477,8 | 1,04 | 8,00 |
| 5.000 | 3,20 | 14,23 / 1,28 | 10,59 / 1,59 | 2,14 | 1.446,6 | 2,85 | 24,13 |

Her turda iki kütüphane sayfası birlikte bütün kapakları bellekte tuttu.
5.000 seride ilk anime ziyareti 20,05 CPU saniyesi, ilk manga ziyareti 12,09 CPU saniyesi tüketti.
Aynı boyutta iki kütüphanenin özet sorguları birlikte ilk çağrıda 487 ms, tekrarda 91 ms sürdü.
