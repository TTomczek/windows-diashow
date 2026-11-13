using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace diashow;

public sealed record PlaylistSummary(Guid Id, string Name);

public sealed record PlaylistFolderSnapshot(
    IReadOnlyList<PlaylistSummary> Playlists,
    Guid? ActivePlaylistId,
    IReadOnlySet<string> ActiveRelativePaths);

public enum PlaylistNameError
{
    Empty,
    TooLong,
    Duplicate
}

public sealed class PlaylistNameException(PlaylistNameError error)
    : Exception(error switch
    {
        PlaylistNameError.Empty => "Playlist names cannot be empty.",
        PlaylistNameError.TooLong => "Playlist names cannot exceed 100 text elements.",
        _ => "A playlist with that name already exists."
    })
{
    public PlaylistNameError Error { get; } = error;
}

public sealed class PlaylistStore
{
    private static readonly object ProviderLock = new();
    private static bool _providerInitialized;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;

    public PlaylistStore(string? databasePath = null)
    {
        _databasePath = databasePath
            ?? Environment.GetEnvironmentVariable("DIASHOW_PLAYLISTS_PATH")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "diashow",
                "playlists.db");
    }

    public async Task<PlaylistFolderSnapshot> LoadFolderAsync(
        string folderPath,
        CancellationToken cancellationToken = default)
    {
        var (_, folderKey) = NormalizeFolder(folderPath);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var playlists = new List<PlaylistSummary>();

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT id, name
                FROM playlists
                WHERE folder_key = $folder
                """;
            command.Parameters.AddWithValue("$folder", folderKey);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                playlists.Add(new PlaylistSummary(Guid.Parse(reader.GetString(0)), reader.GetString(1)));
        }

        playlists.Sort((left, right) =>
            StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name));

        Guid? activePlaylistId = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT active_playlist_id
                FROM folder_state
                WHERE folder_key = $folder
                """;
            command.Parameters.AddWithValue("$folder", folderKey);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value is string idText &&
                Guid.TryParse(idText, out var id) &&
                playlists.Any(playlist => playlist.Id == id))
                activePlaylistId = id;
        }

        var memberPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (activePlaylistId is { } activeId)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT relative_path
                FROM playlist_items
                WHERE playlist_id = $playlist
                """;
            command.Parameters.AddWithValue("$playlist", activeId.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                memberPaths.Add(reader.GetString(0));
        }

        return new PlaylistFolderSnapshot(playlists, activePlaylistId, memberPaths);
    }

    public async Task<PlaylistSummary> CreatePlaylistAsync(
        string folderPath,
        string name,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPath, folderKey) = NormalizeFolder(folderPath);
        var normalizedName = NormalizeName(name);
        var id = Guid.NewGuid();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        try
        {
            await ThrowIfDuplicateNameAsync(
                connection, transaction, folderKey, normalizedName, null, cancellationToken);

            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO playlists (id, folder_key, name, name_key, created_utc)
                    VALUES ($id, $folder, $name, $nameKey, $created)
                    """;
                command.Parameters.AddWithValue("$id", id.ToString("D"));
                command.Parameters.AddWithValue("$folder", folderKey);
                command.Parameters.AddWithValue("$name", normalizedName);
                command.Parameters.AddWithValue("$nameKey", normalizedName.ToUpperInvariant());
                command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await SaveActivePlaylistAsync(connection, transaction, normalizedPath, folderKey, id, cancellationToken);
            transaction.Commit();
            return new PlaylistSummary(id, normalizedName);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            throw new PlaylistNameException(PlaylistNameError.Duplicate);
        }
    }

    public async Task<PlaylistSummary> RenamePlaylistAsync(
        string folderPath,
        Guid playlistId,
        string name,
        CancellationToken cancellationToken = default)
    {
        var (_, folderKey) = NormalizeFolder(folderPath);
        var normalizedName = NormalizeName(name);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        try
        {
            await ThrowIfDuplicateNameAsync(
                connection, transaction, folderKey, normalizedName, playlistId, cancellationToken);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE playlists
                SET name = $name, name_key = $nameKey
                WHERE id = $id AND folder_key = $folder
                """;
            command.Parameters.AddWithValue("$name", normalizedName);
            command.Parameters.AddWithValue("$nameKey", normalizedName.ToUpperInvariant());
            command.Parameters.AddWithValue("$id", playlistId.ToString("D"));
            command.Parameters.AddWithValue("$folder", folderKey);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                throw new InvalidOperationException("The playlist does not exist in this folder.");
            transaction.Commit();
            return new PlaylistSummary(playlistId, normalizedName);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            throw new PlaylistNameException(PlaylistNameError.Duplicate);
        }
    }

    public async Task DeletePlaylistAsync(
        string folderPath,
        Guid playlistId,
        CancellationToken cancellationToken = default)
    {
        var (_, folderKey) = NormalizeFolder(folderPath);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();

        await using (var activeCommand = connection.CreateCommand())
        {
            activeCommand.Transaction = transaction;
            activeCommand.CommandText = """
                SELECT 1
                FROM folder_state
                WHERE folder_key = $folder AND active_playlist_id = $id
                """;
            activeCommand.Parameters.AddWithValue("$folder", folderKey);
            activeCommand.Parameters.AddWithValue("$id", playlistId.ToString("D"));
            if (await activeCommand.ExecuteScalarAsync(cancellationToken) is not null)
                throw new InvalidOperationException("The active playlist cannot be deleted.");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM playlists WHERE id = $id AND folder_key = $folder";
        command.Parameters.AddWithValue("$id", playlistId.ToString("D"));
        command.Parameters.AddWithValue("$folder", folderKey);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            throw new InvalidOperationException("The playlist does not exist in this folder.");
        transaction.Commit();
    }

    public async Task SetActivePlaylistAsync(
        string folderPath,
        Guid? playlistId,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPath, folderKey) = NormalizeFolder(folderPath);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        if (playlistId is { } id)
        {
            await using var verifyCommand = connection.CreateCommand();
            verifyCommand.Transaction = transaction;
            verifyCommand.CommandText = """
                SELECT 1 FROM playlists
                WHERE id = $id AND folder_key = $folder
                """;
            verifyCommand.Parameters.AddWithValue("$id", id.ToString("D"));
            verifyCommand.Parameters.AddWithValue("$folder", folderKey);
            if (await verifyCommand.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("The playlist does not exist in this folder.");
        }

        await SaveActivePlaylistAsync(
            connection, transaction, normalizedPath, folderKey, playlistId, cancellationToken);
        transaction.Commit();
    }

    public async Task<IReadOnlySet<string>> GetMembershipsAsync(
        string folderPath,
        Guid playlistId,
        CancellationToken cancellationToken = default)
    {
        var (_, folderKey) = NormalizeFolder(folderPath);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT item.relative_path
            FROM playlist_items AS item
            INNER JOIN playlists AS playlist ON playlist.id = item.playlist_id
            WHERE playlist.folder_key = $folder AND playlist.id = $id
            """;
        command.Parameters.AddWithValue("$folder", folderKey);
        command.Parameters.AddWithValue("$id", playlistId.ToString("D"));
        var memberships = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            memberships.Add(reader.GetString(0));
        return memberships;
    }

    public async Task SetMembershipAsync(
        string folderPath,
        Guid playlistId,
        string relativePath,
        bool isMember,
        CancellationToken cancellationToken = default)
    {
        var (_, folderKey) = NormalizeFolder(folderPath);
        var normalizedRelativePath = NormalizeRelativePath(relativePath);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();

        await using (var verifyCommand = connection.CreateCommand())
        {
            verifyCommand.Transaction = transaction;
            verifyCommand.CommandText = """
                SELECT 1 FROM playlists
                WHERE id = $id AND folder_key = $folder
                """;
            verifyCommand.Parameters.AddWithValue("$id", playlistId.ToString("D"));
            verifyCommand.Parameters.AddWithValue("$folder", folderKey);
            if (await verifyCommand.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("The playlist does not exist in this folder.");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", playlistId.ToString("D"));
        command.Parameters.AddWithValue("$path", normalizedRelativePath);
        command.Parameters.AddWithValue("$pathKey", normalizedRelativePath.ToUpperInvariant());
        command.CommandText = isMember
            ? """
              INSERT INTO playlist_items (playlist_id, relative_path, path_key)
              VALUES ($id, $path, $pathKey)
              ON CONFLICT (playlist_id, path_key) DO NOTHING
              """
            : "DELETE FROM playlist_items WHERE playlist_id = $id AND path_key = $pathKey";
        await command.ExecuteNonQueryAsync(cancellationToken);
        transaction.Commit();
    }

    public async Task<IReadOnlySet<Guid>> GetMembershipsForItemAsync(
        string folderPath,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        var (_, folderKey) = NormalizeFolder(folderPath);
        var normalizedRelativePath = NormalizeRelativePath(relativePath);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT item.playlist_id
            FROM playlist_items AS item
            INNER JOIN playlists AS playlist ON playlist.id = item.playlist_id
            WHERE playlist.folder_key = $folder AND item.path_key = $pathKey
            """;
        command.Parameters.AddWithValue("$folder", folderKey);
        command.Parameters.AddWithValue("$pathKey", normalizedRelativePath.ToUpperInvariant());
        var memberships = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            memberships.Add(Guid.Parse(reader.GetString(0)));
        return memberships;
    }

    public static string GetRelativePath(string folderPath, string itemPath)
    {
        var root = NormalizeFolder(folderPath).NormalizedPath;
        var item = Path.GetFullPath(itemPath);
        var relative = Path.GetRelativePath(root, item);
        return NormalizeRelativePath(relative);
    }

    public static string GetAbsolutePath(string folderPath, string relativePath)
    {
        var root = NormalizeFolder(folderPath).NormalizedPath;
        var canonicalRelativePath = NormalizeRelativePath(relativePath)
            .Replace('/', Path.DirectorySeparatorChar);
        var item = Path.GetFullPath(Path.Combine(root, canonicalRelativePath));
        var relative = Path.GetRelativePath(root, item);
        if (relative == "." ||
            relative == ".." ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
            throw new ArgumentException("The relative path is outside the slideshow directory.", nameof(relativePath));
        return item;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var connection = CreateConnection();
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
            return;

        await _initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_databasePath))!);
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA foreign_keys = ON;
                CREATE TABLE IF NOT EXISTS playlists (
                    id TEXT PRIMARY KEY NOT NULL,
                    folder_key TEXT NOT NULL,
                    name TEXT NOT NULL,
                    name_key TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    UNIQUE (folder_key, name_key)
                );
                CREATE INDEX IF NOT EXISTS idx_playlists_folder ON playlists(folder_key);
                CREATE TABLE IF NOT EXISTS playlist_items (
                    playlist_id TEXT NOT NULL REFERENCES playlists(id) ON DELETE CASCADE,
                    relative_path TEXT NOT NULL,
                    path_key TEXT NOT NULL,
                    PRIMARY KEY (playlist_id, path_key)
                );
                CREATE TABLE IF NOT EXISTS folder_state (
                    folder_key TEXT PRIMARY KEY NOT NULL,
                    folder_path TEXT NOT NULL,
                    active_playlist_id TEXT NULL REFERENCES playlists(id) ON DELETE SET NULL
                );
                PRAGMA user_version = 1;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private SqliteConnection CreateConnection()
    {
        lock (ProviderLock)
        {
            if (!_providerInitialized)
            {
                Batteries_V2.Init();
                _providerInitialized = true;
            }
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true
        }.ToString();
        return new SqliteConnection(connectionString);
    }

    private static async Task ThrowIfDuplicateNameAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string folderKey,
        string name,
        Guid? exceptPlaylistId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM playlists
            WHERE folder_key = $folder AND name_key = $nameKey
              AND ($except IS NULL OR id <> $except)
            """;
        command.Parameters.AddWithValue("$folder", folderKey);
        command.Parameters.AddWithValue("$nameKey", name.ToUpperInvariant());
        command.Parameters.AddWithValue("$except", exceptPlaylistId?.ToString("D") is { } value
            ? value
            : DBNull.Value);
        if (await command.ExecuteScalarAsync(cancellationToken) is not null)
            throw new PlaylistNameException(PlaylistNameError.Duplicate);
    }

    private static async Task SaveActivePlaylistAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string folderPath,
        string folderKey,
        Guid? playlistId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO folder_state (folder_key, folder_path, active_playlist_id)
            VALUES ($folder, $path, $active)
            ON CONFLICT (folder_key) DO UPDATE SET
                folder_path = excluded.folder_path,
                active_playlist_id = excluded.active_playlist_id
            """;
        command.Parameters.AddWithValue("$folder", folderKey);
        command.Parameters.AddWithValue("$path", folderPath);
        command.Parameters.AddWithValue("$active", playlistId?.ToString("D") is { } value
            ? value
            : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string NormalizeName(string name)
    {
        var normalizedName = name.Trim();
        if (normalizedName.Length == 0)
            throw new PlaylistNameException(PlaylistNameError.Empty);
        if (StringInfo.ParseCombiningCharacters(normalizedName).Length > 100)
            throw new PlaylistNameException(PlaylistNameError.TooLong);
        return normalizedName;
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new ArgumentException("A playlist item path must be relative.", nameof(relativePath));

        var canonicalPath = relativePath.Replace('\\', '/');
        if (canonicalPath.Split('/').Any(segment => segment == ".."))
            throw new ArgumentException("A playlist item path cannot leave the slideshow directory.", nameof(relativePath));
        return canonicalPath;
    }

    private static (string NormalizedPath, string FolderKey) NormalizeFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            throw new ArgumentException("A slideshow directory is required.", nameof(folderPath));
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        return (normalizedPath, normalizedPath.ToUpperInvariant());
    }
}
