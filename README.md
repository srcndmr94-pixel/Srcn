# SNIPER ZOOM

Harici Windows ekran büyüteci. Oyun dosyalarına, belleğine veya işlemine müdahale etmez; DLL enjeksiyonu yapmaz. Windows Magnification API ile ekranın imleç çevresindeki alanını ayrı, üstte duran bir pencerede büyütür.

## İlk özellikler
- 2x / 4x / 6x / 8x büyütme
- F8: büyüteci aç/kapat
- F9: büyütme seviyesini değiştir
- F2: görüntü kalitesini değiştir (Net / Yumuşak / Piksel)
- Fare yan tuşları (XButton1/XButton2): seviyeyi azalt/artır
- Sistem tepsisinden kontrol ve çıkış
- Oyun kurulumuna dokunmayan bağımsız uygulama

## Görüntü kalitesi (piksel bozulması düzeltmesi)
Büyütme artık GDI+ yerine kendi CPU büyütücümüzle yapılır (`Resampler.cs`, kare başına yaklaşık 2 ms):
- **Net (Lanczos-3 + hafif netlik)**: varsayılan; kenarlar temiz ve keskin.
- **Yumuşak (Bikübik)**: daha yumuşak, halka/parlama yapmaz.
- **Piksel (en yakın komşu)**: her oyun pikseli eşit kare olur, hiç bulanıklık yok.

Bozulmanın nedenleri ve çözümleri:
- Lens çapı 24'ün katı yapıldı; 2x/4x/6x/8x'te kaynak alan tam sayı çıkar (eskiden örn. 260/6 = 43,3 olduğundan pikseller farklı genişlikte çiziliyordu).
- GDI+ `DrawImage` kenar gölgesi ve yarım piksel kayması kaldırıldı; kenar pikselleri tekrarlanır.
- Artı işareti artık imlecin bulunduğu pikselin tam ortasına oturur.
- Uygulama DPI farkında (PerMonitorV2). Windows ekran ölçeklemesi %100 değilse eskiden görüntü önce bulanıklaştırılıp sonra büyütülüyordu.
- Not: oyun ekranı zaten monitör çözünürlüğünde çizildiği için büyütme yeni detay üretmez; sadece mevcut pikselleri en temiz şekilde büyütür.

## Gereksinimler
- Windows 10 sürüm 2004 (build 19041) veya üzeri
- .NET 8 SDK (kaynak koddan derlemek için)

## Derleme
PowerShell:
```powershell
dotnet publish .\SniperZoom\SniperZoom.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true
```

Çıktı: `SniperZoom\bin\Release\net8.0-windows\win-x64\publish\SniperZoom.exe`

## Notlar
- İlk prototipte büyüteç ekranın ortasında açılır; büyütülen kaynak alan imleci takip eder.
- F8/F9 kısayolları başka uygulamalar tarafından kullanılıyorsa çakışabilir.
- Bazı oyunların exclusive fullscreen veya korumalı görüntü yüzeylerinde Windows'un harici büyüteç katmanı görünmeyebilir. Borderless/windowed mod daha uyumludur.
- Bu kaynak ilk prototiptir; hedef Windows sürümlerinde derleme ve gerçek oyun üstü testleri henüz doğrulanmamıştır.
