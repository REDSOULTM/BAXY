using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Baxy.Installer;

/// <summary>
/// INS3 (SES2, 1.5.6): the exe this installer runs from, which becomes the copy that uninstalls
/// (<see cref="WindowsIntegration.Register"/>). That copy is the last step, often half an hour after the installer started,
/// and it was made from the path the installer was started from. A browser opens what it downloaded from a temporary
/// folder of its own and clears it meanwhile: Windows refuses to delete a running exe but lets its folder be moved
/// (measured on Windows 11 26300 with a copy of ping.exe: deleting the file or its folder, «Access denied»; moving the
/// folder, done, with the process still running). The path then named nothing, BAXY was left with neither its entry nor
/// its shortcut, and «try again» failed the same way each time.
/// The file is told by its id instead, read as the installer starts and opened by it at the end (Microsoft Learn,
/// FILE_ID_INFO and OpenFileById): a move within its volume keeps it, and a running exe cannot be deleted, so the id
/// cannot pass to another file meanwhile. Nothing is held open in between, which would keep its folder from being
/// moved (an NTFS folder with a file open in it refuses the move, measured too), and nothing is left on the disk. Where
/// Windows does not give the id (a volume without one), the copy is made from the path, as before.
/// GetMappedFileNameW was measured first and gives the path the image had when it started, not the one it has now.
/// </summary>
internal sealed partial class OwnInstaller
{
    private const int LongestPath = 32_768;
    private const int FileIdInfoClass = 0x12;
    private const int ExtendedFileIdType = 2;
    private const uint GenericRead = 0x8000_0000;
    private const uint BackupSemantics = 0x0200_0000;

    private static OwnInstaller? running;

    private readonly string startedFrom;
    private readonly string? volume;
    private readonly FileIdInfo? id;
    // Review RVT6 (A2): the copies this process made of it, each as it was left in its place.
    private readonly Dictionary<string, Copy> made = new(StringComparer.OrdinalIgnoreCase);

    private OwnInstaller(string startedFrom, string? volume, FileIdInfo? id)
    {
        this.startedFrom = startedFrom;
        this.volume = volume;
        this.id = id;
    }

    /// <summary>
    /// This process's own exe, as <see cref="TellRunning"/> told it when the installer started. Never told here, at the
    /// last step (review RVT4, I3): by then its path may already be gone, which is the failure INS3 fixed; a start that
    /// lost its call is a loud error instead of that failure coming back quietly.
    /// </summary>
    internal static OwnInstaller Running =>
        running ?? throw new InvalidOperationException(
            "the installer's own exe was not told by its id as it started (OwnInstaller.TellRunning in Program.Started)");

    /// <summary>Tells this process's own exe by its id; <see cref="Program"/> calls it as it starts, while the folder it
    /// was opened from is surely where it was.</summary>
    internal static void TellRunning() =>
        running ??= At(Environment.ProcessPath ?? throw new InvalidOperationException("this process has no exe"));

    /// <summary>The file at <paramref name="path"/>, told by its id from now on.</summary>
    internal static OwnInstaller At(string path)
    {
        try
        {
            return new(path, VolumeOf(path), IdOf(path));
        }
        catch (Exception unknown) when (unknown is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Program.Log($"{path} has no id Windows gives: its copy will be made from its path ({unknown.Message})");
            return new(path, null, null);
        }
    }

    /// <summary>The path it was started from (the file may no longer be there).</summary>
    internal string StartedFrom => startedFrom;

    /// <summary>
    /// Beside <paramref name="destination"/> first and then in its place, so a copy cut short (a full disk) never leaves a
    /// broken uninstaller where one was.
    /// </summary>
    internal void CopyTo(string destination)
    {
        // The installer started from the copy that uninstalls (the installed one, run again): it is that copy already.
        if (id is { } own && File.Exists(destination) && SameFile(destination, own))
        {
            return;
        }

        string coming = destination + ".new";
        try
        {
            using (FileStream? byId = OpenById())
            {
                if (byId is null)
                {
                    // Review RVT4 (I2): no file has its id and its path names nothing (a drive taken out, a share gone,
                    // the file deleted): the installer is nowhere, and only opening it again can make this copy.
                    if (!File.Exists(startedFrom))
                    {
                        // Review RVT6 (A2): an earlier try of this step made the copy before the installer went, and
                        // it is still the file this process left there: nothing is missing.
                        if (made.TryGetValue(destination, out Copy done) && AsLeft(destination) == done)
                        {
                            Program.Log($"the installer is no longer at {startedFrom}: its copy at {destination} was already made");
                            return;
                        }

                        throw new InstallerGoneException(startedFrom);
                    }

                    File.Copy(startedFrom, coming, overwrite: true);
                }
                else
                {
                    if (!File.Exists(startedFrom))
                    {
                        Program.Log($"the installer is no longer at {startedFrom}: copied from the same file, told by its id");
                    }

                    using FileStream copy = new(coming, FileMode.Create, FileAccess.Write, FileShare.None);
                    byId.CopyTo(copy);
                }
            }

            File.Move(coming, destination, overwrite: true);
            if (AsLeft(destination) is { } left)
            {
                made[destination] = left;
            }
            else
            {
                made.Remove(destination);
            }
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(coming);
            }
            catch (Exception left) when (left is IOException or UnauthorizedAccessException)
            {
                Program.Log(left.ToString());
            }

            throw;
        }
    }

    /// <summary>The file by its id, or null when there is none or Windows does not open it by it.</summary>
    private unsafe FileStream? OpenById()
    {
        if (volume is null || id is not { } known)
        {
            return null;
        }

        using SafeFileHandle hint = CreateFileW(volume, 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics, 0);
        if (hint.IsInvalid)
        {
            Program.Log($"the volume {volume} did not open ({Marshal.GetLastPInvokeErrorMessage()}): copied from the path");
            return null;
        }

        FileIdDescriptor descriptor = new((uint)sizeof(FileIdDescriptor), ExtendedFileIdType, known.FileId);
        SafeFileHandle file = OpenFileById(hint, in descriptor, GenericRead, FileShare.Read | FileShare.Delete, 0, 0);
        if (file.IsInvalid)
        {
            Program.Log($"no file has its id on {volume} ({Marshal.GetLastPInvokeErrorMessage()}): copied from the path");
            file.Dispose();
            return null;
        }

        // Review RVT4 (I4): the id is unique within a volume only. Another volume mounted where the installer's was (a
        // removable drive taken out and another put in) may have a file with that number: what opened is read again and
        // copied only if it is the very file told (its volume's serial and its id).
        if (!GetFileInformationByHandleEx(file, FileIdInfoClass, out FileIdInfo opened, (uint)Marshal.SizeOf<FileIdInfo>())
            || opened != known)
        {
            Program.Log($"the file opened by its id on {volume} is not the installer told as it started: copied from the path");
            file.Dispose();
            return null;
        }

        try
        {
            return new FileStream(file, FileAccess.Read);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>The same file told as if its volume had another serial number: tests of the check above (RVT4, I4).</summary>
    internal OwnInstaller OnAVolumeWithSerial(ulong serial) =>
        new(startedFrom, volume, id is { } known ? known with { VolumeSerialNumber = serial } : null);

    private static FileIdInfo IdOf(string path)
    {
        using SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandleEx(file, FileIdInfoClass, out FileIdInfo info, (uint)Marshal.SizeOf<FileIdInfo>())
            ? info
            : throw new Win32Exception();
    }

    private static bool SameFile(string path, FileIdInfo own)
    {
        try
        {
            return IdOf(path) == own;
        }
        catch (Exception unknown) when (unknown is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>The file at <paramref name="path"/> as it is now (its id where Windows gives one, its length and when it
    /// was written), or null when it cannot be read.</summary>
    private static Copy? AsLeft(string path)
    {
        try
        {
            FileInfo file = new(path);
            if (!file.Exists)
            {
                return null;
            }

            FileIdInfo? id;
            try
            {
                id = IdOf(path);
            }
            catch (Win32Exception)
            {
                id = null;
            }

            return new(id, file.Length, file.LastWriteTimeUtc);
        }
        catch (Exception unknown) when (unknown is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The folder its volume is mounted at (C:\, or a folder a volume is mounted in).</summary>
    private static unsafe string VolumeOf(string path)
    {
        char[] name = new char[LongestPath];
        fixed (char* buffer = name)
        {
            return GetVolumePathNameW(path, buffer, (uint)name.Length)
                ? new string(buffer)
                : throw new Win32Exception();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileId128(ulong Low, ulong High);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdInfo(ulong VolumeSerialNumber, FileId128 FileId);

    private readonly record struct Copy(FileIdInfo? Id, long Length, DateTime Written);

    /// <summary>FILE_ID_DESCRIPTOR with ExtendedFileIdType: its size, its type and the 128-bit id (24 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdDescriptor(uint Size, int Type, FileId128 FileId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileIdInfo info, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumePathNameW(string path, char* volume, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security, FileMode creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle OpenFileById(SafeFileHandle volume, in FileIdDescriptor id, uint access, FileShare share, nint security, uint flags);
}

/// <summary>
/// The installer told as it started is no longer anywhere this process can read it (review RVT4, I2): its copy that
/// uninstalls cannot be made by trying again, only by opening the installer again.
/// </summary>
internal sealed class InstallerGoneException(string path)
    : FileNotFoundException($"the installer is no longer at {path} and no file on its volume has its id", path);
