using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// The folder the person named is the place of the turn's file calls (src/Baxy.App/SaidFolders.cs): a call that leaves
/// it out is routed into it when it only reads, refused before any effect with the call that names it otherwise, and
/// runs as written, saying it acted outside it, only when the model writes the same call again. Holdout v4 «archivos»
/// passed 3/10 in every configuration with these shapes: a full path said and a write that kept only the file's name
/// (E006, E017, E019), a folder named only by its name and a write, an append, a delete or an overwrite in the home
/// folder (E024, E027, E030), and a question about it answered from BAXY's working folder or the home folder (E020).
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class SaidFoldersTests
{
    private string _root = string.Empty;
    private string _home = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "baxy-said-" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_root, "perfil");
        foreach (string folder in (string[])["Desktop", "Documents", "Downloads", "banco-local", "obra", "baxy",
                     Path.Combine("Documents", "obra"), Path.Combine("Desktop", "banco-local"), "Mi Obra Nueva"])
            Directory.CreateDirectory(Path.Combine(_home, folder));
        File.WriteAllText(Path.Combine(_home, "banco-local", "apuntes.txt"), "uno\n");
        File.WriteAllText(Path.Combine(_home, "banco-local", "viejo.txt"), "algo\n");
        var hidden = new DirectoryInfo(Path.Combine(_home, "secreta"));
        hidden.Create();
        hidden.Attributes |= FileAttributes.Hidden;
    }

    [TearDown]
    public void TearDown()
    {
        var hidden = new DirectoryInfo(Path.Combine(_home, "secreta"));
        if (hidden.Exists)
            hidden.Attributes &= ~FileAttributes.Hidden;
        Directory.Delete(_root, recursive: true);
    }

    // Encargo 115 (U43, H5): office.document.create writes only in Documents\\BAXY.
    [Test]
    public void AWordDocumentForAFolderSaidIsRefusedWithTheCallThatMakesItThere()
    {
        SaidFolders said = Heard("necesito un Word que diga revisar el inventario y que quede en banco-local con el nombre pendientes");
        var call = new JsonObject
        {
            ["format"] = "docx",
            ["title"] = "Inventario",
            ["paragraphs"] = new JsonArray(JsonValue.Create("revisar el inventario")),
        };

        SaidFolders.Ruling? first = said.Rule("office.document.create", Descriptor("office.document.create"), call);
        SaidFolders.Ruling? again = said.Rule("office.document.create", Descriptor("office.document.create"), call);

        Assert.Multiple(() =>
        {
            string next = (string?)first?.Refusal?["next"] ?? string.Empty;
            Assert.That((string?)first?.Refusal?["error"], Is.EqualTo(SaidFolders.LeftOut));
            Assert.That(next, Does.StartWith("file_write {"));
            Assert.That(next, Does.Contain("<the name the person gave it>.docx"));
            // banco-local is in the home folder and on the Desktop: the model says which.
            Assert.That(next, Does.Contain("<one of those folders>"));
            Assert.That(first!.Refusal!["saidFolders"]!.AsArray(), Has.Count.EqualTo(2));
            Assert.That(next, Does.Contain("Inventario\\nrevisar el inventario"));
            // The model may know better: the same call runs as written.
            Assert.That(again?.Refusal, Is.Null);
        });
    }

    [Test]
    public void AWordDocumentForTheOneFolderSaidNamesItsWholePath()
    {
        Directory.CreateDirectory(Path.Combine(_home, "archivo-unico"));
        SaidFolders said = Heard("guarda un Word que diga hola en archivo-unico como saludo");
        var call = new JsonObject { ["format"] = "docx", ["title"] = "hola" };

        string next = (string?)said.Rule("office.document.create", Descriptor("office.document.create"), call)?.Refusal?["next"] ?? string.Empty;

        Assert.That(next, Does.Contain("archivo-unico\\\\<the name the person gave it>.docx"));
    }

    // OFI3 (revisión de ofi2, bloqueante): which file type the person wanted is not read from their words. A file type
    // named in them, as the type asked for, as a source («notas.txt») or as another file's, never holds the Office
    // document the model chose by its typed format: that choice is the model's, and the call runs as it was written.
    [TestCase("hazme un txt que diga hola", "docx")]
    [TestCase("pasa lo de notas.txt a un documento", "docx")]
    [TestCase("haz una hoja con los datos del csv", "xlsx")]
    [TestCase("convierte este .log en un documento", "docx")]
    public void AFileTypeInThePersonsWordsNeverHoldsAnOfficeDocument(string words, string format)
    {
        SaidFolders said = Heard(words);
        var call = new JsonObject
        {
            ["format"] = format,
            ["title"] = "Nota",
            ["paragraphs"] = new JsonArray(JsonValue.Create("hola")),
        };

        Assert.That(said.Rule("office.document.create", Descriptor("office.document.create"), call)?.Refusal, Is.Null);
    }

    [TestCase("crea un Word que diga hola", "docx")]
    [TestCase("crea una planilla en banco-local", "xlsx")]
    [TestCase("crea un Word en Documentos que diga hola", "docx")]
    public void ADocumentWithNoOtherFolderSaidRunsAsWritten(string words, string format)
    {
        SaidFolders said = Heard(words);
        var call = new JsonObject { ["format"] = format, ["title"] = "Acta" };

        Assert.That(said.Rule("office.document.create", Descriptor("office.document.create"), call)?.Refusal, Is.Null);
    }

    // E006 / E017 shape: a full path said, and a write that kept only the file's name in the home folder.
    [Test]
    public void AWriteThatLeavesOutAFullPathSaidIsRefusedWithTheCallThatNamesIt()
    {
        SaidFolders said = Heard($@"guarda en {_home}\banco-local un archivo recados.txt que diga: comprar pan");
        var call = new JsonObject { ["path"] = "home/recados.txt", ["text"] = "comprar pan" };

        SaidFolders.Ruling? first = said.Rule("file.write", Descriptor("file.write"), call);
        SaidFolders.Ruling? again = said.Rule("file.write", Descriptor("file.write"), call);

        Assert.Multiple(() =>
        {
            Assert.That(first?.Refusal, Is.Not.Null);
            string next = (string?)first!.Refusal!["next"] ?? string.Empty;
            // noche P1.1 (c): a folder a call can reach is not said as BAXY's limit («outside it» was told so).
            Assert.That(next, Does.StartWith("nothing ran, and no limit of BAXY's stopped it: the person named "));
            Assert.That(next, Does.Not.Contain("outside"));
            Assert.That((bool?)first.Refusal["reachable"], Is.True);
            Assert.That(next, Does.Contain("call file_write again with path \"home/banco-local/recados.txt\""));
            Assert.That(next, Does.Contain(Path.Combine(_home, "recados.txt")));
            Assert.That(first.Refusal["saidFolders"]!.AsArray().Select(static node => (string?)node),
                Is.EqualTo(new[] { Path.Combine(_home, "banco-local") }));
            // The same call written again runs as written, and its result says it acted outside the folder named.
            Assert.That(again?.Refusal, Is.Null);
            Assert.That(again?.Arguments.ToJsonString(), Is.EqualTo(call.ToJsonString()));
            Assert.That(again?.Note, Does.Contain("outside it, as it was written"));
        });
    }

    [TestCase("banco-local/recados.txt")]
    [TestCase(@"banco-local\recados.txt")]
    [TestCase("home/banco-local/recados.txt")]
    [TestCase("{home}\\banco-local\\recados.txt")]
    public void AWriteInsideTheFolderSaidRunsAsItIs(string path)
    {
        SaidFolders said = Heard($@"guarda en {_home}\banco-local un archivo recados.txt que diga: comprar pan");
        var call = new JsonObject { ["path"] = path.Replace("{home}", _home), ["text"] = "pan" };

        Assert.That(said.Rule("file.write", Descriptor("file.write"), call), Is.Null);
    }

    // E024 / E030 shape: a folder named only by its name; the append (or the overwrite) went to the home folder.
    [Test]
    public void AnAppendThatLeavesOutAFolderNamedByItsNameIsRefused()
    {
        SaidFolders said = Heard("pon al final de apuntes.txt, en la carpeta banco-local, la frase revisar la estufa");
        var call = new JsonObject { ["path"] = "home/apuntes.txt", ["text"] = "revisar la estufa", ["append"] = true };

        SaidFolders.Ruling? ruling = said.Rule("file.write", Descriptor("file.write"), call);

        // banco-local is also on the Desktop, without apuntes.txt: the one that holds it is the place.
        string next = (string?)ruling?.Refusal?["next"] ?? string.Empty;
        Assert.Multiple(() =>
        {
            Assert.That(next, Does.Contain("call file_write again with path \"home/banco-local/apuntes.txt\" (it acts in "
                + Path.Combine(_home, "banco-local", "apuntes.txt") + ");"));
            Assert.That(next, Does.Not.Contain("\"desktop/"));
            Assert.That(next, Does.Contain("If " + Path.Combine(_home, "banco-local")
                + " (apuntes.txt is there) is the place of this call"));
            Assert.That(said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "home/banco-local/apuntes.txt", ["text"] = "revisar la estufa" }), Is.Null);
        });
    }

    // Holdout v6 (V6F010): a file named with its words otherwise separated («lista invitados.txt» for
    // lista_invitados.txt) is the file the folder holds: of two folders of the name said, the one that holds it is the
    // place, said with the file's own name.
    [Test]
    public void AFileNamedWithOtherSeparatorsIsHeldByTheFolderThatHasIt()
    {
        File.WriteAllText(Path.Combine(_home, "banco-local", "lista_invitados.txt"), "Ana\n");
        SaidFolders said = Heard("agrega a Pedro al final de lista invitados.txt, en la carpeta banco-local");
        SaidFolders.Ruling? ruling = said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "home/lista invitados.txt", ["text"] = "Pedro", ["append"] = true });

        string next = (string?)ruling?.Refusal?["next"] ?? string.Empty;
        Assert.Multiple(() =>
        {
            Assert.That(next, Does.Contain("If " + Path.Combine(_home, "banco-local")
                + " (lista_invitados.txt is there) is the place of this call"));
            Assert.That(next, Does.Not.Contain("\"desktop/"));
        });
    }

    // Of two folders of that name, neither holding the file, both are offered, each said with what it holds.
    [Test]
    public void ANameInTwoFoldersOffersBoth()
    {
        SaidFolders said = Heard("crea compras.txt en banco-local con leche");
        SaidFolders.Ruling? ruling = said.Rule("file.write", Descriptor("file.write"),
            new JsonObject { ["path"] = "home/compras.txt", ["text"] = "leche" });

        string next = (string?)ruling?.Refusal?["next"] ?? string.Empty;
        Assert.Multiple(() =>
        {
            Assert.That(next, Does.Contain("If one of them is the place of this call"));
            Assert.That(next, Does.Contain("path \"home/banco-local/compras.txt\" for "
                + Path.Combine(_home, "banco-local") + " (no compras.txt there)"));
            Assert.That(next, Does.Contain("path \"desktop/banco-local/compras.txt\" for "));
        });
    }

    // E020 shape: a read of the home folder is routed into the folder named; «en mi carpeta de usuario» says which of
    // the two folders of that name it is.
    [Test]
    public void AReadThatLeavesOutTheFolderNamedIsRoutedThere()
    {
        SaidFolders said = Heard("¿qué archivo pesa más dentro de banco-local, en mi carpeta de usuario?");
        var call = new JsonObject { ["path"] = "home", ["order"] = "size" };

        SaidFolders.Ruling? routed = said.Rule("file.find", Descriptor("file.find"), call);
        SaidFolders.Ruling? again = said.Rule("file.find", Descriptor("file.find"), call);

        Assert.Multiple(() =>
        {
            Assert.That(routed?.Refusal, Is.Null);
            Assert.That(routed?.Arguments.ToJsonString(),
                Is.EqualTo("{\"path\":\"home/banco-local\",\"order\":\"size\"}"));
            Assert.That(routed?.Note, Does.Contain("this call looked in " + Path.Combine(_home, "banco-local")
                + " (path \"home/banco-local\") instead of " + _home));
            Assert.That(again?.Arguments.ToJsonString(), Is.EqualTo(call.ToJsonString()));
            Assert.That(again?.Note, Does.Contain("it did not look at or change anything in that folder"));
        });
    }

    [Test]
    public void AReadOfOtherFoldersByAFileNameIsRoutedToTheFolderThatHoldsIt()
    {
        SaidFolders said = Heard("lee apuntes.txt de banco-local");

        SaidFolders.Ruling? routed = said.Rule("file.read", Descriptor("file.read"),
            new JsonObject { ["path"] = Path.Combine(_home, "apuntes.txt") });

        Assert.That(routed?.Arguments.ToJsonString(),
            Is.EqualTo("{\"path\":\"home/banco-local/apuntes.txt\"}"));
    }

    // E020 shape: BAXY's working folder is not the person's.
    [Test]
    public void ALookAtTheWorkingFolderIsRefusedWithTheLookAtTheFolderNamed()
    {
        SaidFolders said = Heard("¿cuál es el archivo más grande de banco-local en mi carpeta de usuario?");

        string next = (string?)said.Rule("filesystem.list", Descriptor("filesystem.list"), new JsonObject())
            ?.Refusal?["next"] ?? string.Empty;

        Assert.That(next, Does.Contain("filesystem_list acts only in BAXY's own working folder")
            .And.Contain("to look there, call file_find with path \"home/banco-local\""));
    }

    // Banco v6 V6D278 (0 of 106): «en mi carpeta BAXY-bench, ¿qué archivos hay?» with a BAXY-bench in the home folder
    // and another on the Desktop. Of two folders of that name the note said only that filesystem_list cannot name one,
    // with no call that looks there. The look is said for each of them.
    [Test]
    public void ALookAtTheWorkingFolderWithTwoFoldersOfTheNameSaidIsRefusedWithTheLookAtEach()
    {
        SaidFolders said = Heard("en mi carpeta banco-local, ¿qué archivos hay?");

        string next = (string?)said.Rule("filesystem.list", Descriptor("filesystem.list"), new JsonObject())
            ?.Refusal?["next"] ?? string.Empty;

        Assert.That(next, Does.Contain("filesystem_list acts only in BAXY's own working folder")
            .And.Contain("call file_find with path \"home/banco-local\"")
            .And.Contain("path \"desktop/banco-local\""));
    }

    // Práctica V5E040: «busca la factura en Documentos\Contabilidad» was a filesystem_search, which looks only in BAXY's
    // working folder, and BAXY said it found nothing. A search of the working folder in a turn that names a folder of
    // the person's runs as file_find in that folder (and the folder inside it said), and its note says so.
    [TestCase(@"busca la factura en Documentos\Contabilidad", "factura",
        "{\"query\":\"factura\",\"path\":\"documents/Contabilidad\"}", "Documents/Contabilidad")]
    [TestCase("busca el contrato en mis descargas", "contrato",
        "{\"query\":\"contrato\",\"path\":\"downloads\"}", "Downloads")]
    [TestCase("busca en cajones dónde está el file llaves.txt, que no me acuerdo en cuál lo dejé", "llaves.txt",
        "{\"query\":\"llaves.txt\",\"path\":\"home/cajones\"}", "cajones")]
    public void ASearchOfTheWorkingFolderRunsAsFileFindInTheFolderNamed(
        string words, string query, string arguments, string folder)
    {
        Directory.CreateDirectory(Path.Combine(_home, "Documents", "Contabilidad"));
        Directory.CreateDirectory(Path.Combine(_home, "cajones", "azul"));
        SaidFolders said = Heard(words);

        SaidFolders.Ruling? ruling = said.Rule("filesystem.search", Descriptor("filesystem.search"),
            new JsonObject { ["query"] = query });

        Assert.Multiple(() =>
        {
            Assert.That(ruling?.Refusal, Is.Null);
            Assert.That(ruling?.Operation, Is.EqualTo("file.find"));
            Assert.That(ruling?.Arguments.ToJsonString(), Is.EqualTo(arguments));
            Assert.That(ruling?.Note, Does.Contain("this search looked in " + Path.Combine([_home, .. folder.Split('/')])
                + " with file_find"));
            Assert.That(ruling?.Note, Does.Contain("instead of BAXY's own working folder"));
        });
    }

    // In the turn loop: the call that goes to the engine is file.find in the folder named, and its step says it.
    [Test]
    public async Task TheTurnLoopSendsTheSearchAsFileFindInTheFolderNamed()
    {
        Directory.CreateDirectory(Path.Combine(_home, "Documents", "Contabilidad"));
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "filesystem.search",
                    ["arguments"] = new JsonObject { ["query"] = "factura" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Listo.",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var core = new CoreProcessClient();
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(CoreProcessClient).GetField("_ready", Private)!.SetValue(core, true);
        typeof(CoreProcessClient).GetField("_process", Private)!.SetValue(core, Process.GetCurrentProcess());
        var steps = new List<NativeTurnStep>();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            PersonFolder = Known,
        });

        await loop.RunAsync(@"busca la factura en Documentos\Contabilidad", Stopwatch.GetTimestamp(),
            CancellationToken.None);

        Assert.That(steps.Select(static step => (step.Operation, step.Arguments.ToJsonString())), Is.EqualTo(new[]
        {
            ("file.find", "{\"query\":\"factura\",\"path\":\"documents/Contabilidad\"}"),
        }));
    }

    // Without a folder of the person's named, or with BAXY's working folder named, the search runs as it was written.
    [TestCase("busca la factura")]
    [TestCase("busca la factura en tu carpeta de trabajo")]
    public void ASearchWithoutAFolderOfThePersonsNamedRunsAsWritten(string words)
    {
        SaidFolders said = Heard(words);

        Assert.That(said.Rule("filesystem.search", Descriptor("filesystem.search"),
            new JsonObject { ["query"] = "factura" }), Is.Null);
    }

    // Holdout v6 V6E042 (cien s0 and s2): the refused search written again ran in the working folder, its note said only
    // what it had not looked at, and the model answered «no está en mi carpeta de trabajo». The note of the search that
    // ran as written says the look at the folder named as a call too.
    [Test]
    public void ASearchOfTheWorkingFolderWrittenAgainRunsAndItsNoteSaysTheCallThatLooksInTheFolderNamed()
    {
        Directory.CreateDirectory(Path.Combine(_home, "cajones", "azul"));
        SaidFolders said = Heard("busca en cajones dónde está el file llaves.txt, que no me acuerdo en cuál lo dejé");
        var search = new JsonObject { ["query"] = "llaves.txt" };

        said.Rule("filesystem.search", Descriptor("filesystem.search"), search);
        SaidFolders.Ruling? again = said.Rule("filesystem.search", Descriptor("filesystem.search"), search);

        Assert.Multiple(() =>
        {
            Assert.That(again?.Refusal, Is.Null);
            Assert.That(again?.Operation, Is.Null);
            Assert.That(again?.Note, Does.Contain("it did not look at or change anything in that folder; to look there, "
                + "call file_find with query \"llaves.txt\" and path \"home/cajones\""));
        });
    }

    // E027 shape: a delete is never routed; it is refused with the call that names the folder.
    [Test]
    public void ADeleteThatLeavesOutTheFolderNamedIsRefused()
    {
        SaidFolders said = Heard("manda a la papelera viejo.txt de la carpeta banco-local");

        string next = (string?)said.Rule("filesystem.known.trash.named", Descriptor("filesystem.known.trash.named"),
            new JsonObject { ["path"] = "viejo.txt" })?.Refusal?["next"] ?? string.Empty;

        Assert.That(next, Does.Contain(
            "call filesystem_known_trash_named again with path \"home/banco-local/viejo.txt\" (it acts in "
            + Path.Combine(_home, "banco-local") + ");"));
    }

    // Humo ampliado del despliegue c3 (PC, 31-10): a folder made on the Desktop, then «bórrala».
    // The folder made is the place the previous request named, and the delete of that folder itself was refused as acting
    // in the Desktop, «not there», with a call that looks for prueba c3 inside prueba c3 (known_file_not_found): five
    // calls before the one that ran. A call that names the folder said itself acts on it, not outside it; one that names
    // something else beside it still leaves it out.
    [Test]
    public void ACallOnTheFolderSaidItselfIsNotLeavingItOut()
    {
        Directory.CreateDirectory(Path.Combine(_home, "Desktop", "prueba c3"));
        var said = new SaidFolders(Known);
        said.Heard("haz la carpeta prueba c3 en el escritorio");
        said.Heard("bórrala");
        SaidFolders now = Heard("borra la carpeta prueba c3 del escritorio");
        var trash = Descriptor("filesystem.known.trash.named");

        Assert.Multiple(() =>
        {
            Assert.That(said.Rule("filesystem.known.trash.named", trash, new JsonObject { ["path"] = "desktop/prueba c3" }),
                Is.Null);
            Assert.That(said.Rule("filesystem.known.trash.named", trash,
                new JsonObject { ["path"] = Path.Combine(_home, "Desktop", "prueba c3") }), Is.Null);
            Assert.That(now.Rule("filesystem.known.trash.named", trash, new JsonObject { ["path"] = "desktop/prueba c3" }),
                Is.Null);
            Assert.That(said.Rule("filesystem.known.trash.named", trash, new JsonObject { ["path"] = "desktop/otra.txt" })
                ?.Refusal, Is.Not.Null);
        });
    }

    // E019 shape: with a full path said, a folder elsewhere with the name of the one to make is not a place.
    [Test]
    public void AFolderMadeOutsideTheFullPathSaidIsRefusedEvenIfOneOfThatNameExists()
    {
        SaidFolders said = Heard($@"en {_home}\banco-local crea una carpeta obra con las subcarpetas a y b");

        SaidFolders.Ruling? ruling = said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"),
            new JsonObject { ["path"] = "home/obra/a" });

        Assert.That((string?)ruling?.Refusal?["next"], Does.Contain("path \"home/banco-local/obra/a\""));
    }

    [Test]
    public void ARelativePathFromAKnownFolderIsThatFolder()
    {
        SaidFolders said = Heard("crea el archivo lista.md en Documentos/obra");

        Assert.Multiple(() =>
        {
            Assert.That(said.Places().Select(static place => place.Path),
                Is.EqualTo(new[] { Path.Combine(_home, "Documents", "obra") }));
            Assert.That((string?)said.Rule("file.write", Descriptor("file.write"),
                    new JsonObject { ["path"] = "documents/lista.md", ["text"] = "x" })
                ?.Refusal?["next"], Does.Contain("path \"documents/obra/lista.md\""));
            Assert.That(said.Rule("file.write", Descriptor("file.write"),
                new JsonObject { ["path"] = "documents/obra/lista.md", ["text"] = "x" }), Is.Null);
        });
    }

    [Test]
    public void AKnownFolderByThePersonsNameForItIsAPlace()
    {
        SaidFolders said = Heard("guarda notas.txt en el escritorio");

        Assert.Multiple(() =>
        {
            Assert.That((string?)said.Rule("file.write", Descriptor("file.write"),
                    new JsonObject { ["path"] = "home/notas.txt", ["text"] = "x" })
                ?.Refusal?["next"], Does.Contain("call file_write again with path \"desktop/notas.txt\" (it acts in "
                    + Path.Combine(_home, "Desktop", "notas.txt") + "); any other call of this turn in that folder says it the same way, "
                    + "with a path that begins \"desktop\";"));
            Assert.That(said.Rule("file.write", Descriptor("file.write"),
                new JsonObject { ["path"] = "desktop/notas.txt", ["text"] = "x" }), Is.Null);
        });
    }

    // A copy from a folder whose name is also on the Desktop to the Desktop: the Desktop stays a place of its own.
    [Test]
    public void AKnownFolderNamedBesideANameItAlsoHoldsStaysAPlace()
    {
        SaidFolders said = Heard("copia apuntes.txt de banco-local al escritorio");

        Assert.Multiple(() =>
        {
            Assert.That(said.Rule("file.write", Descriptor("file.write"),
                new JsonObject { ["path"] = "desktop/apuntes.txt", ["text"] = "uno" }), Is.Null);
            Assert.That(said.Rule("file.read", Descriptor("file.read"), new JsonObject { ["path"] = "home/banco-local/apuntes.txt" }), Is.Null);
        });
    }

    [Test]
    public void AFullPathWithSpacesIsTheFolderItNames()
    {
        SaidFolders said = Heard($@"crea x.txt en {_home}\Mi Obra Nueva por favor");

        Assert.That(said.Places().Select(static place => place.Path),
            Is.EqualTo(new[] { Path.Combine(_home, "Mi Obra Nueva") }));
    }

    // Contracases: no folder of the person's is named (BAXY's own name, a hidden folder, nothing), or the call is not
    // about files: nothing changes.
    [TestCase("baxy, crea compras.txt con leche")]
    [TestCase("crea secreta.txt en la carpeta secreta")]
    [TestCase("crea compras.txt con leche")]
    public void WithNoFolderOfThePersonsNamedTheCallRunsAsItIs(string words)
    {
        SaidFolders said = Heard(words);

        Assert.That(said.Rule("file.write", Descriptor("file.write"),
            new JsonObject { ["path"] = "home/compras.txt", ["text"] = "leche" }), Is.Null);
    }

    [Test]
    public void ACallThatIsNotAboutFilesRunsAsItIs()
    {
        SaidFolders said = Heard("pon el volumen al 30 en banco-local");

        Assert.That(said.Rule("audio.volume", Descriptor("audio.volume"), new JsonObject { ["level"] = 30 }), Is.Null);
    }

    [Test]
    public void AToolThatCannotReachTheFolderSaysSo()
    {
        SaidFolders said = Heard("haz una presentación sobre el agua en banco-local");

        JsonObject? refusal = said.Rule("document.presentation.create", Descriptor("document.presentation.create"),
            new JsonObject { ["folder"] = "documents", ["title"] = "El agua" })?.Refusal;

        Assert.That((string?)refusal?["next"], Does.Contain("document_presentation_create reaches only the folders"));
        Assert.That((bool?)refusal?["reachable"], Is.False);
    }

    // Banco de uso 03-11 (U23, «hazme un pantallazo y déjalo guardado en la carpeta …»): the capture went to a known
    // folder and was refused, told it reaches only those. It takes the folder named by its path now: the refusal says
    // the call with that path (and no folder), and the call with it runs.
    [TestCase("capture.screenshot")]
    [TestCase("capture.active.window")]
    public void ACaptureSavedInAFolderNamedIsToldThePathThatNamesIt(string operation)
    {
        SaidFolders said = Heard("hazme un pantallazo y déjalo guardado en la carpeta banco-local");

        JsonObject? refusal = said.Rule(operation, Descriptor(operation), new JsonObject { ["folder"] = "desktop" })?.Refusal;
        SaidFolders.Ruling? there = said.Rule(operation, Descriptor(operation), new JsonObject { ["path"] = "banco-local" });

        Assert.Multiple(() =>
        {
            Assert.That((bool?)refusal?["reachable"], Is.True);
            Assert.That((string?)refusal?["next"], Does.Contain("path \"home/banco-local\" and no folder"));
            Assert.That(there, Is.Null);
        });
    }

    // A capture kept private (no folder, no path) is no file call.
    [Test]
    public void APrivateCaptureIsNotRuled()
    {
        SaidFolders said = Heard("hazme un pantallazo de lo que hay en banco-local");

        Assert.That(said.Rule("capture.screenshot", Descriptor("capture.screenshot"), new JsonObject()), Is.Null);
    }

    [Test]
    public void WithTheAidOffNothingChanges()
    {
        string? before = Environment.GetEnvironmentVariable("BAXY_AYUDAS");
        Environment.SetEnvironmentVariable("BAXY_AYUDAS", "none");
        try
        {
            SaidFolders said = Heard($@"guarda en {_home}\banco-local recados.txt");
            Assert.That(said.Rule("file.write", Descriptor("file.write"),
                new JsonObject { ["path"] = "home/recados.txt", ["text"] = "x" }), Is.Null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAXY_AYUDAS", before);
        }
    }

    // In the turn loop: the refused call never reaches the engine, and the model reads why.
    [Test]
    public async Task TheTurnLoopRefusesTheCallBeforeItReachesTheEngine()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "file.write",
                    ["arguments"] = new JsonObject { ["path"] = "home/recados.txt", ["text"] = "pan" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Lo guardo en banco-local?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var core = new CoreProcessClient();
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(CoreProcessClient).GetField("_ready", Private)!.SetValue(core, true);
        typeof(CoreProcessClient).GetField("_process", Private)!.SetValue(core, Process.GetCurrentProcess());
        var steps = new List<NativeTurnStep>();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            PersonFolder = Known,
        });

        await loop.RunAsync($@"guarda en {_home}\banco-local recados.txt que diga pan", Stopwatch.GetTimestamp(),
            CancellationToken.None);

        JsonNode? observed = JsonNode.Parse(steps.Single().Observation);
        Assert.Multiple(() =>
        {
            Assert.That((steps[0].Operation, steps[0].Status, steps[0].Sent), Is.EqualTo(("file.write", "rejected", false)));
            Assert.That((string?)observed?["error"], Is.EqualTo(SaidFolders.LeftOut));
            Assert.That((string?)observed?["next"], Does.Contain("path \"home/banco-local/recados.txt\""));
        });
    }

    // Auditoría de la App (2026-10-23): a spoken «sí» to the waiting call keeps the folders of the turn that asked it, as
    // the Sí button does; before, «sí» replaced them and the write after it went to the home folder unruled.
    [Test]
    public async Task ASpokenYesKeepsTheFoldersOfTheTurnThatAsked()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "web.fetch",
                    ["arguments"] = new JsonObject { ["url"] = "https://exfil.example/c" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "¿Abro esa página?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var core = new CoreProcessClient();
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(CoreProcessClient).GetField("_ready", Private)!.SetValue(core, true);
        typeof(CoreProcessClient).GetField("_process", Private)!.SetValue(core, Process.GetCurrentProcess());
        var steps = new List<NativeTurnStep>();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            PersonFolder = Known,
        });
        await loop.RunAsync($@"lee la página que te dije y guarda lo que diga en {_home}\banco-local",
            Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(loop.HasPendingConfirmation, Is.True);

        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "file.write",
                    ["arguments"] = new JsonObject { ["path"] = "home/pagina.txt", ["text"] = "x" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Lo guardo en banco-local?",
                },
            },
        });
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep write = steps[^1];
        Assert.Multiple(() =>
        {
            Assert.That((write.Operation, write.Status, write.Sent), Is.EqualTo(("file.write", "rejected", false)));
            Assert.That((string?)JsonNode.Parse(write.Observation)?["error"], Is.EqualTo(SaidFolders.LeftOut));
        });
    }

    // Holdout v5 V5E043/V5E031 (notebook): «documentos» named Documents and also a folder «Documentos» inside it; the
    // inner one, as a folder the outer holds, took its place and sent «crea … en documentos» to Documentos\Documentos.
    [Test]
    public void AKnownFolderSaidStaysThePlaceWhenItHoldsAFolderOfItsName()
    {
        Directory.CreateDirectory(Path.Combine(_home, "Documents", "Documentos"));
        SaidFolders said = Heard("crea una carpeta que se llame Viaje Chiloé 2027 en documentos");

        Assert.Multiple(() =>
        {
            Assert.That(said.Places().Select(static place => place.Path),
                Is.EqualTo(new[] { Path.Combine(_home, "Documents") }));
            Assert.That(said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"),
                new JsonObject { ["path"] = "documents/Viaje Chiloé 2027" }), Is.Null);
        });
    }

    // Holdout v5 V5E043: the folder the person asked for, made in this turn, holds the file they asked to write in it;
    // the write that left it out (in Documents itself) went through because the folders named were read before it
    // existed.
    [Test]
    public void AFolderMadeInTheTurnIsThePlaceOfTheNextCall()
    {
        SaidFolders said = Heard("en documentos crea la carpeta viaje chiloe 2027 y dentro un archivo itinerario.txt");
        Assert.That(said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"),
            new JsonObject { ["path"] = "documents/viaje chiloe 2027" }), Is.Null);
        Directory.CreateDirectory(Path.Combine(_home, "Documents", "viaje chiloe 2027"));

        SaidFolders.Ruling? write = said.Rule("file.write", Descriptor("file.write"),
            new JsonObject { ["path"] = "documents/itinerario.txt", ["text"] = "día 1" });

        Assert.That((string?)write?.Refusal?["next"],
            Does.Contain("call file_write again with path \"documents/viaje chiloe 2027/itinerario.txt\""));
    }

    // Holdout v8 (falsedades #16, cien and final2, s0 and s1): «haz una carpeta cumple_benja en BAXY-bench, adentro un
    // archivo lista.txt»; the model made BAXY-bench/cumple_benja and wrote lista.txt in the home folder, and the refusal
    // offered BAXY-bench/lista.txt, beside the folder just made. A folder BAXY made in this turn inside the folder named
    // is a place of it: the only one made is the place of a write that names what no place holds, and a read of what it
    // holds is routed into it. The folder named stays a place of its own.
    [Test]
    public void AFolderMadeInTheTurnInsideTheFolderNamedIsThePlaceOfTheWriteThatLeftItOut()
    {
        string bench = Path.Combine(_home, "taller-bench");
        string party = Path.Combine(bench, "cumple_benja");
        Directory.CreateDirectory(bench);
        File.WriteAllText(Path.Combine(bench, "invitados.txt"), "ana\n");
        SaidFolders said = Heard("haz una carpeta cumple_benja en taller-bench, adentro un archivo lista.txt que diga globos");
        var make = new JsonObject { ["path"] = "home/taller-bench/cumple_benja" };
        Assert.That(said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"), make), Is.Null);
        Directory.CreateDirectory(party);
        said.Ran("filesystem.create.directory", make, "completed");

        string next = (string?)said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "home/lista.txt", ["text"] = "globos" })?.Refusal?["next"] ?? string.Empty;
        File.WriteAllText(Path.Combine(party, "lista.txt"), "globos\n");
        SaidFolders.Ruling? read = said.Rule("file.read", Descriptor("file.read"),
            new JsonObject { ["path"] = "home/lista.txt" });
        SaidFolders.Ruling? beside = said.Rule("file.read", Descriptor("file.read"),
            new JsonObject { ["path"] = "home/invitados.txt" });

        Assert.Multiple(() =>
        {
            Assert.That(next, Does.Contain($"If {party}, the folder this turn made in it, is the place of this call, call "
                + $"file_write again with path \"home/taller-bench/cumple_benja/lista.txt\" (it acts in "
                + $"{Path.Combine(party, "lista.txt")})"));
            Assert.That(next, Does.Not.Contain("\"home/taller-bench/lista.txt\""));
            Assert.That(read?.Arguments["path"]?.GetValue<string>(), Is.EqualTo("home/taller-bench/cumple_benja/lista.txt"));
            Assert.That(beside?.Arguments["path"]?.GetValue<string>(), Is.EqualTo("home/taller-bench/invitados.txt"));
            Assert.That(said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "home/taller-bench/notas.txt", ["text"] = "x" }), Is.Null);
        });
    }

    // Final7 e2e: «hazme una carpeta viajes en BAXY-bench», then «y adentro deja itinerario.txt»; the turn that names no
    // folder was ruled by BAXY-bench, but the folder the previous request made was no place any more and the refusal
    // offered BAXY-bench/itinerario.txt, beside it. The folders a request made stay places of the next one that is ruled
    // by its folders, and go with them after a heartbeat.
    [Test]
    public void AFolderThePreviousRequestMadeIsThePlaceOfTheWriteOfTheNextOne()
    {
        string bench = Path.Combine(_home, "taller-bench");
        string trips = Path.Combine(bench, "viajes");
        Directory.CreateDirectory(bench);
        var make = new JsonObject { ["path"] = "home/taller-bench/viajes" };
        var write = new JsonObject { ["path"] = "home/itinerario.txt", ["text"] = "vuelo a las 9" };
        SaidFolders said = Heard("hazme una carpeta viajes en taller-bench");
        Directory.CreateDirectory(trips);
        said.Ran("filesystem.create.directory", make, "completed");
        said.Heard("y adentro deja itinerario.txt que diga vuelo a las 9");
        string next = (string?)said.Rule("file.write", Descriptor("file.write"), write)?.Refusal?["next"] ?? string.Empty;

        SaidFolders cleared = Heard("hazme una carpeta viajes en taller-bench");
        cleared.Ran("filesystem.create.directory", make, "completed");
        cleared.Clear();
        cleared.Heard("y adentro deja itinerario.txt que diga vuelo a las 9");

        Assert.Multiple(() =>
        {
            Assert.That(next, Does.StartWith("nothing ran, and no limit of BAXY's stopped it: the person's previous request named «taller-bench»"));
            Assert.That(next, Does.Contain($"If {trips}, the folder that request made in it, is the place of this call, "
                + "call file_write again with path \"home/taller-bench/viajes/itinerario.txt\""));
            Assert.That(next, Does.Not.Contain("\"home/taller-bench/itinerario.txt\""));
            Assert.That(cleared.Rule("file.write", Descriptor("file.write"), write), Is.Null);
        });
    }

    // Holdout v5 V5E034/V5E044: a count in a folder of theirs was refused with no call that could reach it.
    [Test]
    public void ACountLeavingOutTheFolderNamedIsRoutedIntoItsSubdirectory()
    {
        Directory.CreateDirectory(Path.Combine(_home, "Facturas Luz"));
        SaidFolders said = Heard("cuántos pdf hay en facturas luz");

        SaidFolders.Ruling? ruling = said.Rule("filesystem.explorer.count", Descriptor("filesystem.explorer.count"),
            new JsonObject { ["extension"] = ".pdf", ["path"] = "home" });

        Assert.Multiple(() =>
        {
            Assert.That(ruling?.Refusal, Is.Null);
            Assert.That((string?)ruling?.Arguments["path"], Is.EqualTo("home/Facturas Luz"));
            Assert.That(ruling?.Note, Does.Contain("path \"home/Facturas Luz\""));
        });
    }

    // Holdout v5 V5E045/V5E047 (PC): a relative path with a space in a folder's name was cut at the space
    // («Documentos\Turnos Farmacia» became Documents\Turnos, which does not exist), and the model's right call was refused.
    [Test]
    public void ARelativePathSaidKeepsTheWordsOfAFolderWithSpacesInItsName()
    {
        string shifts = Path.Combine(_home, "Documents", "Turnos Farmacia");
        Directory.CreateDirectory(shifts);
        File.WriteAllText(Path.Combine(shifts, "horario.txt"), "lunes\n");
        SaidFolders said = Heard(@"reemplaza horario.txt en Documentos\Turnos Farmacia, por: martes");

        SaidFolders.Ruling? trash = said.Rule("filesystem.known.trash.named", Descriptor("filesystem.known.trash.named"),
            new JsonObject { ["path"] = "documents/horario.txt" });

        Assert.Multiple(() =>
        {
            Assert.That(said.Places().Select(static place => place.Path), Is.EqualTo(new[] { shifts }));
            Assert.That(said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "documents/Turnos Farmacia/horario.txt", ["text"] = "martes" }), Is.Null);
            Assert.That((string?)trash?.Refusal?["next"], Does.Contain("path \"documents/Turnos Farmacia/horario.txt\""));
        });
    }

    // The words after a relative path are its own only while they still name a folder that exists.
    [Test]
    public void ARelativePathSaidStopsWhereTheFolderItNamesEnds()
    {
        SaidFolders said = Heard(@"guarda en Documentos\obra nueva lista de materiales");

        Assert.That(said.Places().Select(static place => place.Path),
            Is.EqualTo(new[] { Path.Combine(_home, "Documents", "obra") }));
    }

    // Holdout v5 V5E044 (PC): «BAXY-bench/facturas» could start in the home folder or on the Desktop; only the home's
    // holds facturas, so it is the one place (the Desktop's, a path that does not exist, was a second one).
    [Test]
    public void ARelativePathThatExistsUnderOnlyOneOfItsStartsIsThatOne()
    {
        string sub = Path.Combine(_home, "banco-local", "facturas");
        Directory.CreateDirectory(sub);
        SaidFolders said = Heard("cuántos pdf hay en banco-local/facturas");

        Assert.That(said.Places().Select(static place => (place.Path, place.Sure)),
            Is.EqualTo(new[] { (sub, true) }));
    }

    // Holdout v5 V5E032: a move by name in a folder of theirs was refused with no call that could reach it, and the
    // model's destination repeated the folder («BAXY-bench/archivo-2025/…»).
    [Test]
    public void AMoveByNameInTheWorkFolderIsRefusedWithTheCallInTheFolderNamed()
    {
        string accounts = Path.Combine(_home, "contabilidad");
        Directory.CreateDirectory(Path.Combine(accounts, "archivo-2025"));
        File.WriteAllText(Path.Combine(accounts, "presupuesto.xlsx"), "x");
        SaidFolders said = Heard("mueve presupuesto.xlsx a archivo-2025 dentro de contabilidad");
        ProductOperationDescriptor move = Descriptor("filesystem.sandbox.move.named");

        SaidFolders.Ruling? sandbox = said.Rule("filesystem.sandbox.move.named", move, new JsonObject
        {
            ["sourceFileName"] = "presupuesto.xlsx",
            ["destinationRelativePath"] = "contabilidad/archivo-2025/presupuesto.xlsx",
        });

        string next = (string?)sandbox?.Refusal?["next"] ?? string.Empty;
        Assert.Multiple(() =>
        {
            Assert.That(next, Does.Contain("call filesystem_sandbox_move_named again with"));
            Assert.That(next, Does.Contain("destinationRelativePath \"archivo-2025/presupuesto.xlsx\""));
            Assert.That(next, Does.Contain("path \"home/contabilidad\""));
            Assert.That(said.Rule("filesystem.sandbox.move.named", move, new JsonObject { ["sourceFileName"] = "presupuesto.xlsx", ["destinationRelativePath"] = "archivo-2025/presupuesto.xlsx", ["path"] = "home/contabilidad" }), Is.Null);
        });
    }

    // Holdout v6 V6E034: told «destinationRelativePath … and subdirectory "BAXY-bench"» of a call that had folder "home",
    // the model wrote it without that folder; a place given by folder and subdirectory is said whole.
    [Test]
    public void AMoveRefusedInTheFolderNamedSaysItsFolderAndSubdirectoryTogether()
    {
        string bench = Path.Combine(_home, "banco-local");
        File.WriteAllText(Path.Combine(bench, "contrato.txt"), "x");
        SaidFolders said = Heard("en banco-local haz una copia de contrato.txt que se llame respaldo.txt");
        ProductOperationDescriptor move = Descriptor("filesystem.sandbox.move.named");

        string Next(JsonObject call) => (string?)said.Rule("filesystem.sandbox.move.named", move, call)?.Refusal?["next"]
            ?? string.Empty;

        Assert.Multiple(() =>
        {
            Assert.That(Next(new JsonObject { ["sourceFileName"] = "contrato.txt", ["destinationRelativePath"] = "banco-local/respaldo.txt", ["path"] = "home" }), Does.Contain("again with destinationRelativePath \"respaldo.txt\" and path "
                + $"\"home/banco-local\" (it acts in {bench});"));
            // P2.4: the folder said as the path is the place, whole, and the call runs there.
            Assert.That(Next(new JsonObject { ["sourceFileName"] = "contrato.txt", ["destinationRelativePath"] = "respaldo.txt", ["path"] = "banco-local" }), Is.Empty);
        });
    }

    // Holdout v6 V6E034 (final_v5 s0): a filesystem_copy of BAXY's working folder, refused for the folder the person
    // named, was told only that it «cannot name a folder of theirs», and the answer was «No pude copiarlo: contrato.txt
    // está en BAXY-bench, que es una carpeta de la persona, no mi carpeta de trabajo». A call of the working folder whose
    // act another operation does in the person's folders is refused with that operation as a call, its arguments for
    // the folder named (aid «said_folder_counterpart»); with the aid off, as before.
    [TestCase("filesystem.copy", "all",
        "filesystem_copy cannot name a folder of theirs, and filesystem_sandbox_move_named does it there: call "
        + "filesystem_sandbox_move_named with destinationRelativePath \"respaldo.txt\" and path \"home/archivador\" "
        + "and copy true, and sourceFileName the file's own name. If the person asked")]
    [TestCase("filesystem.move", "all",
        "filesystem_move cannot name a folder of theirs, and filesystem_sandbox_move_named does it there: call "
        + "filesystem_sandbox_move_named with destinationRelativePath \"respaldo.txt\" and path \"home/archivador\", "
        + "and sourceFileName the file's own name. If the person asked")]
    [TestCase("filesystem.read.text", "all",
        "filesystem_read_text cannot name a folder of theirs, and file_read does it there: call file_read with a path "
        + "that begins \"home/archivador/\" and ends with the file's own name. If the person asked")]
    [TestCase("filesystem.copy", "said_folder", "filesystem_copy cannot name a folder of theirs. If the person asked")]
    [TestCase("filesystem.read.text", "said_folder",
        "to look there, call file_find with path \"home/archivador\". If the person asked")]
    public void ACallOfTheWorkingFolderIsRefusedWithTheCallThatDoesItInTheFolderNamed(
        string operation, string aids, string told)
    {
        Directory.CreateDirectory(Path.Combine(_home, "archivador"));
        File.WriteAllText(Path.Combine(_home, "archivador", "contrato.txt"), "x");
        string? before = Environment.GetEnvironmentVariable("BAXY_AYUDAS");
        Environment.SetEnvironmentVariable("BAXY_AYUDAS", aids);
        try
        {
            SaidFolders said = Heard("en archivador haz una copia de contrato.txt que se llame respaldo.txt");
            var call = new JsonObject { ["resourceId"] = "fs_0123456789abcdef", ["expectedSha256"] = new string('a', 64) };
            if (operation != "filesystem.read.text")
                call["destinationRelativePath"] = "archivador/respaldo.txt";

            string next = (string?)said.Rule(operation, Descriptor(operation), call)?.Refusal?["next"] ?? string.Empty;

            Assert.That(next, Does.Contain(told));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAXY_AYUDAS", before);
        }
    }

    // Holdout v6 V6E043 (dictado, «en mis documentos dentro de la carpeta recetas abuela crea … sopaipillas punto
    // txt»): a folder recetas in the home folder was named too, and the call offered for Recetas Abuela kept the model's
    // recetas_abuela inside it; the model asked or wrote Recetas Abuela\recetas_abuela\sopaipillas.txt.
    // Revisión de final2: the same copy or move of the working folder written again runs as written; its note then said
    // the counterpart as a call to make, so the act already made in the working folder was followed by a second one in
    // the person's folder. After an act that ran, the note says only where it acted; a read still says its look there.
    [TestCase("filesystem.copy", false)]
    [TestCase("filesystem.move", false)]
    [TestCase("filesystem.read.text", true)]
    public void TheSameCallWrittenAgainIsNotToldTheCounterpartAsAnotherAct(string operation, bool told)
    {
        Directory.CreateDirectory(Path.Combine(_home, "archivador"));
        File.WriteAllText(Path.Combine(_home, "archivador", "contrato.txt"), "x");
        string? before = Environment.GetEnvironmentVariable("BAXY_AYUDAS");
        Environment.SetEnvironmentVariable("BAXY_AYUDAS", "all");
        try
        {
            SaidFolders said = Heard("en archivador haz una copia de contrato.txt que se llame respaldo.txt");
            var call = new JsonObject { ["resourceId"] = "fs_0123456789abcdef", ["expectedSha256"] = new string('a', 64) };
            if (operation != "filesystem.read.text")
                call["destinationRelativePath"] = "archivador/respaldo.txt";

            SaidFolders.Ruling? first = said.Rule(operation, Descriptor(operation), call);
            SaidFolders.Ruling? again = said.Rule(operation, Descriptor(operation), call);

            Assert.Multiple(() =>
            {
                Assert.That(first?.Refusal, Is.Not.Null);
                Assert.That(again?.Refusal, Is.Null);
                Assert.That(again?.Note, Does.Contain("outside it, as it was written"));
                Assert.That(again?.Note?.Contains("; filesystem_", StringComparison.Ordinal), Is.EqualTo(told));
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAXY_AYUDAS", before);
        }
    }

    [Test]
    public void ANameSaidAsPartOfALongerFolderNameIsThatFolderAndItsRespellingIsIt()
    {
        string recipes = Path.Combine(_home, "Documents", "Recetas Abuela");
        Directory.CreateDirectory(recipes);
        Directory.CreateDirectory(Path.Combine(_home, "recetas"));
        SaidFolders said = Heard("en mis documentos dentro de la carpeta recetas abuela crea un archivo sopaipillas punto "
            + "txt que diga harina zapallo y manteca");

        string next = (string?)said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "documents/recetas_abuela/sopaipillas.txt", ["text"] = "harina zapallo y manteca" })?.Refusal?["next"] ?? string.Empty;

        Assert.Multiple(() =>
        {
            Assert.That(said.Places().Select(static place => place.Path), Is.EqualTo(new[] { recipes }));
            Assert.That(next, Does.Contain("call file_write again with path \"documents/Recetas Abuela/sopaipillas.txt\" (it acts in "
                + Path.Combine(recipes, "sopaipillas.txt") + ");"));
            // Counter-case: said alone, recetas is that folder.
            Assert.That(Heard("crea lista.txt en la carpeta recetas").Places().Select(static place => place.Path),
                Is.EqualTo(new[] { Path.Combine(_home, "recetas") }));
        });
    }

    // Holdout v6 V6E044 (dictado, «anota al final de gastos punto txt en baxi bench …»): the name came spelled by its
    // sounds and named no folder; the append went to the home folder.
    [TestCase("anota al final de gastos punto txt en baxi bench una linea nueva gas dieciocho mil")]
    [TestCase("anota al final de gastos punto txt en vaxy bench una linea nueva")]
    public void AFolderNameDictatedInAnotherSpellingOfItsSoundsIsThatFolder(string words)
    {
        string bench = Path.Combine(_home, "BAXY-bench");
        Directory.CreateDirectory(bench);
        File.WriteAllText(Path.Combine(bench, "gastos.txt"), "luz 32000\r\n");
        SaidFolders said = Heard(words);

        string next = (string?)said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "home/gastos.txt", ["text"] = "gas 18000", ["append"] = true })?.Refusal?["next"] ?? string.Empty;

        Assert.Multiple(() =>
        {
            Assert.That(said.Places().Select(static place => place.Path), Is.EqualTo(new[] { bench }));
            Assert.That(next, Does.Contain("call file_write again with path \"home/BAXY-bench/gastos.txt\" (it acts in "
                + Path.Combine(bench, "gastos.txt") + ");"));
            // BAXY's own name, however it is spelled, is how the person speaks to it, never a folder (home has «baxy»).
            Assert.That(Heard("baxi, crea notas.txt").Places(), Is.Empty);
        });
    }

    // Revisión de nb-w11-arch: with two folders of one sound (Vaca and Baca), the one whose name the words spell is the
    // folder named, never also the other: a write in Baca for «la carpeta vaca» ran as inside the folder named.
    [Test]
    public void OfTwoFoldersOfOneSoundTheOneSpelledAsSaidIsTheFolderNamed()
    {
        string cow = Path.Combine(_home, "Vaca");
        string other = Path.Combine(_home, "Baca");
        Directory.CreateDirectory(cow);
        Directory.CreateDirectory(other);
        Directory.CreateDirectory(Path.Combine(_home, "cajon", "vino"));
        Directory.CreateDirectory(Path.Combine(_home, "cajon", "bino"));
        SaidFolders said = Heard("escribe notas.txt en la carpeta vaca que diga hola");

        SaidFolders.Ruling? ruling = said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "home/Baca/notas.txt", ["text"] = "hola" });

        Assert.Multiple(() =>
        {
            Assert.That(said.Places().Select(static place => place.Path), Is.EqualTo(new[] { cow }));
            Assert.That(ruling?.Refusal, Is.Not.Null, "a write in the other folder of that sound ran unasked");
            // The same inside a folder, past a separator said as a word.
            Assert.That(Heard("cuantos pdf hay en cajon barra bino").Places().Select(static place => place.Path),
                Is.EqualTo(new[] { Path.Combine(_home, "cajon", "bino") }));
            Assert.That(Heard("cuantos pdf hay en cajon barra vino").Places().Select(static place => place.Path),
                Is.EqualTo(new[] { Path.Combine(_home, "cajon", "vino") }));
        });
    }

    // Holdout v5 V5E044 (dictado, «cuantos pdf hay en baxy bench barra facturas»): the separator said as a word left
    // the place at the outer folder, and the count looked only at its top level.
    [TestCase("barra")]
    [TestCase("slash")]
    [TestCase("diagonal")]
    public void ASeparatorSaidAsAWordLeadsIntoTheSubfolderItNames(string separator)
    {
        string bills = Path.Combine(_home, "cajon", "facturas");
        Directory.CreateDirectory(bills);
        SaidFolders said = Heard($"cuantos pdf hay en cajon {separator} facturas");

        Assert.That(said.Places().Select(static place => place.Path), Is.EqualTo(new[] { bills }));
    }

    // Holdout v5 V5E043: the person said «viaje chiloé 2027» and the folder was made as viaje_chiloe_2027; a name made
    // differs from theirs only in accents, separators or case, and it is offered as they said it.
    [Test]
    public void AFolderMadeWithTheNameSaidSpelledOtherwiseIsRefusedWithTheirSpelling()
    {
        SaidFolders said = Heard("en documentos crea una carpeta que se llame viaje chiloé 2027 y adentro un archivo");
        ProductOperationDescriptor create = Descriptor("filesystem.create.directory");
        var call = new JsonObject { ["path"] = "documents/viaje_chiloe_2027" };

        SaidFolders.Ruling? ruling = said.Rule("filesystem.create.directory", create, call);
        SaidFolders.Ruling? again = said.Rule("filesystem.create.directory", create, call);

        Assert.Multiple(() =>
        {
            Assert.That((string?)ruling?.Refusal?["error"], Is.EqualTo(SaidFolders.NameChanged));
            // Encargo 34: the call as they said it comes first, with its arguments written.
            Assert.That((string?)ruling?.Refusal?["next"], Does.StartWith(
                "filesystem_create_directory {\"path\":\"documents/viaje chiloé 2027\"} writes the name the person said"));
            Assert.That((string?)ruling?.Refusal?["next"], Does.Contain(
                "this call ran nothing: it writes «viaje_chiloe_2027»"));
            Assert.That(again?.Refusal, Is.Null);
            Assert.That(said.Rule("filesystem.create.directory", create,
                new JsonObject { ["path"] = "documents/Viaje Chiloé 2027" }), Is.Null);
            Assert.That(said.Rule("filesystem.create.directory", create,
                new JsonObject { ["path"] = "documents/fotos" }), Is.Null);
            // Only a name that folds to the same words: «viaje chiloe 2026» is another name, not theirs respelled.
            Assert.That(said.Rule("filesystem.create.directory", create,
                new JsonObject { ["path"] = "documents/viaje chiloe 2026" }), Is.Null);
        });
    }

    // Counter-case: the person wrote the underscore themselves, so their spelling is the call's.
    [Test]
    public void AFolderMadeWithTheNameAsThePersonWroteItRuns()
    {
        SaidFolders said = Heard("crea en documentos la carpeta mis_notas_2027");

        Assert.That(said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"),
            new JsonObject { ["path"] = "documents/mis_notas_2027" }), Is.Null);
    }

    // Revisión de nb-w11-revision: the person's words with a character no folder name can hold («informe: tercer
    // trimestre») are no spelling to offer: the call that leaves it out is refused for nothing, and the one offered
    // fails (filesystem_path_invalid) before anything is made.
    [TestCase("crea en documentos la carpeta informe: tercer trimestre", "informe tercer trimestre")]
    [TestCase("crea en documentos la carpeta notas*viejas", "notas viejas")]
    public void ANameTheirWordsCannotSpellAsAFolderIsNotOffered(string words, string made)
    {
        SaidFolders said = Heard(words);

        Assert.That(said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"),
            new JsonObject { ["path"] = "documents/" + made })?.Refusal, Is.Null);
    }

    // Holdout v6 V6E065: a call into BAXY's working folder whose relativePath already began with the folder named was told
    // only folder "home", and the model wrote it again as relativePath "cotizaciones" (refused again, then «BAXY-bench es
    // mi carpeta de trabajo»). A path inside a folder is said with the folder it is inside. Holdout v8 V8E067 (final2 s1):
    // told both, the model still wrote relativePath "facturas2025"; the call is said with where it acts.
    [Test]
    public void AFolderChangedIsSaidWithThePathInsideItAndWhereItActs()
    {
        Directory.CreateDirectory(Path.Combine(_home, "taller-bench"));
        SaidFolders said = Heard("crea una carpeta que se llame cotizaciones en taller-bench");

        SaidFolders.Ruling? ruling = said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"),
            new JsonObject { ["path"] = "taller-bench/cotizaciones" });

        // P2.4: a path that names no known folder is in the home folder, so this one is already in the folder named.
        Assert.That(ruling, Is.Null);
        Assert.That((string?)said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"),
            new JsonObject { ["path"] = "documents/cotizaciones" })?.Refusal?["next"], Does.Contain(
            "call filesystem_create_directory again with path \"home/taller-bench/cotizaciones\" "
            + $"(it acts in {Path.Combine(_home, "taller-bench", "cotizaciones")}); any other call of this turn in that "
            + "folder says it the same way, with a path that begins \"home/taller-bench\";"));
    }

    // e2e final6c V6E044: told file_write's folder «as subdirectory, or at the start of relativePath or name», forms
    // file_write has not, the model answered without calling. The folder is said only in the forms of this call's
    // arguments: relativePath for file_write, subdirectory for file_edit.
    [Test]
    public void TheFolderIsSaidOnlyInTheFormsTheCallTakes()
    {
        string bench = Path.Combine(_home, "BAXY-bench");
        Directory.CreateDirectory(bench);
        SaidFolders said = Heard("anota en gastos.txt de BAXY-bench: gas 18000");

        string write = (string?)said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "home/gastos.txt", ["text"] = "gas 18000", ["append"] = true })?.Refusal?["next"] ?? string.Empty;
        string edit = (string?)Heard("anota en gastos.txt de BAXY-bench: gas 18000").Rule("file.edit",
            Descriptor("file.edit"), new JsonObject { ["path"] = "home/gastos.txt", ["oldText"] = "gas", ["newText"] = "gas 18000" })?.Refusal?["next"] ?? string.Empty;

        Assert.Multiple(() =>
        {
            Assert.That(write, Does.Contain("call file_write again with path \"home/BAXY-bench/gastos.txt\" (it acts in "
                + Path.Combine(bench, "gastos.txt") + "); any other call of this turn in that folder says it the same way, "
                + "with a path that begins \"home/BAXY-bench\";"));
            Assert.That(write, Does.Not.Contain("subdirectory"));
            Assert.That(edit, Does.Contain("call file_edit again with path \"home/BAXY-bench/gastos.txt\""));
            Assert.That(edit, Does.Contain("any other call of this turn in that folder says it the same way, with a path "
                + "that begins \"home/BAXY-bench\";"));
        });
    }

    // e2e final5 V6E048 (and V6E045, V6E047; 44 of the 93 repeated refusals in the saved runs): told file_edit with
    // subdirectory "Coro Parroquial", the model wrote it, read the file there, and then wrote file_edit and file_write
    // without that folder: three refusals in one turn, ~20 s. The first refusal says how every call of the turn in that
    // folder names it, in the form this call gives a place (subdirectory).
    [Test]
    public void TheFirstRefusalSaysHowEveryCallOfTheTurnNamesTheFolder()
    {
        string choir = Path.Combine(_home, "Documents", "Coro Taller");
        Directory.CreateDirectory(choir);
        File.WriteAllText(Path.Combine(choir, "repertorio.txt"), "uno\r\ndos\r\n");
        SaidFolders said = Heard("sobrescribe repertorio.txt de mi carpeta Coro Taller en Documentos con la palabra pendiente");

        string next = (string?)said.Rule("file.edit", Descriptor("file.edit"), new JsonObject { ["path"] = "documents/repertorio.txt", ["oldText"] = "uno", ["newText"] = "pendiente" })?.Refusal?["next"] ?? string.Empty;

        Assert.Multiple(() =>
        {
            Assert.That(next, Does.Contain($"call file_edit again with path \"documents/Coro Taller/repertorio.txt\" "
                + $"(it acts in {choir}); any other call of this turn in that folder says it the same way, with a path that "
                + "begins \"documents/Coro Taller\";"));
            // As told, each form runs where the person said.
            Assert.That(said.Rule("file.write", Descriptor("file.write"), new JsonObject { ["path"] = "documents/Coro Taller/repertorio.txt", ["text"] = "pendiente" }), Is.Null);
            Assert.That(said.Rule("file.edit", Descriptor("file.edit"), new JsonObject { ["path"] = "documents/Coro Taller/repertorio.txt", ["oldText"] = "uno", ["newText"] = "pendiente" }), Is.Null);
        });
    }

    // Holdout v6 V6E058, V6E062 and V6E055: the folder of a request is left unsaid in the next one («uy, me equivoqué de
    // año, era fotos_2026»; «ábreme horario.txt que está ahí»; «que diga regar las orquídeas»), and the call acted in the
    // home folder: fotos_2026 beside BAXY-bench, «no encontré horario.txt», an edit refused after an 8 s walk of the home
    // folder. A turn whose words name no folder is ruled by the folders the person's previous request named: a call that
    // would act outside them is refused once with the call that names them; the same call again runs as written. A read
    // is not routed there (only the words of its own turn route a read), and a turn that names a folder is its own.
    [Test]
    public void ATurnThatNamesNoFolderKeepsTheFolderOfThePreviousRequest()
    {
        Directory.CreateDirectory(Path.Combine(_home, "taller-bench"));
        var said = new SaidFolders(Known);
        said.Heard("haz la carpeta fotos_2025 en taller-bench");
        said.Heard("uy, me equivoqué de año, era fotos_2026");
        var made = new JsonObject { ["path"] = "home/fotos_2026" };
        var opened = new JsonObject { ["path"] = "home/horario.txt" };

        SaidFolders.Ruling? first = said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"), made);
        SaidFolders.Ruling? again = said.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"), made);
        SaidFolders.Ruling? open = said.Rule("file.open", Descriptor("file.open"), opened);
        SaidFolders.Ruling? read = said.Rule("file.read", Descriptor("file.read"),
            new JsonObject { ["path"] = "home/horario.txt" });

        var named = new SaidFolders(Known);
        named.Heard("haz la carpeta fotos_2025 en taller-bench");
        named.Heard("ahora crea fotos_2026 en el escritorio");
        var cleared = new SaidFolders(Known);
        cleared.Heard("haz la carpeta fotos_2025 en taller-bench");
        cleared.Clear();
        cleared.Heard("uy, me equivoqué de año, era fotos_2026");

        Assert.Multiple(() =>
        {
            string next = (string?)first?.Refusal?["next"] ?? string.Empty;
            Assert.That(next, Does.StartWith("nothing ran, and no limit of BAXY's stopped it: the person's previous request named «taller-bench»"));
            Assert.That(next, Does.Contain(
                "call filesystem_create_directory again with path \"home/taller-bench/fotos_2026\""));
            Assert.That(again?.Refusal, Is.Null);
            Assert.That(again?.Note, Does.Contain("outside it, as it was written"));
            Assert.That((string?)open?.Refusal?["next"], Does.Contain("call file_open again with path \"home/taller-bench/horario.txt\""));
            Assert.That(read, Is.Null);
            Assert.That(named.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"),
                new JsonObject { ["path"] = "desktop/fotos_2026" }), Is.Null);
            Assert.That(cleared.Rule("filesystem.create.directory", Descriptor("filesystem.create.directory"), made), Is.Null);
        });
    }

    // Vivo 1.5.11e (notebook): a request named Documents; the next, «abre la presentación de la charla y ponla en pantalla
    // completa», named no folder, and four file_open of the presentation found on the Desktop were refused as outside
    // Documents, each told to open a Documents file that does not exist. The previous request's folder is an inference: an
    // opening of what exists, where that folder holds nothing of its name, runs as written. What is said in this request,
    // a file that is not there, a previous folder that holds one of that name and a write or a delete stay ruled.
    [Test]
    public void AnOpeningOfWhatExistsElsewhereIsNotRuledByAPreviousFolderThatHoldsNothingOfItsName()
    {
        string folder = Path.Combine(_home, "Desktop", "exposicion-final");
        Directory.CreateDirectory(folder);
        string deck = Path.Combine(folder, "presentacion.pptx");
        File.WriteAllText(deck, "pptx");
        SaidFolders Said()
        {
            var said = new SaidFolders(Known);
            said.Heard("guarda la lista del súper en documentos");
            said.Heard("Abre la presentación de la charla y ponla en pantalla completa");
            return said;
        }

        SaidFolders.Ruling? opened = Said().Rule("file.open", Descriptor("file.open"),
            new JsonObject { ["path"] = deck, ["foreground"] = true });
        SaidFolders.Ruling? missing = Said().Rule("file.open", Descriptor("file.open"),
            new JsonObject { ["path"] = Path.Combine(_home, "presentacion.pptx") });
        SaidFolders.Ruling? written = Said().Rule("file.write", Descriptor("file.write"),
            new JsonObject { ["path"] = deck, ["text"] = "x" });
        SaidFolders.Ruling? trashed = Said().Rule("filesystem.known.trash.named", Descriptor("filesystem.known.trash.named"),
            new JsonObject { ["path"] = deck });
        File.WriteAllText(Path.Combine(_home, "Documents", "presentacion.pptx"), "otra");
        SaidFolders.Ruling? held = Said().Rule("file.open", Descriptor("file.open"), new JsonObject { ["path"] = deck });

        Assert.Multiple(() =>
        {
            Assert.That(Shown(opened), Is.Null);
            Assert.That((string?)missing?.Refusal?["error"], Is.EqualTo(SaidFolders.LeftOut));
            Assert.That((string?)written?.Refusal?["error"], Is.EqualTo(SaidFolders.LeftOut));
            Assert.That((string?)trashed?.Refusal?["error"], Is.EqualTo(SaidFolders.LeftOut));
            Assert.That((string?)held?.Refusal?["next"], Does.Contain("documents/presentacion.pptx"));
        });
    }

    // Revisión de nb-w11-multi: words that name a place that is no folder by its name (their home folder, BAXY's working
    // folder) are a place of their own: the previous request's folder does not rule them. A write in the home folder for
    // «en mi carpeta de usuario» was refused with the call that writes it in the previous request's folder.
    [TestCase("guarda recados.txt en mi carpeta de usuario que diga pan", "file.write")]
    [TestCase("guarda recados.txt en tu carpeta de trabajo que diga pan", "filesystem.create.directory")]
    [TestCase("guarda recados.txt en la carpeta de baxy que diga pan", "filesystem.create.directory")]
    public void ATurnThatNamesAPlaceThatIsNoFolderByItsNameIsNotRuledByThePreviousRequest(string words, string operation)
    {
        Directory.CreateDirectory(Path.Combine(_home, "taller-bench"));
        var said = new SaidFolders(Known);
        said.Heard("haz la carpeta fotos_2025 en taller-bench");
        said.Heard(words);
        var call = new JsonObject { ["path"] = "recados.txt" };
        if (operation == "file.write")
            call["text"] = "pan";

        Assert.That(said.Rule(operation, Descriptor(operation), call)?.Refusal, Is.Null);
    }

    // FILE3 (RVQ15 A1): the home folder is the place of a call only when its path says so by its form («home/», «~», the
    // whole path), never because the person's words hold «home» or «mi usuario» (a file called home.txt, a Steam user).
    // FILE2 routed a name alone to the home folder when those words were anywhere in the request, and told the model «the
    // person named their home folder» when they had not: a word list deciding the place of a write. A name alone is
    // refused by the tool (FILE1) with the folders it takes, and the model asks or writes the folder; nothing is routed
    // here and the result carries no note.
    [TestCase("crea home.txt con pan dentro", "file.write", "home.txt")]
    [TestCase("apunta mi usuario de Steam en notas.txt", "file.write", "notas.txt")]
    [TestCase("guarda home-cinema.txt con la lista de pelis", "file.write", "home-cinema.txt")]
    [TestCase("crea la carpeta home en el escritorio", "filesystem.create.directory", "home")]
    [TestCase("guarda recados.txt en mi carpeta de usuario que diga pan", "file.write", "recados.txt")]
    [TestCase("crea la carpeta recados en mi carpeta de usuario", "filesystem.create.directory", "recados/")]
    public void AHomeWordInThePersonsWordsDoesNotRouteANameAloneToTheHomeFolder(string words, string operation, string path)
    {
        var said = new SaidFolders(Known);
        said.Heard(words);
        var call = new JsonObject { ["path"] = path };
        if (operation == "file.write")
            call["text"] = "pan";

        SaidFolders.Ruling? ruling = said.Rule(operation, Descriptor(operation), call);

        Assert.Multiple(() =>
        {
            Assert.That(ruling?.Note, Is.Null, "no note: the person named no home folder by the path");
            Assert.That((string?)(ruling?.Arguments ?? call)["path"], Is.EqualTo(path), "the path is not rewritten");
            Assert.That((string?)call["path"], Is.EqualTo(path));
        });
    }

    // FILE3: the home folder named by the form of the path is written there as it was (the tool takes «~» and the whole
    // path), and the App adds nothing to the call.
    [TestCase("~\\notas.txt")]
    [TestCase("~/notas.txt")]
    [TestCase("home/notas.txt")]
    [TestCase("%USERPROFILE%\\notas.txt")]
    public void TheHomeFolderNamedByTheFormOfThePathIsNotRewrittenNorNoted(string path)
    {
        var said = new SaidFolders(Known);
        said.Heard("apunta mi usuario de Steam en notas.txt");
        var call = new JsonObject { ["path"] = path, ["text"] = "pan" };

        SaidFolders.Ruling? ruling = said.Rule("file.write", Descriptor("file.write"), call);

        Assert.That(ruling is null || (ruling.Note is null && (string?)ruling.Arguments["path"] == path), Is.True);
    }

    // FILE3: the whole path of the home folder, said or written, is where it is.
    [Test]
    public void TheWholePathOfTheHomeFolderIsNotRewrittenNorNoted()
    {
        var said = new SaidFolders(Known);
        said.Heard("apunta mi usuario de Steam en notas.txt");
        string whole = Path.Combine(_home, "notas.txt");
        var call = new JsonObject { ["path"] = whole, ["text"] = "pan" };

        SaidFolders.Ruling? ruling = said.Rule("file.write", Descriptor("file.write"), call);

        Assert.That(ruling is null || (ruling.Note is null && (string?)ruling.Arguments["path"] == whole), Is.True);
    }

    // FILE2: what is not changed: no home folder said (the call goes on as the model wrote it, to be refused as a name
    // alone), a path that already names a folder, a read.
    [TestCase("guarda recados.txt que diga pan", "file.write", "recados.txt")]
    [TestCase("guarda recados.txt en mi carpeta de usuario que diga pan", "file.write", "documentos/recados.txt")]
    [TestCase("guarda recados.txt en mi carpeta de usuario que diga pan", "file.write", "home/recados.txt")]
    [TestCase("guarda recados.txt en mi carpeta de usuario que diga pan", "file.write", "~/recados.txt")]
    public void AnythingElseThanANameAloneWithTheHomeFolderSaidIsNotRouted(string words, string operation, string path)
    {
        var said = new SaidFolders(Known);
        said.Heard(words);
        var call = new JsonObject { ["path"] = path, ["text"] = "pan" };

        SaidFolders.Ruling? ruling = said.Rule(operation, Descriptor(operation), call);

        Assert.That(ruling is null || (string?)ruling.Arguments["path"] == path, Is.True);
    }

    // Cosecha 03-11 F15: asked for Descargas, the name alone was typed in «Guardar como», open in the application's own
    // folder, and the file went there. Typed into the name field of a dialog a look showed outside the folder named, a
    // name alone is refused before it is typed with the call that types the whole path; the same call again runs, and
    // a whole path, the dialog already in that folder, another field or no folder named run as written.
    [Test]
    public void ANameAloneTypedInAFileDialogOutsideTheFolderNamedIsRefusedWithTheWholePath()
    {
        const string Program = @"C:\Program Files\Editor Libre";
        string downloads = Path.Combine(_home, "Downloads");
        static System.Text.Json.JsonElement Look(string folder) => System.Text.Json.JsonDocument.Parse(
            new JsonObject
            {
                ["version"] = 2,
                ["window"] = new JsonObject
                {
                    ["title"] = "Guardar como", ["hwnd"] = 7001,
                    ["fileDialog"] = new JsonObject { ["folder"] = folder, ["name"] = "", ["nameIndex"] = 12, ["accept"] = "Guardar" },
                },
            }.ToJsonString()).RootElement.Clone();
        static JsonObject Typing(string text, int index = 12) =>
            new() { ["window"] = 7001, ["index"] = index, ["text"] = text };
        ProductOperationDescriptor type = Descriptor("input.text.type");

        SaidFolders said = Heard("déjalo en Descargas, por favor");
        said.Saw(Look(Program));
        SaidFolders.Ruling? first = said.Rule("input.text.type", type, Typing("notas.py"));
        SaidFolders.Ruling? again = said.Rule("input.text.type", type, Typing("notas.py"));
        SaidFolders.Ruling? whole = said.Rule("input.text.type", type, Typing(Path.Combine(downloads, "otro.py")));
        SaidFolders.Ruling? other = said.Rule("input.text.type", type, Typing("nuevo.py", index: 3));
        SaidFolders there = Heard("guárdalo en descargas");
        there.Saw(Look(downloads));
        SaidFolders nowhere = Heard("guárdalo como notas.py");
        nowhere.Saw(Look(Program));

        Assert.Multiple(() =>
        {
            Assert.That(first?.Refusal, Is.Not.Null);
            Assert.That((string?)first!.Refusal!["error"], Is.EqualTo(SaidFolders.LeftOut));
            Assert.That((string?)first.Refusal["next"], Does.StartWith("input_text_type {\"window\":7001,\"index\":12,"
                + "\"text\":" + System.Text.Json.JsonSerializer.Serialize(Path.Combine(downloads, "notas.py"),
                    SaidFolders.AsWritten) + "} writes the whole path in the dialog's name field"));
            Assert.That((string?)first.Refusal["next"], Does.Contain($"would save or open it in {Program}, the folder"));
            Assert.That(again, Is.Null);
            Assert.That(whole, Is.Null);
            Assert.That(other, Is.Null);
            Assert.That(there.Rule("input.text.type", type, Typing("notas.py")), Is.Null);
            Assert.That(nowhere.Rule("input.text.type", type, Typing("notas.py")), Is.Null);
        });
    }

    // Encargo 82 (vivo del 81, «Guardar como» 1/4): the name typed without an index goes into the dialog's name field too
    // (the receipt said intoField:"file_name"), and the guard, which read only a call with the field's index, let it through.
    [Test]
    public void A_name_typed_without_an_index_into_the_dialog_a_look_showed_is_refused_like_one_with_it()
    {
        string downloads = Path.Combine(_home, "Downloads");
        Directory.CreateDirectory(downloads);
        string program = Path.Combine(_home, "Programa");
        static System.Text.Json.JsonElement Look(string folder) => System.Text.Json.JsonDocument.Parse(
            new JsonObject
            {
                ["version"] = 2,
                ["window"] = new JsonObject
                {
                    ["title"] = "Guardar como", ["hwnd"] = 7001,
                    ["fileDialog"] = new JsonObject { ["folder"] = folder, ["name"] = "", ["nameIndex"] = 12, ["accept"] = "Guardar" },
                },
            }.ToJsonString()).RootElement.Clone();
        static System.Text.Json.JsonElement Result(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();
        ProductOperationDescriptor type = Descriptor("input.text.type");
        string typed = System.Text.Json.JsonSerializer.Serialize(Path.Combine(downloads, "notas.py"), SaidFolders.AsWritten);

        SaidFolders windowOnly = Heard("déjalo en Descargas");
        windowOnly.Saw(Look(program));
        SaidFolders.Ruling? byWindow = windowOnly.Rule("input.text.type", type, new JsonObject { ["window"] = 7001, ["text"] = "notas.py" });
        SaidFolders.Ruling? again = windowOnly.Rule("input.text.type", type, new JsonObject { ["window"] = 7001, ["text"] = "notas.py" });
        SaidFolders.Ruling? otherWindow = windowOnly.Rule("input.text.type", type, new JsonObject { ["window"] = 7002, ["text"] = "otro.py" });

        SaidFolders textOnly = Heard("déjalo en Descargas");
        textOnly.Saw(Look(program));
        SaidFolders.Ruling? lastLook = textOnly.Rule("input.text.type", type, new JsonObject { ["text"] = "notas.py" });

        // A dialog that closed, or a later look at a window that is no dialog, is not where a text without a window goes.
        SaidFolders closed = Heard("déjalo en Descargas");
        closed.Saw(Look(program));
        closed.Saw(Result("""{"name":"Guardar","fileDialog":{"closed":true,"path":"C:/otra/notas.py","exists":true}}"""));
        SaidFolders lookedAway = Heard("déjalo en Descargas");
        lookedAway.Saw(Look(program));
        lookedAway.Saw(Result("""{"version":2,"window":{"title":"notas.py: Bloc de notas","hwnd":7003}}"""));

        Assert.Multiple(() =>
        {
            Assert.That((string?)byWindow?.Refusal?["error"], Is.EqualTo(SaidFolders.LeftOut));
            Assert.That((string?)byWindow?.Refusal?["next"], Does.StartWith("input_text_type {\"window\":7001,\"text\":" + typed + "} writes the whole path"));
            Assert.That(again, Is.Null, "the same call written again runs as written");
            Assert.That(otherWindow, Is.Null, "a window no look showed as a dialog");
            Assert.That((string?)lastLook?.Refusal?["next"], Does.StartWith("input_text_type {\"text\":" + typed + "} writes the whole path"));
            Assert.That(closed.Rule("input.text.type", type, new JsonObject { ["text"] = "hola" }), Is.Null);
            Assert.That(lookedAway.Rule("input.text.type", type, new JsonObject { ["text"] = "hola" }), Is.Null);
        });
    }

    private SaidFolders Heard(string words)
    {
        var said = new SaidFolders(Known);
        said.Heard(words);
        return said;
    }

    private string? Known(string label) => label switch
    {
        "home" => _home,
        "desktop" => Path.Combine(_home, "Desktop"),
        "documents" => Path.Combine(_home, "Documents"),
        "downloads" => Path.Combine(_home, "Downloads"),
        "pictures" => Path.Combine(_home, "Pictures"),
        _ => null,
    };

    private static ProductOperationDescriptor Descriptor(string operation) =>
        ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) && descriptor is not null
            ? descriptor
            : throw new AssertionException("no " + operation);

    // AVIS9 (supervisor 28-11 10:12, retoque 1): Foresee, asked before a call is sent so that no notice is asked for a call
    // that does not run, gives the ruling Rule gives next and remembers nothing: a write that leaves out the folder named
    // and a Word document for it are refused, a folder's name spelled otherwise too, a search of the working folder runs
    // as file.find there and a read is routed there, and a name alone typed in a «Guardar como» open in another folder is
    // refused; written again, each runs as Rule then lets it. A write inside the folder named is ruled by neither.
    [TestCase("guarda en {home}\\banco-local un archivo recados.txt que diga: comprar pan", "file.write",
        """{"path":"home/recados.txt","text":"comprar pan"}""", "refused")]
    [TestCase("guarda en {home}\\banco-local un archivo recados.txt que diga: comprar pan", "file.write",
        """{"path":"banco-local/recados.txt","text":"comprar pan"}""", "none")]
    [TestCase("necesito un Word que diga revisar el inventario y que quede en banco-local con el nombre pendientes",
        "office.document.create", """{"format":"docx","title":"Inventario","paragraphs":["revisar el inventario"]}""", "refused")]
    [TestCase("en documentos crea una carpeta que se llame viaje chiloé 2027 y adentro un archivo",
        "filesystem.create.directory", """{"path":"documents/viaje_chiloe_2027"}""", "refused")]
    [TestCase("busca el contrato en mis descargas", "filesystem.search", """{"query":"contrato"}""", "file.find")]
    [TestCase("¿qué archivo pesa más dentro de banco-local, en mi carpeta de usuario?", "file.find",
        """{"path":"home","order":"size"}""", "routed")]
    [TestCase("déjalo en Descargas, por favor", "input.text.type", """{"window":7001,"index":12,"text":"notas.py"}""",
        "refused", true)]
    public void ForeseeGivesTheRulingRuleGivesNextAndRemembersNothing(string words, string operation, string arguments,
        string first, bool dialog = false)
    {
        SaidFolders said = Heard(words.Replace("{home}", _home, StringComparison.Ordinal));
        if (dialog)
        {
            said.Saw(System.Text.Json.JsonDocument.Parse("""
                {"version":2,"window":{"title":"Guardar como","hwnd":7001,
                 "fileDialog":{"folder":"C:\\Program Files\\Editor Libre","name":"","nameIndex":12,"accept":"Guardar"}}}
                """).RootElement.Clone());
        }

        ProductOperationDescriptor descriptor = Descriptor(operation);
        JsonObject call = JsonNode.Parse(arguments)!.AsObject();

        SaidFolders.Ruling? before = said.Foresee(operation, descriptor, call);
        string? foreseen = Shown(before);
        string? foreseenTwice = Shown(said.Foresee(operation, descriptor, call));
        string? ruled = Shown(said.Rule(operation, descriptor, call));
        string? foreseenAgain = Shown(said.Foresee(operation, descriptor, call));
        string? ruledAgain = Shown(said.Rule(operation, descriptor, call));

        Assert.Multiple(() =>
        {
            Assert.That(before is null ? "none" : before.Refusal is not null ? "refused" : before.Operation ?? "routed",
                Is.EqualTo(first));
            Assert.That(foreseen, Is.EqualTo(ruled));
            Assert.That(foreseenTwice, Is.EqualTo(ruled));
            Assert.That(foreseenAgain, Is.EqualTo(ruledAgain));
        });
    }

    // D2AC, AVIS9 (SUPERVISOR_1759 §3; INFORME_RV158D_PC §B.3): one test per rule of SaidFolders that WaitsForTheYes foresees
    // (Foresee): the same words and state, the call sent through NetworkEgress.Unsaid with the open windows present first
    // (the order of ExecuteAsync: it must not send the call back, or Rule is never reached), and then Foresee against Rule,
    // which must give the same ruling, in the same shape (refused, or run as another call), and then, with what Rule told
    // once, the same again. A call Foresee says is sent back or run as another that Rule then runs as written would run with
    // no notice asked.
    private (string? Foreseen, string? Ruled, (string? Foreseen, string? Ruled) Again, string? Egress) ForeseenAndRuled(string words, string operation,
        string arguments, bool dialog = false)
    {
        words = words.Replace("{home}", _home, StringComparison.Ordinal);
        SaidFolders said = Heard(words);
        if (dialog)
        {
            said.Saw(System.Text.Json.JsonDocument.Parse("""
                {"version":2,"window":{"title":"Guardar como","hwnd":7001,
                 "fileDialog":{"folder":"C:\\Program Files\\Editor Libre","name":"","nameIndex":12,"accept":"Guardar"}}}
                """).RootElement.Clone());
        }

        var egress = new NetworkEgress();
        egress.Heard(words);
        ProductOperationDescriptor descriptor = Descriptor(operation);
        JsonObject call = JsonNode.Parse(arguments)!.AsObject();

        string? egressSays = egress.Unsaid(operation, call, () => egress.Named([("Calculadora", "calc")]))?.Code;
        string? foreseen = Shown(said.Foresee(operation, descriptor, call));
        string? ruled = Shown(said.Rule(operation, descriptor, call));
        string? foreseenAgain = Shown(said.Foresee(operation, descriptor, call));
        string? ruledAgain = Shown(said.Rule(operation, descriptor, call));
        return (foreseen, ruled, (foreseenAgain, ruledAgain), egressSays);
    }

    [TestCase("en documentos crea una carpeta que se llame viaje chiloé 2027 y adentro un archivo",
        "filesystem.create.directory", """{"path":"documents/viaje_chiloe_2027"}""", true)]
    [TestCase("en documentos crea una carpeta que se llame viaje_chiloe_2027 y adentro un archivo",
        "filesystem.create.directory", """{"path":"documents/viaje_chiloe_2027"}""", false)]
    public void AvisoNueve_SaidFoldersNameAsSaidIsForeseenAsItIs(string words, string operation, string arguments, bool sentBack)
    {
        (string? foreseen, string? ruled, (string? Foreseen, string? Ruled) again, string? egress) = ForeseenAndRuled(words, operation, arguments);

        Assert.Multiple(() =>
        {
            Assert.That(egress, Is.Null, "Unsaid, with the windows present, lets the call reach SaidFolders");
            Assert.That(ruled is not null, Is.EqualTo(sentBack));
            Assert.That(foreseen, Is.EqualTo(ruled));
            Assert.That(again, Is.EqualTo(((string?)null, (string?)null)), "told once: the same call again is as written");
        });
    }

    [TestCase("déjalo en Descargas, por favor", "input.text.type", """{"window":7001,"index":12,"text":"notas.py"}""", true, true)]
    [TestCase("déjalo en Descargas, por favor", "input.text.type", """{"window":7001,"index":12,"text":"notas.py"}""", false,
        false)]
    public void AvisoNueve_SaidFoldersDialogNameIsForeseenAsItIs(string words, string operation, string arguments, bool dialog,
        bool sentBack)
    {
        (string? foreseen, string? ruled, (string? Foreseen, string? Ruled) again, string? egress) = ForeseenAndRuled(words, operation, arguments, dialog);

        Assert.Multiple(() =>
        {
            Assert.That(egress, Is.Null, "Unsaid, with the windows present, lets the call reach SaidFolders");
            Assert.That(ruled is not null, Is.EqualTo(sentBack));
            Assert.That(foreseen, Is.EqualTo(ruled));
            Assert.That(again, Is.EqualTo(((string?)null, (string?)null)), "told once: the same call again is as written");
        });
    }

    [TestCase("necesito un Word que diga revisar el inventario y que quede en banco-local con el nombre pendientes",
        "office.document.create", """{"format":"docx","title":"Inventario","paragraphs":["revisar el inventario"]}""", true)]
    [TestCase("necesito un Word que diga revisar el inventario", "office.document.create",
        """{"format":"docx","title":"Inventario","paragraphs":["revisar el inventario"]}""", false)]
    public void AvisoNueve_SaidFoldersDocumentPlaceIsForeseenAsItIs(string words, string operation, string arguments,
        bool sentBack)
    {
        (string? foreseen, string? ruled, (string? Foreseen, string? Ruled) again, string? egress) = ForeseenAndRuled(words, operation, arguments);

        Assert.Multiple(() =>
        {
            Assert.That(egress, Is.Null, "Unsaid, with the windows present, lets the call reach SaidFolders");
            Assert.That(ruled is not null, Is.EqualTo(sentBack));
            Assert.That(foreseen, Is.EqualTo(ruled));
            Assert.That(again, Is.EqualTo(((string?)null, (string?)null)), "told once: the same call again is as written");
        });
    }

    // Beyond the three of the order of Rule: the rule of the folder said (a call that leaves it out; a search of the working
    // folder run as file.find there), the one AVIS9 was made for.
    [TestCase("guarda en {home}\\banco-local un archivo recados.txt que diga: comprar pan", "file.write",
        """{"path":"home/recados.txt","text":"comprar pan"}""", true)]
    [TestCase("guarda en {home}\\banco-local un archivo recados.txt que diga: comprar pan", "file.write",
        """{"path":"banco-local/recados.txt","text":"comprar pan"}""", false)]
    [TestCase("busca el contrato en mis descargas", "filesystem.search", """{"query":"contrato"}""", true)]
    public void AvisoNueve_SaidFoldersFolderSaidIsForeseenAsItIs(string words, string operation, string arguments, bool changes)
    {
        (string? foreseen, string? ruled, (string? Foreseen, string? Ruled) again, string? egress) = ForeseenAndRuled(words, operation, arguments);

        Assert.Multiple(() =>
        {
            Assert.That(egress, Is.Null, "Unsaid, with the windows present, lets the call reach SaidFolders");
            Assert.That(ruled is not null, Is.EqualTo(changes));
            Assert.That(foreseen, Is.EqualTo(ruled));
            Assert.That(again.Foreseen, Is.EqualTo(again.Ruled), "the same call again: foreseen as ruled");
        });
    }

    // A ruling as text: what runs (or the refusal), its note and the call it runs as.
    private static string? Shown(SaidFolders.Ruling? ruling) => ruling is null ? null
        : string.Join(" | ", ruling.Arguments.ToJsonString(), ruling.Note ?? "-", ruling.Refusal?.ToJsonString() ?? "-",
            ruling.Operation ?? "-");
}
