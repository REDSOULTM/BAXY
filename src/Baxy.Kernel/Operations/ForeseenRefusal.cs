using System.Text.Json;

namespace Baxy.Kernel.Operations;

/// <summary>
/// AVIS3 (fila 13, VIVOPC1): what the form of a call alone says the engine refuses every time, so the App knows it before the
/// engine answers. One source: the engine's <c>system.settings.set</c> handler asks it too. BAXY's confirmation bypass is
/// switched on only by <c>baxy.settings.set</c> with the person's «sí»; through <c>system.settings.set</c> only 0 (back to
/// Normal) is a call, any other value is refused (<c>confirmation_bypass_interface_only</c>, or the value is invalid).
/// It compares form and answers nothing in words: the model's notice for such a call is simply not opened.
/// AVIS5 (fila 13 (a), AVIS4 §4): and the same for <c>baxy.settings.set</c> whose arguments the schema of the catalog does not
/// take, or whose value is not one the setting takes (<see cref="OwnSettingDomain"/>): the handler answers
/// <c>invalid_arguments</c> whatever the state, so a notice for it («Estoy activando…») would be written for a change that
/// never was.
/// </summary>
public static class ForeseenRefusal
{
    /// <summary>The operation that carries the setting.</summary>
    public const string SettingsOperation = "system.settings.set";

    /// <summary>BAXY's confirmation mode, as <c>system.settings.set</c> names it.</summary>
    public const string ConfirmationBypass = "confirmation_bypass";

    /// <summary>
    /// Whether the arguments name the confirmation bypass setting; <paramref name="value"/> is its integer value, or -1 when
    /// none came or it is not an integer.
    /// </summary>
    public static bool IsBypassSetting(JsonElement arguments, out int value)
    {
        value = -1;
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("setting", out JsonElement named)
            || named.ValueKind != JsonValueKind.String
            || named.GetString() != ConfirmationBypass)
        {
            return false;
        }

        if (arguments.TryGetProperty("value", out JsonElement asked) && asked.ValueKind == JsonValueKind.Number
            && asked.TryGetInt32(out int number))
        {
            value = number;
        }

        return true;
    }

    /// <summary>
    /// The call is <c>system.settings.set</c> on the confirmation bypass with anything but 0: the engine refuses it whatever
    /// the state, so nothing it does can match what a notice about it would say.
    /// </summary>
    public static bool AlwaysRefused(string operation, JsonElement arguments) =>
        operation == SettingsOperation
            ? IsBypassSetting(arguments, out int value) && value != 0
            : operation == OwnSettingDomain.Operation && OwnSettingNotTaken(arguments);

    /// <summary>
    /// The arguments of a <c>baxy.settings.set</c> call that the engine refuses as invalid whatever the state: the catalog's
    /// schema does not take them (a name, a type or a value it does not declare), or the value is not one the setting takes.
    /// Only the form is compared: the setting and the value are read as the handler reads them (a string, or none).
    /// </summary>
    public static bool OwnSettingNotTaken(JsonElement arguments)
    {
        if (!ProductCatalog.TryGet(OwnSettingDomain.Operation, out ProductOperationDescriptor? descriptor)
            || descriptor is null)
        {
            return false;
        }

        if (!OperationArgumentValidator.IsValid(arguments, descriptor.ArgumentsSchema))
        {
            return true;
        }

        string? setting = Text(arguments, "setting");
        string? value = Text(arguments, "value");
        return OwnSettingDomain.ValuesOf(setting) is not { } taken || value is null || !taken.Contains(value);
    }

    private static string? Text(JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out JsonElement named) && named.ValueKind == JsonValueKind.String
            ? named.GetString()
            : null;
}
