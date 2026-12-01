using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Infrastructure;

namespace Baxy.App;

/// <summary>
/// The person's verbs pick what a call does (c3-final6b e2e: the 4B model does not follow a receipt that tells it the
/// other call; refused, it asks the person with ask_user). These rewrites of the model's call by the person's verbs are
/// inherited debt of law (APLAZADOS: SAYV3C): SAYV2 took out what its measure could (the Calculator's «the person asked»,
/// the lists of negations and joints) and kept the rest (the 4B of serie did less of what was asked without it:
/// INFORME_SAYV2); SAYV3 (its measure on pre-v7d) brought the append and the copy back: without them the model asked «add
/// or replace?» of a clear «append», and moved a file the person said to copy and keep and said it kept it
/// (INFORME_SAYV3). LIN159F (RVLIN159 B1) took out the rule over file.edit (e2e final6c V6E048, «sobrescribe … con la
/// palabra pendiente»): Rule gives back arguments only, so the edit stayed a file.edit with file.write's arguments, the
/// kernel refused it (invalid_arguments) and the model read of an overwrite and a Recycle Bin that never happened. By its
/// own account, what INFORME_SAYV2 counted as done in V6E048 came from that refusal (the 4B then wrote with file.write and
/// Replace put the hash on it), while RVSAYV3 read that the benches' oracle did not refuse it; taking out this branch
/// alone was never measured (the measure it needs is the tanda in INFORME_LIN159F). The edit runs as the model wrote it, and its result says how many of the
/// file's lines it kept (SAYV2: linesBefore, linesKept, lines). In a turn the person opened, before anything runs:
/// <list type="bullet">
/// <item>Holdout v6 V6E041 («agrégale al file jugadores.txt … la línea: Matías, arquero», 8 of 8 runs file.write without
/// append): a file.write without append over a file of theirs that is there, when their words say to add to it and
/// nothing of replacing it, goes as an append, which keeps all the file had; a text that already holds what the file has
/// (the model rewrote it whole) goes as written. Aid «overwrite_guard».</item>
/// <item>e2e final6 («sobrescribe metas.txt de BAXY-bench con: correr 5 km los domingos»: file_write without hash over the
/// file, refused as a version conflict, and the model asked the person itself): a file.write without hash and without
/// append over a file of theirs that is there, when their words say to overwrite it, goes under the file's own hash,
/// which in normal mode asks the person's «sí» first when it would lose the file's text
/// (LocalFilesystemProvider.ReplacementAsksFirst). Aid «overwrite_guard».</item>
/// <item>Final7 e2e («copia X a Y»: the move ran without copy and the file left where it was): a call of an operation that
/// takes copy (the catalog's moves), without it, when their words say to copy and nothing of moving, goes with copy,
/// which keeps the file where it was. Aid «overwrite_guard».</item>
/// </list>
/// The verbs are data (Assets/said-verbs.v1.json, embedded); the words are read as SaidFolders reads them (Spoken), and the
/// result of the call says what it did instead of what was written. LEYOPE1 (LEY159L §1c) took out the operator their words
/// put before a bare number for the Calculator (holdout v5 V5E021, «súmale 53» → «+53»; it also pressed +53 for «dime la
/// suma con lo que había», SAYV2 H3-5): «53» runs as written, and its refusal (no_operator, before anything is pressed)
/// reads what the open Calculator shows and names the four operators alike, the one the person asked for
/// (WindowsDeviceControlAdapter.LoneNumberNext).
/// </summary>
internal sealed class SaidVerbs
{
    /// <summary>The fact in the result of a call the person's verb changed: the key it goes under.</summary>
    internal const string NoteKey = "saidVerb";

    // Text past this is no file an append is weighed for: it goes as written.
    private const long MaximumComparedBytes = 1_048_576;

    private static readonly Lazy<(string[] Append, string[] KeepWhole, string[] Overwrite, string[] Copy, string[] Move)> Verbs =
        new(() =>
        {
            using Stream stream = typeof(SaidVerbs).Assembly.GetManifestResourceStream("Baxy.App.SaidVerbs.json")
                ?? throw new InvalidOperationException("The said verbs are not embedded.");
            JsonObject data = JsonNode.Parse(stream) as JsonObject
                ?? throw new InvalidDataException("The said verbs are not an object.");
            static string[] Words(JsonNode? node) =>
                [.. (node as JsonArray ?? throw new InvalidDataException("A list of said verbs is missing."))
                    .Select(word => SaidFolders.Spoken((string)word!))];
            return (Words(data["append"]), Words(data["keepWhole"]), Words(data["overwrite"]), Words(data["copy"]),
                Words(data["move"]));
        });

    private string _spoken = string.Empty;

    /// <summary>The person's words open a turn.</summary>
    internal void Heard(string words)
    {
        _spoken = SaidFolders.Spoken(words ?? string.Empty);
    }

    /// <summary>The person's words answer the call that waits for their «sí»: the turn's words still hold, with these.</summary>
    internal void Answered(string words)
    {
        string spoken = SaidFolders.Spoken(words ?? string.Empty);
        _spoken = _spoken.Length == 0 ? spoken : _spoken + "\n" + spoken;
    }

    /// <summary>A heartbeat or a new session: no words of the person's hold.</summary>
    internal void Clear() => _spoken = string.Empty;

    /// <summary>
    /// The call as the person's verb picks it, and what its result says; null: it runs as it is.
    /// <paramref name="fileThere"/> gives the one file of the person's a file call (its operation and arguments) names
    /// when it is there (SaidFolders).
    /// </summary>
    internal (JsonObject Arguments, string Note)? Rule(string operation, JsonObject arguments,
        Func<string, JsonObject, string?> fileThere)
    {
        if (_spoken.Trim().Length == 0)
            return null;
        return operation switch
        {
            "file.write" => Append(arguments, () => fileThere(operation, arguments)) ?? Replace(arguments, fileThere),
            _ => Copy(operation, arguments),
        };
    }

    private (JsonObject, string)? Append(JsonObject arguments, Func<string?> fileThere)
    {
        if (!ModelAids.On(ModelAids.OverwriteGuard)
            || (arguments["append"] is JsonValue append && append.TryGetValue(out bool on) && on)
            || Text(arguments["text"]) is not { } text
            || !Says(Verbs.Value.Append) || Says(Verbs.Value.KeepWhole)
            || fileThere() is not { } file || Holds(text, file))
            return null;
        var appended = (JsonObject)arguments.DeepClone();
        appended["append"] = true;
        string name = Path.GetFileName(file);
        return (appended, $"the person said to add to {name}: this call appended the text as a new line at its end and "
            + $"kept all {name} had, instead of replacing it, as it was written");
    }

    private (JsonObject, string)? Copy(string operation, JsonObject arguments)
    {
        if (!ModelAids.On(ModelAids.OverwriteGuard)
            || (arguments["copy"] is JsonValue copy && copy.TryGetValue(out bool on) && on)
            || !ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) || descriptor is null
            || !descriptor.ArgumentsSchema.Properties.Any(static property => property.Name == "copy")
            || !Says(Verbs.Value.Copy) || Says(Verbs.Value.Move))
            return null;
        var copied = (JsonObject)arguments.DeepClone();
        copied["copy"] = true;
        return (copied, "the person said to copy: this call copied the file with copy true and kept it where it was, "
            + "instead of moving it, as it was written");
    }

    private (JsonObject, string)? Replace(JsonObject arguments, Func<string, JsonObject, string?> fileThere)
    {
        if (!ModelAids.On(ModelAids.OverwriteGuard) || !Says(Verbs.Value.Overwrite)
            || Text(arguments["expectedSha256"]) is not null
            || (arguments["append"] is JsonValue append && append.TryGetValue(out bool on) && on)
            || Text(arguments["text"]) is null)
            return null;
        var written = (JsonObject)arguments.DeepClone();
        written["append"] = false;
        return UnderHash(written, fileThere, name => $"replaces all {name} had under its current hash, its previous "
            + "version to the Recycle Bin, instead of a write without hash");
    }

    // The file.write over the one file of the person's it names, under that file's current hash.
    private static (JsonObject, string)? UnderHash(JsonObject written, Func<string, JsonObject, string?> fileThere,
        Func<string, string> instead)
    {
        if (fileThere("file.write", written) is not { } file || Sha256(file) is not { } hash)
            return null;
        written["expectedSha256"] = hash;
        string name = Path.GetFileName(file);
        return (written, $"the person said to overwrite {name}: this call "
            + instead(name) + ", as it was written");
    }

    private static string? Sha256(string file)
    {
        try
        {
            using FileStream stream = File.OpenRead(file);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool Says(string[] words) => words.Any(word => _spoken.Contains(word, StringComparison.Ordinal));

    // Whether the text already holds all the file has (the model rewrote it whole with the new line): appending it would
    // write the file's text twice. A file that cannot be read whole as text is weighed as holding nothing.
    private static bool Holds(string text, string file)
    {
        try
        {
            if (new FileInfo(file).Length > MaximumComparedBytes)
                return true;
            string before = Lines(File.ReadAllText(file));
            return before.Length == 0 || Lines(text).Contains(before, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
}
