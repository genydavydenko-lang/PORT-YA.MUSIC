using System.IO;
using Microsoft.Data.Sqlite;

namespace MusicPort;

internal sealed class LocalDatabase
{
    private readonly string _connectionString;

    public LocalDatabase()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicPort");
        Directory.CreateDirectory(folder);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "musicport.db") }.ToString();
    }

    public async Task InitializeAsync()
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync();
        var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS AppSettings (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS PlayHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TrackId TEXT NOT NULL,
                TrackTitle TEXT NOT NULL,
                PlayedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_PlayHistory_PlayedAt ON PlayHistory(PlayedAt);
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task SavePlayedTrackAsync(string id, string title)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync();
        var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO PlayHistory(TrackId, TrackTitle, PlayedAt) VALUES($id, $title, $at)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync();
    }
}
