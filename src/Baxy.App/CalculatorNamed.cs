using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Infrastructure;

namespace Baxy.App;

/// <summary>
/// Encargo 61 (banco de uso R18, 6 of 6): «usa la calculadora para pasar…» went to the currency search, whose result has
/// the figure, and the model said it and never opened the Calculator. When the person's words of the turn hold a name of
/// the application calculator.expression.evaluate presses its keypad in (OperationApplications; its names are the names
/// data's, ApplicationAliases, compared as whole words), a currency result says that fact (namedInWords) and the call
/// with the expression. Only the fact: what their words want of it («no uses la calculadora», «déjala cerrada») is the
/// model's to read (SAYV2; encargo 61b's lists of negations and joints, which said «the person asked» of a name no
/// negation came before, went out with SaidVerbs' rewrites of the model's call).
/// </summary>
internal sealed class CalculatorNamed
{
    private const string Evaluate = "calculator.expression.evaluate";

    // What calculator.expression.evaluate takes: at most 12 digits before the point and 6 after (the catalog's description).
    private const decimal CalculatorLimit = 1_000_000_000_000m;
    private const int CalculatorDecimals = 6;

    // The person's words of the turn as SaidFolders reads them (Spoken: folded, « a b c »).
    private string _spoken = string.Empty;

    /// <summary>The person's words open a turn.</summary>
    internal void Heard(string words) => _spoken = SaidFolders.Spoken(words ?? string.Empty);

    /// <summary>The person's words answer the call that waits for their «sí»: the turn's words still hold, with these.</summary>
    internal void Answered(string words)
    {
        string spoken = SaidFolders.Spoken(words ?? string.Empty);
        _spoken = _spoken.Length == 0 ? spoken : _spoken + "\n" + spoken;
    }

    /// <summary>A heartbeat or a new session: no words of the person's hold.</summary>
    internal void Clear() => _spoken = string.Empty;

    /// <summary>A currency result, with the Calculator's name in their words: the fact and the call it computes in.</summary>
    internal string WithCalculatorNamed(string operation, string observation)
    {
        if (operation != "web.search" || !ModelAids.On(ModelAids.CalculatorNext)
            || OperationApplications.Of(Evaluate) is not { } application || !Named(application))
            return observation;
        try
        {
            if (JsonNode.Parse(observation) is not JsonObject facts || facts["observed"] is not JsonObject observed
                || observed["next"] is not null || Text(observed["source"]) != "currency"
                || observed["results"] is not JsonArray { Count: 1 } results || results[0] is not JsonObject row
                || row["amount"] is not JsonValue given || row["rate"] is not JsonValue read
                || !given.TryGetValue(out decimal amount) || !read.TryGetValue(out decimal rate))
                return observation;
            decimal shown = decimal.Round(rate, CalculatorDecimals);
            if (shown <= 0 || amount <= 0 || amount >= CalculatorLimit
                || decimal.Round(amount, CalculatorDecimals) != amount || shown >= CalculatorLimit)
                return observation;
            string expression = string.Create(CultureInfo.InvariantCulture, $"{amount:0.######}*{shown:0.######}");
            observed["namedInWords"] = new JsonArray(application);
            observed["next"] = $"in the {application}: call "
                + WireNames.Call(Evaluate, new() { ["expression"] = expression });
            return facts.ToJsonString(SaidFolders.AsWritten);
        }
        catch (JsonException)
        {
            return observation;
        }
    }

    // Whether their words hold the application's name (any of its forms in the names data, or its own name folded) as a
    // whole word.
    private bool Named(string application)
    {
        IReadOnlyList<string> forms = ApplicationAliases.FormsOf(application) is { Count: > 0 } known
            ? known
            : [SaidFolders.Spoken(application).Trim()];
        return forms.Any(form => _spoken.Contains(" " + form + " ", StringComparison.Ordinal));
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
}
