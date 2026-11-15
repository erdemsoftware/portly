# Portly tasarım kimliği (web sitesi)

Site: https://portly.erdemsoftware.com · kaynak: `site-src/` (şablon + metinler) → `tools/build-site.py` → `site/` (yayınlanan dosyalar).

## Ton
Sakin, teknik, güven veren bir araç sitesi. Gösteriş yerine ürünün kendisi: sayfanın merkezinde Portly'nin canlı, HTML ile yapılmış bir penceresi durur. Referans tarz: sade koyu arayüzler (masaüstü uygulama siteleri); metin, logo ve görsel kopyalanmaz.

## Yazı tipleri (sitenin kendi sunucusunda, `site/assets/fonts/`)
- **Geist** (400–700, OFL): başlık ve metin. Başlıklar 600–650 ağırlık, sıkı harf aralığı (h1 −0.045em, h2 −0.03em).
- **Geist Mono** (400–600, OFL): kod, terminal, bölüm etiketleri (küçük, büyük harf, +0.12em aralık), teknik notlar.
- Alt kümeler: latin + latin-ext (Türkçe ğ, ş, ı, İ). `font-display: swap`.

## Renkler
| Ad | Değer | Kullanım |
|---|---|---|
| zemin | `#0c0e12` | sayfa |
| zemin-2 | `#111419` | bölüm arka planı, pencere içi |
| panel | `#15191f` | kutular, pencere |
| çizgi | `rgb(255 255 255 / .08)` | kenarlar, ayraçlar |
| metin | `#f1f3f6` | başlık, ana metin |
| soluk | `#9aa1ad` | açıklamalar |
| sönük | `#858d9a` | küçük notlar, alt bilgi (kontrast ≥ 4.5) |
| mavi (vurgu) | `#3b82f6` → `#2563eb` | birincil düğme, bağlantı, seçili öğe |
| sarı nokta | `#facc15` | logo noktası, beta etiketi |
| yeşil | `#22c55e` | "çalışıyor" durumu |
Tek vurgu rengi mavi; geçişli (gradient) arka plan yok, yalnız düğmede ve kurulum kutusunun köşesinde çok hafif ışık.

## Ölçüler
- İçerik genişliği 1120 px, yan boşluk en az 20 px.
- Köşe: düğme 10 px, kutu 14 px, pencere 12 px.
- Bölüm arası 120 px (telefonda 80 px).
- Gölge yalnız pencere ve açılır kutularda: `0 30px 80px rgb(0 0 0 / .5)`.

## Düzen kuralları
- Hero sola yaslı, sağda canlı uygulama penceresi (telefonda alt alta).
- Bölümler: küçük mono etiket → büyük sola yaslı başlık (nokta ile biter) → soluk açıklama.
- Özellik listesi kart değil: iki sütun, ince çizgiyle ayrılmış maddeler, altında mono teknik not.
- İndirme bölümü hero'nun hemen altında (kullanıcı kararı 2026-11-14).

## Hareket
- Canlı pencere: servisler sırayla "Durdu → Başlıyor → Çalışıyor", günlük satırları akar; "Hepsini başlat" düğmesiyle tekrar oynar.
- Bölümler kaydırınca 16 px yukarıdan yumuşakça belirir (0.6 s).
- `prefers-reduced-motion`: pencere doğrudan "çalışıyor" hâlinde, belirme yok.

## Simgeler
Basit çizgi simgeler (2 px kalınlık, yuvarlak uç), satır içi SVG. İşletim sistemi logoları yalnız indirme kartlarında.

## Kurallar
- Dışarıya istek yok (yalnız GitHub API: sürüm numarası ve indirme bağlantıları). Yazı tipi, betik, görsel hepsi sitede.
- Sıkı CSP: satır içi stil ve betik yok.
- Her metin iki dilde (`site-src/strings.json`); yeni bölüm eklerken ikisini birden yaz.
