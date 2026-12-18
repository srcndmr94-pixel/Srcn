# SNIPER ZOOM

Harici Windows ekran büyüteci. Oyun dosyalarına, belleğine veya işlemine müdahale etmez; DLL enjeksiyonu yapmaz. Windows Magnification API ile ekranın imleç çevresindeki alanını ayrı, üstte duran bir pencerede büyütür.

## İlk özellikler
- 2x / 4x / 6x / 8x büyütme
- F8: büyüteci aç/kapat
- F9: büyütme seviyesini değiştir
- Fare yan tuşları (XButton1/XButton2): seviyeyi azalt/artır
- Sistem tepsisinden kontrol ve çıkış
- Oyun kurulumuna dokunmayan bağımsız uygulama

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
