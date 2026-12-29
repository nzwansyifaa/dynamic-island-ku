# Dynamic Island untuk Windows

Aplikasi **Dynamic Island** native untuk Windows berbasis **C# / WPF (.NET 8)** — ringan, melayang halus di tengah atas layar, dengan animasi morphing lembut ala iOS dan tanpa dependensi NuGet eksternal.

## Fitur Utama

1. **Floating Pill (Compact Mode)**
   - Melayang di tengah atas layar (`Always on Top`, tersembunyi dari `Alt+Tab`).
   - Menampilkan jam real-time, mini album art / visualizer equalizer saat musik diputar, badge jumlah to-do aktif, dan indikator baterai/charging.
   - Klik atau arahkan kursor (*hover*) untuk memperbesar panel secara halus.

2. **Kontrol Musik & Media (SMTC)**
   - Terintegrasi langsung dengan Windows Media Session (Spotify, Chrome, Edge, Firefox, VLC, Media Player, dll.).
   - Menampilkan judul lagu, artis, sumber aplikasi, album art, progress bar (bisa di-seek), tombol Play/Pause/Prev/Next, serta slider volume cepat.

3. **Indikator Sistem & HUD Otomatis**
   - HUD volume otomatis muncul sesaat saat tombol volume/mute ditekan.
   - HUD daya otomatis muncul saat charger dipasang atau dilepas.
   - Tab **Sistem** menampilkan status baterai, estimasi sisa waktu, jam & tanggal, dan kontrol volume.

4. **To-Do dengan Reminder**
   - Tambah tugas cepat dengan preset pengingat (`+5m`, `+15m`, `+30m`, `+1j`) atau jam kustom (`HH:mm`).
   - Saat waktu pengingat tiba, Dynamic Island otomatis membesar dengan peringatan warna amber, bunyi notifikasi, tombol **Selesai**, dan **+5 menit** (snooze).
   - Data tersimpan otomatis di `%AppData%\DynamicIsland\todos.json`.

5. **Ask AI (Gemini API)**
   - Tanya langsung ke Google Gemini dari dalam Dynamic Island (ringkasan, ide, terjemahan, kode singkat).
   - Mendukung riwayat obrolan singkat, tombol **Salin** jawaban, dan pilihan model (`gemini-3.5-flash-lite`, `gemini-2.5-flash`, `gemini-2.5-pro`, atau model kustom).
   - API key disimpan **terenkripsi** menggunakan Windows DPAPI di `%AppData%\DynamicIsland\settings.json`.

6. **System Tray & Menu Klik Kanan**
   - Ikon di system tray untuk membuka/menutup panel, membuka pengaturan, atau keluar.
   - Klik kanan pada island untuk pin/unpin, toggle Always on Top, reset posisi, atau keluar.
   - Tekan `Esc` untuk menutup panel dengan cepat.

## Cara Menjalankan

Pastikan **.NET 8 SDK** sudah terpasang, lalu jalankan di folder proyek:

```powershell
dotnet run
```

Atau build file executable:

```powershell
dotnet build -c Release
.\bin\Release\net8.0-windows10.0.19041.0\DynamicIsland.exe
```

## Cara Mengaktifkan Ask AI (Gemini)

1. Buat API key di Google AI Studio: https://aistudio.google.com/apikey
2. Buka Dynamic Island → tab **Sistem**
3. Masukkan API key pada kolom **GEMINI API KEY**
4. Pilih model (default: `gemini-3.5-flash-lite`) lalu klik **Simpan Pengaturan**
5. Pindah ke tab **Ask AI** dan mulai bertanya!
