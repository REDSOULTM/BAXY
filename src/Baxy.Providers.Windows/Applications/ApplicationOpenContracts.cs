namespace Baxy.Providers.Windows.Applications;

public static class ApplicationIds
{
    public static bool IsValidRequest(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256)
        {
            return false;
        }

        foreach (char character in id)
        {
            if (char.IsControl(character)
                || character == '\uFFFD'
                || character is '\\' or '/' or ':' or ';' or '|' or '&' or '>' or '<' or '$')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Encargo 18 (banco de uso, U08/U14/U15: two installed applications of one name, and no way to open either): what an
    /// opening takes is a name, or one of the identities an ambiguous opening tells its candidates by —the program's path
    /// already resolved, or the application's id— which may hold «\» and «:». It is only compared with the installed
    /// catalog (InstalledApplicationResolver), never started as a path; what a shell would read stays refused.
    /// </summary>
    public static bool IsValidOpening(string id)
    {
        if (IsValidRequest(id))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(id) || id.Length > 512)
        {
            return false;
        }

        foreach (char character in id)
        {
            if (char.IsControl(character)
                || character == '�'
                || character is ';' or '|' or '&' or '>' or '<' or '$')
            {
                return false;
            }
        }

        return true;
    }
}

public static class ApplicationOpenErrorCodes
{
    public const string InvalidApplication = "invalid_application";
    public const string ApplicationNotFound = "app_not_found";
    public const string ApplicationAmbiguous = "app_ambiguous";
    public const string InventoryFailed = "inventory_failed";
    public const string LaunchFailed = "launch_failed";
    // cu-v3-abrir-archivo: Windows does not list the application among the handlers («Abrir con») of that type of file.
    public const string FileNotAccepted = "app_file_not_accepted";
    // cu-v3-archivo-empaquetado: Windows lists the application for that type of file and the shell did not hand it the
    // file (its handler refused the invocation, or the file could not be made into what the shell hands).
    public const string FileActivationFailed = "app_file_activation_failed";
    public const string VerificationFailed = "verification_failed";
    // cu-v3-documento-nuevo: the person asked for a new document and the application's New command (Ctrl+N, sent only
    // to its window in front) showed no new window nor a new document in it; nothing is written anywhere.
    public const string NewDocumentNotCreated = "new_document_not_created";
    // Auditoría final V1: Windows gives the application no identity its windows can be told by (no package, no
    // executable behind its shortcut); nothing is launched nor said about its windows.
    public const string WindowIdentityUnavailable = "application_window_identity_unavailable";
}

// Foreground: the person asked for the application in front (or opened it outside a computer-use mission). Without
// it the application opens behind the person's window and is never handed the front (v3 point 0, arreglo 4).
// ForControl: the application is opened so that BAXY can read and press its window (v3 r5a M5): a program Windows would
// raise to administrator unasked is started with the person's own rights, and a raised window of it whose program opens
// again with those rights is not reused. cu-v3-elevacion: every opening carries it unless the person asked for
// administrator rights, which keeps the shell's path and the rights Windows gives it.
// FilePath (cu-v3-abrir-archivo): the full path of a file the application opens (file.open with an application): the
// shell hands it the file (package activation for files, or its executable with the path as argument), never a window
// of it that already runs, and never keys.
// NewDocument (cu-v3-documento-nuevo, uso real t4-c14 «pegame lo que copie en un bloc de notas nuevo» pasted into the
// person's note): the person asked for a new document. Auditoría D6: a new instance of the application is launched,
// never a window it already had, and the New command of that new window makes the document; the result is the new
// window (or that window showing the new document), never a window of the person's.
public record ApplicationOpenRequest(
    string ApplicationId,
    string InvocationId,
    bool Foreground = false,
    bool ForControl = false,
    string? FilePath = null,
    bool NewDocument = false);

public record ApplicationLaunchReceipt(
    string InvocationId,
    string ApplicationId,
    bool LaunchIssued,
    bool ReusedExisting,
    int? ProcessId,
    long? ProcessCreationTimeUtcTicks,
    string? ExecutablePath,
    string? PackageFamilyName,
    string? PackageFullName,
    long? WindowHandle,
    string? ErrorCode);

public record ApplicationOpenResult(
    bool Succeeded,
    bool Verified,
    string DisplayName,
    bool AlreadyRunning,
    int? ProcessId,
    long? WindowHandle,
    string? ErrorCode,
    ApplicationLaunchReceipt Receipt,
    bool WindowsActivation = false,
    // cu-v3-foco-segunda: the hand-back of a WindowsActivation was read back as held.
    bool FrontRestored = false,
    // cu-v3-documento-nuevo: the window is a new document the opening made and saw (ApplicationOpenRequest.NewDocument).
    bool NewDocument = false,
    // r20b palanca 4: asked in front while the person worked in another window, the window was raised above it without
    // the activation, and their keyboard stayed where it was.
    bool ShownWithoutFocus = false,
    // Auditoría D1: no installed application is called so; the closest installed names, none of them opened.
    IReadOnlyList<string>? Candidates = null,
    // Renew al máximo (velocidad): unverified because Windows shows the application's frame with nothing of it inside.
    bool EmptyFrame = false,
    // Banco de entorno del NB (R17): with no application of that name, the one installed name that holds the name asked
    // (InstalledApplicationResolver.HolderOf), none of them opened.
    string? NameHolder = null,
    // uso-108 C12: unverified because a process of the launch ended on this crash code (0xC0000135), with nothing of it left.
    string? ExitedWithError = null,
    // Encargo 98: instead of the new document, the opening met this dialog of the application.
    ApplicationDialogMet? DialogOpened = null,
    // APP2 (grupo 9): refused for no window identity, the address its Start entry is instead of a program (a game
    // store's «steam://rungameid/N»); null for any other refusal.
    string? EntryAddress = null,
    // DEMA1: with no application of that name, how many entries of Windows' list of this PC's applications (shell:AppsFolder,
    // Start's «All apps») it was looked for among; null when the provider did not look in that list.
    int? ApplicationsSearched = null,
    // CND1 (RVL21 D1): how many seconds before the failure that list was read (it is kept up to five minutes, and the last
    // one read stands when a refresh does not answer); null when the provider says nothing of it.
    int? CatalogAgeSeconds = null,
    // APP2 (grupo 9): with no application of that name, the installed ones whose names have every word asked as a whole
    // word (InstalledApplicationResolver.WithEveryWordOf), none of them opened.
    IReadOnlyList<string>? WithEveryWord = null,
    // NDOC1 (VIVO48: newDocument asked of an application that makes no documents): with NewDocumentNotCreated, the
    // opening of the launch when its new process and its window were verified, read again at the end; null otherwise.
    ApplicationOpenResult? OpenedWithoutDocument = null);

/// <summary>Encargo 98: a dialog met by a new document's opening, and whether it was closed as its Cancel.</summary>
public sealed record ApplicationDialogMet(string Title, bool Closed);

/// <summary>Encargo 94: an installed application as a paste judges it (<see cref="IApplicationOpenProvider.InstalledFactsAsync"/>).</summary>
public sealed record InstalledApplicationFacts(string Name, bool IsBrowser, IReadOnlyList<long>? Windows);

// APP3 (RVT14 B1): a Start entry that is an address, by its installed name.
public sealed record InstalledStartAddress(string Name, string Address);

public interface IApplicationOpenProvider
{
    ValueTask<ApplicationOpenResult> OpenAsync(
        ApplicationOpenRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Renew al máximo (guarda msconfig): read only, nothing launched. Whether the application this name resolves to is
    /// a tool that configures Windows itself, by the same rule no click acts on such a tool; false when it resolves to
    /// none or the provider cannot tell (the opening then fails or runs as always).
    /// </summary>
    ValueTask<bool> OpensSystemToolAsync(string applicationId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    /// <summary>
    /// APP3 (RVT14 B1): read only, nothing launched. The Start entry this name resolves to when it is an address and not a
    /// program (a game store's launch address for one of its games): its name and that address. Null when it resolves to
    /// none, it is a program, or the provider cannot tell.
    /// </summary>
    ValueTask<InstalledStartAddress?> StartAddressAsync(string applicationId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<InstalledStartAddress?>(null);

    /// <summary>
    /// Encargo 94: read only, nothing launched. The installed application this name resolves to: whether it is a web
    /// browser, and the windows it has open (null when they could not be read); null when it resolves to none.
    /// </summary>
    ValueTask<InstalledApplicationFacts?> InstalledFactsAsync(string applicationId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<InstalledApplicationFacts?>(null);

    /// <summary>
    /// Encargo 94: read only, nothing launched. The installed name of the program Windows opens plain text with; null when
    /// none is set, it is not an installed application or it is no fit place for text (a web browser, a system tool).
    /// </summary>
    ValueTask<string?> PlainTextEditorAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(null);

    /// <summary>
    /// Ajuste c5, read only, nothing launched: the installed applications that bear this name, its words whole inside
    /// theirs (a game's own launcher). Null when the provider cannot tell.
    /// </summary>
    ValueTask<ApplicationNameLook?> LookForAsync(string name, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ApplicationNameLook?>(null);
}

// Ajuste c5: what a look for a name found. Name: the one application that bears it, to open by that name. Several: more
// than one does, none chosen. Near: none does, the names with a word that begins as it does.
public sealed record ApplicationNameLook(string? Name, IReadOnlyList<string> Several, IReadOnlyList<string> Near);

// Candidates: not installed under that name, the installed names closest to it, as app.open says them (auditoría D1).
public sealed record ApplicationInstalledResult(
    string RequestedName,
    string? DisplayName,
    bool Installed,
    bool Verified,
    string? ErrorCode,
    string? InstalledVersion = null,
    IReadOnlyList<string>? Candidates = null,
    // APP2 (grupo 9): as app.open says them (ApplicationOpenResult.WithEveryWord).
    IReadOnlyList<string>? WithEveryWord = null);

public sealed record ApplicationWindowStatusResult(
    string RequestedName,
    string? DisplayName,
    bool Installed,
    bool HasVisibleWindow,
    int VisibleWindowCount,
    bool Verified,
    string? ErrorCode,
    // BAXY Renew al máximo, F002: who each visible window is (its handle, process id and process creation time), so
    // whether BAXY launched it is told beside the count (LaunchProvenance).
    IReadOnlyList<(long WindowHandle, int ProcessId, long ProcessCreationTimeUtcTicks)>? VisibleWindows = null);

public interface IApplicationInventoryProvider
{
    ValueTask<ApplicationInstalledResult> IsInstalledAsync(
        string applicationName,
        CancellationToken cancellationToken);

    ValueTask<ApplicationWindowStatusResult> GetWindowStatusAsync(
        string applicationName,
        CancellationToken cancellationToken);
}

public sealed record InstalledApplicationCatalogSnapshot(
    bool Verified,
    bool Complete,
    IReadOnlyList<string> Names);
