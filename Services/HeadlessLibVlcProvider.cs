using LibVLCSharp.Shared;

namespace VideoTriage.Services;

/// <summary>
/// Provides a shared headless LibVLC instance (audio/OSD/subtitles disabled)
/// used for in-process metadata parsing, pHash frame extraction, and JPEG thumbnail generation.
/// </summary>
public sealed class HeadlessLibVlcProvider : IDisposable
{
    private bool _disposed;

    public HeadlessLibVlcProvider()
    {
        // Note: Do NOT pass --vout=vdummy here, because SetVideoCallbacks requires LibVLC's vmem vout.
        Instance = new LibVLC(
            "--no-audio",
            "--no-osd",
            "--no-video-title-show",
            "--no-spu",
            "--no-sub-autodetect-file",
            "--quiet");
    }

    public LibVLC Instance { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Instance.Dispose();
    }
}
