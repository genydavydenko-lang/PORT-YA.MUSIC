using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using YandexMusic;
using YandexMusic.Authentication;
using YandexMusic.Models.Playlists;
using YandexMusic.Models.Radio;
using YandexMusic.Models.Tracks;

namespace MusicPort;

public partial class MainWindow : Window
{
    private readonly LocalDatabase _database = new();
    private readonly ObservableCollection<DisplayItem> _items = [];
    private readonly MediaPlayer _player = new();
    private YandexMusicClient? _client;
    private long _uid;
    private readonly List<Track> _queue = [];
    private int _queueIndex = -1;
    private bool _isWave;
    private bool _paused;

    public MainWindow()
    {
        InitializeComponent();
        ItemsList.ItemsSource = _items;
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
        _player.MediaEnded += (_, _) => Dispatcher.Invoke(NextTrack);
        _player.MediaFailed += (_, e) => Dispatcher.Invoke(() => PlayerStatus.Text = e.ErrorException?.Message ?? "Ошибка воспроизведения");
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
        _items.Clear();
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
        if (_client is null || ItemsList.SelectedItem is not DisplayItem item) return;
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
            foreach (var shortTrack in full.Tracks)
            {
                if (shortTrack.Track is { } track)
                    _items.Add(new DisplayItem(track.Title, string.Join(", ", track.Artists.Select(a => a.Name)), track));
            }
            _queue.Clear();
            _queue.AddRange(full.Tracks.Where(t => t.Track is not null).Select(t => t.Track!));
            _queueIndex = -1;
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Wave_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || !_client.Authentication.IsAuthenticated) { MessageBox.Show("Сначала войдите в Яндекс Музыку."); return; }
        try
        {
            _isWave = true;
            _items.Clear();
            PageTitle.Text = "Моя волна";
            PageSubtitle.Text = "Персональная радиостанция Яндекса. Ваши прослушивания и оценки влияют на рекомендации.";
            var batch = await _client.Radio.GetStationTracksAsync("user:onyourwave");
            if (batch is null) { PlayerStatus.Text = "Волна не вернула треки"; return; }
            _queue.Clear();
            _queue.AddRange(batch.Sequence.Where(s => s.Track is not null).Select(s => s.Track!));
            foreach (var track in _queue)
                _items.Add(new DisplayItem(track.Title, string.Join(", ", track.Artists.Select(a => a.Name)), track));
            if (_queue.Count > 0) await PlayTrackAtAsync(0);
            PlayerStatus.Text = $"Получено треков: {_queue.Count}";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task PlayTrackAtAsync(int index)
    {
        if (_client is null || index < 0 || index >= _queue.Count) return;
        _queueIndex = index;
        var track = _queue[index];
        var url = await _client.Tracks.GetDirectLinkAsync(track.Id);
        if (string.IsNullOrWhiteSpace(url)) { PlayerStatus.Text = "Нет доступного потока для трека"; return; }
        _player.Open(new Uri(url));
        _player.Play();
        _paused = false;
        NowTitle.Text = track.Title;
        NowArtist.Text = string.Join(", ", track.Artists.Select(a => a.Name));
        PlayerStatus.Text = "Воспроизведение";
        PlayPauseButton.Content = "Ⅱ";
        await _database.SavePlayedTrackAsync(track.Id, track.Title);
        if (_isWave)
            await _client.Radio.SendStationFeedbackTrackStartedAsync("user:onyourwave", track.Id);
    }

    private async void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_queueIndex < 0) return;
        if (!_paused) { _player.Pause(); _paused = true; PlayPauseButton.Content = "▶"; PlayerStatus.Text = "Пауза"; }
        else { _player.Play(); _paused = false; PlayPauseButton.Content = "Ⅱ"; PlayerStatus.Text = "Воспроизведение"; }
        await Task.CompletedTask;
    }

    private async void Next_Click(object sender, RoutedEventArgs e) => await NextTrackAsync();
    private async void Previous_Click(object sender, RoutedEventArgs e)
        => await PlayTrackAtAsync(Math.Max(0, _queueIndex - 1));

    private async Task NextTrackAsync()
    {
        if (_isWave && _client is not null && _queueIndex >= _queue.Count - 2)
        {
            var batch = await _client.Radio.GetStationTracksAsync("user:onyourwave");
            if (batch is not null)
                _queue.AddRange(batch.Sequence.Where(s => s.Track is not null).Select(s => s.Track!));
        }
        if (_queueIndex + 1 < _queue.Count) await PlayTrackAtAsync(_queueIndex + 1);
    }

    private void NextTrack() => _ = NextTrackAsync();

    private void Logout_Click(object sender, RoutedEventArgs e)
    {
        _player.Stop();
        _client?.Dispose();
        _client = null;
        TokenStore.Clear();
        _queue.Clear();
        _items.Clear();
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
