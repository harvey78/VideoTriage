using System.Text;
using LibVLCSharp.Shared;
using VideoTriage.FileOperations;
using VideoTriage.Models;
using VideoTriage.Services;

namespace VideoTriage.Scanning;

/// <summary>
/// Extracts video technical metadata (duration, resolution, codecs, bitrate, framerate)
/// directly in-process via LibVLCSharp without requiring ffprobe.exe.
///
/// Serializes LibVLC preparser calls and guarantees Media.Dispose() always runs off LibVLC's
/// native callback thread to avoid libvlc_media_release use-after-free crashes (0xc0000005).
/// </summary>
public sealed class LibVlcMetadataService
{
    private readonly HeadlessLibVlcProvider _libVlcProvider;
    private readonly SemaphoreSlim _parseGate = new(1, 1);
    private readonly int _timeoutMs;

    public LibVlcMetadataService(HeadlessLibVlcProvider libVlcProvider, int timeoutMs = 8_000)
    {
        _libVlcProvider = libVlcProvider;
        _timeoutMs = timeoutMs;
    }

    public async Task<VideoMetadata> ProbeAsync(
        string videoFilePath,
        long fileSizeBytes,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoFilePath) || !File.Exists(videoFilePath))
        {
            throw new FileNotFoundException($"File video non trovato: '{videoFilePath}'.", videoFilePath);
        }

        await _parseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string fullPath = Path.GetFullPath(videoFilePath);
            string? libVlcPath = WindowsPathHelper.TryGetLibVlcSafePath(fullPath);

            FileStream? stream = null;
            StreamMediaInput? streamInput = null;
            Media media;

            if (libVlcPath is not null)
            {
                media = new Media(_libVlcProvider.Instance, libVlcPath, FromType.FromPath);
            }
            else
            {
                stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 64 * 1024,
                    FileOptions.RandomAccess);
                streamInput = new StreamMediaInput(stream);
                media = new Media(_libVlcProvider.Instance, streamInput);
            }

            try
            {
                MediaParsedStatus status = await media
                    .Parse(MediaParseOptions.ParseLocal, _timeoutMs, cancellationToken)
                    .ConfigureAwait(false);

                // Immediately hop off LibVLC's native ParsedChanged callback thread onto the .NET ThreadPool
                // so libvlc_event_send() finishes and releases its internal locks before we touch/dispose Media.
                await Task.Yield();

                if (status == MediaParsedStatus.Failed && media.Duration <= 0 && media.Tracks.Length == 0)
                {
                    throw new InvalidOperationException(
                        $"LibVLC non è riuscito a leggere i metadati di '{Path.GetFileName(videoFilePath)}'.");
                }

                double durationSeconds = media.Duration > 0 ? media.Duration / 1000.0 : 0.0;
                int width = 0;
                int height = 0;
                string videoCodec = string.Empty;
                string audioCodec = string.Empty;
                long combinedTrackBitrate = 0;
                double frameRate = 0.0;

                MediaTrack[] tracks = media.Tracks;
                foreach (MediaTrack track in tracks)
                {
                    if (track.TrackType == TrackType.Video && string.IsNullOrEmpty(videoCodec))
                    {
                        width = (int)track.Data.Video.Width;
                        height = (int)track.Data.Video.Height;
                        videoCodec = NormalizeCodecName(DecodeFourCc(track.Codec));

                        if (track.Data.Video.FrameRateDen > 0 && track.Data.Video.FrameRateNum > 0)
                        {
                            double fps = (double)track.Data.Video.FrameRateNum / track.Data.Video.FrameRateDen;
                            if (double.IsFinite(fps) && fps is > 0.0 and < 1000.0)
                            {
                                frameRate = Math.Round(fps, 3);
                            }
                        }

                        if (track.Bitrate > 0)
                        {
                            combinedTrackBitrate += track.Bitrate;
                        }
                    }
                    else if (track.TrackType == TrackType.Audio && string.IsNullOrEmpty(audioCodec))
                    {
                        audioCodec = NormalizeCodecName(DecodeFourCc(track.Codec));
                        if (track.Bitrate > 0)
                        {
                            combinedTrackBitrate += track.Bitrate;
                        }
                    }
                }

                long bitrateBps = combinedTrackBitrate;
                if (bitrateBps <= 0 && durationSeconds > 0 && fileSizeBytes > 0)
                {
                    bitrateBps = (long)(fileSizeBytes * 8.0 / durationSeconds);
                }

                return new VideoMetadata
                {
                    DurationSeconds = durationSeconds,
                    Width = width,
                    Height = height,
                    VideoCodec = videoCodec,
                    AudioCodec = audioCodec,
                    BitrateBps = bitrateBps,
                    FrameRate = frameRate
                };
            }
            finally
            {
                // Always stop any pending parse and dispose Media on a clean ThreadPool thread.
                await Task.Run(() =>
                {
                    try
                    {
                        if (!media.IsParsed)
                        {
                            media.ParseStop();
                        }
                    }
                    catch
                    {
                        // Ignore parse stop race.
                    }

                    media.Dispose();
                    streamInput?.Dispose();
                    stream?.Dispose();
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            _parseGate.Release();
        }
    }

    private static string DecodeFourCc(uint fourCc)
    {
        if (fourCc == 0)
        {
            return string.Empty;
        }

        Span<byte> bytes =
        [
            (byte)(fourCc & 0xFF),
            (byte)((fourCc >> 8) & 0xFF),
            (byte)((fourCc >> 16) & 0xFF),
            (byte)((fourCc >> 24) & 0xFF)
        ];

        var sb = new StringBuilder(4);
        foreach (byte b in bytes)
        {
            if (b is >= 32 and <= 126)
            {
                sb.Append((char)b);
            }
        }

        return sb.ToString().Trim();
    }

    private static string NormalizeCodecName(string rawFourCc)
    {
        if (string.IsNullOrWhiteSpace(rawFourCc))
        {
            return string.Empty;
        }

        return rawFourCc.ToLowerInvariant() switch
        {
            "avc1" or "h264" or "x264" => "h264",
            "hevc" or "hev1" or "hvc1" or "h265" => "hevc",
            "av01" => "av1",
            "vp90" or "vp09" or "vp9" => "vp9",
            "vp80" or "vp8" => "vp8",
            "mp4v" or "xvid" or "divx" or "dx50" => "mpeg4",
            "wmv3" or "wmv2" or "wmv1" => "wmv",
            "mp4a" => "aac",
            "mpga" or "mp3" => "mp3",
            "opus" => "opus",
            "vorb" => "vorbis",
            "a52" or "ac-3" => "ac3",
            _ => rawFourCc.ToLowerInvariant()
        };
    }
}
