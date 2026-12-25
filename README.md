# PORT-YA.MUSIC

MusicPort is a native Windows desktop client built with .NET 8 and WPF. It uses the YandexMusic .NET client as an API adapter; it does not embed or display the Yandex Music website.

## Desktop app
See [MusicPort.App](MusicPort.App/README.md).

Quick start on Windows with .NET 8 SDK:
```powershell
dotnet run --project MusicPort.App/MusicPort.App.csproj
```

## Repository layout
- `MusicPort.App/` — our Windows desktop application.
- `YandexMusic-0.7.0/` — upstream .NET API library source retained as a separate reference/dependency project.

## Synchronization model
- Yandex-owned playlists and catalogue tracks are fetched from Yandex on demand; Yandex remains the source of truth for those objects.
- SQLite stores local app data, cache/history, and later MusicPort-specific playlist metadata.
- Cross-user MusicPort playlists and user-owned audio require a separate backend (metadata database + object storage). Only audio the uploader owns or is authorized to share should be synchronized. Yandex catalogue audio is never copied into MusicPort cloud storage.
