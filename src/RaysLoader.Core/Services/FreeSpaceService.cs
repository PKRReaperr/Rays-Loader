using System.Runtime.InteropServices;

namespace RaysLoader.Services;

public interface IFreeSpaceService
{
    /// <summary>
    /// The bytes that this user can still write to a folder, which does not have to exist yet. Null when
    /// that is unknown. A network folder can take long to answer, so never call it on the UI thread.
    /// </summary>
    long? GetAvailableBytes(string directory);
}

public sealed class FreeSpaceService : IFreeSpaceService
{
    public long? GetAvailableBytes(string directory)
    {
        try
        {
            // The folder is created by the download. Asking for the folder and not the drive letter
            // also covers network shares, mounted folders and quotas.
            var existing = Path.GetFullPath(directory);
            while (!Directory.Exists(existing))
            {
                if (Path.GetDirectoryName(existing) is not { Length: > 0 } parent) return null;
                existing = parent;
            }

            if (!Path.EndsInDirectorySeparator(existing)) existing += Path.DirectorySeparatorChar;
            return GetDiskFreeSpaceEx(existing, out var available, IntPtr.Zero, IntPtr.Zero) ? (long)Math.Min(available, long.MaxValue) : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, IntPtr total, IntPtr free);
}
