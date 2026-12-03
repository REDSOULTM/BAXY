using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;

namespace Baxy.Core.Operations;

/// <summary>
/// baxy.update (actualizar-ordenes-app, encargo del dueño 2026-11-09: «un botón de actualizar y decirle BAXY actualízate»):
/// whether there is a newer BAXY where this one came from (<see cref="BaxyDistribution"/>), and moving to it.
/// <list type="bullet">
/// <item>GitHub: check reads the latest stable release (<see cref="GitHubLatestRelease"/>) and, when it is newer, its
/// release.json under the owner's signature (FIR1, <see cref="ReleaseSignature"/>): a release without it is never offered
/// nor installed. Install downloads its BAXY-Instalador.exe beside the profile's data, keeps it only when its bytes are
/// the size and SHA-256 that signed release.json gives (GitHub's own digest moves with whoever uploads), starts it
/// with <c>--update --dir &lt;this folder&gt;</c> and asks the App to exit as «Salir» does. The installer waits for BAXY
/// to close, downloads its own parts against the SHA-256 it carries, unpacks them beside this folder and only then swaps
/// them in; anything that fails before the swap leaves this BAXY as it was, and a swap that fails puts it back
/// (src/Baxy.Installer/Installation.cs). The person's data (%LOCALAPPDATA%\BAXY) is not in that folder.</item>
/// <item>Steam and itch.io update what they installed themselves: Steam updates its apps (Steamworks, «Uploading to
/// Steam»: a build set live reaches the customers), and the itch app «looks for game updates on start-up, and every 30
/// minutes» and installs one with a single candidate (https://itch.io/docs/itch/integrating/updates.html, read
/// 2026-11-09). BAXY never downloads around them: check says so, and install opens the store's page of BAXY (Steam's
/// library; itch.io's page from the itch app's receipt).</item>
/// </list>
/// The operation is declared an installation; each invocation lowers it (<see cref="PreflightAsync"/>): check reads, a
/// store only opens its page, and since AUT1 (orden del dueño, 13-11-2026) installing BAXY's own newer version, signed,
/// asks no yes either: «actualízate» is the yes. There is nothing to ask when there is no newer version. The installer
/// it starts has no window (src/Baxy.Installer/SilentUpdate.cs): it downloads only the files that differ, opens the new
/// BAXY and goes back to this one if that one does not start.
/// </summary>
internal sealed class BaxyUpdateHandler : IOperationHandler, IInvocationPreflight
{
    internal const string Operation = "baxy.update";
    private const string InstallerPrefix = "BAXY-Instalador-";

    // REV_APP UPD-b (2026-11-09): no byte of the installer in this long and the download is cut. HttpClient's timeout does
    // not do it: «when using the ResponseHeadersRead option, the timeout applies only up to where the headers end and the
    // content starts» (learn.microsoft.com/dotnet/api/system.net.http.httpcompletionoption, read 2026-11-09). The figure
    // is the one the installer's own downloads use (src/Baxy.Installer/PartFetcher.cs).
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(60);

    private readonly string? _dataRoot;
    private readonly BaxyDistribution _distribution;
    private readonly Version _installed;
    private readonly HttpClient _http;
    private readonly Func<ProcessStartInfo, bool> _start;
    private readonly Func<ProcessStartInfo, CancellationToken, Task<int?>> _run;
    private readonly string _exitEvent;
    private readonly TimeSpan _stall;
    private readonly TimeSpan _budget;
    private readonly IReadOnlyList<string> _keys;

    internal BaxyUpdateHandler(
        string? dataRoot,
        BaxyDistribution? distribution = null,
        Version? installed = null,
        HttpClient? http = null,
        Func<ProcessStartInfo, bool>? start = null,
        string exitEvent = BaxyExitHandler.AppExitEventName,
        TimeSpan? stall = null,
        TimeSpan? budget = null,
        IReadOnlyList<string>? keys = null,
        Func<ProcessStartInfo, CancellationToken, Task<int?>>? run = null)
    {
        _dataRoot = dataRoot;
        _distribution = distribution ?? BaxyDistribution.OfCore(AppContext.BaseDirectory);
        _installed = installed ?? OwnVersion();
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _start = start ?? Start;
        _run = run ?? Run;
        _exitEvent = exitEvent;
        _stall = stall ?? Stall;
        _budget = budget ?? UpdateInstallerFile.Budget;
        _keys = keys ?? ReleaseSignature.BuiltInKeys(typeof(BaxyUpdateHandler).Assembly);
    }

    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition(Operation);

    /// <summary>
    /// INS-7: every update left its installer (about 80 MB) in &lt;data&gt;\updates for good. The BAXY that starts removes
    /// the ones that install its own version or an older one, whole or half downloaded; a newer one, downloaded and
    /// not yet run, stays, and so does any file this handler did not name.
    /// </summary>
    internal static void RemoveSpentInstallers(string dataRoot) => RemoveInstallersUpTo(dataRoot, OwnVersion());

    internal static void RemoveInstallersUpTo(string dataRoot, Version installed)
    {
        string folder = UpdateInstallerFile.Folder(dataRoot);
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(folder, InstallerPrefix + "*"))
        {
            if (InstallerVersion(Path.GetFileName(path)) is not { } version || version > installed)
            {
                continue;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception inUse) when (inUse is IOException or UnauthorizedAccessException)
            {
                // The installer that just opened this BAXY may still be closing, and Windows does not delete a file in
                // use: the next start takes it.
            }
        }
    }

    // The version in a name DownloadAsync gave: BAXY-Instalador-1.4.0.exe, or the same with .part while it arrives.
    private static Version? InstallerVersion(string name)
    {
        string rest = name[InstallerPrefix.Length..];
        foreach (string ending in (ReadOnlySpan<string>)[".exe.part", ".exe"])
        {
            if (rest.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
            {
                return Version.TryParse(rest[..^ending.Length], out Version? version) && version is { Build: >= 0, Revision: -1 }
                    ? version
                    : null;
            }
        }

        return null;
    }

    private string UserAgent => $"BAXY/{_installed.ToString(3)}";

    public async ValueTask<InvocationPreflightResult> PreflightAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (Action(arguments) != "install")
        {
            return InvocationPreflightResult.Lowered(OperationRisk.ReadOnly);
        }

        switch (_distribution.Channel)
        {
            case BaxyDistribution.Steam or BaxyDistribution.Itch:
                // Only the store's page opens: nothing is installed by BAXY.
                return InvocationPreflightResult.Lowered(OperationRisk.Reversible);
            case BaxyDistribution.GitHub:
                // No yes is asked for what cannot run: no newer version, or none that can be checked.
                (LatestRelease? latest, string? unread) = await LatestAsync(cancellationToken).ConfigureAwait(false);
                if (NotInstallable(latest, unread) is { } failure)
                {
                    return InvocationPreflightResult.Fails(failure);
                }

                // FIR1: nor for one the owner did not sign.
                (_, OperationOutcome? refused) = latest is null
                    ? (null, null)
                    : await SignedAsync(latest, Facts(), cancellationToken).ConfigureAwait(false);
                // AUT1 (orden del dueño, 13-11-2026: «El usuario debe simplemente decir Baxi actualízate y que se actualice
                // automáticamente»): the order is the yes, and nothing more is asked. What the identity confirms is installing
                // or uninstalling programs («Peligro y confirmación»); this is BAXY replaced by its own newer version, only
                // under the owner's signature (checked just above), with the person's data untouched and the version before
                // kept and put back by itself if the new one does not start (src/Baxy.Installer/SilentUpdate.cs).
                return refused is null
                    ? InvocationPreflightResult.Lowered(OperationRisk.Reversible)
                    : InvocationPreflightResult.Fails(refused);
            default:
                return InvocationPreflightResult.Fails(Development());
        }
    }

    public async ValueTask<OperationOutcome> ExecuteAsync(OperationInvocation invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return Action(invocation.Arguments) switch
        {
            "check" => await CheckAsync(cancellationToken).ConfigureAwait(false),
            "install" => await InstallAsync(cancellationToken).ConfigureAwait(false),
            _ => OperationOutcome.InvalidArguments(Definition, invocation.Arguments),
        };
    }

    private async Task<OperationOutcome> CheckAsync(CancellationToken cancellationToken)
    {
        JsonObject receipt = Facts();
        if (_distribution.Channel is BaxyDistribution.Steam or BaxyDistribution.Itch)
        {
            receipt["updatedBy"] = _distribution.Channel;
            receipt["storeUpdatesItself"] = true;
            receipt["authority"] = "baxy_distribution_store";
            return Success(receipt);
        }

        if (_distribution.Channel != BaxyDistribution.GitHub)
        {
            return Development();
        }

        (LatestRelease? latest, string? unread) = await LatestAsync(cancellationToken).ConfigureAwait(false);
        if (unread is not null)
        {
            return OperationOutcome.RetryableFailure(unread, Json(receipt));
        }

        receipt["checked"] = true;
        receipt["updatedBy"] = BaxyDistribution.GitHub;
        receipt["latest"] = latest?.Version.ToString(3);
        receipt["newer"] = latest is not null && latest.Version > _installed;
        if (latest is not null && latest.Version > _installed)
        {
            (ReleaseInstaller? signed, OperationOutcome? refused) = await SignedAsync(latest, receipt, cancellationToken)
                .ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            receipt["downloadBytes"] = signed?.Bytes;
            receipt["toInstall"] = ToInstall(latest.Version.ToString(3));
        }
        else if (latest is not null)
        {
            receipt["upToDate"] = UpToDate(_installed, latest.Version);
        }

        receipt["releasePage"] = latest?.Page?.AbsoluteUri;
        receipt["authority"] = "github_releases_latest";
        return Success(receipt);
    }

    private async Task<OperationOutcome> InstallAsync(CancellationToken cancellationToken)
    {
        JsonObject receipt = Facts();
        switch (_distribution.Channel)
        {
            case BaxyDistribution.Steam:
                // Steam's library, as src/baxy_mind/data/app_places.v1.json already opens it: Steam shows there the update
                // it has for BAXY and installs it itself.
                return Opened(receipt, "steam://open/games", "steam_library");

            case BaxyDistribution.Itch:
                return _distribution.ItchPage() is { } page
                    ? Opened(receipt, page.AbsoluteUri, "itch_page")
                    : OperationOutcome.Failure("baxy_update_by_itch_app", Json(Store(receipt)));
            case BaxyDistribution.GitHub:
                break;
            default:
                return Development();
        }

        (LatestRelease? latest, string? unread) = await LatestAsync(cancellationToken).ConfigureAwait(false);
        if (NotInstallable(latest, unread) is { } failure)
        {
            return failure;
        }

        receipt["checked"] = true;
        if (latest is not { Installer: not null } || _dataRoot is not { } dataRoot)
        {
            return OperationOutcome.Failure("baxy_update_installer_missing", Json(receipt));
        }

        receipt["latest"] = latest.Version.ToString(3);
        (SignedRelease? release, OperationOutcome? refused) = await SignedReleaseAsync(latest, receipt, cancellationToken)
            .ConfigureAwait(false);
        if (release is null)
        {
            return refused ?? NotSigned(receipt, "invalid");
        }

        ReleaseInstaller installer = release.Installer;
        string folder = UpdateInstallerFile.Folder(dataRoot);

        // The App stops waiting for this answer (UpdatePanel.InstallTimeout) and then says it does not know whether the
        // installer opened: by then the download ended here, as done or as failed, and no installer starts after it.
        using CancellationTokenSource within = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        within.CancelAfter(_budget);

        // AUT2: an agreement this installation did not accept is asked for by voice before anything is downloaded.
        if (await NewAgreementAsync(release, dataRoot, receipt, within.Token).ConfigureAwait(false) is { } ask)
        {
            return ask;
        }

        // AUT2: the installer this BAXY already has, when the release says it is enough; else the release's own.
        // A release published without its files.json (a step of the publishing missed) is applied by its own installer,
        // which carries it: the installed one, given --release, would refuse it and nothing would update.
        (string Path, string Sha256)? installed = latest.FilesListed
            ? await InstalledInstallerAsync(release, within.Token).ConfigureAwait(false)
            : null;

        // UPDFIX: at most twice, and the second time always with the release's own installer (installed is null then).
        while (true)
        {
            receipt["installerDownloaded"] = installed is null;
            string? exe;
            try
            {
                exe = installed is not null
                    ? CopyInstalled(installed.Value.Path, folder, _installed.ToString(3))
                    : await DownloadAsync(
                        installer, UpdateInstallerFile.Target(dataRoot, latest.Version.ToString(3)), within.Token).ConfigureAwait(false);
            }
            catch (IOException full) when (IsDiskFull(full))
            {
                // UPD1 (REV10 m2): not a cut download, and trying again at once fills the disk again.
                return OperationOutcome.Failure("baxy_update_disk_full", Json(receipt));
            }
            catch (Exception failed) when (failed is HttpRequestException or IOException or UnauthorizedAccessException
                or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return OperationOutcome.RetryableFailure("baxy_update_download_failed", Json(receipt));
            }

            if (exe is null)
            {
                // What came is not what the owner signed: it is deleted and never run.
                return OperationOutcome.Failure("baxy_update_hash_mismatch", Json(receipt));
            }

            // UNI1 (REV8 S2): from the check to the start the installer is held open with no sharing for writing or deleting,
            // so no other program can change or replace it in between (CWE-367, time-of-check time-of-use), and its SHA-256
            // is read again through that same handle. Windows still starts it: an image is opened for execute, which the
            // read sharing allows (Microsoft Learn, CreateFileW, dwShareMode; measured in
            // BaxyUpdateHandlerTests.AnExeHeldOpenWithReadSharingStillStarts).
            using FileStream held = new(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            string sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(held, cancellationToken).ConfigureAwait(false));
            if (sha != (installed?.Sha256 ?? installer.Sha256))
            {
                // UPD1 (REV10 m1): what the view says for this code is «I deleted it and did not open it».
                await held.DisposeAsync().ConfigureAwait(false);
                Delete(exe);
                return OperationOutcome.Failure("baxy_update_hash_mismatch", Json(receipt));
            }

            // AUT2: an older installer applies the newer release published where its parts are (--release); the release's own
            // installer carries it.
            string[] update = installed is null ? ["--update", "--dir", _distribution.Root]
                : ["--update", "--dir", _distribution.Root, "--release", release.BaseUrl!];

            // AUT2 (encargo: «que la bajada de los ficheros la haga BAXY abierta […] y que se cierre sólo para el cambio de
            // carpeta»): a release that names its oldest installer has one that downloads apart (--fetch). It runs first,
            // with BAXY open, and the App says and shows how far it is (update-progress.json); BAXY closes only after it.
            if (release.InstallerMin is not null
                && await FetchAsync(Started(exe, folder, [.. update, "--fetch"]), folder, receipt, within.Token).ConfigureAwait(false) is { } notFetched)
            {
                // UPDFIX (UPD1650 §3): the installed installer refused the release itself before changing anything: it does
                // not trust the key this handler just verified release.json with (one built for a test; every installation
                // the day the key changes), or it is older than the release allows. The release's own installer, under the
                // same signed size and SHA-256 as any download, gets its one try; any other failure stands as it is.
                if (installed is null || (string?)receipt["reason"] is not (RefusedUnsigned or RefusedTooOld))
                {
                    return notFetched;
                }

                receipt["installedInstallerRefused"] = receipt["reason"]?.DeepClone();
                receipt.Remove("reason");
                // The App shows the progress file while it is newer than this install (UpdatePanel.Fetching): the refused
                // one would say the old installer's version, with no count, while the release's installer downloads.
                Delete(Path.Combine(folder, UpdateProgressFile));
                installed = null;
                continue;
            }

            if (!_start(Started(exe, folder, update)))
            {
                return OperationOutcome.Failure("baxy_update_installer_not_started", Json(receipt));
            }

            receipt["installerSha256"] = sha;
            receipt["installerStarted"] = true;
            receipt["installerBytes"] = installer.Bytes;
            receipt["updated"] = false;
            receipt["now"] = Updating(latest.Version.ToString(3), installer.Bytes);
            receipt["appExitRequested"] = AskTheAppToExit();
            receipt["delivered"] = true;
            receipt["authority"] = "baxy_update_installer_started";
            return Success(receipt);
        }
    }

    // UPDFIX: the reasons an installer's --release refuses a release before downloading or changing anything
    // (src/Baxy.Installer/SilentUpdate.cs Reason and Program.cs TooOld).
    private const string RefusedUnsigned = "unsigned";
    private const string RefusedTooOld = "installer_too_old";

    // INT36F (orden del dueño, 13-11-2026: «el usuario debe simplemente decir Baxi actualízate y que se actualice
    // automáticamente. Así de simple»). Measured on int36c: to «Baxi, actualízate» the model called check 20 of 20 and,
    // reading «newer», asked «¿quieres que la instale?» 19 of 20, though the description says to call install directly.
    // What the check found says what is true of the next step: which call installs it and that nothing more is asked
    // (the preflight lowers it to Reversible since AUT1); whether the person asked to update or only whether there is one
    // is the model's to read in their words, never this code's.
    private static string ToInstall(string latest) =>
        $"action install updates BAXY to {latest} now and asks the person nothing more: their order to update BAXY is "
        + "the yes. If they asked BAXY to update itself, that call is what they asked for: make it now. If they only asked "
        + "whether there is a newer version, tell them it is there";

    // INT36F: right after this call the model said «Ya te actualicé a la versión 1.5.4» 1 of 20 times, while the installer
    // had only started (src/Baxy.Installer/SilentUpdate.cs: it compares, downloads what changed, swaps the folder, then
    // opens the new BAXY, which says «Me actualicé» by itself from last-update.json). What it is now, said plainly.
    private static string Updating(string latest, long installerBytes) =>
        $"BAXY is updating to {latest}: its installer ({(installerBytes / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture)} MB) "
        + "started and downloads only the files that changed; BAXY closes and opens again by itself in version "
        + $"{latest}. It is not updated yet: tell the person it is updating now, not that it is done";

    // INT36G (VIVO21, 3 of 3: «¿estás al día?» with 1.5.3 installed and 1.5.2 the latest published was answered «estoy
    // desactualizado», though the receipt said installed 1.5.3, latest 1.5.2, newer false). Which of the two is newer and
    // that there is nothing to update, in one sentence, whenever nothing published is newer than what is installed.
    private static string UpToDate(Version installed, Version latest) =>
        (latest < installed
            ? $"BAXY {installed.ToString(3)} is installed, newer than {latest.ToString(3)}, the latest version published"
            : $"BAXY {installed.ToString(3)} is installed and it is the latest version published")
        + ": BAXY is up to date and there is nothing to update";

    // Why GitHub's latest release cannot be installed now, or null when it can. Pure: preflight and the run both use it.
    private OperationOutcome? NotInstallable(LatestRelease? latest, string? unread)
    {
        JsonObject receipt = Facts();
        if (unread is not null)
        {
            return OperationOutcome.RetryableFailure(unread, Json(receipt));
        }

        receipt["checked"] = true;
        receipt["latest"] = latest?.Version.ToString(3);
        if (latest is null || latest.Version <= _installed)
        {
            receipt["newer"] = false;
            if (latest is not null)
            {
                receipt["upToDate"] = UpToDate(_installed, latest.Version);
            }

            return OperationOutcome.Failure("baxy_update_already_latest", Json(receipt));
        }

        return latest.Installer is null || string.IsNullOrWhiteSpace(_dataRoot)
            ? OperationOutcome.Failure("baxy_update_installer_missing", Json(receipt))
            : null;
    }

    /// <summary>
    /// FIR1: the release's installer as the owner signed it, or why it is refused. release.json and release.json.sig are
    /// read whole into memory (a few hundred bytes, never more than <see cref="ReleaseSignature.ManifestLimit"/>); the
    /// signature must be one of the built-in keys over exactly those bytes, and what it signs must be this release's version
    /// (an old release.json, signed for real, under a newer tag is refused) and name its installer by size and SHA-256.
    /// «signature» in the receipt says which: missing, invalid or version.
    /// </summary>
    private async Task<(ReleaseInstaller? Installer, OperationOutcome? Refused)> SignedAsync(
        LatestRelease latest, JsonObject receipt, CancellationToken cancellationToken)
    {
        (SignedRelease? signed, OperationOutcome? refused) = await SignedReleaseAsync(latest, receipt, cancellationToken)
            .ConfigureAwait(false);
        return (signed?.Installer, refused);
    }

    /// <summary>The same, with what else the signed release.json says (AUT2: its address, oldest installer, agreement).</summary>
    private async Task<(SignedRelease? Release, OperationOutcome? Refused)> SignedReleaseAsync(
        LatestRelease latest, JsonObject receipt, CancellationToken cancellationToken)
    {
        if (latest.Manifest is not { } manifestAsset || latest.Signature is not { } signatureAsset || latest.Installer is not { } listed)
        {
            return (null, NotSigned(receipt, "missing"));
        }

        byte[]? manifest;
        byte[]? signature;
        try
        {
            manifest = await SmallAsync(manifestAsset.Download, ReleaseSignature.ManifestLimit, cancellationToken).ConfigureAwait(false);
            signature = await SmallAsync(signatureAsset.Download, ReleaseSignature.SignatureLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failed) when (failed is HttpRequestException or IOException
            or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return (null, OperationOutcome.RetryableFailure("baxy_update_unreachable", Json(receipt)));
        }

        if (manifest is null || signature is null || !ReleaseSignature.Verifies(manifest, signature, _keys))
        {
            return (null, NotSigned(receipt, manifest is null || signature is null ? "missing" : "invalid"));
        }

        if (SignedInstaller(manifest, listed.Download) is not { } signed)
        {
            return (null, NotSigned(receipt, "invalid"));
        }

        return signed.Version == latest.Version && signed.Version > _installed
            ? (signed, null)
            : (null, NotSigned(receipt, "version"));
    }

    private static OperationOutcome NotSigned(JsonObject receipt, string signature)
    {
        receipt["signature"] = signature;
        return OperationOutcome.Failure("baxy_update_not_signed", Json(receipt));
    }

    // What a signed release.json says of its version and its installer (scripts/build_github_release.py writes it); AUT2:
    // and where its parts are, the oldest installer that applies it and its agreement, when it says them.
    private static SignedRelease? SignedInstaller(byte[] manifest, Uri download)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(manifest);
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("version", out JsonElement version) && version.ValueKind == JsonValueKind.String
                && GitHubLatestRelease.ParseVersion(version.GetString()) is { } number
                && root.TryGetProperty("installer", out JsonElement installer) && installer.ValueKind == JsonValueKind.Object
                && installer.TryGetProperty("file", out JsonElement file) && file.ValueKind == JsonValueKind.String
                && file.GetString() == GitHubLatestRelease.InstallerName
                && installer.TryGetProperty("bytes", out JsonElement bytes) && bytes.TryGetInt64(out long size) && size > 0
                && installer.TryGetProperty("sha256", out JsonElement sha) && sha.ValueKind == JsonValueKind.String
                && sha.GetString() is { Length: 64 } hash && IsHash(hash)
                    ? new SignedRelease(number, new ReleaseInstaller(download, size, hash), Text(root, "baseUrl"),
                        GitHubLatestRelease.ParseVersion(Text(root, "installerMin")), Agreement(root))
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsHash(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower);

    private static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out JsonElement named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;

    // AUT2: «agreement»: its fingerprint and, per language, the published text by size and SHA-256; null when not whole.
    private static SignedAgreement? Agreement(JsonElement root)
    {
        if (!root.TryGetProperty("agreement", out JsonElement agreement) || agreement.ValueKind != JsonValueKind.Object
            || Text(agreement, "sha256") is not { } fingerprint || !IsHash(fingerprint))
        {
            return null;
        }

        Dictionary<string, AgreementText> texts = [];
        foreach (string language in SignedAgreement.Languages)
        {
            if (!agreement.TryGetProperty(language, out JsonElement text) || text.ValueKind != JsonValueKind.Object
                || Text(text, "file") is not { Length: > 0 } file || file[0] == '.'
                || !file.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
                || !text.TryGetProperty("bytes", out JsonElement bytes) || !bytes.TryGetInt64(out long size)
                || size is <= 0 or > SignedAgreement.Limit || Text(text, "sha256") is not { } sha || !IsHash(sha))
            {
                return null;
            }

            texts[language] = new AgreementText(file, size, sha);
        }

        return new SignedAgreement(fingerprint, texts);
    }

    /// <summary>
    /// AUT2 (encargo: «cuando una actualización trae un acuerdo cuyo texto cambió, o la instalación no tiene apuntada la
    /// aceptación, BAXY lo dice»; norma «todo por voz»: quien no tiene manos no puede quedar frente a una ventana con un
    /// botón). The agreement the signed release brings, when it is not the one this installation accepted (the
    /// fingerprint the installer keeps, src/Baxy.Installer/AcceptedAgreement.cs) or none is recorded: nothing is installed,
    /// its two texts are downloaded and checked against the signed hashes into the updates folder, and the receipt says
    /// where, for the App to hold this call until the person's own «sí, lo acepto» (NativeTurnLoop.AgreementHeld), read it
    /// to them or open it. Null when there is nothing to accept (or the release names no agreement: its installer asks).
    /// </summary>
    private async Task<OperationOutcome?> NewAgreementAsync(
        SignedRelease release, string dataRoot, JsonObject receipt, CancellationToken cancellationToken)
    {
        if (release.Agreement is not { } agreement || release.BaseUrl is null
            || AcceptedAgreement(_distribution.Root) == agreement.Sha256)
        {
            return null;
        }

        string kept = Path.Combine(UpdateInstallerFile.Folder(dataRoot), "acuerdo-" + release.Version.ToString(3));
        JsonObject said = new()
        {
            ["fingerprint"] = agreement.Sha256,
            ["recorded"] = AcceptedAgreement(_distribution.Root) is not null,
        };
        try
        {
            Directory.CreateDirectory(kept);
            foreach ((string language, AgreementText text) in agreement.Texts)
            {
                byte[]? bytes = await SmallAsync(new Uri(new Uri(release.BaseUrl), text.File), SignedAgreement.Limit, cancellationToken)
                    .ConfigureAwait(false);
                if (bytes is null || bytes.LongLength != text.Bytes || Convert.ToHexStringLower(SHA256.HashData(bytes)) != text.Sha256)
                {
                    return NotSigned(receipt, "agreement");
                }

                string path = Path.Combine(kept, text.File);
                await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
                said[language] = path;
            }
        }
        catch (Exception failed) when (failed is HttpRequestException or IOException or UnauthorizedAccessException or UriFormatException
            or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return OperationOutcome.RetryableFailure("baxy_update_unreachable", Json(receipt));
        }

        receipt["agreement"] = said;
        receipt["authority"] = AgreementNew;
        return OperationOutcome.Failure("baxy_update_agreement_new", Json(receipt));
    }

    /// <summary>AUT2: the code of an update that waits for the person to accept a new agreement (nothing was installed).</summary>
    internal const string AgreementNew = "baxy_update_agreement_new";

    /// <summary>The fingerprint the installation in <paramref name="root"/> accepted, as the installer keeps it; null when none.</summary>
    internal static string? AcceptedAgreement(string root)
    {
        try
        {
            string text = File.ReadAllText(Path.Combine(root, "licenses", AcceptedAgreementFile)).Trim();
            return IsHash(text) ? text : null;
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>src/Baxy.Installer/AcceptedAgreement.cs, FileName.</summary>
    internal const string AcceptedAgreementFile = "BAXY-acuerdo-aceptado.sha256";

    /// <summary>The fingerprint of an agreement as the installer computes it (AcceptedAgreement.Of): both texts, LF line
    /// endings, joined by a NUL, SHA-256 of their UTF-8.</summary>
    internal static string AgreementFingerprint(string spanish, string english) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            spanish.Replace("\r\n", "\n", StringComparison.Ordinal) + "\0" + english.Replace("\r\n", "\n", StringComparison.Ordinal))));

    /// <summary>
    /// AUT2 (orden del dueño: «No debe volver a descargar nada que ya exista»): the installer this BAXY already has (the
    /// copy that uninstalls, in its folder), with its SHA-256, when it applies <paramref name="release"/> itself: at least
    /// the oldest installer the release names, and carrying the agreement the release brings (the license texts it left
    /// installed are that agreement), since it leaves its own texts installed. Null when the release's installer is needed.
    /// Whether it trusts the key release.json is signed with is not read here: its --fetch says so («unsigned»), and then
    /// InstallAsync goes on with the release's own installer (UPDFIX).
    /// </summary>
    private async Task<(string Path, string Sha256)?> InstalledInstallerAsync(SignedRelease release, CancellationToken cancellationToken)
    {
        string path = Path.Combine(_distribution.Root, GitHubLatestRelease.InstallerName);
        string licenses = Path.Combine(_distribution.Root, "licenses");
        try
        {
            if (release.InstallerMin is not { } oldest || release.Agreement is not { } agreement || release.BaseUrl is null
                || !File.Exists(path)
                || GitHubLatestRelease.ParseVersion(FileVersionInfo.GetVersionInfo(path).ProductVersion) is not { } version
                || version < oldest
                || AgreementFingerprint(
                    await File.ReadAllTextAsync(Path.Combine(licenses, "BAXY-licencia-es.txt"), cancellationToken).ConfigureAwait(false),
                    await File.ReadAllTextAsync(Path.Combine(licenses, "BAXY-license-en.txt"), cancellationToken).ConfigureAwait(false))
                    != agreement.Sha256)
            {
                return null;
            }

            return (path, await HashAsync(path, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The installed installer, copied beside the profile's data as a downloaded one would be: it is not run from the
    // folder it replaces, and the outcome it writes beside itself is where the App reads it (LastUpdate).
    private static string CopyInstalled(string installed, string folder, string version)
    {
        Directory.CreateDirectory(folder);
        string copy = Path.Combine(folder, $"{InstallerPrefix}{version}.exe");
        File.Copy(installed, copy, overwrite: true);
        return copy;
    }

    private static ProcessStartInfo Started(string exe, string folder, IEnumerable<string> arguments)
    {
        ProcessStartInfo start = new(exe)
        {
            UseShellExecute = false,
            // Not inside the folder being replaced: Windows does not move a folder that is a process's working one.
            WorkingDirectory = folder,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    /// <summary>
    /// AUT2: the installer's --fetch, waited for with BAXY open: it downloads what this machine needs into the folder
    /// beside the installation and writes how far it is (update-progress.json, src/Baxy.Installer/FetchProgress.cs), which
    /// the App says and shows while this waits. Null when everything came; else why not, with what came, and nothing
    /// installed: what was downloaded stays for the next try. Past this call's limit the download is stopped (its process,
    /// by its handle) and the next «actualízate» goes on from there.
    /// </summary>
    private async Task<OperationOutcome?> FetchAsync(ProcessStartInfo start, string folder, JsonObject receipt, CancellationToken cancellationToken)
    {
        string progress = Path.Combine(folder, UpdateProgressFile);
        Delete(progress);
        int? exit;
        try
        {
            exit = await _run(start, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            exit = null;
            receipt["reason"] = "slow";
        }

        JsonObject? told = ReadProgress(progress);
        receipt["fetched"] = new JsonObject
        {
            ["downloaded"] = told?["downloaded"]?.DeepClone(),
            ["done"] = told?["done"]?.DeepClone(),
            ["needed"] = told?["total"]?.DeepClone(),
        };
        if (exit == 0 && (string?)told?["phase"] == "fetched")
        {
            return null;
        }

        receipt["reason"] ??= (string?)told?["reason"] ?? "other";
        // Each code written whole: the view's table of failures is checked against them (e2e/logic.spec.ts).
        return (string?)receipt["reason"] switch
        {
            "network" or "slow" => OperationOutcome.RetryableFailure("baxy_update_download_failed", Json(receipt)),
            "disk" => OperationOutcome.Failure("baxy_update_disk_full", Json(receipt)),
            _ => OperationOutcome.Failure("baxy_update_fetch_failed", Json(receipt)),
        };
    }

    /// <summary>src/Baxy.Installer/FetchProgress.cs, FileName: beside the installer, in the profile's updates folder.</summary>
    internal const string UpdateProgressFile = UpdateInstallerFile.Progress;

    internal static JsonObject? ReadProgress(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch (Exception unread) when (unread is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // Runs the installer and waits for its end; its exit code, or null when Windows did not start it. Cancelled, it is
    // ended by its own handle with what it started (never another process by name).
    private static async Task<int?> Run(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        Process? started;
        try
        {
            started = Process.Start(start);
        }
        catch (Exception refused) when (refused is System.ComponentModel.Win32Exception or InvalidOperationException
            or FileNotFoundException)
        {
            return null;
        }

        if (started is null)
        {
            return null;
        }

        using (started)
        {
            try
            {
                await started.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return started.ExitCode;
            }
            catch (OperationCanceledException)
            {
                started.Kill(entireProcessTree: true);
                throw;
            }
        }
    }

    // A small file of the release, whole; null when it is longer than its limit.
    private async Task<byte[]?> SmallAsync(Uri address, int limit, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, address);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream kept = new();
        byte[] buffer = new byte[4096];
        for (int read; (read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0;)
        {
            if (kept.Length + read > limit)
            {
                return null;
            }

            kept.Write(buffer, 0, read);
        }

        return kept.ToArray();
    }

    // The installer goes to <data>\updates as a «.part», never more bytes of it than the owner signed (REV_APP COR-2), and
    // is kept only when what came has the signed size and SHA-256. Null when it does not. UPD1 (REV10 m1, m2): nothing that
    // is not that installer stays there, whole or partial, whatever stopped the download.
    private async Task<string?> DownloadAsync(ReleaseInstaller installer, string target, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target))
        {
            if (await HashAsync(target, cancellationToken).ConfigureAwait(false) == installer.Sha256)
            {
                return target;
            }

            Delete(target);
        }

        string partial = UpdateInstallerFile.Partial(target);
        try
        {
            return await DownloadToAsync(installer, partial, target, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Delete(partial);
            throw;
        }
    }

    private async Task<string?> DownloadToAsync(ReleaseInstaller installer, string partial, string target, CancellationToken cancellationToken)
    {
        bool fits = true;
        using (HttpRequestMessage request = new(HttpMethod.Get, installer.Download))
        {
            request.Headers.UserAgent.ParseAdd(UserAgent);
            using HttpResponseMessage response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using FileStream file = new(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            byte[] buffer = new byte[1 << 16];
            long written = 0;
            while (fits)
            {
                int read;
                using (CancellationTokenSource stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    stalled.CancelAfter(_stall);
                    read = await body.ReadAsync(buffer, stalled.Token).ConfigureAwait(false);
                }

                if (read == 0)
                {
                    break;
                }

                written += read;
                fits = written <= installer.Bytes;
                if (fits)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        FileInfo downloaded = new(partial);
        if (!fits || downloaded.Length != installer.Bytes
            || await HashAsync(partial, cancellationToken).ConfigureAwait(false) != installer.Sha256)
        {
            File.Delete(partial);
            return null;
        }

        File.Move(partial, target, overwrite: true);
        return target;
    }

    /// <summary>
    /// Windows' ERROR_DISK_FULL (0x70) and ERROR_HANDLE_DISK_FULL (0x27), which .NET gives as an IOException with that
    /// HResult (Microsoft Learn, System Error Codes 0-499; the installer reads it the same way, DownloadFailures.IsDiskFull).
    /// </summary>
    private static bool IsDiskFull(IOException failure) => (failure.HResult & 0xFFFF) is 0x70 or 0x27;

    // A file of this handler's in <data>\updates. One Windows keeps (a scanner reading it) stays, and the next try deletes
    // it (a mismatching installer) or writes over it (a .part).
    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception kept) when (kept is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
    }

    private async Task<(LatestRelease? Latest, string? Unread)> LatestAsync(CancellationToken cancellationToken)
    {
        if (_distribution.Repository is not { } repository)
        {
            return (null, "baxy_update_source_unknown");
        }

        try
        {
            LatestRelease? latest = await GitHubLatestRelease.ReadAsync(_http, repository, UserAgent, cancellationToken)
                .ConfigureAwait(false);
            return latest is null ? (null, "baxy_update_unreachable") : (latest, null);
        }
        catch (Exception unreachable) when (unreachable is HttpRequestException or JsonException
            or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return (null, "baxy_update_unreachable");
        }
    }

    private OperationOutcome Opened(JsonObject receipt, string address, string opened)
    {
        Store(receipt);
        if (!_start(new ProcessStartInfo(address) { UseShellExecute = true }))
        {
            return OperationOutcome.Failure("baxy_update_store_not_opened", Json(receipt));
        }

        receipt["opened"] = opened;
        receipt["delivered"] = true;
        receipt["authority"] = "baxy_update_store_opened";
        return Success(receipt);
    }

    private JsonObject Store(JsonObject receipt)
    {
        receipt["updatedBy"] = _distribution.Channel;
        receipt["storeUpdatesItself"] = true;
        return receipt;
    }

    private OperationOutcome Development() =>
        OperationOutcome.Failure("baxy_update_development_build", Json(Facts()));

    // MEN1-E (AMD2 §9, 2026-11-09: a development build failed before looking and the model said «No hay una versión más
    // reciente»): «checked» says whether this call read the latest version published. It starts false and only the
    // paths that read it turn it true, so a failure before reading (a development copy, GitHub unreachable, an unknown
    // source) and a store that updates BAXY itself never pass for «read, and there is none» (latest and newer beside a
    // true). The mind says it in the result's line of any tool (mind.NOT_CHECKED).
    private JsonObject Facts() => new()
    {
        ["version"] = 1,
        ["channel"] = _distribution.Channel,
        ["installed"] = _installed.ToString(3),
        ["checked"] = false,
    };

    // As baxy.exit asks: the App that listens closes after this call answers.
    private bool AskTheAppToExit()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(_exitEvent, out EventWaitHandle? exit))
            {
                return false;
            }

            using (exit)
            {
                return exit.Set();
            }
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Start(ProcessStartInfo start)
    {
        try
        {
            using Process? started = Process.Start(start);
            return started is not null || start.UseShellExecute;
        }
        catch (Exception refused) when (refused is System.ComponentModel.Win32Exception or InvalidOperationException
            or FileNotFoundException)
        {
            return false;
        }
    }

    private static string? Action(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("action", out JsonElement action)
        && action.ValueKind == JsonValueKind.String
            ? action.GetString()
            : null;

    internal static Version OwnVersion() =>
        GitHubLatestRelease.ParseVersion(Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
        ?? new Version(0, 0, 0);

    private static JsonElement Json(JsonObject receipt)
    {
        using JsonDocument document = JsonDocument.Parse(receipt.ToJsonString());
        return document.RootElement.Clone();
    }

    private static OperationOutcome Success(JsonObject receipt) => OperationOutcome.Success(Json(receipt));
}

/// <summary>What a signed release.json says (FIR1; AUT2: where its parts are, its oldest installer and its agreement).</summary>
internal sealed record SignedRelease(
    Version Version, ReleaseInstaller Installer, string? BaseUrl, Version? InstallerMin, SignedAgreement? Agreement);

/// <summary>AUT2: the agreement a release brings: its fingerprint and its published texts, per language.</summary>
internal sealed record SignedAgreement(string Sha256, IReadOnlyDictionary<string, AgreementText> Texts)
{
    internal static readonly string[] Languages = ["es", "en"];

    /// <summary>The most bytes of one text (each is some 15 kB).</summary>
    internal const int Limit = 1 << 20;
}

/// <summary>AUT2: one published text of the agreement, by size and SHA-256.</summary>
internal sealed record AgreementText(string File, long Bytes, string Sha256);
