namespace CompactGUI.Core;

internal static class FileOperationRecovery
{
    private const int ErrorHandleDiskFull = 39;
    private const int ErrorDiskFull = 112;
    private const int ErrorDiskQuotaExceeded = 1295;

    public static bool IsInsufficientDiskSpaceError(int errorCode) =>
        errorCode is ErrorHandleDiskFull or ErrorDiskFull or ErrorDiskQuotaExceeded;

    public static bool IsInsufficientDiskSpaceHResult(int hResult) =>
        (hResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)
        && IsInsufficientDiskSpaceError(hResult & 0xFFFF);

    public static bool HasRoomForParallelWork(string path, int workerCount, long largestFileSize)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is null || new DriveInfo(root).AvailableFreeSpace / workerCount >= largestFileSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The actual file operation can still report a disk or quota error.
            return true;
        }
    }

    public static bool IsDiskImage(string fileName)
    {
        ReadOnlySpan<char> extension = Path.GetExtension(fileName.AsSpan());
        return extension.Equals(".vhd", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vhdx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".avhd", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".avhdx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vmdk", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".qcow2", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".img", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".iso", StringComparison.OrdinalIgnoreCase);
    }
}
