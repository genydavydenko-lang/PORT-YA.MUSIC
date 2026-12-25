using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    private readonly LocalDatabase _database = new();
    private readonly ObservableCollection<DisplayItem> _items = [];
    private readonly LibVLC _libVlc;
    private readonly LibVLCSharp.Shared.MediaPlayer _player;
    private readonly DispatcherTimer _progressTimer;
    private readonly List<Track> _queue = [];
    private readonly Dictionary<string, string> _waveBatchIds = [];
    private YandexMusicClient? _client;
    private Media? _currentMedia;
    private long _uid;
    private int _queueIndex = -1;
    private int _playRequest;
    private bool _isWave;
    private bool _paused;
    private bool _isAdvancing;
    private bool _isSeeking;
    private bool _ignoreSelection;
    private string? _currentBatchId;

    public MainWindow()
    {
        Core.Initialize();
        _libVlc = new LibVLC("--no-video", "--quiet");
        _player = new LibVLCSharp.Shared.MediaPlayer(_libVlc) { Volume = 85 };
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _progressTimer.Tick += (_, _) => UpdateProgress();
        InitializeComponent();
        ItemsList.ItemsSource = _items;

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
        };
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
        catch (Exception ex) { MessageBox.Show(ex.Message, "MusicPort", MessageBoxButton.OK, MessageBoxImage.Warning); }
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
        _isWave = false;
        _items.Clear();
        ItemsList.SelectedIndex = -1;
        PageTitle.Text = "Мои плейлисты";
        PageSubtitle.Text = "Плейлисты вашего аккаунта Яндекс Музыки.";
        var playlists = await _client.Playlists.GetByUserAsync(_uid.ToString());
        foreach (var playlist in playlists)
            _items.Add(new DisplayItem(playlist.Title, $"{playlist.TrackCount} треков", playlist));
        SidebarStatus.Text = $"Загружено плейлистов: {playlists.Count}";
    }

    private async void Playlists_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadPlaylistsAsync(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadPlaylistsAsync(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ignoreSelection || _client is null || ItemsList.SelectedItem is not DisplayItem item) return;
        if (item.Payload is Track selectedTrack)
        {
            var trackIndex = _queue.FindIndex(t => t.Id == selectedTrack.Id);
            if (trackIndex >= 0) await PlayTrackAtAsync(trackIndex);
            return;
        }
        if (item.Payload is not Playlist playlist) return;
        try
        {
            _isWave = false;
            var full = await _client.Playlists.GetAsync(playlist.Uid.ToString(), playlist.Kind.ToString());
            if (full is null) return;
            _items.Clear();
            PageTitle.Text = full.Title;
            PageSubtitle.Text = $"{full.TrackCount} треков · ревизия {full.Revision}";
            _queue.Clear();
            _queue.AddRange(full.Tracks.Where(t => t.Track is not null).Select(t => t.Track!));
            _queueIndex = -1;
            foreach (var track in _queue)
                _items.Add(new DisplayItem(track.Title, string.Join(", ", track.Artists.Select(a => a.Name)), track));
        }
        catch (Exception ex) { ShowError(ex); }
    }

    // One click starts the personalized station. Rotor supplies a rolling queue;
    // each next request is chained from the track that just played.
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
            _queue.Clear();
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
            _items.Add(new DisplayItem(track.Title, string.Join(", ", track.Artists.Select(a => a.Name)), track));
        }
        _currentBatchId = batch.BatchId;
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
        var track = _queue[index];
        PlayerStatus.Text = "Загружаем аудио…";
        try
        {
            var url = await _client.Tracks.GetDirectLinkAsync(track.Id);
            if (requestId != _playRequest) return;
            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException("Яндекс не выдал ссылку на полный аудиопоток. Проверьте подписку и доступность трека.");
            var media = new Media(_libVlc, new Uri(url));
            media.AddOption(":http-reconnect");
            media.AddOption(":network-caching=1500");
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
            _paused = false;
            NowTitle.Text = track.Title;
            NowArtist.Text = string.Join(", ", track.Artists.Select(a => a.Name));
            PlayerStatus.Text = _isWave ? "Моя волна · запуск…" : "Подключаемся…";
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
                await _client.Radio.SendStationFeedbackTrackStartedAsync(WaveStation, track.Id, batchId);
                _ = EnsureWaveQueueAsync();
            }
        }
        catch (Exception ex)
        {
            if (requestId == _playRequest)
            {
                PlayerStatus.Text = "Не удалось воспроизвести";
                MessageBox.Show(ex.Message, "MusicPort · плеер", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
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
                await _client.Radio.SendStationFeedbackTrackFinishedAsync(WaveStation, finished.Id,
                    Math.Max(0, finished.DurationMs / 1000d), batchId);
            }
            await NextTrackAsync(false);
        }
        catch (Exception ex) { PlayerStatus.Text = "Ошибка продолжения эфира: " + ex.Message; }
        finally { _isAdvancing = false; }
    }

    private async Task NextTrackAsync(bool reportSkip = true)
    {
        if (_queueIndex < 0) return;
        if (reportSkip && _isWave && _client is not null)
        {
            var current = _queue[_queueIndex];
            _waveBatchIds.TryGetValue(current.Id, out var batchId);
            await _client.Radio.SendStationFeedbackSkipAsync(WaveStation, current.Id,
                Math.Max(0, _player.Time / 1000d), batchId);
        }
        if (_isWave && _queue.Count - _queueIndex <= 2)
            await EnsureWaveQueueAsync();
        var next = _queueIndex + 1;
        if (next < _queue.Count) await PlayTrackAtAsync(next);
        else PlayerStatus.Text = "Волна ожидает следующую подборку";
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        try { await NextTrackAsync(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_queueIndex <= 0) return;
        await PlayTrackAtAsync(_queueIndex - 1);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_queueIndex < 0) return;
        if (!_paused)
        {
            _player.Pause();
            _paused = true;
            PlayPauseButton.Content = "▶";
            PlayerStatus.Text = "Пауза";
        }
        else
        {
            _player.Play();
            _paused = false;
            PlayPauseButton.Content = "Ⅱ";
            PlayerStatus.Text = _isWave ? "Моя волна · эфир" : "Воспроизведение";
        }
    }

    private void UpdateProgress()
    {
        if (_queueIndex < 0 || _isSeeking) return;
        var position = Math.Max(0, _player.Time);
        var track = _queue[_queueIndex];
        var duration = track.DurationMs > 0 ? track.DurationMs : _player.Length;
        if (duration > 0)
        {
            ProgressSlider.Maximum = duration;
            ProgressSlider.Value = Math.Min(position, duration);
            DurationLabel.Text = FormatTime(duration / 1000);
        }
        ElapsedLabel.Text = FormatTime(position / 1000);
    }

    private void ProgressSlider_MouseDown(object sender, MouseButtonEventArgs e) => _isSeeking = true;

    private void ProgressSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_queueIndex >= 0)
        {
            _player.Time = (long)ProgressSlider.Value;
            ElapsedLabel.Text = FormatTime(_player.Time / 1000);
        }
        _isSeeking = false;
    }

    private static string FormatTime(long seconds)
        => $"{seconds / 60}:{seconds % 60:00}";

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

    private sealed record DisplayItem(string Title, string Subtitle, object Payload);
}