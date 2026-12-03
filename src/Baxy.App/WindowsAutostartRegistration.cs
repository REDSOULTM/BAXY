using System.Diagnostics;
using System.IO;
using Baxy.Providers.Windows.External;
using Microsoft.Win32;

namespace Baxy.App;

/// <summary>
/// HKCU Run registration that makes BAXY start with Windows. Tests inject
/// <see cref="IWindowsRunKey"/> so they never write the live Run key.
/// Only the owner's own BAXY registers (auditoría de estabilidad r19, hallazgo 5):
/// the installed binary (in the setup's folder or in the one an «Installed apps» entry
/// names), or the build of the owner's own checkout (the folder whose
/// <c>.git</c> is the repository itself), on the default profile. A linked git
/// worktree (its <c>.git</c> is a file), a binary anywhere else, a UI probe, the
/// conductor or a test profile (<c>BAXY_DATA_DIR</c>) never does, because at the
/// next sign-in Windows would start that binary on the default profile, load the
/// model and hold the single instance. Such a run leaves the registration of an
/// existing binary alone and removes only one that cannot start anything any more
/// (its binary is gone) or that a worktree build left behind.
/// </summary>
internal sealed class WindowsAutostartRegistration
{
    private readonly IWindowsRunKey _runKey;
    private readonly Func<string> _executablePath;
    private readonly string _installationRoot;
    private readonly string _defaultDataRoot;
    private readonly Func<string?> _configuredDataRoot;
    private readonly Func<IEnumerable<string>> _installedFolders;

    internal WindowsAutostartRegistration(
        IWindowsRunKey runKey,
        Func<string>? executablePath = null,
        string? installationRoot = null,
        string? defaultDataRoot = null,
        Func<string?>? configuredDataRoot = null,
        Func<IEnumerable<string>>? installedFolders = null)
    {
        _runKey = runKey ?? throw new ArgumentNullException(nameof(runKey));
        _executablePath = executablePath ?? ResolveCurrentExecutable;
        _installedFolders = installedFolders
            ?? (static () => InstalledBaxyEntries.All().Select(static entry => entry.Root));
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _installationRoot = NormalizeDirectory(
            installationRoot ?? Path.Combine(localAppData, "Programs", "BAXY"));
        _defaultDataRoot = NormalizeDirectory(
            defaultDataRoot ?? Path.Combine(localAppData, "BAXY", "1"));
        _configuredDataRoot = configuredDataRoot
            ?? (static () => Environment.GetEnvironmentVariable("BAXY_DATA_DIR"));
    }

    internal static WindowsAutostartRegistration CreateDefault() =>
        new(new CurrentUserRunKey());

    internal static string BuildCommand(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        string full = Path.GetFullPath(executablePath);
        if (!Path.IsPathFullyQualified(full)
            || !string.Equals(
                Path.GetExtension(full),
                ".exe",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Autostart must point at an existing BAXY executable.");
        }

        return "\"" + full + "\" " + PresenceLimits.FromWindowsStartArgument;
    }

    internal static bool IsStartHidden(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        foreach (string argument in arguments)
        {
            if (string.Equals(
                    argument,
                    PresenceLimits.FromWindowsStartArgument,
                    StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    argument,
                    PresenceLimits.TrayArgument,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Registers this executable when it may own the sign-in start; otherwise
    /// writes nothing and removes only a dead or worktree entry.
    /// </summary>
    internal void EnsureRegistered(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        try
        {
            RegisterOrClean(arguments);
            LastFailure = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or System.Security.SecurityException)
        {
            // A Run key a policy blocks must not stop the start: OnStartup would fail, the dispatcher would take the
            // failure as handled and BAXY would hold the single instance with no window. It starts without autostart.
            LastFailure = exception.GetType().Name;
            Trace.TraceWarning("BAXY autostart not registered: " + LastFailure);
        }
    }

    /// <summary>Why the last <see cref="EnsureRegistered"/> could not read or write the Run key (the exception's type,
    /// say a policy that blocks it); null when it could.</summary>
    internal string? LastFailure { get; private set; }

    private void RegisterOrClean(IReadOnlyList<string> arguments)
    {
        string executable = _executablePath();
        if (!MayRegister(executable, arguments))
        {
            string? registered = _runKey.Read(PresenceLimits.AutostartValueName);
            if (!string.IsNullOrWhiteSpace(registered) && IsStale(ExecutableOf(registered)))
            {
                _runKey.Delete(PresenceLimits.AutostartValueName);
            }

            return;
        }

        string command = BuildCommand(executable);
        string? current = _runKey.Read(PresenceLimits.AutostartValueName);
        if (!string.Equals(current, command, StringComparison.OrdinalIgnoreCase)
            && (!StartsAnotherExisting(current, executable) || _runKey.KeepReplaced(executable, current!)))
        {
            _runKey.Write(PresenceLimits.AutostartValueName, command);
        }
    }

    /// <summary>
    /// COX-1: whether the Run command starts another BAXY that is still there (the other installation's own setup wrote
    /// it). Its value has the same name as this one's, so writing this one replaces it: the start does so only after
    /// keeping it where this installation's uninstall gives it back (<see cref="IWindowsRunKey.KeepReplaced"/>), and
    /// with nowhere to keep it leaves it alone (Microsoft Learn, «Run and RunOnce Registry Keys»: a value of Run is the
    /// command line Windows runs at sign-in; one value, one program).
    /// </summary>
    private static bool StartsAnotherExisting(string? command, string executable) =>
        !string.IsNullOrWhiteSpace(command)
        && ExecutableOf(command) is { } other
        && Path.IsPathFullyQualified(other)
        && File.Exists(other)
        && !string.Equals(Path.GetFullPath(other), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase);

    /// <summary>«Arrancar con Windows» (design v4, Settings): whether the Run key starts this executable; null when this
    /// copy may not own the sign-in start (a worktree build, another profile).</summary>
    internal bool? IsRegisteredForCurrent()
    {
        string executable = _executablePath();
        return MayRegister(executable, Environment.GetCommandLineArgs())
            ? string.Equals(_runKey.Read(PresenceLimits.AutostartValueName), BuildCommand(executable), StringComparison.OrdinalIgnoreCase)
            : null;
    }

    /// <summary>The owner's switch: registers this executable, or removes only its own entry. False when this copy
    /// may not own the sign-in start.</summary>
    internal bool SetForCurrent(bool on, IReadOnlyList<string> arguments)
    {
        string executable = _executablePath();
        if (!MayRegister(executable, arguments))
        {
            return false;
        }

        string command = BuildCommand(executable);
        if (on)
        {
            // The person asked for this one: it takes the value even with nowhere to keep the other's.
            string? current = _runKey.Read(PresenceLimits.AutostartValueName);
            if (StartsAnotherExisting(current, executable))
            {
                _ = _runKey.KeepReplaced(executable, current!);
            }

            _runKey.Write(PresenceLimits.AutostartValueName, command);
        }
        else if (string.Equals(_runKey.Read(PresenceLimits.AutostartValueName), command, StringComparison.OrdinalIgnoreCase))
        {
            _runKey.Delete(PresenceLimits.AutostartValueName);
        }

        return true;
    }

    internal bool MayRegister(string executable, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        return LocationOf(executable) is BuildLocation.Installed or BuildLocation.OwnerCheckout
            && UsesDefaultProfile()
            && !FieldUiProbe.IsRequested(arguments)
            && !ProductConductorHost.IsRequested(arguments);
    }

    private bool UsesDefaultProfile()
    {
        string? configured = _configuredDataRoot();
        return string.IsNullOrWhiteSpace(configured)
            || string.Equals(
                NormalizeDirectory(configured),
                _defaultDataRoot,
                StringComparison.OrdinalIgnoreCase);
    }

    private bool IsUnderInstallationRoot(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
        {
            return false;
        }

        // Beside the setup's folder, the GitHub installer's (src/Baxy.Installer, InstallPaths).
        string full = Path.GetFullPath(executable);
        return full.StartsWith(_installationRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(_installationRoot + "-App" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // An entry nothing may keep: one whose binary is gone (or cannot be read from
    // the command), or one a worktree build wrote. The installed binary's entry is
    // the installer's to manage, and an existing binary elsewhere is not ours to judge.
    private bool IsStale(string? registeredExecutable)
    {
        if (string.IsNullOrWhiteSpace(registeredExecutable)
            || !Path.IsPathFullyQualified(registeredExecutable))
        {
            return true;
        }

        return LocationOf(registeredExecutable) switch
        {
            BuildLocation.Installed => false,
            BuildLocation.Worktree => true,
            _ => !File.Exists(registeredExecutable),
        };
    }

    private enum BuildLocation
    {
        Installed,
        OwnerCheckout,
        Worktree,
        Elsewhere,
    }

    // The nearest .git above the binary says whose build it is: a directory is the
    // repository's own checkout, a file is a linked worktree pointing back at it.
    // Reaching first the folder an «Installed apps» entry names (the GitHub installer's
    // --dir, src/Baxy.Installer/CommandLine.cs) makes it an installation: what is above
    // that folder is not the installation's.
    private BuildLocation LocationOf(string executable)
    {
        if (IsUnderInstallationRoot(executable))
        {
            return BuildLocation.Installed;
        }

        if (!Path.IsPathFullyQualified(executable))
        {
            return BuildLocation.Elsewhere;
        }

        string full = Path.GetFullPath(executable);
        string? installedFolder = InstalledFolderHolding(full);
        for (DirectoryInfo? directory = new FileInfo(full).Directory;
             directory is not null;
             directory = directory.Parent)
        {
            string marker = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(marker))
            {
                return BuildLocation.OwnerCheckout;
            }

            if (File.Exists(marker))
            {
                return BuildLocation.Worktree;
            }

            if (installedFolder is not null
                && string.Equals(NormalizeDirectory(directory.FullName), installedFolder, StringComparison.OrdinalIgnoreCase))
            {
                return BuildLocation.Installed;
            }
        }

        return BuildLocation.Elsewhere;
    }

    // UNI2: the innermost folder an installation's entry names (InstallLocation) that holds the file.
    private string? InstalledFolderHolding(string full) =>
        _installedFolders()
            .Where(static folder => !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder))
            .Select(NormalizeDirectory)
            .Where(folder => full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .MaxBy(static folder => folder.Length);

    // The executable a Run command starts: the quoted path BuildCommand writes,
    // or the command up to its first space when it carries no quotes.
    private static string? ExecutableOf(string command)
    {
        string trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            int close = trimmed.IndexOf('"', 1);
            return close > 1 ? trimmed[1..close] : null;
        }

        int space = trimmed.IndexOf(' ');
        return space < 0 ? trimmed : trimmed[..space];
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static string ResolveCurrentExecutable()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
        {
            return Path.GetFullPath(processPath);
        }

        using Process current = Process.GetCurrentProcess();
        string? module = current.MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(module) || !File.Exists(module))
        {
            throw new InvalidOperationException("BAXY could not resolve its executable path.");
        }

        return Path.GetFullPath(module);
    }

    private sealed class CurrentUserRunKey : IWindowsRunKey
    {
        private const string RunSubKey =
            @"Software\Microsoft\Windows\CurrentVersion\Run";

        public string? Read(string name)
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: false);
            object? value = key?.GetValue(name);
            return value as string;
        }

        public void Write(string name, string value)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunSubKey, writable: true)
                ?? throw new InvalidOperationException("Windows refused the HKCU Run key.");
            key.SetValue(name, value, RegistryValueKind.String);
        }

        public void Delete(string name)
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true);
            key?.DeleteValue(name, throwOnMissingValue: false);
        }

        // In the «Installed apps» entry of the GitHub installer's BAXY, whose uninstall reads it back
        // (src/Baxy.Installer/WindowsIntegration.cs, UninstallKey and ReplacedAutostartValue); only in the entry that
        // names the folder this executable is in (UNI2: each installation has its own). A build anywhere else has no
        // uninstall to give it back.
        public bool KeepReplaced(string executable, string command)
        {
            if (InstalledBaxyEntries.Holding(executable) is not { } entry)
            {
                return false;
            }

            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(entry.Key, writable: true);
            if (key is null)
            {
                return false;
            }

            key.SetValue("ReplacedAutostart", command, RegistryValueKind.String);
            return true;
        }
    }
}
