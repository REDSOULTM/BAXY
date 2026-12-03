using System.Text;
using System.Text.Json;

namespace Baxy.Providers.Windows.External;

/// <summary>
/// Auditoría semántica 2026-09-20 (REOPEN1993 grupo S, D11): «Desinstala Worms
/// Rumble en Steam» (H0039, H0612, H0620) es una desinstalación real: el
/// título se resuelve a su AppID instalado, Steam recibe la dirección de
/// desinstalar del dato (encargo imp-steam: ya no se teclea <c>app_uninstall</c>
/// en su consola), su propio diálogo se confirma con el clic de la misión y el
/// manifiesto local deja de decir «instalado». Nada se compra ni se descarga;
/// lo que no está instalado se dice.
/// </summary>
internal sealed partial class SteamLocalAdapter
{
    private const int UninstallObservationIntervals = 90;

    // Al máximo, flujos: the title looked up in the local manifests before the person is asked; a game that is not
    // installed there under that name fails here, before any yes.
    public ValueTask<ExternalCapabilityReceipt?> PreflightAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (operation != "game.uninstall.named")
            return ValueTask.FromResult<ExternalCapabilityReceipt?>(null);
        try
        {
            return ValueTask.FromResult(UninstallTarget(operation, arguments, out _, out _));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            return ValueTask.FromResult<ExternalCapabilityReceipt?>(null);
        }
    }

    private async ValueTask<ExternalCapabilityReceipt> UninstallNamedAsync(
        string operation,
        JsonElement arguments,
        ExternalEffectBoundary effectBoundary,
        CancellationToken cancellationToken)
    {
        if (UninstallTarget(operation, arguments, out string appId, out SteamLocalGame before) is { } refused)
            return refused;

        if ((await ActAsync(operation, "uninstall", appId, effectBoundary, cancellationToken).ConfigureAwait(false)).Failed
            is { } failed)
        {
            return failed;
        }

        for (int observation = 0; observation <= UninstallObservationIntervals; observation++)
        {
            SteamLocalGame? after = _snapshot().SingleOrDefault(candidate => candidate.AppId == appId);
            // FT/proveedores goal (review of receipts): while Steam still deletes the files its manifest says so
            // (StateUninstalling, 2048, without FullyInstalled): not removed yet, it is watched on.
            bool uninstalling = after is not null && (after.StateFlags & 2048UL) != 0;
            if (after is null || (!after.Installed && !uninstalling))
            {
                JsonElement result = ExternalJson.Create(writer =>
                {
                    writer.WriteStartObject(); writer.WriteNumber("version", 1);
                    writer.WriteString("appId", appId); writer.WriteString("name", before.Name);
                    writer.WriteBoolean("removed", true);
                    writer.WriteString("state", after is null ? "manifest_removed" : "manifest_not_installed");
                    writer.WriteString("authority", "steam_local_appmanifest_absence_postread"); writer.WriteEndObject();
                });
                return ExternalJson.Success(operation, result, effectObserved: true);
            }

            if (observation < UninstallObservationIntervals)
                await _delay(ObservationInterval, cancellationToken).ConfigureAwait(false);
        }

        return effectBoundary.Failure(operation, "steam_uninstall_not_verified", effectObserved: true);
    }

    // The installed game the title names, or the refusal before any effect. Ronda final: what is read is the manifests
    // by the exact (folded) title: none bearing it is no manifest of that name (another name may be installed), and
    // only a manifest found and not installed is «not installed».
    private ExternalCapabilityReceipt? UninstallTarget(
        string operation,
        JsonElement arguments,
        out string appId,
        out SteamLocalGame before)
    {
        appId = string.Empty;
        before = null!;
        string title = ExternalJson.RequiredString(arguments, "title");
        string store = arguments.TryGetProperty("store", out JsonElement named)
            && named.ValueKind == JsonValueKind.String ? named.GetString() ?? "steam" : "steam";
        if (store == "epic")
            return ExternalJson.FailureBeforeEffect(operation, "epic_uninstall_not_supported");
        // Ronda final: what is read is the manifests by the exact (folded) title: none bearing it is no manifest of that
        // name (another name may be installed), and only a manifest found and not installed is «not installed».
        IReadOnlyList<SteamLocalGame> catalog = _snapshot();
        string? resolved = Bearing(catalog, FoldTitle(title)) is [string one] ? one : null;
        SteamLocalGame? game = resolved is null ? null : catalog.SingleOrDefault(candidate => candidate.AppId == resolved);
        // Renew al máximo (auditoría de flujos): with the closest titles of the games installed.
        if (resolved is null || game is null)
            return NotResolved(operation, "no_steam_manifest_with_that_name", title,
                ClosestTitles(title, catalog.Where(static game => game.Installed).Select(static game => game.Name)));
        if (!game.Installed)
            return ExternalJson.FailureBeforeEffect(operation, "steam_game_not_installed");
        appId = resolved;
        before = game;
        return null;
    }

    // Epic: el lanzador acepta un enlace de instalación con el espacio de nombres,
    // el id de catálogo y el nombre de app del título; la descarga se ve nacer
    // como un manifiesto incompleto en su carpeta de manifiestos.
    private async ValueTask<ExternalCapabilityReceipt> EpicInstallNamedAsync(
        string operation,
        string title,
        ExternalEffectBoundary effectBoundary,
        CancellationToken cancellationToken)
    {
        string folded = FoldTitle(title);
        string catalogCache = Path.Combine(EpicLauncherDataRoot, "Catalog", "catcache.bin");
        string manifests = Path.Combine(EpicLauncherDataRoot, "Manifests");
        if (!File.Exists(catalogCache))
            return ExternalJson.FailureBeforeEffect(operation, "epic_launcher_data_not_found");
        string? catalogItemId = null;
        string? ns = null;
        string? appName = null;
        string? displayTitle = null;
        try
        {
            byte[] decoded = Convert.FromBase64String(File.ReadAllText(catalogCache, Encoding.ASCII).Trim());
            using JsonDocument document = JsonDocument.Parse(decoded);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in document.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !item.TryGetProperty("title", out JsonElement itemTitle)
                        || itemTitle.ValueKind != JsonValueKind.String
                        || FoldTitle(itemTitle.GetString() ?? string.Empty) != folded)
                    {
                        continue;
                    }

                    displayTitle = itemTitle.GetString();
                    catalogItemId = item.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
                    ns = item.TryGetProperty("namespace", out JsonElement space) && space.ValueKind == JsonValueKind.String ? space.GetString() : null;
                    if (item.TryGetProperty("releaseInfo", out JsonElement releases) && releases.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement release in releases.EnumerateArray())
                        {
                            if (release.ValueKind == JsonValueKind.Object
                                && release.TryGetProperty("appId", out JsonElement releaseApp)
                                && releaseApp.ValueKind == JsonValueKind.String)
                            {
                                appName = releaseApp.GetString();
                                break;
                            }
                        }
                    }

                    break;
                }
            }
        }
        catch (Exception exception) when (exception is FormatException or JsonException or IOException)
        {
            return ExternalJson.FailureBeforeEffect(operation, "epic_launcher_data_not_found");
        }

        if (catalogItemId is null)
            return ExternalJson.FailureBeforeEffect(operation, "epic_entitlement_not_verified");
        if (IsEpicInstalled(manifests, catalogItemId))
        {
            JsonElement installed = ExternalJson.Create(writer =>
            {
                writer.WriteStartObject(); writer.WriteNumber("version", 1);
                writer.WriteString("appId", catalogItemId); writer.WriteString("name", displayTitle ?? title);
                writer.WriteString("store", "epic"); writer.WriteString("state", "already_installed");
                writer.WriteString("authority", "epic_launcher_local_manifest"); writer.WriteEndObject();
            });
            return ExternalJson.Switched(operation, installed, effectObserved: false);
        }

        if (ns is null || appName is null)
            return ExternalJson.FailureBeforeEffect(operation, "epic_install_link_not_resolved");
        string link = "com.epicgames.launcher://apps/" + Uri.EscapeDataString(ns + ":" + catalogItemId + ":" + appName) + "?action=install&silent=true";
        // Ronda final: a manifest already there (a download the person paused) cannot show this request's transition.
        bool hadManifest = Directory.Exists(manifests) && EpicManifestExists(manifests, catalogItemId);
        effectBoundary.Cross(cancellationToken);
        SteamDispatchResult dispatch = await _automation.DispatchAsync(link, cancellationToken).ConfigureAwait(false);
        if (!dispatch.Accepted)
            return effectBoundary.Failure(operation, "epic_install_dispatch_rejected", dispatch.EffectObserved);
        for (int observation = 0; !hadManifest && observation <= InstallObservationIntervals; observation++)
        {
            if (Directory.Exists(manifests) && EpicManifestExists(manifests, catalogItemId))
            {
                JsonElement result = ExternalJson.Create(writer =>
                {
                    writer.WriteStartObject(); writer.WriteNumber("version", 1);
                    writer.WriteString("appId", catalogItemId); writer.WriteString("name", displayTitle ?? title);
                    writer.WriteString("store", "epic"); writer.WriteString("state", "downloading");
                    writer.WriteString("authority", "epic_launcher_manifest_transition"); writer.WriteEndObject();
                });
                return ExternalJson.Success(operation, result, effectObserved: true);
            }

            if (observation < InstallObservationIntervals)
                await _delay(ObservationInterval, cancellationToken).ConfigureAwait(false);
        }

        return effectBoundary.Failure(operation, "epic_install_not_verified", effectObserved: true);
    }

    private static bool IsEpicInstalled(string manifests, string catalogItemId) =>
        Directory.Exists(manifests) && Directory.EnumerateFiles(manifests, "*.item").Any(file =>
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
                JsonElement root = document.RootElement;
                return root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("CatalogItemId", out JsonElement id)
                    && id.ValueKind == JsonValueKind.String
                    && string.Equals(id.GetString(), catalogItemId, StringComparison.OrdinalIgnoreCase)
                    && !(root.TryGetProperty("bIsIncompleteInstall", out JsonElement incomplete)
                        && incomplete.ValueKind == JsonValueKind.True);
            }
            catch (Exception exception) when (exception is JsonException or IOException)
            {
                return false;
            }
        });

    private static bool EpicManifestExists(string manifests, string catalogItemId) =>
        Directory.EnumerateFiles(manifests, "*.item").Any(file =>
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
                JsonElement root = document.RootElement;
                return root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("CatalogItemId", out JsonElement id)
                    && id.ValueKind == JsonValueKind.String
                    && string.Equals(id.GetString(), catalogItemId, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception exception) when (exception is JsonException or IOException)
            {
                return false;
            }
        });
}
