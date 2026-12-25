using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace VideoTriage.Scanning;

/// <summary>
/// Computes a fast partial SHA-256 hash using file length + first 1 MB + last 1 MB
/// for rapid Level-1 exact duplicate detection.
/// </summary>
public sealed class PartialHashService
{
    public const int DefaultChunkSizeBytes = 1024 * 1024; // 1 MB

    private readonly int _chunkSizeBytes;

    public PartialHashService(int chunkSizeBytes = DefaultChunkSizeBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSizeBytes);
        _chunkSizeBytes = chunkSizeBytes;
    }

    public async Task<string> ComputePartialHashAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        long fileLength = stream.Length;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        // Include exact file length in the digest to guarantee size sensitivity.
        byte[] lengthBytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, fileLength);
        hasher.AppendData(lengthBytes);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            if (fileLength <= (long)_chunkSizeBytes * 2)
            {
                // Small file: hash full content once.
                await AppendBytesAsync(stream, hasher, buffer, fileLength, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Hash first chunk.
                await AppendBytesAsync(stream, hasher, buffer, _chunkSizeBytes, cancellationToken).ConfigureAwait(false);

                // Seek and hash last chunk.
                stream.Seek(fileLength - _chunkSizeBytes, SeekOrigin.Begin);
                await AppendBytesAsync(stream, hasher, buffer, _chunkSizeBytes, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        byte[] hashBytes = hasher.GetHashAndReset();
        return Convert.ToHexStringLower(hashBytes);
    }

    private static async Task AppendBytesAsync(
        Stream stream,
        IncrementalHash hasher,
        byte[] buffer,
        long bytesToRead,
        CancellationToken cancellationToken)
    {
        long remaining = bytesToRead;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            hasher.AppendData(buffer, 0, read);
            remaining -= read;
        }
    }
}
