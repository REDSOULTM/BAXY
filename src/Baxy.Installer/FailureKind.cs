using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Baxy.Installer;

internal enum FailureKind
{
    Disk,
    Network,
    Open,
    Damaged,
    Windows,
    Unsigned,
    Older,
    NotBaxys,
    Other,
}

internal sealed class PrerequisiteException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The parts of BAXY's registration with Windows (<see cref="WindowsIntegration.Register"/>).</summary>
[Flags]
internal enum RegistrationParts
{
    None = 0,

    /// <summary>The entry of «Installed apps», with the copy of this installer that uninstalls.</summary>
    Entry = 1,

    /// <summary>The Start-menu shortcut.</summary>
    Shortcut = 2,

    /// <summary>The license texts in BAXY's folder.</summary>
    Licenses = 4,

    /// <summary>The copy that uninstalls is this installer (the entry runs an older one, kept from before).</summary>
    Uninstaller = 8,
}

/// <summary>BAXY is in its folder, but Windows was left without <see cref="Missing"/>; the step can be run again alone.</summary>
internal sealed class NotRegisteredException(string message, Exception inner, RegistrationParts missing = RegistrationParts.Entry | RegistrationParts.Shortcut)
    : Exception(message, inner)
{
    internal RegistrationParts Missing { get; } = missing;

    /// <summary>The installer this ran from is gone (<see cref="InstallerGoneException"/>): «try again» cannot make its
    /// copy that uninstalls; opening the installer again can (review RVT4, I2).</summary>
    internal bool InstallerGone { get; init; }
}

/// <summary>The cause the person is told: said plainly, with what they can do about it.</summary>
internal static partial class Failures
{
    internal static FailureKind Classify(Exception failure, Func<bool> baxyIsOpen) => failure switch
    {
        InstallBlockedException => baxyIsOpen() ? FailureKind.Open : FailureKind.Other,
        UnsignedReleaseException => FailureKind.Unsigned,
        OlderReleaseException => FailureKind.Older,
        NotBaxysException => FailureKind.NotBaxys,
        PrerequisiteException => FailureKind.Windows,
        InvalidDataException => FailureKind.Damaged,
        HttpRequestException { StatusCode: { } status } when IsRefusal(status) => FailureKind.Other,
        HttpRequestException or OperationCanceledException or HttpIOException => FailureKind.Network,
        IOException { InnerException: SocketException } => FailureKind.Network,
        _ when IsDiskFull(failure) => FailureKind.Disk,
        _ => FailureKind.Other,
    };

    internal static string VoiceLine(FailureKind kind) => kind switch
    {
        FailureKind.Disk => "failDisk",
        FailureKind.Network => "failNetwork",
        FailureKind.Open => "failOpen",
        FailureKind.Damaged => "failDamaged",
        FailureKind.Windows => "failWindows",
        _ => "failOther",
    };
}
