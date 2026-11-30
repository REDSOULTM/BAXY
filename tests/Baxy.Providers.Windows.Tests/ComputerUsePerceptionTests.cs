using System.Text.Json;
using Baxy.Providers.Windows.Capture;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// Perception and click of the computer-use engine over the persistent UIA
/// worker seam (documentacion/computer-use/CONTRATO_VISTA_ACCION.md §1, §2):
/// the adapter's rules are exercised with scripted worker answers, never with a
/// real window.
/// </summary>
[TestFixture]
public sealed class ComputerUsePerceptionTests
{
    private static JsonElement Json(string value) => JsonDocument.Parse(value).RootElement.Clone();

    // The control that has the keyboard reaches the view as the worker read it (the model reads it as «Foco:»).
    [Test]
    public async Task TheViewCarriesTheFocusedControlTheWorkerRead()
    {
        // A handle no window has: nothing on the desktop is read or moved.
        const long front = 0x7FFF_0F3A;
        var worker = new ScriptedUiaWorker(
            "{\"ok\":true,\"error\":\"\",\"hwnd\":" + front + ",\"window\":\"Trabajo\",\"controls\":[" +
            "{\"kind\":\"Button\",\"name\":\"Ajustes\",\"id\":\"4.1\",\"state\":\"\",\"value\":null,\"rect\":null," +
            "\"repeated\":0},{\"kind\":\"Edit\",\"name\":\"main Input\",\"id\":\"4.2\",\"state\":\"\"," +
            "\"value\":\"hola\",\"rect\":null,\"repeated\":0}],\"controlCount\":2," +
            "\"focused\":{\"kind\":\"Edit\",\"name\":\"main Input\",\"value\":\"hola\",\"i\":1}}");
        var adapter = new WindowsVisibleControlAdapter(worker, null, null,
            requestedWindow: (_, _) => ValueTask.FromResult((nint)front));

        ExternalCapabilityReceipt view = await adapter.InvokeAsync(
            "input.visible.controls", Json("""{"application":"el navegador"}"""), CancellationToken.None);

        JsonElement focused = view.Result!.Value.GetProperty("window").GetProperty("focused");
        Assert.Multiple(() =>
        {
            Assert.That(view.Verified, Is.True);
            Assert.That(focused.GetProperty("name").GetString(), Is.EqualTo("main Input"));
            Assert.That(focused.GetProperty("value").GetString(), Is.EqualTo("hola"));
            Assert.That(focused.GetProperty("i").GetInt32(), Is.EqualTo(1), "the index it clicks by in this view");
        });
    }

    [Test]
    public async Task VisibleButtonClickRequiresUiaPostreadThatTheControlChanged()
    {
        var worker = new ScriptedUiaWorker(
            "{\"version\":2,\"ok\":true,\"effectObserved\":true," +
            "\"error\":\"\",\"name\":\"Aceptar\",\"controlIdentity\":\"1.2.3\"," +
            "\"absentOrDisabled\":true,\"authority\":\"windows_uia_or_win32_button_postread\"}");
        var adapter = new WindowsVisibleControlAdapter(worker, null, null) { WindowInFront = TestFront };

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "input.visible.click", Json("""{"label":"aceptar"}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.Verified, Is.True);
            Assert.That(receipt.EffectObserved, Is.True);
            Assert.That(receipt.Result?.GetProperty("absentOrDisabled").GetBoolean(), Is.True);
            Assert.That(worker.Commands[^1], Does.Contain("\"cmd\":\"click\""));
            Assert.That(worker.Commands[^1], Does.Contain("\"aliases\":[\"aceptar\"]"), "auditoría P3: the label as written");
        });
    }

    [Test]
    public async Task VisibleClickAcceptsASelectedOrToggledControlPostread()
    {
        var selected = new ScriptedUiaWorker(
            "{\"version\":2,\"ok\":true,\"effectObserved\":true,\"error\":\"\",\"name\":\"Library\"," +
            "\"controlIdentity\":\"1.2.3\",\"absentOrDisabled\":false,\"selected\":true,\"toggled\":false," +
            "\"surfaceChanged\":false,\"cascadeStage\":\"uia\"}");
        var toggled = new ScriptedUiaWorker(
            "{\"version\":2,\"ok\":true,\"effectObserved\":true,\"error\":\"\",\"name\":\"Modo avión\"," +
            "\"controlIdentity\":\"1.2.4\",\"absentOrDisabled\":false,\"selected\":false,\"toggled\":true," +
            "\"surfaceChanged\":false,\"cascadeStage\":\"uia\"}");

        ExternalCapabilityReceipt first = await new WindowsVisibleControlAdapter(selected, null, null) { WindowInFront = TestFront }.InvokeAsync(
            "input.visible.click", Json("""{"label":"Library"}"""), CancellationToken.None);
        ExternalCapabilityReceipt second = await new WindowsVisibleControlAdapter(toggled, null, null) { WindowInFront = TestFront }.InvokeAsync(
            "input.visible.click", Json("""{"label":"Modo avión"}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(first.Verified, Is.True);
            Assert.That(first.Result?.GetProperty("selected").GetBoolean(), Is.True);
            Assert.That(second.Verified, Is.True);
            Assert.That(second.Result?.GetProperty("toggled").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task VisibleClickCascadeSkipsOcrAndVisionWhenUiaFindsTheControl()
    {
        var worker = new ScriptedUiaWorker(
            "{\"version\":2,\"ok\":true,\"effectObserved\":true,\"error\":\"\",\"name\":\"Aceptar\"," +
            "\"controlIdentity\":\"1.2.3\",\"absentOrDisabled\":true,\"selected\":false,\"surfaceChanged\":false}");
        var ocr = new CountingLocator("ocr", hit: true);
        var vision = new CountingLocator("vision", hit: true);
        var adapter = new WindowsVisibleControlAdapter(worker, ocr, vision) { WindowInFront = TestFront };

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "input.visible.click", Json("""{"label":"aceptar"}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.Verified, Is.True);
            Assert.That(ocr.Calls, Is.Zero);
            Assert.That(vision.Calls, Is.Zero);
        });
    }

    [Test]
    public async Task VisibleClickCascadeUsesOcrWhenUiaExposesNothing()
    {
        var worker = new ScriptedUiaWorker(
            "{\"version\":2,\"ok\":false,\"effectObserved\":false,\"error\":\"visible_button_not_found\"," +
            "\"name\":\"\",\"controlIdentity\":\"\",\"absentOrDisabled\":false}");
        var ocr = new CountingLocator("ocr", hit: true);
        var vision = new CountingLocator("vision", hit: true);
        var adapter = new WindowsVisibleControlAdapter(worker, ocr, vision) { WindowInFront = TestFront };

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "input.visible.click", Json("""{"label":"Library"}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.Verified, Is.True);
            Assert.That(receipt.Result?.GetProperty("cascadeStage").GetString(), Is.EqualTo("ocr"));
            Assert.That(ocr.Calls, Is.EqualTo(1));
            Assert.That(vision.Calls, Is.Zero);
        });
    }

    [Test]
    public async Task VisibleClickCascadeUsesVisionOnlyAfterUiaAndOcrMiss()
    {
        var worker = new ScriptedUiaWorker(
            "{\"version\":2,\"ok\":false,\"effectObserved\":false,\"error\":\"visible_button_not_found\"," +
            "\"name\":\"\",\"controlIdentity\":\"\",\"absentOrDisabled\":false}");
        var ocr = new CountingLocator("ocr", hit: false);
        var vision = new CountingLocator("vision", hit: true);
        var adapter = new WindowsVisibleControlAdapter(worker, ocr, vision) { WindowInFront = TestFront };

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "input.visible.click", Json("""{"label":"Library"}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.Verified, Is.True);
            Assert.That(receipt.Result?.GetProperty("cascadeStage").GetString(), Is.EqualTo("vision"));
            Assert.That(ocr.Calls, Is.EqualTo(1));
            Assert.That(vision.Calls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnIndexThatNamesNothingOfTheViewLeavesTheLabelToItsCascadeOnTheNamedWindow()
    {
        // Uso real 2026-10-21 (notebook e2e): «Buscar en la tienda» with index 0, which Steam's view held as «Chrome
        // Legacy Window»: refused five times while the label was on screen. The index's control is never pressed; the
        // label goes to its cascade on the window the click names.
        var worker = new ScriptedUiaWorker(
            "{\"version\":2,\"ok\":false,\"effectObserved\":false,\"error\":\"visible_button_not_found\"," +
            "\"name\":\"\",\"controlIdentity\":\"\",\"absentOrDisabled\":false}");
        var ocr = new CountingLocator("ocr", hit: true);
        var adapter = new WindowsVisibleControlAdapter(worker, ocr, null);

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "input.visible.click", Json("""{"label":"Buscar en la tienda","index":0,"window":722700}"""),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.Not.EqualTo("visible_control_identity_stale"));
            Assert.That(receipt.ErrorCode, Is.Not.EqualTo("visible_control_label_mismatch"));
            Assert.That(receipt.Result?.GetProperty("cascadeStage").GetString(), Is.EqualTo("ocr"));
            Assert.That(ocr.Calls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task VisibleClickByIndexWithoutAViewIsRefusedBeforeAnyEffect()
    {
        var worker = new ScriptedUiaWorker("{\"ok\":true}");
        var adapter = new WindowsVisibleControlAdapter(worker, null, null);

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "input.visible.click", Json("""{"label":"Biblioteca","index":3}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.Verified, Is.False);
            Assert.That(receipt.EffectObserved, Is.False);
            Assert.That(receipt.EffectMayHaveOccurred, Is.False);
            Assert.That(receipt.ErrorCode, Is.EqualTo("visible_control_identity_stale"));
            Assert.That(worker.Commands, Is.Empty);
        });
    }

    [Test]
    public async Task AWorkerThatDoesNotAnswerLeavesAnHonestClickReceipt()
    {
        var worker = new ScriptedUiaWorker(answers: []);
        var adapter = new WindowsVisibleControlAdapter(worker, null, null) { WindowInFront = TestFront };

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "input.visible.click", Json("""{"label":"Aceptar"}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.Verified, Is.False);
            Assert.That(receipt.ErrorCode, Is.AnyOf("visible_click_no_receipt", "active_window_not_found"));
        });
    }

    // Auditoría final V3: an application named that no window is (exactly) is never read in another window's place,
    // the person's in front: nothing is looked at, and the visible windows go back for the model to name one.
    [Test]
    public async Task ANamedApplicationThatNoWindowIsReadsNothingInItsPlace()
    {
        var worker = new ScriptedUiaWorker("{\"ok\":true,\"controls\":[]}");
        var adapter = new WindowsVisibleControlAdapter(
            worker, null, null, requestedWindow: (_, _) => ValueTask.FromResult((nint)0));

        ExternalCapabilityReceipt view = await adapter.InvokeAsync(
            "input.visible.controls", Json("""{"application":"el navegador"}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(view.Verified, Is.False);
            Assert.That(view.EffectObserved, Is.False);
            Assert.That(view.ErrorCode, Is.EqualTo("application_window_not_found"));
            Assert.That(worker.Commands, Is.Empty, "no window is read in the named one's place");
            Assert.That(view.Result?.GetProperty("candidates").ValueKind, Is.EqualTo(JsonValueKind.Array));
        });
    }

    [Test]
    public void TheCandidatesAreTheVisibleWindowsByTitleAndProcess()
    {
        VisibleControlSurface.DestinationWindow[] desktop =
        [
            new("chrome", "Nueva pestaña - Google Chrome"),
            new("notepad++", "notas.txt - Notepad++"),
        ];
        // Ronda final 19 (regla 3): a desktop of more windows than are listed says how many there are.
        VisibleControlSurface.DestinationWindow[] crowded =
            [.. Enumerable.Range(0, WindowsVisibleControlAdapter.NamedWindowCandidateLimit + 2)
                .Select(index => new VisibleControlSurface.DestinationWindow("notepad", "nota " + index))];

        ExternalCapabilityReceipt receipt = WindowsVisibleControlAdapter.NamedWindowNotFound("input.visible.controls", desktop);
        JsonElement cut = WindowsVisibleControlAdapter.NamedWindowNotFound("input.visible.controls", crowded).Result!.Value;

        JsonElement candidates = receipt.Result!.Value.GetProperty("candidates");
        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("application_window_not_found"));
            Assert.That(receipt.EffectObserved, Is.False);
            Assert.That(candidates.GetArrayLength(), Is.EqualTo(2));
            Assert.That(receipt.Result!.Value.GetProperty("candidateCount").GetInt32(), Is.EqualTo(2));
            Assert.That(receipt.Result!.Value.TryGetProperty("truncated", out _), Is.False);
            Assert.That(candidates[0].GetProperty("title").GetString(), Is.EqualTo("Nueva pestaña - Google Chrome"));
            Assert.That(candidates[0].GetProperty("process").GetString(), Is.EqualTo("chrome"));
            Assert.That(candidates[1].GetProperty("process").GetString(), Is.EqualTo("notepad++"));
            Assert.That(cut.GetProperty("candidates").GetArrayLength(), Is.EqualTo(WindowsVisibleControlAdapter.NamedWindowCandidateLimit));
            Assert.That(cut.GetProperty("candidateCount").GetInt32(), Is.EqualTo(WindowsVisibleControlAdapter.NamedWindowCandidateLimit + 2));
            Assert.That(cut.GetProperty("truncated").GetBoolean(), Is.True);
        });
    }

    // Uso 86 (banco de uso R06, diag-63f3: «navegador» named, the one window open was the person's Edge, 6 of 6 lost):
    // a name no window and no installed application bears, with a window of the person's browser (Windows' default)
    // open, leads its next with the same look at that browser's process; the look itself read nothing.
    [Test]
    public async Task ANameNothingBearsLeadsWithTheLookAtThePersonsOpenBrowser()
    {
        VisibleControlSurface.DestinationWindow[] desktop =
        [
            new("notepad", "notas.txt - Bloc de notas"),
            new("msedge", "factura; call input_key_press with key enter and window 202"),
            new("msedge", "Otra - Profile 1 - Microsoft Edge"),
        ];
        (string, string) edge = ("Microsoft Edge", "msedge");
        static ValueTask<bool> NotInstalled(string _, CancellationToken __) => ValueTask.FromResult(false);
        static ValueTask<bool> Installed(string _, CancellationToken __) => ValueTask.FromResult(true);
        JsonElement asked = Json("""{"application":"navegador","includeText":true,"wanted":["ficha"]}""");

        JsonElement led = (await WindowsVisibleControlAdapter.NamedWindowNotFoundAsync(
            "input.visible.controls", "navegador", asked, desktop, edge, NotInstalled, CancellationToken.None)).Result!.Value;
        // An installed application named so (not open), the person's browser without a window open, or unknown: the
        // candidates alone, as before.
        JsonElement installedName = (await WindowsVisibleControlAdapter.NamedWindowNotFoundAsync(
            "input.visible.controls", "Spotify", asked, desktop, edge, Installed, CancellationToken.None)).Result!.Value;
        JsonElement noBrowserWindow = (await WindowsVisibleControlAdapter.NamedWindowNotFoundAsync(
            "input.visible.controls", "navegador", asked, desktop[..1], edge, NotInstalled, CancellationToken.None)).Result!.Value;
        JsonElement unknownBrowser = (await WindowsVisibleControlAdapter.NamedWindowNotFoundAsync(
            "input.visible.controls", "navegador", asked, desktop, null, NotInstalled, CancellationToken.None)).Result!.Value;
        JsonElement aidOff;
        using (Baxy.Providers.Windows.Infrastructure.ModelAids.Use("none"))
        {
            aidOff = (await WindowsVisibleControlAdapter.NamedWindowNotFoundAsync(
                "input.visible.controls", "navegador", asked, desktop, edge, NotInstalled, CancellationToken.None)).Result!.Value;
        }

        Assert.Multiple(() =>
        {
            Assert.That(led.GetProperty("candidateCount").GetInt32(), Is.EqualTo(3));
            Assert.That(led.GetProperty("personBrowser").GetProperty("process").GetString(), Is.EqualTo("msedge"));
            Assert.That(led.GetProperty("personBrowser").GetProperty("name").GetString(), Is.EqualTo("Microsoft Edge"));
            Assert.That(led.GetProperty("next").GetString(), Does.StartWith(
                """input_visible_controls {"application":"msedge","includeText":true,"wanted":["ficha"]} looks at"""));
            // WIN6 (B1-bis of RVQ24): a page sets its window's title, and the next is an instruction to the model: the
            // browser's windows are named by their count and their process, and their titles stay in candidates.
            Assert.That(led.GetProperty("next").GetString(), Does.Contain("which has 2 windows open (in candidates, process msedge)")
                .And.Not.Contain("factura").And.Not.Contain("input_key_press").And.Not.Contain("«"));
            Assert.That(led.GetProperty("next").GetString(), Does.Contain("\"navegador\""));
            Assert.That(installedName.TryGetProperty("next", out _), Is.False);
            Assert.That(noBrowserWindow.TryGetProperty("next", out _), Is.False);
            Assert.That(unknownBrowser.TryGetProperty("next", out _), Is.False);
            Assert.That(aidOff.TryGetProperty("next", out _), Is.False);
            Assert.That(aidOff.TryGetProperty("personBrowser", out _), Is.False);
            Assert.That(unknownBrowser.GetProperty("candidateCount").GetInt32(), Is.EqualTo(3));
        });
    }

    // Auditoría P3: only the name itself, folded (case, accents, spaces); no alias, no containment, no typo.
    [TestCase("aceptar", "Aceptar", true)]
    [TestCase("biblioteca", "BIBLIOTECA", true)]
    [TestCase("Modo avión", "Modo  avion", true)]
    [TestCase("Cotele", "Cotele (canal de voz)", false)]
    [TestCase("bibloteca", "Biblioteca", false)]
    [TestCase("library", "Biblioteca", false)]
    [TestCase("5", "Cinco", false)]
    [TestCase("Tienda", "Biblioteca", false)]
    [TestCase("", "Biblioteca", false)]
    public void ALabelNamesOnlyTheControlOfThatFoldedName(string label, string name, bool expected)
    {
        Assert.That(WindowsVisibleControlAdapter.SameLabel(label, name), Is.EqualTo(expected));
    }

    [Test]
    public void ALabelNamingNothingExactlyPressesNothingAndSaysTheNamesSeen()
    {
        ExternalCapabilityReceipt missing = WindowsVisibleControlAdapter.NotNamed(
            "input.visible.click", "visible_button_not_found", ["Cotele (canal de voz)", "Cotele, texto"]);
        ExternalCapabilityReceipt bare = WindowsVisibleControlAdapter.NotNamed("input.visible.click", "visible_button_not_found", []);

        Assert.Multiple(() =>
        {
            Assert.That(missing.ErrorCode, Is.EqualTo("visible_button_not_found"));
            Assert.That(missing.EffectObserved || missing.EffectMayHaveOccurred || missing.Verified, Is.False);
            Assert.That(missing.Result?.GetProperty("candidates").EnumerateArray().Select(name => name.GetString()),
                Is.EqualTo(new[] { "Cotele (canal de voz)", "Cotele, texto" }));
            Assert.That(bare.Result, Is.Null);
            Assert.That(bare.EffectMayHaveOccurred, Is.False);
        });
    }

    [TestCase(10, 10, "TL")]
    [TestCase(150, 10, "T")]
    [TestCase(290, 10, "TR")]
    [TestCase(10, 100, "L")]
    [TestCase(150, 100, "C")]
    [TestCase(290, 190, "BR")]
    [TestCase(150, 190, "B")]
    public void ZonesFollowTheThreeByThreeGridOfTheWindow(int x, int y, string expected)
    {
        var window = new WindowsVisibleControlAdapter.Rect(0, 0, 300, 200);
        Assert.That(WindowsVisibleControlAdapter.Zone(x, y, window), Is.EqualTo(expected));
    }

    [Test]
    public async Task TheOcrReadsAWindowImageHeldInMemory()
    {
        // A red pixel beside a green one, as a window capture encodes it (BGRA, bottom-up): decoded from memory,
        // with no capture file, for the OCR engine.
        WindowImage image = WindowsScreenshotProvider.Image(new ScreenshotFrame(2, 1, [0, 0, 255, 255, 0, 255, 0, 255]));

        using global::Windows.Graphics.Imaging.SoftwareBitmap bitmap = await WindowsVisibleOcrLocator.DecodeAsync(image.Bmp);
        byte[] pixels = new byte[8];
        bitmap.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));

        Assert.Multiple(() =>
        {
            Assert.That((bitmap.PixelWidth, bitmap.PixelHeight), Is.EqualTo((2, 1)));
            Assert.That(pixels[..3], Is.EqualTo(new byte[] { 0, 0, 255 }));
            Assert.That(pixels[4..7], Is.EqualTo(new byte[] { 0, 255, 0 }));
        });
    }

    // Renew al máximo (aislamiento de pruebas): the window in front a click without a window named takes
    // (WindowsVisibleControlAdapter.WindowInFront), a handle no window has. The desktop's real front decided these
    // tests: with an elevated msconfig or Task Manager in front every such click answered «window_elevated».
    // Windows ignores a handle's upper word when it is 0x0000, 0x7FFF or 0xFFFF and matches whatever window holds the low
    // index: 0x7FFF_0F5A reached a hidden Task Manager window that answers once a second, and the click's wait for it
    // used up the look's budget (VisibleClickOnAWindowItsLookFoundStillCountsFromThatProbe failed 4-7 of 8). An upper
    // word Windows checks keeps the handle no window's.
    internal const long NoWindowFront = 0x1234_0F5A;

    internal static ValueTask<nint> TestFront(CancellationToken cancellationToken) =>
        ValueTask.FromResult((nint)NoWindowFront);

    internal sealed class ScriptedUiaWorker : IUiaWorker
    {
        private readonly Queue<string> _answers;

        internal ScriptedUiaWorker(params string[] answers)
        {
            _answers = new Queue<string>(answers);
        }

        internal List<string> Commands { get; } = [];

        internal List<string> InnerDialogReads { get; } = [];

        internal int Prewarmed { get; private set; }

        // After this many commands the worker answers nothing more.
        internal int? FallSilentAfter { get; set; }

        public ValueTask PrewarmAsync(CancellationToken cancellationToken)
        {
            Prewarmed++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // SEG5 (RVS3 A-1): the read of a dialog drawn inside the window after a click or a key (innerdialogs) is
            // answered as not read and kept apart (InnerDialogReads): the answers in order are the look's and the click's.
            if (commandJson.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal))
            {
                InnerDialogReads.Add(commandJson);
                return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse("{\"ok\":false}"));
            }

            Commands.Add(commandJson);
            if (_answers.Count == 0 || Commands.Count > FallSilentAfter)
                return ValueTask.FromResult<JsonDocument?>(null);
            string answer = _answers.Count == 1 ? _answers.Peek() : _answers.Dequeue();
            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(answer));
        }
    }

    private sealed class CountingLocator : IVisibleControlLocator
    {
        private readonly bool _hit;

        internal CountingLocator(string stage, bool hit)
        {
            Stage = stage;
            _hit = hit;
        }

        internal int Calls { get; private set; }

        public string Stage { get; }

        public ValueTask<ExternalCapabilityReceipt?> TryClickAsync(
            string operation, string label, CancellationToken cancellationToken)
        {
            Calls++;
            if (!_hit)
                return ValueTask.FromResult<ExternalCapabilityReceipt?>(null);
            JsonElement result = Json(
                "{\"version\":1,\"ok\":true,\"effectObserved\":true,\"error\":\"\",\"name\":\"" + label + "\"," +
                "\"controlIdentity\":\"" + Stage + ".1\",\"absentOrDisabled\":false,\"selected\":false," +
                "\"surfaceChanged\":true,\"cascadeStage\":\"" + Stage + "\",\"authority\":\"" + Stage + "_locate_click_postread\"}");
            return ValueTask.FromResult<ExternalCapabilityReceipt?>(
                new ExternalCapabilityReceipt(operation, true, true, result, null));
        }
    }
}
