using LibVLCSharp.Shared;
using VideoTriage.FileOperations;

namespace VideoTriage.Services;

/// <summary>
/// Manages LibVLC and MediaPlayer lifecycle with deadlock-free stopping, Windows file-lock release,
/// and automatic StreamMediaInput fallback for >260-char Windows paths when NTFS 8.3 names are disabled.
/// </summary>
public sealed class VlcPlayerController : IDisposable
{
    private readonly LibVLC _libVlc;
    private readonly SemaphoreSlim _operationLock = new(1, 1);

    private Media? _currentMedia;
    private StreamMediaInput? _currentStreamInput;
    private FileStream? _currentFileStream;
    private string? _currentFilePath;
    private IntPtr _videoHwnd;
    private float _desiredRate = 1.0f;
    private bool _disposed;

    public VlcPlayerController()
    {
        // Only pass verified LibVLC 3.0 CLI options (invalid flags can silently break libvlc_new).
        _libVlc = new LibVLC(
            "--no-video-title-show",
            "--no-snapshot-preview");

        MediaPlayer = new MediaPlayer(_libVlc)
        {
            Volume = 80,
            EnableMouseInput = false,
            EnableKeyInput = false
        };

        MediaPlayer.TimeChanged += (_, e) => TimeChanged?.Invoke(this, e.Time);
        MediaPlayer.LengthChanged += (_, e) => LengthChanged?.Invoke(this, e.Length);
        MediaPlayer.Playing += (_, _) =>
        {
            if (Math.Abs(_desiredRate - 1.0f) > 0.01f)
            {
                _ = Task.Run(() =>
                {
                    if (!_disposed)
                    {
                        MediaPlayer.SetRate(_desiredRate);
                    }
                });
            }

            PlaybackStateChanged?.Invoke(this, true);
        };
        MediaPlayer.Paused += (_, _) => PlaybackStateChanged?.Invoke(this, false);
        MediaPlayer.Stopped += (_, _) => PlaybackStateChanged?.Invoke(this, false);
        MediaPlayer.EndReached += (_, _) =>
        {
            PlaybackStateChanged?.Invoke(this, false);
            MediaEnded?.Invoke(this, EventArgs.Empty);
            // Automatically restart playback from the beginning on a background thread (never call Stop/Play inline in EndReached).
            _ = ReplayCurrentOnEndAsync();
        };
        MediaPlayer.EncounteredError += (_, _) =>
        {
            PlaybackStateChanged?.Invoke(this, false);
            PlaybackError?.Invoke(this, _currentFilePath ?? string.Empty);
        };
    }

    public MediaPlayer MediaPlayer { get; }

    public string? CurrentFilePath => _currentFilePath;

    public bool IsPlaying => MediaPlayer.IsPlaying;

    public event EventHandler<long>? TimeChanged;
    public event EventHandler<long>? LengthChanged;
    public event EventHandler<bool>? PlaybackStateChanged;
    public event EventHandler? MediaEnded;
    public event EventHandler<string>? PlaybackError;

    /// <summary>
    /// Attaches the native Win32 child HWND where LibVLC renders video frames.
    /// </summary>
    public void AttachVideoWindow(IntPtr hwnd)
    {
        if (_disposed)
        {
            return;
        }

        _videoHwnd = hwnd;
        MediaPlayer.Hwnd = hwnd;
    }

    /// <summary>
    /// Detaches the native Win32 child HWND when the host control is destroyed.
    /// </summary>
    public void DetachVideoWindow(IntPtr hwnd)
    {
        if (_disposed)
        {
            return;
        }

        if (_videoHwnd == hwnd)
        {
            _videoHwnd = IntPtr.Zero;
            MediaPlayer.Hwnd = IntPtr.Zero;
        }
    }

    /// <summary>
    /// Stops playback on a background thread (avoiding WPF UI-thread deadlock),
    /// disposes the active Media/Stream instances, and waits until Windows releases the file handle.
    /// </summary>
    public async Task StopAndReleaseAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopAndReleaseCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>
    /// Releases any currently loaded video, then loads and starts playing the specified file.
    /// </summary>
    public async Task LoadAndPlayAsync(
        string filePath,
        int volume,
        bool isMuted,
        float playbackRate,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopAndReleaseCoreAsync(cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return;
            }

            string fullPath = Path.GetFullPath(filePath);
            string? libVlcPath = WindowsPathHelper.TryGetLibVlcSafePath(fullPath);

            Media media;
            if (libVlcPath is not null)
            {
                media = new Media(_libVlc, libVlcPath, FromType.FromPath);
            }
            else
            {
                // Long path (>=250 chars) without 8.3 short name: feed FileStream directly via StreamMediaInput.
                var fs = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 128 * 1024,
                    FileOptions.RandomAccess);
                var streamInput = new StreamMediaInput(fs);
                media = new Media(_libVlc, streamInput);

                _currentFileStream = fs;
                _currentStreamInput = streamInput;
            }

            _currentMedia = media;
            _currentFilePath = fullPath;
            _desiredRate = Math.Clamp(playbackRate, 1.0f, 5.0f);

            await Task.Run(() =>
            {
                if (_videoHwnd != IntPtr.Zero && MediaPlayer.Hwnd != _videoHwnd)
                {
                    MediaPlayer.Hwnd = _videoHwnd;
                }

                MediaPlayer.Volume = Math.Clamp(volume, 0, 100);
                MediaPlayer.Mute = isMuted;
                MediaPlayer.Play(media);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public bool IsFileCurrentlyLoaded(string filePath)
    {
        if (string.IsNullOrWhiteSpace(_currentFilePath) || string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        return Path.GetFullPath(_currentFilePath)
            .Equals(Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase);
    }

    public void TogglePlayPause()
    {
        if (_disposed || _currentMedia is null)
        {
            return;
        }

        if (MediaPlayer.State == VLCState.Ended)
        {
            string? path = _currentFilePath;
            int vol = MediaPlayer.Volume;
            bool mute = MediaPlayer.Mute;
            float rate = _desiredRate;
            if (!string.IsNullOrEmpty(path))
            {
                _ = LoadAndPlayAsync(path, vol, mute, rate);
            }

            return;
        }

        if (MediaPlayer.IsPlaying)
        {
            MediaPlayer.SetPause(true);
        }
        else
        {
            MediaPlayer.Play();
        }
    }

    public void SeekTo(long targetMilliseconds)
    {
        if (_disposed || _currentMedia is null)
        {
            return;
        }

        long length = MediaPlayer.Length;
        long clamped = length > 0
            ? Math.Clamp(targetMilliseconds, 0, Math.Max(0, length - 100))
            : Math.Max(0, targetMilliseconds);

        MediaPlayer.Time = clamped;
    }

    public void SeekRelative(long deltaMilliseconds)
    {
        if (_disposed || _currentMedia is null)
        {
            return;
        }

        long current = Math.Max(0, MediaPlayer.Time);
        SeekTo(current + deltaMilliseconds);
    }

    /// <summary>
    /// Seeks forward or backward by a fraction of the total duration (e.g. +0.10 = +1/10, -0.10 = -1/10).
    /// Returns the new clamped target time in milliseconds.
    /// </summary>
    public long SeekByFraction(double fraction, long fallbackDurationMs = 0)
    {
        if (_disposed || _currentMedia is null)
        {
            return 0;
        }

        long length = MediaPlayer.Length > 0 ? MediaPlayer.Length : fallbackDurationMs;
        long delta = length > 0
            ? (long)Math.Round(length * fraction)
            : (long)Math.Round(Math.Sign(fraction) * 5000.0);

        if (delta == 0 && Math.Abs(fraction) > 0)
        {
            delta = Math.Sign(fraction) * 1000L;
        }

        long current = Math.Max(0, MediaPlayer.Time);
        long maxTarget = length > 0 ? Math.Max(0, length - 150) : long.MaxValue;
        long target = Math.Clamp(current + delta, 0, maxTarget);

        MediaPlayer.Time = target;
        return target;
    }

    private async Task ReplayCurrentOnEndAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _operationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _currentMedia is null || string.IsNullOrEmpty(_currentFilePath))
            {
                return;
            }

            string replayPath = _currentFilePath;
            int vol = MediaPlayer.Volume;
            bool mute = MediaPlayer.Mute;
            float rate = _desiredRate;

            await Task.Run(() =>
            {
                try
                {
                    MediaPlayer.Stop();
                    if (_currentFileStream is not null && _currentFileStream.CanSeek)
                    {
                        _currentFileStream.Position = 0;
                    }

                    if (_videoHwnd != IntPtr.Zero && MediaPlayer.Hwnd != _videoHwnd)
                    {
                        MediaPlayer.Hwnd = _videoHwnd;
                    }

                    MediaPlayer.Volume = Math.Clamp(vol, 0, 100);
                    MediaPlayer.Mute = mute;
                    MediaPlayer.Play(_currentMedia);
                }
                catch
                {
                    // Ignore transient replay race.
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public void SetVolume(int volume)
    {
        if (_disposed)
        {
            return;
        }

        MediaPlayer.Volume = Math.Clamp(volume, 0, 100);
    }

    public void SetMute(bool muted)
    {
        if (_disposed)
        {
            return;
        }

        MediaPlayer.Mute = muted;
    }

    public void SetRate(float rate)
    {
        if (_disposed)
        {
            return;
        }

        _desiredRate = Math.Clamp(rate, 1.0f, 5.0f);
        if (MediaPlayer.IsPlaying)
        {
            MediaPlayer.SetRate(_desiredRate);
        }
    }

    private async Task StopAndReleaseCoreAsync(CancellationToken cancellationToken)
    {
        string? releasedPath = _currentFilePath;
        Media? mediaToDispose = _currentMedia;
        StreamMediaInput? streamInputToDispose = _currentStreamInput;
        FileStream? fileStreamToDispose = _currentFileStream;

        _currentFilePath = null;
        _currentMedia = null;
        _currentStreamInput = null;
        _currentFileStream = null;

        await Task.Run(() =>
        {
            try
            {
                if (MediaPlayer.State is not VLCState.Stopped and not VLCState.NothingSpecial)
                {
                    MediaPlayer.Stop();
                }

                MediaPlayer.Media = null;
            }
            catch
            {
                // Ignore LibVLC shutdown races.
            }

            mediaToDispose?.Dispose();
            streamInputToDispose?.Dispose();
            fileStreamToDispose?.Dispose();
        }, cancellationToken).ConfigureAwait(false);

        // Wait until LibVLC reaches Stopped/NothingSpecial state.
        for (int i = 0; i < 30; i++)
        {
            VLCState state = MediaPlayer.State;
            if (state is VLCState.Stopped or VLCState.NothingSpecial or VLCState.Ended or VLCState.Error)
            {
                break;
            }

            await Task.Delay(30, cancellationToken).ConfigureAwait(false);
        }

        // Briefly probe file lock release on Windows before returning to Move/Delete callers.
        if (!string.IsNullOrEmpty(releasedPath) && File.Exists(releasedPath))
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    using var probe = new FileStream(
                        releasedPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None);
                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(40, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            MediaPlayer.Stop();
            MediaPlayer.Media = null;
        }
        catch
        {
            // Ignore errors during app teardown.
        }

        _currentMedia?.Dispose();
        _currentStreamInput?.Dispose();
        _currentFileStream?.Dispose();
        MediaPlayer.Dispose();
        _libVlc.Dispose();
        _operationLock.Dispose();
    }
}
