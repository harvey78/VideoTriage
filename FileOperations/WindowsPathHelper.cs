using System.Runtime.InteropServices;
using System.Text;

namespace VideoTriage.FileOperations;

/// <summary>
/// Converts Windows long paths (>= 250 characters) into 8.3 short paths (when available on NTFS)
/// or extended-length \\?\ paths so native C/Win32 APIs like LibVLC and SHFileOperationW can open them reliably.
/// </summary>
public static class WindowsPathHelper
{
    private const int LongPathThreshold = 250;

    /// <summary>
    /// Returns a path safe for LibVLC's native Windows filesystem module, or null if the path is >= 250 chars
    /// and NTFS 8.3 short names are disabled (in which case callers should use StreamMediaInput).
    /// Note: LibVLC 3.0 treats \\?\ paths as UNC network shares, so we must NOT pass \\?\ to FromType.FromPath.
    /// </summary>
    public static string? TryGetLibVlcSafePath(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        if (fullPath.Length < LongPathThreshold)
        {
            return fullPath;
        }

        string extended = EnsureExtendedPrefix(fullPath);

        // Prefer 8.3 short path when NTFS 8dot3name is enabled on the volume.
        string? shortPath = TryGetShortPath(extended);
        if (!string.IsNullOrWhiteSpace(shortPath))
        {
            string stripped = StripExtendedPrefix(shortPath);
            if (stripped.Length < 258 && File.Exists(stripped))
            {
                return stripped;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns a path safe for Win32 shell APIs like SHFileOperationW (Recycle Bin).
    /// </summary>
    public static string ToShellSafePath(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        if (fullPath.Length < LongPathThreshold)
        {
            return fullPath;
        }

        string? shortPath = TryGetShortPath(EnsureExtendedPrefix(fullPath));
        if (!string.IsNullOrWhiteSpace(shortPath))
        {
            string stripped = StripExtendedPrefix(shortPath);
            if (stripped.Length < 258)
            {
                return stripped;
            }
        }

        return fullPath;
    }

    public static string EnsureExtendedPrefix(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + fullPath[2..];
        }

        return @"\\?\" + fullPath;
    }

    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path[4..];
        }

        return path;
    }

    private static string? TryGetShortPath(string pathWithExtendedPrefix)
    {
        uint requiredLength = GetShortPathNameW(pathWithExtendedPrefix, null, 0);
        if (requiredLength == 0)
        {
            return null;
        }

        var buffer = new StringBuilder((int)requiredLength + 1);
        uint written = GetShortPathNameW(pathWithExtendedPrefix, buffer, (uint)buffer.Capacity);
        return written > 0 ? buffer.ToString() : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(
        string lpszLongPath,
        StringBuilder? lpszShortPath,
        uint cchBuffer);
}
