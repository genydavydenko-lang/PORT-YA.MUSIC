using System.IO;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using YandexMusic;
using YandexMusic.Authentication;
using YandexMusic.Models.Playlists;
using YandexMusic.Models.Radio;
using YandexMusic.Models.Tracks;

namespace MusicPort;

public partial class MainWindow : Window
{
    private const string WaveStation = "user:onyourwave";
    private const string ReleasesApi = "https://api.github.com/repos/genydavydenko-lang/PORT-YA.MUSIC/releases/latest";
    private static readonly string CurrentVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly Random Random = new();
    private readonly Dictionary<string, Task<string?>> _directLinkTasks = new();

    private readonly LocalDatabase _database = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<DisplayItem> _items = [];
    private readonly LibVLC _libVlc;
    private readonly LibVLCSharp.Shared.MediaPlayer _player;
    private readonly DispatcherTimer _progressTimer;
    private readonly List<Track> _queue = [];
    private readonly List<LocalAudioTrack> _localQueue = [];
    private readonly Dictionary<string, string> _waveBatchIds = [];
    private readonly SemaphoreSlim _playlistLoadGate = new(1, 1);
    private YandexMusicClient? _client;
    private Media? _currentMedia;
    private long _uid;
    private int _queueIndex = -1;
    private int _localQueueIndex = -1;
    private int _playRequest;
    private bool _isWave;
    private bool _isLocalPlayback;
    private bool _isAdvancing;
    private bool _isSeeking;
    private double _pendingSeekValue;
    private DateTime _ignoreProgressUntilUtc = DateTime.MinValue;
    private bool _ignoreSelection;
    private bool _shuffle;
    private string _streamQuality = "hq";
    private string? _currentPlaylistCoverUrl;

    public MainWindow()
    {
        Core.Initialize();
        _libVlc = new LibVLC("--no-video", "--quiet");
        _player = new LibVLCSharp.Shared.MediaPlayer(_libVlc) { Volume = 85 };
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _progressTimer.Tick += (_, _) => UpdateProgress();
        InitializeComponent();
        ItemsList.ItemsSource = _items;
        VolumeSlider.Value = 85;

        _player.EndReached += (_, _) => Dispatcher.BeginInvoke(() => _ = AdvanceAfterNaturalEndAsync());
        _player.EncounteredError += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            PlayerStatus.Text = "Ошибка аудиопотока";
            PlayPauseButton.Content = "▶";
        });
        _player.Playing += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            PlayerStatus.Text = _isWave ? "Моя волна · эфир" : "Воспроизведение";
            PlayPauseButton.Content = "Ⅱ";
        });
        _player.Paused += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            PlayerStatus.Text = "Пауза";
            PlayPauseButton.Content = "▶";
        });

        Loaded += async (_, _) =>
        {
            await _database.InitializeAsync();
            var token = TokenStore.Load();
            if (!string.IsNullOrWhiteSpace(token))
            {
                try
                {
                    _client = new YandexMusicClient();
                    _client.Authentication.SignInWithToken(token);
                    await LoadAccountAsync();
                }
                catch
                {
                    TokenStore.Clear();
                    SetSignedOut();
                }
            }
        };
        Closed += (_, _) =>
        {
            _progressTimer.Stop();
            _player.Stop();
            _currentMedia?.Dispose();
            _player.Dispose();
            _libVlc.Dispose();
            _playlistLoadGate.Dispose();
        };
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MusicPort-Desktop/1.1");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        LoginButton.IsEnabled = false;
        try
        {
            _client?.Dispose();
            _client = new YandexMusicClient();
            var code = await _client.Authentication.RequestDeviceCodeAsync();
            Process.Start(new ProcessStartInfo(code.VerificationUrl) { UseShellExecute = true });
            MessageBox.Show($"Откройте страницу Яндекса и введите код:\n\n{code.UserCode}\n\nПосле подтверждения вернитесь в MusicPort.", "Вход в Яндекс Музыку", MessageBoxButton.OK, MessageBoxImage.Information);
            var expires = DateTimeOffset.UtcNow.AddSeconds(code.ExpiresIn);
            OAuthToken? token = null;
            while (DateTimeOffset.UtcNow < expires && token is null)
            {
                await Task.Delay(Math.Max(2, code.Interval) * 1000);
                token = await _client.Authentication.PollDeviceTokenAsync(code.Code);
            }
            if (token is null) throw new TimeoutException("Время подтверждения входа истекло.");
            _client.Authentication.SignInWithToken(token.AccessToken);
            TokenStore.Save(token.AccessToken);
            await LoadAccountAsync();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { LoginButton.IsEnabled = true; }
    }

    private async Task LoadAccountAsync()
    {
        if (_client is null || !_client.Authentication.IsAuthenticated) return;
        var status = await _client.Account.GetStatusAsync();
        _uid = status?.Account.Uid ?? 0;
        AccountLabel.Text = _uid == 0 ? "Авторизован" : $"Аккаунт · {_uid}";
        LoginButton.Visibility = Visibility.Collapsed;
        LogoutButton.Visibility = Visibility.Visible;
        SidebarStatus.Text = "Подключено к Яндекс Музыке.";
        await LoadPlaylistsAsync();
    }

    private async Task LoadPlaylistsAsync()
    {
        if (_client is null || _uid == 0) return;
        await _playlistLoadGate.WaitAsync();
        try
        {
            _isWave = false;
            _isLocalPlayback = false;
            _items.Clear();
            ItemsList.SelectedIndex = -1;
            PageTitle.Text = "Мои плейлисты";
            PageSubtitle.Text = "Плейлисты вашего аккаунта Яндекс Музыки.";
            var playlists = await _client.Playlists.GetByUserAsync(_uid.ToString());
            var unique = playlists
                .GroupBy(p => (p.Uid, p.Kind))
                .Select(g => g.First())
                .ToList();
            _items.Clear();
            foreach (var playlist in unique)
                _items.Add(new DisplayItem(playlist.Title, $"{playlist.TrackCount} треков", playlist, BuildCoverUrl(playlist.Cover?.Uri ?? playlist.OgImage)));
            SidebarStatus.Text = $"Загружено плейлистов: {unique.Count}";
        }
        finally { _playlistLoadGate.Release(); }
    }

    private async void Playlists_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadPlaylistsAsync(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void UpdateApp_Click(object sender, RoutedEventArgs e)
    {
        UpdateAppButton.IsEnabled = false;
        UpdateAppButton.Content = "Проверяем…";
        string? zipPath = null;
        try
        {
            using var response = await Http.GetAsync(ReleasesApi, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                MessageBox.Show("Пока нет опубликованных релизов MusicPort.", "Обновление MusicPort", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            var latestText = tag.TrimStart('v', 'V');
            if (!Version.TryParse(latestText, out var latest) || !Version.TryParse(CurrentVersion, out var current))
                throw new InvalidOperationException($"Не удалось определить версию релиза: {tag}");

            if (latest <= current)
            {
                MessageBox.Show($"Установлена последняя версия MusicPort ({CurrentVersion}).", "Обновление MusicPort", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var asset = root.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), "MusicPort-win-x64.zip", StringComparison.OrdinalIgnoreCase));
            if (asset.ValueKind == JsonValueKind.Undefined)
                throw new InvalidOperationException($"Найдена версия {tag}, но в релизе нет архива MusicPort-win-x64.zip.");

            var downloadUrl = asset.GetProperty("browser_download_url").GetString();
            if (string.IsNullOrWhiteSpace(downloadUrl) ||
                !Uri.TryCreate(downloadUrl, UriKind.Absolute, out var parsedUrl) ||
                parsedUrl.Scheme != Uri.UriSchemeHttps ||
                parsedUrl.Host is not ("github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com"))
                throw new InvalidOperationException("GitHub вернул некорректную ссылку на архив обновления.");

            var expectedSize = asset.TryGetProperty("size", out var sizeElement) ? sizeElement.GetInt64() : 0L;
            var expectedDigest = asset.TryGetProperty("digest", out var digestElement) ? digestElement.GetString() : null;

            var answer = MessageBox.Show(
                $"Доступна версия {tag} (сейчас {CurrentVersion}). Скачать и установить её? Приложение перезапустится.",
                "Обновление MusicPort", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            zipPath = Path.Combine(Path.GetTempPath(), $"MusicPort-update-{Guid.NewGuid():N}.zip");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            using var downloadResponse = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            downloadResponse.EnsureSuccessStatusCode();

            var total = downloadResponse.Content.Headers.ContentLength ?? expectedSize;
            await using (var input = await downloadResponse.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true))
            {
                var buffer = new byte[131072];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    received += read;
                    if (total > 0)
                    {
                        var percent = Math.Clamp((int)(received * 100 / total), 0, 100);
                        UpdateAppButton.Content = $"Скачивание {percent}%";
                    }
                    else
                    {
                        UpdateAppButton.Content = $"Скачано {received / 1024 / 1024} МБ";
                    }
                }
                await output.FlushAsync(timeout.Token);
                if (expectedSize > 0 && received != expectedSize)
                    throw new InvalidDataException($"Архив скачан не полностью: {received} из {expectedSize} байт.");
            }

            if (!string.IsNullOrWhiteSpace(expectedDigest) && expectedDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                await using var verifyStream = File.OpenRead(zipPath);
                var actualHash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(verifyStream, timeout.Token));
                var expectedHash = expectedDigest["sha256:".Length..];
                if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма архива не совпала. Обновление отменено.");
            }

            UpdateAppButton.Content = "Подготовка установки…";
            var appPath = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var exePath = Environment.ProcessPath ?? Path.Combine(appPath, "MusicPort.exe");
            var processId = Environment.ProcessId;
            var scriptPath = Path.Combine(Path.GetTempPath(), $"MusicPort-update-{Guid.NewGuid():N}.ps1");
            var script = """
                $ErrorActionPreference = 'Stop'
                $processId = __PROCESS_ID__
                $zip = '__ZIP_PATH__'
                $destination = '__APP_PATH__'
                $exe = '__EXE_PATH__'
                $stage = Join-Path $env:TEMP ('MusicPort-stage-' + [guid]::NewGuid().ToString('N'))
                $log = Join-Path $env:TEMP 'MusicPort-update-error.log'
                try {
                    New-Item -ItemType Directory -Path $stage -Force | Out-Null
                    Expand-Archive -LiteralPath $zip -DestinationPath $stage -Force
                    $payload = Get-ChildItem -LiteralPath $stage -Filter 'MusicPort.exe' -File -Recurse | Select-Object -First 1
                    if (-not $payload) { throw 'В архиве не найден MusicPort.exe.' }
                    $source = $payload.Directory.FullName
                    while (Get-Process -Id $processId -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 500 }
                    Get-ChildItem -LiteralPath $source -Force | ForEach-Object {
                        Copy-Item -LiteralPath $_.FullName -Destination $destination -Recurse -Force
                    }
                    if (-not (Test-Path -LiteralPath $exe)) { throw 'После обновления MusicPort.exe не найден.' }
                    Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue
                    Start-Process -FilePath $exe
                    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
                } catch {
                    $_ | Out-String | Add-Content -LiteralPath $log
                    Start-Process -FilePath 'notepad.exe' -ArgumentList $log
                }
                """
                .Replace("__PROCESS_ID__", processId.ToString())
                .Replace("__ZIP_PATH__", zipPath.Replace("'", "''"))
                .Replace("__APP_PATH__", appPath.Replace("'", "''"))
                .Replace("__EXE_PATH__", exePath.Replace("'", "''"));

            await File.WriteAllTextAsync(scriptPath, script);
            var updater = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            updater.ArgumentList.Add("-NoProfile");
            updater.ArgumentList.Add("-ExecutionPolicy");
            updater.ArgumentList.Add("Bypass");
            updater.ArgumentList.Add("-File");
            updater.ArgumentList.Add(scriptPath);
            if (Process.Start(updater) is null)
                throw new InvalidOperationException("Не удалось запустить установщик обновления.");

            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            if (zipPath is not null)
            {
                try { File.Delete(zipPath); } catch { }
            }
            UpdateAppButton.Content = "Ошибка обновления";
            ShowError(ex);
        }
        finally
        {
            UpdateAppButton.IsEnabled = true;
            if (UpdateAppButton.Content is "Проверяем…" or "Подготовка установки…")
                UpdateAppButton.Content = "Проверить обновления";
        }
    }

    private static string GetLocalMusicFolder()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusicPort", "Files", "LocalMusic");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private void LocalMusic_Click(object sender, RoutedEventArgs e) => LoadLocalMusic();

    private void LoadLocalMusic()
    {
        try
        {
            var folder = GetLocalMusicFolder();
            var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".aiff" };
            _localQueue.Clear();
            _localQueue.AddRange(Directory.EnumerateFiles(folder)
                .Where(path => extensions.Contains(Path.GetExtension(path)))
                .OrderBy(path => Path.GetFileName(path), StringComparer.CurrentCultureIgnoreCase)
                .Select(path => new LocalAudioTrack(Path.GetFileNameWithoutExtension(path), path)));

            _isLocalPlayback = false;
            _queueIndex = -1;
            _localQueueIndex = -1;
            _items.Clear();
            ItemsList.SelectedIndex = -1;
            PageTitle.Text = "Локальная музыка";
            PageSubtitle.Text = $"Файлы из {folder}";
            foreach (var track in _localQueue)
                _items.Add(new DisplayItem(track.Title, Path.GetFileName(track.Path), track));
            SidebarStatus.Text = $"Локальных композиций: {_localQueue.Count}";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ImportLocalTracks_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить музыку в MusicPort",
            Filter = "Аудиофайлы|*.mp3;*.flac;*.wav;*.m4a;*.aac;*.ogg;*.opus;*.wma;*.aiff|Все файлы|*.*",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var folder = GetLocalMusicFolder();
            var imported = 0;
            foreach (var source in dialog.FileNames)
            {
                var name = Path.GetFileNameWithoutExtension(source);
                var extension = Path.GetExtension(source);
                var destination = Path.Combine(folder, Path.GetFileName(source));
                if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                    continue;

                var suffix = 2;
                while (File.Exists(destination))
                    destination = Path.Combine(folder, $"{name} ({suffix++}){extension}");

                File.Copy(source, destination, overwrite: false);
                imported++;
            }

            LoadLocalMusic();
            SidebarStatus.Text = $"Добавлено файлов: {imported}. Хранилище: {folder}";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void PlayLocalTrackAt(int index)
    {
        if (index < 0 || index >= _localQueue.Count) return;
        try
        {
            ++_playRequest;
            _isLocalPlayback = true;
            _isWave = false;
            _queueIndex = -1;
            _localQueueIndex = index;
            var track = _localQueue[index];
            var media = new Media(_libVlc, track.Path, FromType.FromPath);
            media.AddOption(":no-video");
            _player.Stop();
            var previousMedia = _currentMedia;
            _currentMedia = media;
            if (!_player.Play(media))
            {
                _currentMedia = previousMedia;
                media.Dispose();
                throw new InvalidOperationException("VLC не смог открыть локальный аудиофайл.");
            }
            previousMedia?.Dispose();

            NowTitle.Text = track.Title;
            NowArtist.Text = "Локальный файл";
            SetNowCover(null);
            PlayPauseButton.Content = "Ⅱ";
            ElapsedLabel.Text = "0:00";
            DurationLabel.Text = _player.Length > 0 ? FormatTime(_player.Length / 1000) : "0:00";
            ProgressSlider.Value = 0;
            ProgressSlider.Maximum = Math.Max(1, _player.Length);
            _progressTimer.Start();

            _ignoreSelection = true;
            var visibleIndex = _items.ToList().FindIndex(item => item.Payload is LocalAudioTrack local && local.Path == track.Path);
            if (visibleIndex >= 0) ItemsList.SelectedIndex = visibleIndex;
            _ignoreSelection = false;
        }
        catch (Exception ex)
        {
            _ignoreSelection = false;
            ShowError(ex);
        }
    }

    private sealed record LocalAudioTrack(string Title, string Path);

    private async void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ignoreSelection || _client is null || ItemsList.SelectedItem is not DisplayItem item) return;
        if (item.Payload is Track selectedTrack)
        {
            var trackIndex = _queue.FindIndex(t => t.Id == selectedTrack.Id);
            if (trackIndex >= 0) await PlayTrackAtAsync(trackIndex);
            return;
        }
        if (item.Payload is LocalAudioTrack localTrack)
        {
            var localIndex = _localQueue.FindIndex(t => t.Path == localTrack.Path);
            if (localIndex >= 0) PlayLocalTrackAt(localIndex);
            return;
        }
        if (item.Payload is not Playlist playlist) return;
        try
        {
            _isWave = false;
            _currentPlaylistCoverUrl = playlist.Cover?.Uri ?? playlist.OgImage;
            var full = await _client.Playlists.GetAsync(playlist.Uid.ToString(), playlist.Kind.ToString());
            if (full is null) return;
            _items.Clear();
            PageTitle.Text = full.Title;
            PageSubtitle.Text = $"{full.TrackCount} треков · ревизия {full.Revision}";
            _currentPlaylistCoverUrl = full.Cover?.Uri ?? full.OgImage ?? _currentPlaylistCoverUrl;
            _queue.Clear();
            _directLinkTasks.Clear();
            _queue.AddRange(full.Tracks.Where(t => t.Track is not null).Select(t => t.Track!));
            _queueIndex = -1;
            foreach (var track in _queue)
                _items.Add(new DisplayItem(track.Title, string.Join(", ", track.Artists.Select(a => a.Name)), track, BuildCoverUrl(track.CoverUri ?? track.OgImage)));
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Wave_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || !_client.Authentication.IsAuthenticated)
        {
            MessageBox.Show("Сначала войдите в Яндекс Музыку.");
            return;
        }
        try
        {
            _isWave = true;
            _isLocalPlayback = false;
            _currentPlaylistCoverUrl = null;
            _queue.Clear();
            _directLinkTasks.Clear();
            _waveBatchIds.Clear();
            _queueIndex = -1;
            _items.Clear();
            ItemsList.SelectedIndex = -1;
            PageTitle.Text = "Моя волна";
            PageSubtitle.Text = "Персональный эфир. MusicPort сам подбирает и включает следующие треки.";
            PlayerStatus.Text = "Подключаем Мою волну…";
            SidebarStatus.Text = "Получаем персональную музыкальную подборку.";
            var batch = await _client.Radio.GetStationTracksAsync(WaveStation);
            if (batch is null || batch.Sequence.Count == 0)
                throw new InvalidOperationException("Яндекс не вернул треки для Моей волны.");
            AppendWaveBatch(batch);
            await _client.Radio.SendStationFeedbackRadioStartedAsync(WaveStation, "musicport-desktop", batch.BatchId);
            SidebarStatus.Text = "Эфир запущен. Следующие композиции будут подгружаться автоматически.";
            await PlayTrackAtAsync(0);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void AppendWaveBatch(StationTracksResult batch)
    {
        foreach (var track in batch.Sequence.Where(s => s.Track is not null).Select(s => s.Track!))
        {
            if (_queue.Any(existing => existing.Id == track.Id)) continue;
            _queue.Add(track);
            _waveBatchIds[track.Id] = batch.BatchId;
            _items.Add(new DisplayItem(track.Title, string.Join(", ", track.Artists.Select(a => a.Name)), track, BuildCoverUrl(track.CoverUri ?? track.OgImage)));
        }
    }

    private async Task EnsureWaveQueueAsync()
    {
        if (!_isWave || _client is null || _queue.Count - _queueIndex > 2) return;
        var lastTrackId = _queueIndex >= 0 && _queueIndex < _queue.Count ? _queue[_queueIndex].Id : null;
        var batch = await _client.Radio.GetStationTracksAsync(WaveStation, queue: lastTrackId);
        if (batch is not null) AppendWaveBatch(batch);
    }

    private async Task PlayTrackAtAsync(int index)
    {
        if (_client is null || index < 0 || index >= _queue.Count) return;
        var requestId = ++_playRequest;
        _isLocalPlayback = false;
        var track = _queue[index];
        PlayerStatus.Text = "Загружаем аудио…";
        try
        {
            _ = PrefetchAdjacentTrackLinks(index);
            var url = await GetDirectLinkCachedAsync(track);
            if (requestId != _playRequest) return;
            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException("Яндекс не выдал ссылку на полный аудиопоток. Проверьте подписку и доступность трека.");
            var media = new Media(_libVlc, new Uri(url));
            media.AddOption(":http-reconnect");
            media.AddOption(":network-caching=1200");
            _player.Stop();
            var previousMedia = _currentMedia;
            _currentMedia = media;
            if (!_player.Play(media))
            {
                _currentMedia = previousMedia;
                media.Dispose();
                throw new InvalidOperationException("VLC не смог открыть аудиопоток.");
            }
            previousMedia?.Dispose();

            _queueIndex = index;
            UpdatePauseState(false);
            NowTitle.Text = track.Title;
            NowArtist.Text = string.Join(", ", track.Artists.Select(a => a.Name));
            SetNowCover(track.CoverUri ?? track.OgImage);
            PlayerStatus.Text = _isWave ? "Моя волна · подключение…" : "Подключаемся…";
            PlayPauseButton.Content = "Ⅱ";
            DurationLabel.Text = FormatTime(track.DurationMs / 1000);
            ElapsedLabel.Text = "0:00";
            ProgressSlider.Value = 0;
            ProgressSlider.Maximum = Math.Max(1, track.DurationMs);
            _progressTimer.Start();

            _ignoreSelection = true;
            var visibleIndex = _items.ToList().FindIndex(x => x.Payload is Track t && t.Id == track.Id);
            if (visibleIndex >= 0) ItemsList.SelectedIndex = visibleIndex;
            _ignoreSelection = false;

            await _database.SavePlayedTrackAsync(track.Id, track.Title);
            if (_isWave && _client is not null)
            {
                _waveBatchIds.TryGetValue(track.Id, out var batchId);
                _ = SendWaveTrackStartedSafelyAsync(track.Id, batchId);
                _ = EnsureWaveQueueSafelyAsync();
            }
        }
        catch (Exception ex)
        {
            _ignoreSelection = false;
            if (requestId == _playRequest)
            {
                PlayerStatus.Text = "Не удалось воспроизвести";
                MessageBox.Show(ex.Message, "MusicPort · плеер", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private async Task SendWaveTrackStartedSafelyAsync(string trackId, string? batchId)
    {
        try { if (_client is not null) await _client.Radio.SendStationFeedbackTrackStartedAsync(WaveStation, trackId, batchId); }
        catch { /* Feedback must never block player controls. */ }
    }

    private async Task EnsureWaveQueueSafelyAsync()
    {
        try { await EnsureWaveQueueAsync(); }
        catch (Exception ex) { _ = Dispatcher.BeginInvoke(() => SidebarStatus.Text = "Не удалось подгрузить продолжение волны: " + ex.Message); }
    }

    private async Task AdvanceAfterNaturalEndAsync()
    {
        if (_isAdvancing) return;
        _isAdvancing = true;
        try
        {
            if (_isWave && _client is not null && _queueIndex >= 0)
            {
                var finished = _queue[_queueIndex];
                _waveBatchIds.TryGetValue(finished.Id, out var batchId);
                try
                {
                    _ = SendWaveFinishedSafelyAsync(finished.Id, finished.DurationMs, batchId);
                }
                catch { /* Radio feedback is non-critical. */ }
            }
            await NextTrackAsync(false);
        }
        catch (Exception ex) { PlayerStatus.Text = "Ошибка продолжения эфира: " + ex.Message; }
        finally { _isAdvancing = false; }
    }

    private async Task NextTrackAsync(bool reportSkip = true)
    {
        if (_isLocalPlayback)
        {
            if (_localQueueIndex + 1 < _localQueue.Count) PlayLocalTrackAt(_localQueueIndex + 1);
            else PlayerStatus.Text = "Локальная очередь завершена";
            return;
        }
        if (_queueIndex < 0 || _queue.Count == 0) return;
        if (reportSkip && _isWave && _client is not null)
        {
            var current = _queue[_queueIndex];
            _waveBatchIds.TryGetValue(current.Id, out var batchId);
            try
            {
                _ = SendWaveSkipSafelyAsync(current.Id, _player.Time, batchId);
            }
            catch { /* Feedback must not stop skipping. */ }
        }

        if (_isWave && _queue.Count - _queueIndex <= 2)
            _ = EnsureWaveQueueSafelyAsync();

        if (_shuffle && !_isWave)
        {
            if (_queue.Count <= 1) { PlayerStatus.Text = "Ожидаем следующую композицию…"; return; }
            int next;
            do { next = Random.Next(_queue.Count); } while (next == _queueIndex);
            await PlayTrackAtAsync(next);
            return;
        }

        var sequential = _queueIndex + 1;
        if (sequential < _queue.Count) await PlayTrackAtAsync(sequential);
        else PlayerStatus.Text = "Плейлист завершён";
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        try { await NextTrackAsync(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_isLocalPlayback)
        {
            if (_localQueueIndex > 0) PlayLocalTrackAt(_localQueueIndex - 1);
            return;
        }
        if (_queueIndex <= 0) return;
        await PlayTrackAtAsync(_queueIndex - 1);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_currentMedia is null) return;
        var shouldPause = _player.IsPlaying;
        _player.SetPause(shouldPause);
        UpdatePauseState(shouldPause);
    }

    private void UpdatePauseState(bool paused)
    {
        PlayPauseButton.Content = paused ? "▶" : "Ⅱ";
        if (paused) PlayerStatus.Text = "Пауза";
        else PlayerStatus.Text = _isWave ? "Моя волна · эфир" : "Воспроизведение";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_player is not null) _player.Volume = (int)Math.Clamp(e.NewValue, 0, 100);
    }

    private void QualityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QualityComboBox.SelectedItem is not ComboBoxItem selected || selected.Tag is not string quality || quality == _streamQuality)
            return;

        _streamQuality = quality;
        _directLinkTasks.Clear();
        SidebarStatus.Text = $"Качество потока: {selected.Content}. Новое качество применится со следующего трека.";
    }

    private void Mixer_Click(object sender, RoutedEventArgs e)
    {
        using var probe = new Equalizer();
        var bandCount = (int)probe.BandCount;
        var window = new Window
        {
            Title = "MusicPort · Профессиональный микшер",
            Owner = this,
            Width = 560,
            Height = 620,
            MinWidth = 500,
            MinHeight = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(25, 35, 38)),
            Foreground = Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = "ЗВУКОВОЙ МИКШЕР",
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(80, 220, 180)),
            Margin = new Thickness(0, 0, 0, 12)
        });

        var presetRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        presetRow.Children.Add(new TextBlock { Text = "Пресет", Width = 90, VerticalAlignment = VerticalAlignment.Center });
        var presets = new ComboBox { MinWidth = 260, Height = 30, VerticalContentAlignment = VerticalAlignment.Center };
        for (uint i = 0; i < probe.PresetCount; i++)
            presets.Items.Add(new ComboBoxItem { Content = probe.PresetName(i) ?? $"Пресет {i + 1}", Tag = i });
        presets.SelectedIndex = 0;
        presetRow.Children.Add(presets);
        root.Children.Add(presetRow);

        var enabled = new CheckBox { Content = "Эквалайзер включён", IsChecked = true, Margin = new Thickness(0, 0, 0, 12) };
        root.Children.Add(enabled);

        var preampRow = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        preampRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        preampRow.ColumnDefinitions.Add(new ColumnDefinition());
        preampRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        preampRow.Children.Add(new TextBlock { Text = "Предусиление", VerticalAlignment = VerticalAlignment.Center });
        var preamp = new Slider { Minimum = -12, Maximum = 12, Value = 0, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(preamp, 1);
        preampRow.Children.Add(preamp);
        var preampValue = new TextBlock { Text = "0 dB", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(preampValue, 2);
        preampRow.Children.Add(preampValue);
        root.Children.Add(preampRow);

        var bandSliders = new List<Slider>();
        var bandsPanel = new StackPanel();
        for (var i = 0; i < bandCount; i++)
        {
            var frequency = probe.BandFrequency((uint)i);
            var frequencyText = frequency >= 1000 ? $"{frequency / 1000:0.#} kHz" : $"{frequency:0} Hz";
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            row.Children.Add(new TextBlock { Text = frequencyText, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(180, 195, 195)) });
            var slider = new Slider { Minimum = -12, Maximum = 12, Value = 0, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(slider, 1);
            row.Children.Add(slider);
            var value = new TextBlock { Text = "0 dB", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            slider.ValueChanged += (_, args) =>
            {
                value.Text = $"{args.NewValue:+0.0;-0.0;0.0} dB";
                if (!syncing) ApplyEqualizer();
            };
            bandSliders.Add(slider);
            bandsPanel.Children.Add(row);
        }
        root.Children.Add(new TextBlock { Text = "Частотные полосы", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        root.Children.Add(bandsPanel);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var reset = new Button { Content = "Сбросить", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "Готово", Padding = new Thickness(14, 7, 14, 7), IsDefault = true };
        footer.Children.Add(reset);
        footer.Children.Add(close);
        root.Children.Add(footer);
        window.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };

        var syncing = false;
        void ApplyEqualizer()
        {
            preampValue.Text = $"{preamp.Value:+0.0;-0.0;0.0} dB";
            if (enabled.IsChecked != true)
            {
                _player.UnsetEqualizer();
                return;
            }

            using var equalizer = new Equalizer();
            equalizer.SetPreamp((float)preamp.Value);
            for (var i = 0; i < bandSliders.Count; i++)
                equalizer.SetAmp((float)bandSliders[i].Value, (uint)i);
            _player.SetEqualizer(equalizer);
        }

        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedItem is not ComboBoxItem item || item.Tag is not uint index) return;
            using var selectedPreset = new Equalizer(index);
            syncing = true;
            preamp.Value = selectedPreset.Preamp;
            for (var i = 0; i < bandSliders.Count; i++)
                bandSliders[i].Value = selectedPreset.Amp((uint)i);
            syncing = false;
            ApplyEqualizer();
        };
        preamp.ValueChanged += (_, _) => { if (!syncing) ApplyEqualizer(); };
        enabled.Checked += (_, _) => ApplyEqualizer();
        enabled.Unchecked += (_, _) => ApplyEqualizer();
        reset.Click += (_, _) =>
        {
            syncing = true;
            preamp.Value = 0;
            foreach (var slider in bandSliders) slider.Value = 0;
            syncing = false;
            presets.SelectedIndex = -1;
            ApplyEqualizer();
        };
        close.Click += (_, _) => window.Close();
        ApplyEqualizer();
        window.Show();
    }

    private void ShuffleButton_Click(object sender, RoutedEventArgs e)
    {
        _shuffle = ShuffleButton.IsChecked == true;
        ShuffleButton.Content = _shuffle ? "Случайно" : "По порядку";
    }

    private void SetNowCover(string? coverTemplate)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(coverTemplate))
            {
                NowCover.Source = null;
                return;
            }
            var url = coverTemplate.Replace("%%", "200x200");
            if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
            else if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "https://" + url.TrimStart('/');
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(url);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 96;
            bitmap.EndInit();
            NowCover.Source = bitmap;
        }
        catch { NowCover.Source = null; }
    }

    private void UpdateProgress()
    {
        if (_isSeeking || DateTime.UtcNow < _ignoreProgressUntilUtc) return;
        if (_isLocalPlayback)
        {
            var localPosition = Math.Max(0, _player.Time);
            var localDuration = _player.Length;
            if (localDuration > 0)
            {
                ProgressSlider.Maximum = localDuration;
                ProgressSlider.Value = Math.Clamp(localPosition, 0, localDuration);
                DurationLabel.Text = FormatTime(localDuration / 1000);
            }
            ElapsedLabel.Text = FormatTime(localPosition / 1000);
            return;
        }
        if (_queueIndex < 0) return;
        var position = Math.Max(0, _player.Time);
        var track = _queue[_queueIndex];
        var duration = track.DurationMs > 0 ? track.DurationMs : _player.Length;
        if (duration > 0)
        {
            ProgressSlider.Maximum = duration;
            ProgressSlider.Value = Math.Clamp(position, 0, duration);
            DurationLabel.Text = FormatTime(duration / 1000);
        }
        ElapsedLabel.Text = FormatTime(position / 1000);
    }

    private void ProgressSlider_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_queueIndex < 0 && !_isLocalPlayback) return;
        var duration = _isLocalPlayback
            ? _player.Length
            : (_queue[_queueIndex].DurationMs > 0 ? _queue[_queueIndex].DurationMs : _player.Length);
        if (duration <= 0) return;
        _isSeeking = true;
        _pendingSeekValue = ProgressSlider.Value;
        _progressTimer.Stop();
    }

    private void ProgressSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSeeking) return;
        _pendingSeekValue = ProgressSlider.Value;
        _isSeeking = false;
        ApplySeek(_pendingSeekValue);
        _ignoreProgressUntilUtc = DateTime.UtcNow.AddMilliseconds(700);
        _progressTimer.Start();
    }

    private static string FormatTime(long seconds) => $"{seconds / 60}:{seconds % 60:00}";

    private void Logout_Click(object sender, RoutedEventArgs e)
    {
        ++_playRequest;
        _progressTimer.Stop();
        _player.Stop();
        _currentMedia?.Dispose();
        _currentMedia = null;
        _client?.Dispose();
        _client = null;
        TokenStore.Clear();
        _queue.Clear();
        _items.Clear();
        _queueIndex = -1;
        NowTitle.Text = "Ничего не играет";
        NowArtist.Text = "MusicPort player";
        NowCover.Source = null;
        SetSignedOut();
    }

    private void SetSignedOut()
    {
        AccountLabel.Text = "Не авторизован";
        LoginButton.Visibility = Visibility.Visible;
        LogoutButton.Visibility = Visibility.Collapsed;
        SidebarStatus.Text = "Войдите, чтобы загрузить библиотеку.";
        PageTitle.Text = "Главная";
        PageSubtitle.Text = "Ваша музыка, без чужого веб-интерфейса.";
    }

    private void ShowError(Exception ex) => MessageBox.Show(ex.Message, "MusicPort", MessageBoxButton.OK, MessageBoxImage.Warning);

    
    private async Task<string?> GetDirectLinkCachedAsync(Track track)
    {
        var cacheKey = $"{_streamQuality}:{track.Id}";
        if (!_directLinkTasks.TryGetValue(cacheKey, out var task))
        {
            task = FetchDirectLinkAsync(track.Id, _streamQuality);
            _directLinkTasks[cacheKey] = task;
        }
        try { return await task; }
        catch
        {
            _directLinkTasks.Remove(cacheKey);
            throw;
        }
    }

    private async Task<string?> FetchDirectLinkAsync(string trackId, string quality)
    {
        if (_client is null) return null;
        var rendition = await _client.Tracks.GetFileInfoAsync(trackId, quality: quality, transport: "raw");
        var url = rendition?.DownloadInfo?.Url;
        if (!string.IsNullOrWhiteSpace(url)) return url;
        return await _client.Tracks.GetDirectLinkAsync(trackId);
    }

    private async Task PrefetchAdjacentTrackLinks(int index)
    {
        foreach (var candidate in new[] { index + 1, index - 1 })
        {
            if (candidate < 0 || candidate >= _queue.Count) continue;
            try { _ = await GetDirectLinkCachedAsync(_queue[candidate]); }
            catch { _directLinkTasks.Remove($"{_streamQuality}:{_queue[candidate].Id}"); }
        }
    }

    private async Task SendWaveFinishedSafelyAsync(string trackId, long durationMs, string? batchId)
    {
        try
        {
            if (_client is not null)
                await _client.Radio.SendStationFeedbackTrackFinishedAsync(WaveStation, trackId, Math.Max(0, durationMs / 1000d), batchId);
        }
        catch { }
    }

    private async Task SendWaveSkipSafelyAsync(string trackId, long elapsedMs, string? batchId)
    {
        try
        {
            if (_client is not null)
                await _client.Radio.SendStationFeedbackSkipAsync(WaveStation, trackId, Math.Max(0, elapsedMs / 1000d), batchId);
        }
        catch { }
    }

    private static string? BuildCoverUrl(string? coverTemplate)
    {
        if (string.IsNullOrWhiteSpace(coverTemplate)) return null;
        var url = coverTemplate.Replace("%%", "100x100");
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return "https://" + url.TrimStart('/');
        return url;
    }

    private void ProgressSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSeeking && _queueIndex >= 0)
            _pendingSeekValue = e.NewValue;
    }

    private void ApplySeek(double value)
    {
        if (_currentMedia is null || (_queueIndex < 0 && !_isLocalPlayback)) return;
        var duration = _isLocalPlayback
            ? _player.Length
            : (_queue[_queueIndex].DurationMs > 0 ? _queue[_queueIndex].DurationMs : _player.Length);
        if (duration <= 0) return;

        var target = (long)Math.Clamp(value, 0, duration);
        var wasPlaying = _player.IsPlaying;
        try
        {
            // Some VLC network inputs ignore a time change while decoding. Briefly
            // pause the decoder, apply the seek, then restore the previous play state.
            if (wasPlaying) _player.SetPause(true);
            _player.Time = target;
            if (wasPlaying) _player.SetPause(false);
            ElapsedLabel.Text = FormatTime(target / 1000);
        }
        catch
        {
            if (wasPlaying)
            {
                try { _player.SetPause(false); } catch { }
            }
            throw;
        }
    }

    private sealed record DisplayItem(string Title, string Subtitle, object Payload, string? CoverUrl = null);
}
