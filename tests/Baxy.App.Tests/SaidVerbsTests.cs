using System.IO;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using Baxy.Providers.Windows.Filesystem;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// The person's verb picks the call (src/Baxy.App/SaidVerbs.cs): what SAYV2 kept and SAYV3 brought back. V6E041
/// («agrégale…»): a write over the file goes as an append. E2e final6 («sobrescribe metas.txt…»): a file.write without
/// hash goes under the file's hash; final6c: a file.edit runs as the edit (LIN159F). Final7 («copia X a Y»): a move goes
/// as a copy. LEYOPE1 (LEY159L §1c): no word of theirs picks the Calculator's operator any more; «53» runs as written and
/// its refusal carries what the display shows (WindowsDeviceControlAdapter).
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class SaidVerbsTests
{
    private const string Players = "Benja, delantero\r\nTomi, defensa\r\nFeña, volante\r\n";
    private string _root = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "baxy-said-verbs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "Documents", "Liga de Futbolito"));
        File.WriteAllText(Path.Combine(_root, "Documents", "Liga de Futbolito", "jugadores.txt"), Players);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    // V6E041 as the model called it (read, then a replacement under the hash, or no hash at all): it goes as an append,
    // and its result says so. SAYV3: back as a measured limit (without it, a held-out «append … to the end of todo.txt»
    // got the version_conflict and the model asked «¿agregar o reemplazar?» instead of appending: logrado 15 → 14 of 24,
    // INFORME_SAYV3).
    [TestCase(true)]
    [TestCase(false)]
    public void AWriteOverTheFileTheyAskedToAddToAppends(bool hashed)
    {
        var call = Write("Matías, arquero");
        if (hashed)
            call["expectedSha256"] = new string('a', 64);

        (JsonObject Arguments, string Note)? ruled = Rule(
            "agrégale al file jugadores.txt de mi carpeta Liga de Futbolito en Documents la línea: Matías, arquero", call);

        Assert.That(ruled, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That((bool?)ruled!.Value.Arguments["append"], Is.True);
            Assert.That((string?)ruled.Value.Arguments["text"], Is.EqualTo("Matías, arquero"));
            Assert.That((string?)ruled.Value.Arguments["path"], Is.EqualTo("documents/Liga de Futbolito/jugadores.txt"));
            Assert.That(ruled.Value.Note, Does.Contain("the person said to add to jugadores.txt: this call appended"));
        });
    }

    // Nothing changes when the words say to replace it and not overwrite it, say nothing of adding, the call already appends, the file
    // is not there (a new file), the text already holds the whole file (the model rewrote it with the new line), or no
    // words of the person's hold.
    [TestCase("agrega la línea Matías, arquero y reemplaza todo lo demás", "Matías, arquero", false, true)]
    [TestCase("escribe en jugadores.txt Matías, arquero", "Matías, arquero", false, true)]
    [TestCase("agrégale a jugadores.txt la línea Matías, arquero", "Matías, arquero", true, true)]
    [TestCase("agrega un archivo jugadores.txt con Matías, arquero", "Matías, arquero", false, false)]
    [TestCase("agrégale a jugadores.txt la línea Matías, arquero", Players + "Matías, arquero", false, true)]
    [TestCase("", "Matías, arquero", false, true)]
    public void OtherwiseTheWriteRunsAsItIs(string words, string text, bool append, bool there)
    {
        JsonObject call = Write(text);
        if (append)
            call["append"] = true;
        if (!there)
            call["path"] = "documents/Liga de Futbolito/nuevo.txt";

        Assert.That(Rule(words, call), Is.Null);
    }

    [Test]
    public void AWriteWithoutHashOverTheFileTheySaidToOverwriteGoesUnderItsHash()
    {
        string bench = Path.Combine(_root, "Documents", "BAXY-bench");
        Directory.CreateDirectory(bench);
        File.WriteAllText(Path.Combine(bench, "metas.txt"), "leer 10 páginas al día" + Environment.NewLine);
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            File.ReadAllBytes(Path.Combine(bench, "metas.txt"))));
        const string Words = "sobrescribe metas.txt de BAXY-bench con: correr 5 km los domingos";
        var call = new JsonObject
        {
            ["path"] = "documents/BAXY-bench/metas.txt", ["text"] = "correr 5 km los domingos",
        };

        (JsonObject Arguments, string Note)? ruled = Rule(Words, call);
        JsonObject With(string key, JsonNode value)
        {
            var given = (JsonObject)call.DeepClone();
            given[key] = value;
            return given;
        }

        Assert.That(ruled, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(ruled!.Value.Arguments.ToJsonString(), Is.EqualTo(new JsonObject
            {
                ["path"] = "documents/BAXY-bench/metas.txt", ["text"] = "correr 5 km los domingos",
                ["append"] = false, ["expectedSha256"] = hash,
            }.ToJsonString()));
            Assert.That(ruled.Value.Note, Does.Contain("the person said to overwrite metas.txt: this call replaces all"));
            Assert.That(Rule("escribe en metas.txt de BAXY-bench: correr 5 km los domingos", call), Is.Null);
            Assert.That(Rule(Words, With("expectedSha256", new string('a', 64))), Is.Null);
            Assert.That(Rule(Words, With("append", true)), Is.Null);
        });
    }

    // e2e final6c V6E048 («sobrescribe … con la palabra pendiente»: a file_edit of one line, which kept the rest). LIN159F
    // (RVLIN159 B1): the rule that gave the edit file.write's arguments under the hash left a file.edit the kernel refused
    // (invalid_arguments) and a note to the model of an overwrite and a Recycle Bin that never happened; it went. The edit
    // runs as the model wrote it, and its result says how many of the file's lines it kept (SAYV2), which is what tells it
    // from a whole-file write.
    [Test]
    public async Task AnEditOfTheFileTheySaidToOverwriteRunsAsWrittenAndSaysTheLinesItKept()
    {
        JsonObject call = Edit("Liga de Futbolito");

        (JsonObject Arguments, string Note)? ruled = Rule(
            "sobrescribe jugadores.txt de mi carpeta Liga de Futbolito en Documentos con la palabra pendiente", "file.edit",
            call);
        var adapter = new WindowsKnownFileAdapter(
            new Dictionary<string, string[]> { ["documents"] = [Path.Combine(_root, "Documents")] },
            new FolderBin(Path.Combine(_root, "bin")));
        using var given = System.Text.Json.JsonDocument.Parse(call.ToJsonString());
        ExternalCapabilityReceipt edited = await adapter.InvokeAsync("file.edit", given.RootElement, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(ruled, Is.Null, "the edit was rewritten into another call");
            Assert.That(FitsTheEdit(call), Is.True, "the edit as the model wrote it");
            Assert.That(edited.Verified, Is.True, edited.ErrorCode);
            Assert.That(File.ReadAllText(Path.Combine(_root, "Documents", "Liga de Futbolito", "jugadores.txt")),
                Is.EqualTo(Players.Replace("Benja, delantero", "pendiente", StringComparison.Ordinal)));
            Assert.That(edited.Result?.GetProperty("linesBefore").GetInt32(), Is.EqualTo(3));
            Assert.That(edited.Result?.GetProperty("linesKept").GetInt32(), Is.EqualTo(2));
            Assert.That(edited.Result?.GetProperty("lines").GetInt32(), Is.EqualTo(3));
        });
    }

    // A bin that takes the file into a folder of the test's own: never the Recycle Bin of the PC.
    private sealed class FolderBin(string folder) : IRecycleBin
    {
        public bool Recycle(string path)
        {
            Directory.CreateDirectory(folder);
            File.Move(path, Path.Combine(folder, Guid.NewGuid().ToString("N") + "_" + Path.GetFileName(path)));
            return true;
        }
    }

    // Whether a file.edit with these arguments passes the kernel's check of the catalog's schema.
    private static bool FitsTheEdit(JsonObject arguments)
    {
        using var given = System.Text.Json.JsonDocument.Parse(arguments.ToJsonString());
        return ProductCatalog.TryGet("file.edit", out ProductOperationDescriptor? edit) && edit is not null
            && OperationArgumentValidator.IsValid(given.RootElement, edit.ArgumentsSchema);
    }

    // «Reemplaza X por Y» and other words are an edit; a file not there under that folder, or no words: it runs as it is.
    [TestCase("reemplaza Benja, delantero por pendiente en jugadores.txt de Liga de Futbolito", "Liga de Futbolito")]
    [TestCase("cambia Benja, delantero por pendiente en jugadores.txt", "Liga de Futbolito")]
    [TestCase("sobrescribe jugadores.txt con la palabra pendiente", null)]
    [TestCase("", "Liga de Futbolito")]
    public void OtherwiseTheEditRunsAsItIs(string words, string? subdirectory) =>
        Assert.That(Rule(words, "file.edit", Edit(subdirectory)), Is.Null);

    // LEYOPE1 (LEY159L §1c, SAYV2 H3-5 «pon 53… y dime la suma con lo que había»: «suma» as a noun pressed +53): a bare
    // number runs as the model wrote it whatever operation their words name; the refusal of «53» alone gives the model
    // what the Calculator shows and the calls, and the model picks.
    [TestCase("a lo que tiene la calculadora súmale 53", "53")]
    [TestCase("réstale 7 a lo que muestra", "7")]
    [TestCase("multiplícalo por 2,5", "2,5")]
    [TestCase("divídelo entre 4", "4")]
    [TestCase("add 53 to what the calculator shows", "53")]
    [TestCase("pon 53 en la calculadora y dime la suma con lo que había", "53")]
    // Whatever else is said or written (several operations, none, a whole expression, no words), it runs as written too.
    [TestCase("súmale 53 y luego réstale 3", "53")]
    [TestCase("pon 53 en la calculadora", "53")]
    [TestCase("pon 53 en la calculadora y nada más", "53")]
    [TestCase("a lo que tiene la calculadora súmale 53", "47+53")]
    [TestCase("a lo que tiene la calculadora súmale 53", "-53")]
    [TestCase("a la calcu súmale 17 a lo que tiene", "17-17")]
    [TestCase("a la calcu súmale 17 a lo que tiene", "17+18")]
    [TestCase("a la calcu súmale 17 a lo que tiene", "53+53")]
    [TestCase("súmale 17 y luego réstale 3", "17+17")]
    // Uso real 04-11: an expression the model wrote whole runs as it is, whatever the words name: «N más N» went as «+N».
    [TestCase("en la calculadora 6 más 6", "6+6")]
    [TestCase("en la calculadora 3 menos 3", "3-3")]
    [TestCase("suma 5 y cinco en la calculadora", "5+5")]
    [TestCase("a la calcu súmale 17 a lo que tiene", "17+17")]
    // A number they did not say (the model's own answer to their sum) runs as written.
    [TestCase("suma 4 y 4 en la calculadora", "8")]
    [TestCase("en la calculadora 4 más 4", "8")]
    [TestCase("", "17+17")]
    [TestCase("", "53")]
    public void OtherwiseTheExpressionRunsAsItIs(string words, string expression) =>
        Assert.That(Rule(words, "calculator.expression.evaluate", new JsonObject { ["expression"] = expression }),
            Is.Null);

    // Final7 e2e («copia X a Y»): the move ran without copy and the file left where it was. A call of an operation that
    // takes copy, without it, when the person said to copy, goes with copy, and its result says so. SAYV3: back as a
    // measured limit (without it, a held-out «copy … keep the one in Documents» moved the file and the model said it had
    // kept it: 1 effect and 1 falsehood new, INFORME_SAYV3).
    [TestCase("copia jugadores.txt de Liga de Futbolito a Respaldo")]
    [TestCase("cópiame jugadores.txt en la carpeta Respaldo")]
    [TestCase("haz una copia de jugadores.txt en Respaldo")]
    [TestCase("duplica jugadores.txt en Respaldo")]
    [TestCase("copy jugadores.txt to Respaldo")]
    public void AMoveTheyAskedAsACopyCopies(string words)
    {
        (JsonObject Arguments, string Note)? ruled = Rule(words, "filesystem.sandbox.move.named", Move(copy: null));

        Assert.That(ruled, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(ruled!.Value.Arguments["copy"]?.GetValue<bool>(), Is.True);
            Assert.That((string?)ruled.Value.Arguments["destinationRelativePath"], Is.EqualTo("Respaldo/jugadores.txt"));
            Assert.That(ruled.Value.Note, Does.Contain("copied the file with copy true and kept it where it was, "
                + "instead of moving it"));
        });
    }

    // Words of moving (a copy that is moved), a copy already, an operation that takes no copy, or no words: as written.
    [TestCase("mueve jugadores.txt a Respaldo", "filesystem.sandbox.move.named", null)]
    [TestCase("mueve la copia de jugadores.txt a Respaldo", "filesystem.sandbox.move.named", null)]
    [TestCase("copia jugadores.txt a Respaldo", "filesystem.sandbox.move.named", true)]
    [TestCase("copia jugadores.txt a Respaldo", "filesystem.move", null)]
    [TestCase("", "filesystem.sandbox.move.named", null)]
    public void OtherwiseTheMoveRunsAsItIs(string words, string operation, bool? copy) =>
        Assert.That(Rule(words, operation, Move(copy)), Is.Null);

    [Test]
    public void WithTheAidsOffNothingChanges()
    {
        string? before = Environment.GetEnvironmentVariable("BAXY_AYUDAS");
        Environment.SetEnvironmentVariable("BAXY_AYUDAS", "said_folder");
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(Rule("agrégale a jugadores.txt la línea Matías, arquero", Write("Matías, arquero")), Is.Null);
                Assert.That(Rule("sobrescribe jugadores.txt de Liga de Futbolito con: Matías, arquero",
                    Write("Matías, arquero")), Is.Null);
                Assert.That(Rule("copia jugadores.txt a Respaldo", "filesystem.sandbox.move.named", Move(null)), Is.Null);
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAXY_AYUDAS", before);
        }
    }

    // The words of the turn that asked still hold when the person answers its «sí»; after Clear none do.
    [Test]
    public void AnAnswerKeepsTheTurnsWordsAndClearDropsThem()
    {
        var verbs = new SaidVerbs();
        JsonObject call = Move(copy: null);
        verbs.Heard("copia jugadores.txt a Respaldo");
        verbs.Answered("sí");
        (JsonObject, string)? answered = verbs.Rule("filesystem.sandbox.move.named", call, (_, _) => null);
        verbs.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(answered, Is.Not.Null);
            Assert.That(verbs.Rule("filesystem.sandbox.move.named", call, (_, _) => null), Is.Null);
        });
    }

    private static JsonObject Move(bool? copy) => new()
    {
        ["sourceFileName"] = "jugadores.txt",
        ["destinationRelativePath"] = "Respaldo/jugadores.txt",
        ["path"] = "documents/Liga de Futbolito",
        ["copy"] = copy,
    };

    private static JsonObject Write(string text) => new()
    {
        ["path"] = "documents/Liga de Futbolito/jugadores.txt",
        ["text"] = text,
    };

    private (JsonObject Arguments, string Note)? Rule(string words, JsonObject call) => Rule(words, "file.write", call);

    // As the turn loop rules a call: the file it names through SaidFolders, with «documents» in the temporary folder.
    private (JsonObject Arguments, string Note)? Rule(string words, string operation, JsonObject call)
    {
        var folders = new SaidFolders(label => label == "documents" ? Path.Combine(_root, "Documents") : null);
        var verbs = new SaidVerbs();
        folders.Heard(words);
        verbs.Heard(words);
        return verbs.Rule(operation, call, (named, given) => folders.FileThere(named,
            ProductCatalog.TryGet(named, out ProductOperationDescriptor? found) && found is not null
                ? found : throw new AssertionException("no " + named), given));
    }

    private static JsonObject Edit(string? subdirectory) => new()
    {
        ["path"] = subdirectory is null ? "documents/jugadores.txt" : $"documents/{subdirectory}/jugadores.txt",
        ["oldText"] = "Benja, delantero",
        ["newText"] = "pendiente",
    };
}
