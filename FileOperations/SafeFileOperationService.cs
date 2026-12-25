using System.Runtime.InteropServices;

namespace VideoTriage.FileOperations;

/// <summary>
/// Performs safe, non-destructive Windows file operations:
/// collision-free moves with transient file-lock retry, and Recycle Bin deletion via SHFileOperationW.
/// Never performs permanent hard deletes.
/// </summary>
public sealed class SafeFileOperationService
{
    private const int MaxLockRetries = 8;

    /// <summary>
    /// Moves a file into the target directory without overwriting existing files.
    /// Appends " (1)", " (2)", etc. on name collision.
    /// </summary>
    public async Task<string> MoveToDirectoryAsync(
        string sourceFilePath,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException($"File sorgente non trovato: '{sourceFilePath}'.", sourceFilePath);
        }

        Directory.CreateDirectory(destinationDirectory);

        string fileName = Path.GetFileName(sourceFilePath);
        string desiredPath = Path.Combine(destinationDirectory, fileName);

        return await MoveToUniquePathAsync(sourceFilePath, desiredPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves a file to desiredDestinationPath, generating a unique suffix if that path is already occupied.
    /// </summary>
    public async Task<string> MoveToUniquePathAsync(
        string sourceFilePath,
        string desiredDestinationPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException($"File sorgente non trovato: '{sourceFilePath}'.", sourceFilePath);
        }

        string normalizedSource = Path.GetFullPath(sourceFilePath);
        string? targetDir = Path.GetDirectoryName(desiredDestinationPath);
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            throw new ArgumentException("Percorso di destinazione non valido.", nameof(desiredDestinationPath));
        }

        Directory.CreateDirectory(targetDir);

        string finalDestination = ResolveNonCollidingPath(desiredDestinationPath);
        if (normalizedSource.Equals(Path.GetFullPath(finalDestination), StringComparison.OrdinalIgnoreCase))
        {
            return finalDestination;
        }

        await ExecuteWithLockRetryAsync(() =>
        {
            // Re-check collision just before moving in case a concurrent operation took the name.
            finalDestination = ResolveNonCollidingPath(finalDestination);
            File.Move(normalizedSource, finalDestination, overwrite: false);
        }, cancellationToken).ConfigureAwait(false);

        return finalDestination;
    }

    /// <summary>
    /// Sends a file to the Windows Recycle Bin (never hard-deletes).
    /// </summary>
    public async Task SendToRecycleBinAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        string fullPath = Path.GetFullPath(filePath);

        await ExecuteWithLockRetryAsync(() =>
        {
            if (!File.Exists(fullPath))
            {
                return;
            }

            int result = SendToRecycleBinNative(fullPath);
            if (result != 0)
            {
                // Throw IOException on sharing/lock/access errors so ExecuteWithLockRetryAsync retries cleanly.
                if (result is 0x20 or 0x21 or 0x05 or 0x78)
                {
                    throw new IOException($"File momentaneamente bloccato (codice Win32: 0x{result:X}).");
                }

                throw new IOException($"Impossibile spostare nel Cestino '{Path.GetFileName(fullPath)}' (codice Win32: 0x{result:X}).");
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a new first-level subfolder inside the root folder after validating its name.
    /// </summary>
    public string CreateSubfolder(string rootFolder, string folderName)
    {
        if (string.IsNullOrWhiteSpace(rootFolder) || !Directory.Exists(rootFolder))
        {
            throw new DirectoryNotFoundException("Seleziona prima una cartella principale valida.");
        }

        string trimmed = folderName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Il nome della cartella non può essere vuoto.");
        }

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed is "." or "..")
        {
            throw new ArgumentException("Il nome della cartella contiene caratteri non validi.");
        }

        string targetPath = Path.Combine(rootFolder, trimmed);
        Directory.CreateDirectory(targetPath);
        return targetPath;
    }

    /// <summary>
    /// Generates a non-colliding file path by appending " (1)", " (2)", etc. if needed.
    /// </summary>
    public static string ResolveNonCollidingPath(string desiredPath)
    {
        if (!File.Exists(desiredPath))
        {
            return desiredPath;
        }

        string directory = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string extension = Path.GetExtension(desiredPath);

        int counter = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(directory, $"{stem} ({counter}){extension}");
            counter++;
        }
        while (File.Exists(candidate));

        return candidate;
    }

    private static async Task ExecuteWithLockRetryAsync(Action action, CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        int delayMs = 50;

        for (int attempt = 0; attempt < MaxLockRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await Task.Run(action, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastException = ex;
                if (attempt == MaxLockRetries - 1)
                {
                    break;
                }

                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                delayMs = Math.Min(delayMs * 2, 300);
            }
        }

        throw lastException ?? new IOException("Operazione sul file non riuscita a causa di un blocco persistente.");
    }

    private static int SendToRecycleBinNative(string fullPath)
    {
        string shellPath = WindowsPathHelper.ToShellSafePath(fullPath);
        var op = new SHFILEOPSTRUCTW
        {
            hwnd = IntPtr.Zero,
            wFunc = FO_DELETE,
            pFrom = shellPath + "\0\0",
            pTo = null,
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT,
            fAnyOperationsAborted = false,
            hNameMappings = IntPtr.Zero,
            lpszProgressTitle = null
        };

        int result = SHFileOperationW(ref op);
        if (result == 0 && op.fAnyOperationsAborted)
        {
            return 0x4C7; // ERROR_CANCELLED
        }

        return result;
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW fileOp);
}
