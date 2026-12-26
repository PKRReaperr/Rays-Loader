using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RaysLoader.Services;

/// <summary>
/// A file that nobody else can write to, replace, move or delete until this is disposed. What is
/// checked here is therefore what gets moved, because neither looks the path up again.
/// </summary>
internal sealed class HeldFile : IDisposable
{
    private const uint Delete = 0x00010000;
    private const uint ReadData = 0x0001;
    private const uint ReadAttributes = 0x0080;
    private const int FileRenameInformation = 3;
    private const int FileAttributeTagInformation = 9;
    // Set in the tag of everything that stands for another file or folder. OneDrive's tags do not have it.
    private const uint NameSurrogate = 0x20000000;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    private readonly SafeFileHandle _handle;

    private HeldFile(SafeFileHandle handle) => _handle = handle;

    /// <summary>Opens what is at the path itself, also when that is a link or a folder.</summary>
    /// <exception cref="IOException">It is not there, or something can still write to it or is using it otherwise. Its text does not contain the path.</exception>
    public static HeldFile Open(string path) => Open(path, Delete | ReadAttributes);

    /// <summary>The same for a file whose content is read too.</summary>
    /// <param name="movable">
    /// Needed to move it. An executable that has to run meanwhile must not be: many of them open
    /// themselves, and Windows refuses that unless they expect that somebody can move them.
    /// </param>
    public static HeldFile OpenToRead(string path, bool movable) => Open(path, ReadData | ReadAttributes | (movable ? Delete : 0));

    private static HeldFile Open(string path, uint access)
    {
        // Sharing only the right to read also fails when somebody already has another one.
        var handle = OwnedDirectory.Open(path, access, FileShare.Read);
        if (!handle.IsInvalid) return new HeldFile(handle);
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw OwnedDirectory.Failure("The file could not be opened", error);
    }

    public long Length => RandomAccess.GetLength(_handle);

    /// <summary>It is a file, and neither a folder nor a link to something else.</summary>
    public bool IsRegularFile
    {
        get
        {
            if (!GetFileInformationByHandleEx(_handle, FileAttributeTagInformation, out var found, (uint)Marshal.SizeOf<AttributeTag>()))
                throw OwnedDirectory.Failure("The file could not be checked", Marshal.GetLastPInvokeError());
            if (found.Attributes.HasFlag(FileAttributes.Directory)) return false;
            return !found.Attributes.HasFlag(FileAttributes.ReparsePoint) || (found.Tag & NameSurrogate) == 0;
        }
    }

    /// <summary>Only after <see cref="OpenToRead"/>.</summary>
    /// <returns>The SHA-256 hash of the content in upper case.</returns>
    public string ComputeHash(CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long position = 0;
        for (int count; (count = RandomAccess.Read(_handle, buffer, position)) > 0; position += count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Moves the file to another path on the same volume, and never replaces anything there.</summary>
    /// <returns>False when the name is taken.</returns>
    public bool TryMoveTo(string path)
    {
        var error = Move(path, replace: false);
        if (error == 0) return true;
        // Windows can answer something else for a name that is taken, such as that access is denied.
        if (error is ErrorFileExists or ErrorAlreadyExists || Path.Exists(path)) return false;
        throw OwnedDirectory.Failure("The file could not be moved", error);
    }

    /// <summary>Moves the file to another path on the same volume, and replaces a file there in the same step.</summary>
    /// <exception cref="IOException">Nothing has changed.</exception>
    public void MoveOver(string path)
    {
        var error = Move(path, replace: true);
        if (error != 0) throw OwnedDirectory.Failure("The file could not be moved", error);
    }

    /// <returns>The Windows error, or zero.</returns>
    private int Move(string path, bool replace)
    {
        // FILE_RENAME_INFO: whether to replace, a folder that is not used, the length of the name, and the name.
        var name = Encoding.Unicode.GetBytes(OwnedDirectory.Extended(path));
        var lengthOffset = 2 * IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(int);
        // Everything else stays zero, including the end of the name.
        var information = new byte[nameOffset + name.Length + sizeof(char)];
        BitConverter.TryWriteBytes(information.AsSpan(lengthOffset), name.Length);
        name.CopyTo(information, nameOffset);
        information[0] = replace ? (byte)1 : (byte)0;
        return SetFileInformationByHandle(_handle, FileRenameInformation, information, (uint)information.Length) ? 0 : Marshal.GetLastPInvokeError();
    }

    public void Dispose() => _handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        public FileAttributes Attributes;
        public uint Tag;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out AttributeTag information, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] information, uint size);
}
