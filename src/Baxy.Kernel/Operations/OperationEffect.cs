using System.Text.Json;
using Baxy.Contracts;

namespace Baxy.Kernel.Operations;

/// <summary>
/// One effect a descriptor declares (al máximo 5.1; <see cref="OperationEffects"/>): what its provider does, read from
/// the provider, as a typed fact of the catalog. Without conditions the operation always has it; with them, only a call
/// whose arguments meet one of them (app.open raises a window only with foreground, newDocument or a place).
/// </summary>
public sealed class OperationEffect
{
    private readonly EffectCondition[] _when;

    private OperationEffect(string kind, EffectCondition[] when)
    {
        if (!OperationEffects.IsKnown(kind))
        {
            throw new ArgumentException("The operation effect is not canonical.", nameof(kind));
        }

        Kind = kind;
        _when = when;
    }

    public string Kind { get; }

    internal IReadOnlyList<EffectCondition> When => _when;

    public static OperationEffect Always(string kind) => new(kind, []);

    public static OperationEffect With(string kind, params EffectCondition[] when)
    {
        ArgumentNullException.ThrowIfNull(when);
        if (when.Length == 0)
        {
            throw new ArgumentException("A conditional effect needs a condition.", nameof(when));
        }

        return new(kind, when);
    }

    public bool Applies(JsonElement arguments) =>
        _when.Length == 0 || _when.Any(condition => condition.Holds(arguments));
}

/// <summary>
/// REPE1 (VIVO9 R6: the same «create a reminder» fifteen times in one turn, fifteen reminders): that the same call made
/// again in the same turn, with the same arguments, is one more step of what was asked (a key, a scroll, the next track,
/// a new document), as a typed fact of the catalog. Without conditions every call of the operation is; with them, only a
/// call whose arguments meet one of them (media.control with next or previous). For an operation with an effect that does
/// not declare it, the same call again in the turn is taken as a duplicate, never as what was asked: a product decision
/// on the operation (RVR1 A9), not the shape of its effect — a second identical note.create does add a second note, and
/// «two equal notes» asked on purpose get one, said so (the cost measured in INFORME_REPE1).
/// </summary>
public sealed class OperationRepeat
{
    private readonly EffectCondition[] _when;

    private OperationRepeat(EffectCondition[] when) => _when = when;

    public IReadOnlyList<EffectCondition> When => _when;

    public static OperationRepeat Always() => new([]);

    public static OperationRepeat With(params EffectCondition[] when)
    {
        ArgumentNullException.ThrowIfNull(when);
        if (when.Length == 0)
        {
            throw new ArgumentException("A conditional repeat needs a condition.", nameof(when));
        }

        return new(when);
    }

    public bool Adds(JsonElement arguments) =>
        _when.Length == 0 || _when.Any(condition => condition.Holds(arguments));
}

/// <summary>One condition on one argument of the call, as the provider reads it.</summary>
public sealed class EffectCondition
{
    private readonly Func<JsonElement?, bool> _holds;

    private EffectCondition(string argument, string kind, string? expected, Func<JsonElement?, bool> holds)
    {
        Argument = argument;
        Kind = kind;
        Expected = expected;
        _holds = holds;
    }

    public string Argument { get; }

    /// <summary>Which test it is, as the mind reads it (catalog.configure «addsOnRepeat»): «isTrue», «named»,
    /// «unnamed» or «is» (with <see cref="Expected"/>).</summary>
    public string Kind { get; }

    /// <summary>The string an «is» condition compares with; null for the others.</summary>
    public string? Expected { get; }

    /// <summary>The argument is the boolean true.</summary>
    public static EffectCondition IsTrue(string argument) =>
        new(argument, "isTrue", null, static value => value?.ValueKind == JsonValueKind.True);

    /// <summary>The argument is a string with something in it.</summary>
    public static EffectCondition Named(string argument) =>
        new(argument, "named", null, static value => Text(value) is not null);

    /// <summary>The argument is absent, null or a blank string.</summary>
    public static EffectCondition Unnamed(string argument) =>
        new(argument, "unnamed", null, static value => Text(value) is null);

    /// <summary>The argument is that string, in any case.</summary>
    public static EffectCondition Is(string argument, string expected) =>
        new(argument, "is", expected,
            value => string.Equals(Text(value), expected, StringComparison.OrdinalIgnoreCase));

    internal bool Holds(JsonElement arguments) =>
        _holds(arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(Argument, out JsonElement value)
            ? value
            : null);

    private static string? Text(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text && !string.IsNullOrWhiteSpace(text.GetString())
            ? text.GetString()
            : null;
}
