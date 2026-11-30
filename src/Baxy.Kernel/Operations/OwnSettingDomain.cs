using Baxy.Kernel.Policy;

namespace Baxy.Kernel.Operations;

/// <summary>
/// AVIS5 (fila 13 (a), VIVOPC3): the values each of BAXY's own settings takes (<c>baxy.settings.set</c>), one source for the
/// engine's handler (which refuses a value the setting does not take) and for <see cref="ForeseenRefusal"/> (so the App
/// knows that refusal before it opens a notice for the call). It is the declared domain of each setting, a table of what
/// the setting accepts; it reads no words and decides nothing for the model.
/// </summary>
public static class OwnSettingDomain
{
    /// <summary>The operation that carries the setting.</summary>
    public const string Operation = "baxy.settings.set";

    /// <summary>The proposals' silence setting (30m, 1h or tomorrow; «on» ends it).</summary>
    public const string Proposals = "proposals";

    /// <summary>The tool profile setting (a ready-made profile).</summary>
    public const string ToolProfile = "tool_profile";

    /// <summary>The language setting (spanish or english).</summary>
    public const string Language = "language";

    private static readonly string[] SwitchValues = ["on", "off"];

    private static readonly string[] SilenceValues = ["30m", "1h", "tomorrow", "on"];

    private static readonly string[] LanguageValues = ["english", "spanish"];

    /// <summary>
    /// The values a setting takes, or null for a setting BAXY does not have (or none given): the settings are the ones the
    /// catalog's schema declares for the operation; the proposals, the tool profile and the language take their own values
    /// and every other one is a switch, «on» or «off».
    /// </summary>
    public static string[]? ValuesOf(string? setting) =>
        setting is null || !Declared.Value.Contains(setting) ? null
        : setting == Proposals ? SilenceValues
        : setting == ToolProfile ? ToolProfileStore.Presets
        : setting == Language ? LanguageValues
        : SwitchValues;

    private static readonly Lazy<HashSet<string>> Declared = new(static () =>
        ProductCatalog.TryGet(Operation, out ProductOperationDescriptor? descriptor) && descriptor is not null
            ? (descriptor.ArgumentsSchema.Properties.FirstOrDefault(static p => p.Name == "setting")?.AllowedValues ?? [])
                .ToHashSet(StringComparer.Ordinal)
            : []);
}
