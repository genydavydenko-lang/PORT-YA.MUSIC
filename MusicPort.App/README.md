# MusicPort

Native Windows desktop client built with .NET 8 WPF. The UI is implemented in WPF and does not embed the Yandex Music website.

## Current baseline
- OAuth Device Code sign-in. The browser is used only for the Yandex authorization step.
- Session token encrypted with Windows DPAPI for the current Windows user.
- Load the account's playlists and inspect tracks.
- Minimal playback bar using the native WPF MediaPlayer.
- "My Wave" requests recommendations from Yandex Rotor and reports track-start feedback.
- Local SQLite database for playback history and future playlist metadata/cache.

## Run
Requires Windows and .NET 8 SDK:
```powershell
dotnet restore MusicPort.App/MusicPort.App.csproj
dotnet run --project MusicPort.App/MusicPort.App.csproj
```

## Local data
Database: `%LOCALAPPDATA%\MusicPort\musicport.db`  
Encrypted session: `%LOCALAPPDATA%\MusicPort\session.dat`

## Synchronization design
Yandex playlists remain owned and synchronized by Yandex. MusicPort reads them through the API and keeps a local cache. MusicPort-specific playlists and user-owned audio files need a separate sync service (for example Supabase Storage + Postgres metadata). Do not mirror or redistribute catalogue tracks from Yandex. For shared playlists, sync only track identifiers/metadata for Yandex tracks and upload only files the user owns or has permission to distribute.

## Notes
The YandexMusic .NET client is unofficial and depends on undocumented service endpoints. Login and API behavior can change without notice. A valid subscription may be required for full-length playback.
