using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using VideoTriage.FileOperations;
using VideoTriage.Models;
using VideoTriage.Services;

namespace VideoTriage.Deduplication;

/// <summary>
/// Extracts sampled 32x32 grayscale frames (for pHash) and 50%-mark static JPEG thumbnails
/// completely in-process via LibVLCSharp headless video callbacks (no ffmpeg.exe required).
/// </summary>
public sealed class LibVlcFrameExtractor
{
    public static readonly float[] DefaultSamplePositions = [0.15f, 0.30f, 0.50f, 0.70f, 0.85f];

    private readonly HeadlessLibVlcProvider _libVlcProvider;
    private readonly TimeSpan _perSeekTimeout;

    public LibVlcFrameExtractor(HeadlessLibVlcProvider libVlcProvider, TimeSpan? perSeekTimeout = null)
    {
        _libVlcProvider = libVlcProvider;
        _perSeekTimeout = perSeekTimeout ?? TimeSpan.FromSeconds(4);
    }

    /// <summary>
    /// Extracts 5 grayscale 32x32 raw frames at 15%, 30%, 50%, 70%, 85% of the video.
    /// </summary>
    public async Task<byte[]?> ExtractSampleFramesRawAsync(
        string videoFilePath,
        double durationSeconds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoFilePath) || !File.Exists(videoFilePath))
        {
            return null;
        }

        const int width = PerceptualHashService.FrameWidth;
        const int height = PerceptualHashService.FrameHeight;

        using var session = new HeadlessCaptureSession(_libVlcProvider.Instance, width, height);
        return await session
            .CaptureGrayscaleSamplesAsync(videoFilePath, durationSeconds, DefaultSamplePositions, _perSeekTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Extracts a single static JPEG thumbnail at 50% of the video duration, preserving aspect ratio.
    /// </summary>
    public async Task<byte[]?> ExtractThumbnailJpegAsync(
        string videoFilePath,
        VideoMetadata? metadata,
        int maxWidth = 320,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoFilePath) || !File.Exists(videoFilePath))
        {
            return null;
        }

        (int thumbW, int thumbH) = ComputeThumbnailDimensions(metadata, maxWidth);
        double durationSeconds = metadata?.DurationSeconds ?? 0.0;

        using var session = new HeadlessCaptureSession(_libVlcProvider.Instance, thumbW, thumbH);
        byte[]? bgraFrame = await session
            .CaptureSingleBgraFrameAsync(videoFilePath, durationSeconds, position: 0.50f, _perSeekTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (bgraFrame is null || bgraFrame.Length < thumbW * thumbH * 4)
        {
            return null;
        }

        return EncodeBgraToJpeg(bgraFrame, thumbW, thumbH, qualityLevel: 80);
    }

    private static (int Width, int Height) ComputeThumbnailDimensions(VideoMetadata? metadata, int maxWidth)
    {
        if (metadata is not { Width: > 0, Height: > 0 })
        {
            return (maxWidth, 180);
        }

        int srcW = metadata.Width;
        int srcH = metadata.Height;

        double scale = Math.Min(1.0, (double)maxWidth / srcW);
        int targetW = Math.Max(32, ((int)Math.Round(srcW * scale)) & ~1);
        int targetH = Math.Max(32, ((int)Math.Round(srcH * scale)) & ~1);

        // Clamp extremely tall vertical videos so thumbnails fit neatly in comparison cards.
        if (targetH > maxWidth)
        {
            double vScale = (double)maxWidth / targetH;
            targetH = maxWidth & ~1;
            targetW = Math.Max(32, ((int)Math.Round(targetW * vScale)) & ~1);
        }

        return (targetW, targetH);
    }

    private static byte[] EncodeBgraToJpeg(byte[] bgraPixels, int width, int height, int qualityLevel)
    {
        int stride = width * 4;
        BitmapSource bitmap = BitmapSource.Create(
            width,
            height,
            dpiX: 96,
            dpiY: 96,
            PixelFormats.Bgr32,
            palette: null,
            bgraPixels,
            stride);
        bitmap.Freeze();

        var encoder = new JpegBitmapEncoder { QualityLevel = qualityLevel };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Encapsulates one headless LibVLC MediaPlayer session with unmanaged RV32 pixel buffer
    /// and strongly rooted callback delegates to guarantee GC safety.
    /// </summary>
    private sealed class HeadlessCaptureSession : IDisposable
    {
        private readonly LibVLC _libVlc;
        private readonly MediaPlayer _player;
        private readonly int _width;
        private readonly int _height;
        private readonly int _pitch;
        private readonly int _bufferSize;
        private readonly IntPtr _nativeBuffer;
        private readonly object _syncLock = new();

        // Keep strong references to delegates passed into native LibVLC for the entire lifetime of _player.
        private readonly MediaPlayer.LibVLCVideoLockCb _lockCb;
        private readonly MediaPlayer.LibVLCVideoUnlockCb _unlockCb;
        private readonly MediaPlayer.LibVLCVideoDisplayCb _displayCb;

        private TaskCompletionSource<byte[]>? _pendingFrameTcs;
        private int _framesToSkipBeforeCapture;
        private long _expectedMinTimeMs;
        private long _expectedMaxTimeMs;
        private int _framesObservedAfterSeek;
        private bool _disposed;

        public HeadlessCaptureSession(LibVLC libVlc, int width, int height)
        {
            _libVlc = libVlc;
            _width = width;
            _height = height;
            _pitch = width * 4;
            _bufferSize = _pitch * height;
            _nativeBuffer = Marshal.AllocHGlobal(_bufferSize);

            _player = new MediaPlayer(_libVlc);
            _lockCb = OnLock;
            _unlockCb = OnUnlock;
            _displayCb = OnDisplay;

            _player.SetVideoFormat("RV32", (uint)_width, (uint)_height, (uint)_pitch);
            _player.SetVideoCallbacks(_lockCb, _unlockCb, _displayCb);
        }

        public async Task<byte[]?> CaptureGrayscaleSamplesAsync(
            string videoFilePath,
            double durationSeconds,
            float[] positions,
            TimeSpan perSeekTimeout,
            CancellationToken cancellationToken)
        {
            string? libVlcPath = WindowsPathHelper.TryGetLibVlcSafePath(videoFilePath);
            using FileStream? longPathStream = libVlcPath is null
                ? new FileStream(videoFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess)
                : null;
            using StreamMediaInput? streamInput = longPathStream is not null ? new StreamMediaInput(longPathStream) : null;
            using var media = libVlcPath is not null
                ? new Media(_libVlc, libVlcPath, FromType.FromPath)
                : new Media(_libVlc, streamInput!);
            media.AddOption(":no-audio");
            media.AddOption(":avcodec-fast");
            media.AddOption(":avcodec-skiploopfilter=4");

            bool started = await StartPlaybackAsync(media, perSeekTimeout, cancellationToken).ConfigureAwait(false);
            if (!started)
            {
                return null;
            }

            try
            {
                long durationMs = _player.Length > 0 ? _player.Length : (long)(durationSeconds * 1000.0);
                byte[] output = new byte[positions.Length * PerceptualHashService.FrameByteLength];
                bool anyCaptured = false;

                for (int i = 0; i < positions.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    byte[]? bgra = await SeekAndCaptureFrameAsync(
                        positions[i],
                        durationMs,
                        perSeekTimeout,
                        cancellationToken).ConfigureAwait(false);

                    if (bgra is not null && bgra.Length >= _bufferSize)
                    {
                        ConvertBgraToGrayscale(
                            bgra,
                            output.AsSpan(i * PerceptualHashService.FrameByteLength, PerceptualHashService.FrameByteLength));
                        anyCaptured = true;
                    }
                }

                return anyCaptured ? output : null;
            }
            finally
            {
                StopPlayerSafely();
            }
        }

        public async Task<byte[]?> CaptureSingleBgraFrameAsync(
            string videoFilePath,
            double durationSeconds,
            float position,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            string? libVlcPath = WindowsPathHelper.TryGetLibVlcSafePath(videoFilePath);
            using FileStream? longPathStream = libVlcPath is null
                ? new FileStream(videoFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess)
                : null;
            using StreamMediaInput? streamInput = longPathStream is not null ? new StreamMediaInput(longPathStream) : null;
            using var media = libVlcPath is not null
                ? new Media(_libVlc, libVlcPath, FromType.FromPath)
                : new Media(_libVlc, streamInput!);
            media.AddOption(":no-audio");
            media.AddOption(":avcodec-fast");
            media.AddOption(":avcodec-skiploopfilter=4");

            bool started = await StartPlaybackAsync(media, timeout, cancellationToken).ConfigureAwait(false);
            if (!started)
            {
                return null;
            }

            try
            {
                long durationMs = _player.Length > 0 ? _player.Length : (long)(durationSeconds * 1000.0);
                byte[]? frame = await SeekAndCaptureFrameAsync(position, durationMs, timeout, cancellationToken)
                    .ConfigureAwait(false);

                // Fallback: capture first available frame if seek failed on a short/damaged stream.
                if (frame is null && position > 0.0f)
                {
                    frame = await SeekAndCaptureFrameAsync(0.0f, durationMs, timeout, cancellationToken)
                        .ConfigureAwait(false);
                }

                return frame;
            }
            finally
            {
                StopPlayerSafely();
            }
        }

        private async Task<bool> StartPlaybackAsync(
            Media media,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var playingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void OnPlaying(object? s, EventArgs e) => playingTcs.TrySetResult(true);
            void OnError(object? s, EventArgs e) => playingTcs.TrySetResult(false);
            void OnEnded(object? s, EventArgs e) => playingTcs.TrySetResult(false);

            _player.Playing += OnPlaying;
            _player.EncounteredError += OnError;
            _player.EndReached += OnEnded;

            try
            {
                if (!_player.Play(media))
                {
                    return false;
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(timeout);

                using CancellationTokenRegistration reg = cts.Token.Register(() => playingTcs.TrySetCanceled(cts.Token));
                return await playingTcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                _player.Playing -= OnPlaying;
                _player.EncounteredError -= OnError;
                _player.EndReached -= OnEnded;
            }
        }

        private async Task<byte[]?> SeekAndCaptureFrameAsync(
            float position,
            long durationMs,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var frameTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            long targetMs = durationMs > 0 ? (long)(durationMs * position) : 0;
            long windowMs = Math.Max(3500, (long)(durationMs * 0.08));

            lock (_syncLock)
            {
                _pendingFrameTcs = frameTcs;
                // Skip at least 1 pre-seek queued frame when seeking forward.
                _framesToSkipBeforeCapture = position > 0.0f ? 1 : 0;
                _framesObservedAfterSeek = 0;
                _expectedMinTimeMs = position > 0.0f ? Math.Max(0, targetMs - windowMs) : 0;
                _expectedMaxTimeMs = durationMs > 0 ? targetMs + windowMs : long.MaxValue;
            }

            if (position > 0.0f)
            {
                if (durationMs > 0)
                {
                    _player.Time = Math.Clamp(targetMs, 0, Math.Max(0, durationMs - 200));
                }
                else
                {
                    _player.Position = Math.Clamp(position, 0.0f, 0.98f);
                }
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            using CancellationTokenRegistration reg = cts.Token.Register(() => frameTcs.TrySetCanceled(cts.Token));
            try
            {
                return await frameTcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                lock (_syncLock)
                {
                    if (ReferenceEquals(_pendingFrameTcs, frameTcs))
                    {
                        _pendingFrameTcs = null;
                    }
                }
            }
        }

        private IntPtr OnLock(IntPtr opaque, IntPtr planes)
        {
            Marshal.WriteIntPtr(planes, _nativeBuffer);
            return IntPtr.Zero;
        }

        private void OnUnlock(IntPtr opaque, IntPtr picture, IntPtr planes)
        {
            // No-op: frame copy happens in OnDisplay once the decoded frame is ready.
        }

        private void OnDisplay(IntPtr opaque, IntPtr picture)
        {
            TaskCompletionSource<byte[]>? targetTcs = null;

            lock (_syncLock)
            {
                if (_pendingFrameTcs is null || _pendingFrameTcs.Task.IsCompleted)
                {
                    return;
                }

                _framesObservedAfterSeek++;
                if (_framesObservedAfterSeek <= _framesToSkipBeforeCapture)
                {
                    return;
                }

                // Capture immediately once inside the seek neighborhood, or accept after 3 decoded frames
                // so streams with sparse keyframes never slow down bulk fingerprinting.
                long currentTime = _player.Time;
                bool inSeekWindow = currentTime >= _expectedMinTimeMs && currentTime <= _expectedMaxTimeMs;
                if (!inSeekWindow && _framesObservedAfterSeek < 3)
                {
                    return;
                }

                targetTcs = _pendingFrameTcs;
                _pendingFrameTcs = null;
            }

            if (targetTcs is not null)
            {
                byte[] managedCopy = new byte[_bufferSize];
                Marshal.Copy(_nativeBuffer, managedCopy, 0, _bufferSize);
                targetTcs.TrySetResult(managedCopy);
            }
        }

        private static void ConvertBgraToGrayscale(ReadOnlySpan<byte> bgra, Span<byte> grayscale)
        {
            int pixelCount = grayscale.Length;
            for (int i = 0; i < pixelCount; i++)
            {
                int src = i * 4;
                byte b = bgra[src];
                byte g = bgra[src + 1];
                byte r = bgra[src + 2];
                // ITU-R BT.601 luma approximation in integer arithmetic.
                grayscale[i] = (byte)((77 * r + 150 * g + 29 * b) >> 8);
            }
        }

        private void StopPlayerSafely()
        {
            try
            {
                _player.Stop();
                _player.Media = null;
            }
            catch
            {
                // Ignore LibVLC stop races.
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopPlayerSafely();
            _player.Dispose();
            // Brief settle ensures no native vmem worker thread still writes into _nativeBuffer.
            Thread.Sleep(15);
            Marshal.FreeHGlobal(_nativeBuffer);
        }
    }
}
