using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using VideoTriage.Models;

namespace VideoTriage.Persistence;

/// <summary>
/// SQLite-backed cache for scanned video metadata, partial hashes, perceptual hashes, and thumbnails.
/// Uses WAL mode and serialized writes to support concurrent worker threads safely.
/// </summary>
public sealed class SqliteVideoCacheRepository : IVideoCacheRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SqliteVideoCacheRepository(string? databasePath = null)
    {
        string dbPath = string.IsNullOrWhiteSpace(databasePath)
            ? Path.Combine(AppContext.BaseDirectory, "video_cache.db")
            : databasePath;

        string? directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 10
        };

        _connectionString = builder.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;

                CREATE TABLE IF NOT EXISTS VideoCache (
                    FullPath            TEXT PRIMARY KEY COLLATE NOCASE,
                    FileSizeBytes       INTEGER NOT NULL,
                    LastWriteTimeTicks  INTEGER NOT NULL,
                    PartialHash         TEXT NULL,
                    DurationSeconds     REAL NULL,
                    Width               INTEGER NULL,
                    Height              INTEGER NULL,
                    VideoCodec          TEXT NULL,
                    AudioCodec          TEXT NULL,
                    BitrateBps          INTEGER NULL,
                    FrameRate           REAL NULL,
                    FrameHashesBlob     BLOB NULL,
                    ThumbnailJpeg       BLOB NULL,
                    UpdatedAtUtcTicks   INTEGER NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_VideoCache_SizeHash
                    ON VideoCache (FileSizeBytes, PartialHash);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<Dictionary<string, VideoFileInfo>> LoadAllUnderRootAsync(
        string rootFolder,
        CancellationToken cancellationToken = default)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootFolder))
            + Path.DirectorySeparatorChar;

        var map = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                FullPath,
                FileSizeBytes,
                LastWriteTimeTicks,
                PartialHash,
                DurationSeconds,
                Width,
                Height,
                VideoCodec,
                AudioCodec,
                BitrateBps,
                FrameRate,
                FrameHashesBlob,
                ThumbnailJpeg
            FROM VideoCache;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string fullPath = reader.GetString(0);
            if (!fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long size = reader.GetInt64(1);
            DateTime lastWriteUtc = new(reader.GetInt64(2), DateTimeKind.Utc);
            string? partialHash = reader.IsDBNull(3) ? null : reader.GetString(3);

            VideoMetadata? metadata = null;
            if (!reader.IsDBNull(4))
            {
                metadata = new VideoMetadata
                {
                    DurationSeconds = reader.GetDouble(4),
                    Width = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                    Height = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                    VideoCodec = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                    AudioCodec = reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
                    BitrateBps = reader.IsDBNull(9) ? 0 : reader.GetInt64(9),
                    FrameRate = reader.IsDBNull(10) ? 0.0 : reader.GetDouble(10)
                };
            }

            ulong[]? frameHashes = reader.IsDBNull(11)
                ? null
                : DeserializeUlongArray((byte[])reader[11]);

            byte[]? thumbnail = reader.IsDBNull(12)
                ? null
                : (byte[])reader[12];

            map[fullPath] = new VideoFileInfo
            {
                FullPath = fullPath,
                FileSizeBytes = size,
                LastWriteTimeUtc = lastWriteUtc,
                PartialHash = partialHash,
                Metadata = metadata,
                FrameHashes = frameHashes,
                ThumbnailJpeg = thumbnail
            };
        }

        return map;
    }

    public async Task<VideoFileInfo?> TryGetValidAsync(
        string fullPath,
        long fileSizeBytes,
        DateTime lastWriteTimeUtc,
        bool isInRootFolder,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                FileSizeBytes,
                LastWriteTimeTicks,
                PartialHash,
                DurationSeconds,
                Width,
                Height,
                VideoCodec,
                AudioCodec,
                BitrateBps,
                FrameRate,
                FrameHashesBlob,
                ThumbnailJpeg
            FROM VideoCache
            WHERE FullPath = $fullPath
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$fullPath", fullPath);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        long cachedSize = reader.GetInt64(0);
        long cachedTicks = reader.GetInt64(1);
        if (cachedSize != fileSizeBytes || cachedTicks != lastWriteTimeUtc.Ticks)
        {
            return null;
        }

        string? partialHash = reader.IsDBNull(2) ? null : reader.GetString(2);

        VideoMetadata? metadata = null;
        if (!reader.IsDBNull(3))
        {
            metadata = new VideoMetadata
            {
                DurationSeconds = reader.GetDouble(3),
                Width = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                Height = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                VideoCodec = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                AudioCodec = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                BitrateBps = reader.IsDBNull(8) ? 0 : reader.GetInt64(8),
                FrameRate = reader.IsDBNull(9) ? 0.0 : reader.GetDouble(9)
            };
        }

        ulong[]? frameHashes = reader.IsDBNull(10)
            ? null
            : DeserializeUlongArray((byte[])reader[10]);

        byte[]? thumbnail = reader.IsDBNull(11)
            ? null
            : (byte[])reader[11];

        return new VideoFileInfo
        {
            FullPath = fullPath,
            IsInRootFolder = isInRootFolder,
            FileSizeBytes = fileSizeBytes,
            LastWriteTimeUtc = lastWriteTimeUtc,
            PartialHash = partialHash,
            Metadata = metadata,
            FrameHashes = frameHashes,
            ThumbnailJpeg = thumbnail
        };
    }

    public async Task UpsertAsync(VideoFileInfo video, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO VideoCache (
                    FullPath,
                    FileSizeBytes,
                    LastWriteTimeTicks,
                    PartialHash,
                    DurationSeconds,
                    Width,
                    Height,
                    VideoCodec,
                    AudioCodec,
                    BitrateBps,
                    FrameRate,
                    FrameHashesBlob,
                    ThumbnailJpeg,
                    UpdatedAtUtcTicks
                )
                VALUES (
                    $fullPath,
                    $fileSizeBytes,
                    $lastWriteTimeTicks,
                    $partialHash,
                    $durationSeconds,
                    $width,
                    $height,
                    $videoCodec,
                    $audioCodec,
                    $bitrateBps,
                    $frameRate,
                    $frameHashesBlob,
                    $thumbnailJpeg,
                    $updatedAtUtcTicks
                )
                ON CONFLICT(FullPath) DO UPDATE SET
                    FileSizeBytes      = excluded.FileSizeBytes,
                    LastWriteTimeTicks = excluded.LastWriteTimeTicks,
                    PartialHash        = COALESCE(excluded.PartialHash, VideoCache.PartialHash),
                    DurationSeconds    = COALESCE(excluded.DurationSeconds, VideoCache.DurationSeconds),
                    Width              = COALESCE(excluded.Width, VideoCache.Width),
                    Height             = COALESCE(excluded.Height, VideoCache.Height),
                    VideoCodec         = COALESCE(excluded.VideoCodec, VideoCache.VideoCodec),
                    AudioCodec         = COALESCE(excluded.AudioCodec, VideoCache.AudioCodec),
                    BitrateBps         = COALESCE(excluded.BitrateBps, VideoCache.BitrateBps),
                    FrameRate          = COALESCE(excluded.FrameRate, VideoCache.FrameRate),
                    FrameHashesBlob    = COALESCE(excluded.FrameHashesBlob, VideoCache.FrameHashesBlob),
                    ThumbnailJpeg      = COALESCE(excluded.ThumbnailJpeg, VideoCache.ThumbnailJpeg),
                    UpdatedAtUtcTicks  = excluded.UpdatedAtUtcTicks;
                """;

            cmd.Parameters.AddWithValue("$fullPath", video.FullPath);
            cmd.Parameters.AddWithValue("$fileSizeBytes", video.FileSizeBytes);
            cmd.Parameters.AddWithValue("$lastWriteTimeTicks", video.LastWriteTimeUtc.Ticks);
            cmd.Parameters.AddWithValue("$partialHash", (object?)video.PartialHash ?? DBNull.Value);

            if (video.Metadata is { } meta)
            {
                cmd.Parameters.AddWithValue("$durationSeconds", meta.DurationSeconds);
                cmd.Parameters.AddWithValue("$width", meta.Width);
                cmd.Parameters.AddWithValue("$height", meta.Height);
                cmd.Parameters.AddWithValue("$videoCodec", meta.VideoCodec);
                cmd.Parameters.AddWithValue("$audioCodec", meta.AudioCodec);
                cmd.Parameters.AddWithValue("$bitrateBps", meta.BitrateBps);
                cmd.Parameters.AddWithValue("$frameRate", meta.FrameRate);
            }
            else
            {
                cmd.Parameters.AddWithValue("$durationSeconds", DBNull.Value);
                cmd.Parameters.AddWithValue("$width", DBNull.Value);
                cmd.Parameters.AddWithValue("$height", DBNull.Value);
                cmd.Parameters.AddWithValue("$videoCodec", DBNull.Value);
                cmd.Parameters.AddWithValue("$audioCodec", DBNull.Value);
                cmd.Parameters.AddWithValue("$bitrateBps", DBNull.Value);
                cmd.Parameters.AddWithValue("$frameRate", DBNull.Value);
            }

            byte[]? frameBlob = video.FrameHashes is { Length: > 0 }
                ? SerializeUlongArray(video.FrameHashes)
                : null;

            cmd.Parameters.AddWithValue("$frameHashesBlob", (object?)frameBlob ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$thumbnailJpeg", (object?)video.ThumbnailJpeg ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$updatedAtUtcTicks", DateTime.UtcNow.Ticks);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpsertBatchAsync(
        IReadOnlyCollection<VideoFileInfo> videos,
        CancellationToken cancellationToken = default)
    {
        if (videos.Count == 0)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var tx = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO VideoCache (
                    FullPath,
                    FileSizeBytes,
                    LastWriteTimeTicks,
                    PartialHash,
                    DurationSeconds,
                    Width,
                    Height,
                    VideoCodec,
                    AudioCodec,
                    BitrateBps,
                    FrameRate,
                    FrameHashesBlob,
                    ThumbnailJpeg,
                    UpdatedAtUtcTicks
                )
                VALUES (
                    $fullPath,
                    $fileSizeBytes,
                    $lastWriteTimeTicks,
                    $partialHash,
                    $durationSeconds,
                    $width,
                    $height,
                    $videoCodec,
                    $audioCodec,
                    $bitrateBps,
                    $frameRate,
                    $frameHashesBlob,
                    $thumbnailJpeg,
                    $updatedAtUtcTicks
                )
                ON CONFLICT(FullPath) DO UPDATE SET
                    FileSizeBytes      = excluded.FileSizeBytes,
                    LastWriteTimeTicks = excluded.LastWriteTimeTicks,
                    PartialHash        = COALESCE(excluded.PartialHash, VideoCache.PartialHash),
                    DurationSeconds    = COALESCE(excluded.DurationSeconds, VideoCache.DurationSeconds),
                    Width              = COALESCE(excluded.Width, VideoCache.Width),
                    Height             = COALESCE(excluded.Height, VideoCache.Height),
                    VideoCodec         = COALESCE(excluded.VideoCodec, VideoCache.VideoCodec),
                    AudioCodec         = COALESCE(excluded.AudioCodec, VideoCache.AudioCodec),
                    BitrateBps         = COALESCE(excluded.BitrateBps, VideoCache.BitrateBps),
                    FrameRate          = COALESCE(excluded.FrameRate, VideoCache.FrameRate),
                    FrameHashesBlob    = COALESCE(excluded.FrameHashesBlob, VideoCache.FrameHashesBlob),
                    ThumbnailJpeg      = COALESCE(excluded.ThumbnailJpeg, VideoCache.ThumbnailJpeg),
                    UpdatedAtUtcTicks  = excluded.UpdatedAtUtcTicks;
                """;

            var pFullPath = cmd.Parameters.Add("$fullPath", SqliteType.Text);
            var pSize = cmd.Parameters.Add("$fileSizeBytes", SqliteType.Integer);
            var pTicks = cmd.Parameters.Add("$lastWriteTimeTicks", SqliteType.Integer);
            var pHash = cmd.Parameters.Add("$partialHash", SqliteType.Text);
            var pDur = cmd.Parameters.Add("$durationSeconds", SqliteType.Real);
            var pWidth = cmd.Parameters.Add("$width", SqliteType.Integer);
            var pHeight = cmd.Parameters.Add("$height", SqliteType.Integer);
            var pVCodec = cmd.Parameters.Add("$videoCodec", SqliteType.Text);
            var pACodec = cmd.Parameters.Add("$audioCodec", SqliteType.Text);
            var pBitrate = cmd.Parameters.Add("$bitrateBps", SqliteType.Integer);
            var pFps = cmd.Parameters.Add("$frameRate", SqliteType.Real);
            var pFrames = cmd.Parameters.Add("$frameHashesBlob", SqliteType.Blob);
            var pThumb = cmd.Parameters.Add("$thumbnailJpeg", SqliteType.Blob);
            var pUpdated = cmd.Parameters.Add("$updatedAtUtcTicks", SqliteType.Integer);

            long nowTicks = DateTime.UtcNow.Ticks;
            foreach (VideoFileInfo video in videos)
            {
                pFullPath.Value = video.FullPath;
                pSize.Value = video.FileSizeBytes;
                pTicks.Value = video.LastWriteTimeUtc.Ticks;
                pHash.Value = (object?)video.PartialHash ?? DBNull.Value;

                if (video.Metadata is { } meta)
                {
                    pDur.Value = meta.DurationSeconds;
                    pWidth.Value = meta.Width;
                    pHeight.Value = meta.Height;
                    pVCodec.Value = meta.VideoCodec;
                    pACodec.Value = meta.AudioCodec;
                    pBitrate.Value = meta.BitrateBps;
                    pFps.Value = meta.FrameRate;
                }
                else
                {
                    pDur.Value = DBNull.Value;
                    pWidth.Value = DBNull.Value;
                    pHeight.Value = DBNull.Value;
                    pVCodec.Value = DBNull.Value;
                    pACodec.Value = DBNull.Value;
                    pBitrate.Value = DBNull.Value;
                    pFps.Value = DBNull.Value;
                }

                byte[]? frameBlob = video.FrameHashes is { Length: > 0 }
                    ? SerializeUlongArray(video.FrameHashes)
                    : null;

                pFrames.Value = (object?)frameBlob ?? DBNull.Value;
                pThumb.Value = (object?)video.ThumbnailJpeg ?? DBNull.Value;
                pUpdated.Value = nowTicks;

                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdatePathAsync(string oldFullPath, string newFullPath, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Remove any stale row already occupying newFullPath before updating.
            await using (var deleteCmd = connection.CreateCommand())
            {
                deleteCmd.Transaction = tx;
                deleteCmd.CommandText = "DELETE FROM VideoCache WHERE FullPath = $newPath AND FullPath <> $oldPath;";
                deleteCmd.Parameters.AddWithValue("$newPath", newFullPath);
                deleteCmd.Parameters.AddWithValue("$oldPath", oldFullPath);
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var updateCmd = connection.CreateCommand())
            {
                updateCmd.Transaction = tx;
                updateCmd.CommandText = """
                    UPDATE VideoCache
                    SET FullPath = $newPath, UpdatedAtUtcTicks = $updatedAt
                    WHERE FullPath = $oldPath;
                    """;
                updateCmd.Parameters.AddWithValue("$newPath", newFullPath);
                updateCmd.Parameters.AddWithValue("$oldPath", oldFullPath);
                updateCmd.Parameters.AddWithValue("$updatedAt", DateTime.UtcNow.Ticks);
                await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RemoveAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM VideoCache WHERE FullPath = $fullPath;";
            cmd.Parameters.AddWithValue("$fullPath", fullPath);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> PruneMissingUnderRootAsync(
        string rootFolder,
        IReadOnlySet<string> existingFullPaths,
        CancellationToken cancellationToken = default)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootFolder))
            + Path.DirectorySeparatorChar;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            var stalePaths = new List<string>();
            await using (var selectCmd = connection.CreateCommand())
            {
                selectCmd.CommandText = "SELECT FullPath FROM VideoCache;";
                await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    string cachedPath = reader.GetString(0);
                    if (cachedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
                        !existingFullPaths.Contains(cachedPath))
                    {
                        stalePaths.Add(cachedPath);
                    }
                }
            }

            if (stalePaths.Count == 0)
            {
                return 0;
            }

            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var deleteCmd = connection.CreateCommand();
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM VideoCache WHERE FullPath = $path;";
            var pathParam = deleteCmd.Parameters.Add("$path", SqliteType.Text);

            foreach (string stale in stalePaths)
            {
                pathParam.Value = stale;
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return stalePaths.Count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writeLock.Dispose();
        SqliteConnection.ClearAllPools();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static byte[] SerializeUlongArray(ulong[] values)
    {
        byte[] buffer = new byte[values.Length * sizeof(ulong)];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(i * sizeof(ulong), sizeof(ulong)), values[i]);
        }

        return buffer;
    }

    private static ulong[] DeserializeUlongArray(byte[] bytes)
    {
        int count = bytes.Length / sizeof(ulong);
        ulong[] result = new ulong[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i * sizeof(ulong), sizeof(ulong)));
        }

        return result;
    }
}
