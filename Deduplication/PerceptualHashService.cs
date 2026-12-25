using System.Numerics;

namespace VideoTriage.Deduplication;

/// <summary>
/// Computes 64-bit DCT perceptual hashes (pHash) from 32x32 grayscale frames and hardware-accelerated Hamming distances.
/// </summary>
public sealed class PerceptualHashService
{
    public const int FrameWidth = 32;
    public const int FrameHeight = 32;
    public const int FrameByteLength = FrameWidth * FrameHeight;

    private const int DctSize = 8;

    // Precomputed orthonormal 1D DCT basis table for low frequencies k = 0..7 over n = 0..31.
    private static readonly double[,] CosTable = BuildCosineTable();

    private static double[,] BuildCosineTable()
    {
        var table = new double[DctSize, FrameWidth];
        double invSqrt2 = 1.0 / Math.Sqrt(2.0);

        for (int k = 0; k < DctSize; k++)
        {
            double alpha = k == 0 ? invSqrt2 : 1.0;
            for (int n = 0; n < FrameWidth; n++)
            {
                table[k, n] = alpha * Math.Cos(((2 * n + 1) * k * Math.PI) / (2.0 * FrameWidth));
            }
        }

        return table;
    }

    /// <summary>
    /// Computes a 64-bit pHash from a raw 32x32 8-bit grayscale buffer (1024 bytes, row-major).
    /// Returns 0 for nearly uniform/blank frames (e.g. solid black transitions).
    /// </summary>
    public ulong ComputePHash(ReadOnlySpan<byte> grayscale32x32)
    {
        if (grayscale32x32.Length < FrameByteLength)
        {
            throw new ArgumentException(
                $"Expected at least {FrameByteLength} bytes for a 32x32 grayscale frame, got {grayscale32x32.Length}.",
                nameof(grayscale32x32));
        }

        byte minVal = byte.MaxValue;
        byte maxVal = byte.MinValue;
        for (int i = 0; i < FrameByteLength; i++)
        {
            byte p = grayscale32x32[i];
            if (p < minVal) minVal = p;
            if (p > maxVal) maxVal = p;
        }

        // Ignore virtually flat/blank frames to prevent false matches across black intros/outros.
        if (maxVal - minVal <= 2)
        {
            return 0UL;
        }

        // Separable 2D DCT: Step 1 â€” horizontal transform for all 32 rows, keeping top 8 frequencies.
        Span<double> horizontal = stackalloc double[FrameHeight * DctSize];
        for (int y = 0; y < FrameHeight; y++)
        {
            int rowOffset = y * FrameWidth;
            int outRowOffset = y * DctSize;

            for (int v = 0; v < DctSize; v++)
            {
                double sum = 0.0;
                for (int x = 0; x < FrameWidth; x++)
                {
                    sum += grayscale32x32[rowOffset + x] * CosTable[v, x];
                }

                horizontal[outRowOffset + v] = sum;
            }
        }

        // Step 2 â€” vertical transform for top 8x8 low-frequency block, collecting the 63 AC coefficients.
        Span<double> acValues = stackalloc double[63];
        Span<double> sortedAc = stackalloc double[63];
        int acIndex = 0;

        for (int u = 0; u < DctSize; u++)
        {
            for (int v = 0; v < DctSize; v++)
            {
                if (u == 0 && v == 0)
                {
                    continue; // Skip DC component (overall brightness).
                }

                double sum = 0.0;
                for (int y = 0; y < FrameHeight; y++)
                {
                    sum += horizontal[y * DctSize + v] * CosTable[u, y];
                }

                acValues[acIndex] = sum;
                sortedAc[acIndex] = sum;
                acIndex++;
            }
        }

        sortedAc.Sort();
        double median = sortedAc[31]; // Median of 63 AC coefficients.

        ulong hash = 0UL;
        for (int i = 0; i < 63; i++)
        {
            if (acValues[i] > median)
            {
                hash |= 1UL << (i + 1);
            }
        }

        return hash;
    }

    /// <summary>
    /// Computes perceptual hashes for a concatenated raw buffer of N 32x32 grayscale frames.
    /// </summary>
    public ulong[] ComputeBatchPHashes(ReadOnlySpan<byte> concatenatedFrames, int frameCount)
    {
        var hashes = new ulong[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            int offset = i * FrameByteLength;
            if (offset + FrameByteLength <= concatenatedFrames.Length)
            {
                hashes[i] = ComputePHash(concatenatedFrames.Slice(offset, FrameByteLength));
            }
        }

        return hashes;
    }

    /// <summary>
    /// Hardware-accelerated Hamming distance between two 64-bit hashes (0..64).
    /// </summary>
    public static int ComputeHammingDistance(ulong hashA, ulong hashB) =>
        BitOperations.PopCount(hashA ^ hashB);

    /// <summary>
    /// Computes the mean Hamming distance across corresponding sampled frames.
    /// Pairs where both frames are blank (0) are skipped; returns PositiveInfinity if no informative frames exist.
    /// </summary>
    public static double ComputeAverageHammingDistance(ReadOnlySpan<ulong> hashesA, ReadOnlySpan<ulong> hashesB)
    {
        int count = Math.Min(hashesA.Length, hashesB.Length);
        if (count == 0)
        {
            return double.PositiveInfinity;
        }

        int totalDistance = 0;
        int informativeFrames = 0;

        for (int i = 0; i < count; i++)
        {
            ulong a = hashesA[i];
            ulong b = hashesB[i];

            if (a == 0UL && b == 0UL)
            {
                continue;
            }

            totalDistance += ComputeHammingDistance(a, b);
            informativeFrames++;
        }

        if (informativeFrames == 0)
        {
            return double.PositiveInfinity;
        }

        return (double)totalDistance / informativeFrames;
    }

    /// <summary>
    /// Returns true if at least one sampled frame produced a non-blank perceptual hash.
    /// </summary>
    public static bool HasInformativeHashes(ulong[]? hashes)
    {
        if (hashes is null || hashes.Length == 0)
        {
            return false;
        }

        foreach (ulong h in hashes)
        {
            if (h != 0UL)
            {
                return true;
            }
        }

        return false;
    }
}
