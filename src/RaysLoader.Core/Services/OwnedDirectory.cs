using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RaysLoader.Services;

/// <summary>
/// A folder that this app created, recognized by the folder itself and not by its path. Another
/// program can move it away and put something else where it was, and that must never be taken for
/// this one. A handle stays open as long as the folder is needed, because a file system can give
/// the identity of a deleted folder to a new one. It does not keep anybody from using, moving or
/// deleting the folder.
/// </summary>
internal sealed class OwnedDirectory : IDisposable
{
    private const uint Delete = 0x00010000;
    private const uint ListDirectory = 0x0001;
    private const uint ReadAttributes = 0x0080;
    private const uint Synchronize = 0x00100000;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    // The same for NtCreateFile, which has its own numbers.
    private const uint CreateOnly = 2;
    private const uint DirectoryOnly = 0x01;
    private const uint FileOnly = 0x40;
    private const uint DeleteOnClose = 0x1000;
    private const uint SynchronousIo = 0x20;
    private const uint IgnoreCase = 0x40;
    private const int FileDispositionInformation = 4;
    private const int FileIdInformation = 18;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    private readonly SafeFileHandle _handle;

    private OwnedDirectory(string path, SafeFileHandle handle)
    {
        Path = path;
        _handle = handle;
    }

    public string Path { get; }

    /// <summary>Creates the folder. Unlike <see cref="Directory.CreateDirectory(string)"/>, this fails when something is there already.</summary>
    /// <param name="path">A full path. The folder that it is in has to exist.</param>
    /// <param name="created">For tests. Runs at the first moment at which something else could take the folder's place.</param>
    /// <exception cref="IOException">Its text does not contain the path.</exception>
    public static OwnedDirectory CreateNew(string path, Action<string>? created = null)
    {
        // The form that Windows itself uses. The other one is only translated to it.
        var handle = CreateAndOpen(@"\??\" + Extended(path)[4..], null, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, DirectoryOnly);
        created?.Invoke(path);
        // Without an identity, nothing in the folder could be used or deleted safely later.
        if (ReadIdentity(handle) is not null) return new OwnedDirectory(path, handle);
        handle.Dispose();
        throw new IOException("The folder could not be identified.");
    }

    /// <summary>
    /// Checks that the path still leads to this folder, and keeps it that way until the result is
    /// disposed: meanwhile nobody can move, replace or delete the folder.
    /// </summary>
    /// <param name="pin">Null unless the result is <see cref="PinResult.Pinned"/>.</param>
    /// <exception cref="IOException">Something is using the folder, or it cannot be opened now.</exception>
    public PinResult TryPin(bool forDeletion, out Pin? pin)
    {
        pin = null;
        // Not sharing the right to delete is what keeps the folder in place.
        var handle = Open(Path, ListDirectory | ReadAttributes | (forDeletion ? Delete : 0), FileShare.ReadWrite);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return error is ErrorFileNotFound or ErrorPathNotFound ? PinResult.Missing : throw Failure("The folder could not be opened", error);
        }

        // Both are read now, because some file systems change an identity when they move a folder.
        if (ReadIdentity(handle) is { } found && found == ReadIdentity(_handle))
        {
            pin = new Pin(handle);
            return PinResult.Pinned;
        }

        handle.Dispose();
        return PinResult.Replaced;
    }

    /// <summary>Keeps a folder in place that is inside one of the app's own. A link is held itself, and not what it points to.</summary>
    /// <exception cref="IOException">Something is using the folder, or it cannot be opened now.</exception>
    public static Pin PinForDeletion(string path)
    {
        var handle = Open(path, ListDirectory | ReadAttributes | Delete, FileShare.ReadWrite);
        if (!handle.IsInvalid) return new Pin(handle);
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw Failure("The folder could not be opened", error);
    }

    /// <summary>Keeps a folder in place that this app does not own. Others can still use it, but not move, replace or delete it.</summary>
    /// <exception cref="IOException">Something is about to move or delete the folder, or it cannot be opened now.</exception>
    public static Pin PinExisting(string path)
    {
        var handle = Open(path, ListDirectory | ReadAttributes, FileShare.ReadWrite);
        if (!handle.IsInvalid) return new Pin(handle);
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw Failure("The folder could not be opened", error);
    }

    public void Dispose() => _handle.Dispose();

    /// <summary>
    /// Creates a folder or file and opens it in one step. Opening it by its path afterwards could
    /// already open something else, and CreateDirectoryW does not return a handle.
    /// </summary>
    /// <param name="parent">The folder to create it in, wherever that is. The name is then only a name.</param>
    private static SafeFileHandle CreateAndOpen(string name, SafeFileHandle? parent, uint access, FileShare share, uint options)
    {
        var length = name.Length * sizeof(char);
        if (length > ushort.MaxValue - sizeof(char)) throw new IOException("The folder could not be created, because its path is too long.");

        var text = Marshal.StringToHGlobalUni(name);
        var nameInformation = IntPtr.Zero;
        try
        {
            nameInformation = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(new UnicodeString { Length = (ushort)length, MaximumLength = (ushort)(length + sizeof(char)), Buffer = text }, nameInformation, fDeleteOld: false);
            var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), ObjectName = nameInformation, Attributes = IgnoreCase, RootDirectory = parent?.DangerousGetHandle() ?? IntPtr.Zero };
            var status = NtCreateFile(
                out var handle, access | Synchronize, ref attributes, out _, IntPtr.Zero, FileAttributes.Normal,
                share, CreateOnly, options | SynchronousIo | OpenReparsePoint, IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            if (status >= 0) return handle;
            handle.Dispose();
            throw Failure("The folder could not be created", RtlNtStatusToDosError(status));
        }
        finally
        {
            Marshal.FreeHGlobal(nameInformation);
            Marshal.FreeHGlobal(text);
        }
    }

    internal static SafeFileHandle Open(string path, uint access, FileShare share) =>
        // A link is opened itself, and not what it points to.
        CreateFileW(Extended(path), access, share, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);

    private static Identity? ReadIdentity(SafeFileHandle handle)
    {
        if (GetFileInformationByHandleEx(handle, FileIdInformation, out var full, (uint)Marshal.SizeOf<FileIdInfo>()))
            return Create(full.VolumeSerialNumber, full.Low, full.High);
        // FAT, exFAT and some network shares have the short identity only.
        return GetFileInformationByHandle(handle, out var basic)
            ? Create(basic.VolumeSerialNumber, ((ulong)basic.FileIndexHigh << 32) | basic.FileIndexLow, 0)
            : null;

        // These are what a file system answers that has none.
        static Identity? Create(ulong volume, ulong low, ulong high) => (low, high) is (0, 0) or (ulong.MaxValue, _) ? null : new Identity(volume, low, high);
    }

    /// <summary>Windows limits a path to 260 characters without this, and .NET adds it only to its own calls.</summary>
    internal static string Extended(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    internal static IOException Failure(string text, int? error = null)
    {
        var code = error ?? Marshal.GetLastPInvokeError();
        return new IOException($"{text} (Windows error {code}).");
    }

    public enum PinResult
    {
        Pinned,
        /// <summary>Nothing is at the path.</summary>
        Missing,
        /// <summary>Something else is at the path.</summary>
        Replaced,
    }

    /// <summary>Keeps the folder at its path.</summary>
    public sealed class Pin(SafeFileHandle handle) : IDisposable
    {
        private SafeFileHandle? _occupant;

        /// <summary>
        /// Puts an empty file into the folder that nobody else can open or delete, and that disappears
        /// with this. Windows can turn an empty folder into a link to another one without replacing
        /// it, which would redirect everything that uses its path. It refuses that for any other folder.
        /// </summary>
        public void Occupy(string name) => _occupant ??= CreateAndOpen(name, handle, Delete, FileShare.None, FileOnly | DeleteOnClose);

        /// <summary>
        /// Deletes the folder if it is empty apart from the occupant. It disappears when everything that has
        /// it open is closed. If it becomes a link at the last moment, only the link is deleted.
        /// </summary>
        public void DeleteFolder()
        {
            _occupant?.Dispose();
            _occupant = null;
            var delete = 1;
            if (!SetFileInformationByHandle(handle, FileDispositionInformation, ref delete, sizeof(int))) throw Failure("The folder could not be deleted");
        }

        public void Dispose()
        {
            _occupant?.Dispose();
            handle.Dispose();
        }
    }

    private readonly record struct Identity(ulong Volume, ulong Low, ulong High);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong Low;
        public ulong High;
    }

    // The three times are pairs of 32-bit values, which a 64-bit field would align differently.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct BasicFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(
        out SafeFileHandle file, uint access, ref ObjectAttributes attributes, out IoStatusBlock result, IntPtr allocationSize, FileAttributes fileAttributes,
        FileShare share, uint creation, uint options, IntPtr extendedAttributes, uint extendedAttributesLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr securityAttributes, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileIdInfo information, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out BasicFileInformation information);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref int information, uint size);
}
