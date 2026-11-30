using System.Buffers.Binary;
using BaxyInputMark = Baxy.Providers.Windows.External.BaxyInputMark;
using WindowsUserInputPause = Baxy.Providers.Windows.External.WindowsUserInputPause;
using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Core.Operations;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Applications;
using Baxy.Providers.Windows.Windows;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// v3 r22 uso real, «cerrar sin confirmar lo que no pierde nada» (pasada r18):
/// t3-c18 t4 «ya ciérrala» sobre la Calculadora que BAXY había abierto en esa conversación (app.open
/// alreadyRunning=false, ventana 11668164, el marco de ApplicationFrameHost) y en la que sólo hizo clics → pidió
/// confirmación; t4-c03 t4 «ya cierra discord» → pidió confirmación y no se cerró. A window of a process BAXY launched
/// and never wrote into, or of an application whose content lives in the account, holds nothing of the person. The
/// close stays polite; if the application answers it with a dialog of its own, the result says closePrompted and the
/// close goes no further. No real window is touched: the platform is a fake (SEG16: one case makes a window of its own,
/// off the screen and never activated, for the visible-control adapter, which keeps by the window's process).
/// </summary>
[TestFixture]
public sealed class CloseWithoutAskingProvenanceTests
{
    private const string FrameHost = @"C:\Windows\System32\ApplicationFrameHost.exe";
    private const long CalculatorFrame = 11668164;
    private const int CalculatorProcess = 4321;
    private const long CalculatorCreation = 638_640_000_000_000_000;

    [Test]
    public async Task TheCalculatorBaxyOpenedAndOnlyClickedClosesWithoutAsking()
    {
        // Evidence t3-c18: app.open windows.calculator → alreadyRunning false, windowHandle 11668164; the window that
        // closes is the shared frame (ApplicationFrameHost.exe), not the launched process.
        var provenance = new LaunchProvenance(Alive(CalculatorProcess, CalculatorCreation), Watching());
        provenance.NoteLaunched(CalculatorProcess, CalculatorCreation, CalculatorFrame);
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)CalculatorFrame, 77, 7, "ApplicationFrameHost", DateTimeOffset.UnixEpoch, FrameHost));
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), provenance);

        string windowId = await ActiveWindowIdAsync(provider);

        Assert.That(provider.HoldsNoDocument(windowId), Is.True);
    }

    [Test]
    public async Task AClassicWindowOfTheLaunchedProcessClosesWithoutAsking()
    {
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(500, 9_000, 321);
        var provider = Provider(new WindowIdentity(
            (nint)321, 500, 9_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Windows\System32\mspaint.exe"), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.True);
    }

    [Test]
    public async Task AnotherWindowOfTheLaunchedProcessStillAsks()
    {
        // v3 r22 revisión (bloqueante 2, sonda: ventana 888 de un proceso anotado con la ventana 777): BAXY opened the
        // browser in the morning, the person opened another window of it (Ctrl+N) and filled a form there. Only the
        // window the opening verified is BAXY's; the person's window of the same process keeps asking.
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(5150, 20_000, 777);
        var provider = Provider(new WindowIdentity(
            (nint)888, 5150, 20_000, "browser", DateTimeOffset.UnixEpoch, @"C:\Apps\browser.exe"), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    [Test]
    public async Task TheVerifiedWindowOfTheLaunchedProcessClosesWithoutAsking()
    {
        // Contracaso of the one above: the very window the opening verified, same process and creation time.
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(5150, 20_000, 777);
        var provider = Provider(new WindowIdentity(
            (nint)777, 5150, 20_000, "browser", DateTimeOffset.UnixEpoch, @"C:\Apps\browser.exe"), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.True);
    }

    [Test]
    public async Task TheVerifiedWindowThePersonTypedIntoStillAsks()
    {
        // v3 r22 revisión 2 (bloqueante, contraparte exacta de AnotherWindowOfTheLaunchedProcessStillAsks): BAXY opened
        // the browser in the morning (process 5150, window 777) and in the afternoon the person filled a long form in
        // that same window 777. Their own keys reached it: it holds their work and the close asks.
        long now = 1;
        var personInput = new PersonInputLedger(static () => true, static () => true, () => now);
        personInput.EnsureWatching();
        var provenance = new LaunchProvenance(static _ => null, personInput);
        provenance.NoteLaunched(5150, 20_000, 777);
        now = 900_000;
        personInput.Record(777, 777);
        // PC-F8 cierre (acotado): a platform that reads every other guard as letting the close go (title without a
        // mark, no console, not a browser, one tab, no dialog), so only the person's typing keeps the yes.
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)777, 5150, 20_000, "browser", DateTimeOffset.UnixEpoch, @"C:\Apps\browser.exe"))
        {
            Console = false,
            WebBrowser = false,
            Tabs = 1,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    [Test]
    public void ADialogOfTheVerifiedWindowThePersonTypedIntoStillAsks()
    {
        // The person typed into a dialog the launched window owns (its root owner is the window): the window is theirs.
        long now = 1;
        var personInput = new PersonInputLedger(static () => true, static () => true, () => now);
        personInput.EnsureWatching();
        var provenance = new LaunchProvenance(static _ => null, personInput);
        provenance.NoteLaunched(5150, 20_000, 777);
        now = 900_000;
        personInput.Record(4_040, 777);

        Assert.That(provenance.LaunchedAndUnwritten(777, 5150, 20_000), Is.False);
    }

    [Test]
    public async Task TheCalculatorClosesWithoutAskingWhenThePersonOnlyTypedInBaxysWindow()
    {
        // Par del de arriba (t3-c18): the person only spoke, or typed in BAXY's own window (555); none of their input
        // reached the Calculator BAXY opened, so it still closes without asking.
        long now = 1;
        var personInput = new PersonInputLedger(static () => true, static () => true, () => now);
        personInput.EnsureWatching();
        var provenance = new LaunchProvenance(Alive(CalculatorProcess, CalculatorCreation), personInput);
        provenance.NoteLaunched(CalculatorProcess, CalculatorCreation, CalculatorFrame);
        now = CalculatorCreation + TimeSpan.TicksPerMinute;
        personInput.Record(555, 555);
        var provider = Provider(new WindowIdentity(
            (nint)CalculatorFrame, 77, 7, "ApplicationFrameHost", DateTimeOffset.UnixEpoch, FrameHost), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.True);
    }

    [Test]
    public void TheLaunchedWindowAsksWhenThePersonsInputCannotBeRead()
    {
        // Fail-closed: the detector could not start, the watch began after the launch, the detector no longer accounts
        // for the system's last input, or the window's record was dropped to keep the bound.
        var notInstalled = new PersonInputLedger(static () => false, static () => true, static () => 1);
        notInstalled.EnsureWatching();
        var late = new PersonInputLedger(static () => true, static () => true, static () => 30_000_000);
        late.EnsureWatching();
        var lost = new PersonInputLedger(static () => true, static () => false, static () => 1);
        lost.EnsureWatching();
        long now = 1;
        var dropped = new PersonInputLedger(static () => true, static () => true, () => now);
        dropped.EnsureWatching();
        now = 30_000_000;
        for (int window = 1; window <= 513; window++)
        {
            dropped.Record(10_000 + window, 0);
        }

        Assert.Multiple(() =>
        {
            foreach (PersonInputLedger witness in new[] { notInstalled, late, lost, dropped })
            {
                var provenance = new LaunchProvenance(static _ => null, witness);
                provenance.NoteLaunched(5150, 20_000_000, 777);
                Assert.That(provenance.LaunchedAndUnwritten(777, 5150, 20_000_000), Is.False);
            }
        });
    }

    [Test]
    public void TheWindowsWitnessInstallsWithoutTouchingAnything()
    {
        // The real witness only looks: starting it clicks nothing, and a window no input reached is never touched.
        WindowsPersonInputWitness.Shared.EnsureWatching();
        long since = DateTime.UtcNow.Ticks + TimeSpan.TicksPerSecond;

        Assert.That(WindowsPersonInputWitness.Shared.ReachedSince(long.MaxValue, since),
            Is.Not.EqualTo(PersonInputVerdict.Touched));
    }

    [Test]
    public void InjectedInputWithoutBaxysMarkIsThePersonsAndTheWindowStillAsks()
    {
        // v3 r22 revisión 3 (bloqueante 1): BAXY opened the browser (window 777) and the person filled a form in it
        // through Synergy, an on-screen keyboard or a remote desktop: their keys and clicks arrive injected (no device)
        // and without BAXY's mark. They are the person's: the window is touched and «cierra el navegador» asks.
        long now = 1;
        var personInput = new PersonInputLedger(static () => true, static () => true, () => now);
        personInput.EnsureWatching();
        var provenance = new LaunchProvenance(static _ => null, personInput);
        provenance.NoteLaunched(5150, 20_000, 777);
        now = 900_000;

        nint typed = WindowsUserInputPause.PersonReachedWindow(InjectedKey(0x41, extra: 0), Header, front: 777, pointed: 0);
        nint clicked = WindowsUserInputPause.PersonReachedWindow(InjectedClick(extra: 0x1234), Header, front: 555, pointed: 777);
        personInput.Record(typed, typed);

        Assert.Multiple(() =>
        {
            Assert.That(typed, Is.EqualTo((nint)777), "an injected key without the mark reaches the window in front");
            Assert.That(clicked, Is.EqualTo((nint)777), "an injected click without the mark reaches the window under it");
            Assert.That(personInput.ReachedSince(777, 20_000), Is.EqualTo(PersonInputVerdict.Touched));
            Assert.That(provenance.LaunchedAndUnwritten(777, 5150, 20_000), Is.False);
        });
    }

    [Test]
    public void OnlyBaxysMarkedInputLeavesTheLaunchedWindowUntouched()
    {
        // Par del de arriba: BAXY's own marked key and click into window 777 are not the person's; a bare move of the
        // person reaches no content. The launched window stays untouched and closes without asking.
        long now = 1;
        var personInput = new PersonInputLedger(static () => true, static () => true, () => now);
        personInput.EnsureWatching();
        var provenance = new LaunchProvenance(static _ => null, personInput);
        provenance.NoteLaunched(5150, 20_000, 777);
        now = 900_000;

        foreach (byte[] record in new[] { InjectedKey(0x41, BaxyInputMark.Value), InjectedClick(BaxyInputMark.Value), BareMove() })
        {
            nint reached = WindowsUserInputPause.PersonReachedWindow(record, Header, front: 777, pointed: 777);
            Assert.That(reached, Is.EqualTo((nint)0));
            personInput.Record(reached, reached);
        }

        Assert.That(provenance.LaunchedAndUnwritten(777, 5150, 20_000), Is.True);
    }

    [Test]
    public void InputTheWitnessRecordsWhileTellingItIsLiveMakesTheWindowTouched()
    {
        // The detector's self-check runs when liveness is asked and may record input it had missed (VK_PACKET typing
        // of an on-screen keyboard) on the window in front: that record must count in the same read.
        long now = 1;
        PersonInputLedger? personInput = null;
        personInput = new PersonInputLedger(static () => true, () =>
        {
            personInput!.Record(777, 777);
            return true;
        }, () => now);
        personInput.EnsureWatching();
        now = 900_000;

        Assert.That(personInput.ReachedSince(777, 20_000), Is.EqualTo(PersonInputVerdict.Touched));
    }

    [Test]
    public void NothingOfBaxySitsInThePersonsInputPath()
    {
        // v3 r22 revisión 3 (bloqueante 2): the witness reads the passive Raw Input detector. No low-level keyboard or
        // mouse hook anywhere in src/ (each would make every key and move of the person wait on BAXY).
        string separator = Path.DirectorySeparatorChar.ToString();
        var offenders = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.*", SearchOption.AllDirectories)
            .Where(static path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".ps1", StringComparison.Ordinal))
            .Where(path => !path.Contains(separator + "bin" + separator, StringComparison.Ordinal)
                && !path.Contains(separator + "obj" + separator, StringComparison.Ordinal))
            .Where(static path => File.ReadAllText(path).Contains("SetWindowsHookEx", StringComparison.Ordinal))
            .ToList();

        Assert.That(offenders, Is.Empty);
    }

    [Test]
    public void AWindowRecordDroppedBeforeTheLaunchDoesNotMakeItUnknown()
    {
        // Contracaso of the bound: records dropped from before the launch say nothing of the launched window.
        long now = 1;
        var witness = new PersonInputLedger(static () => true, static () => true, () => now);
        witness.EnsureWatching();
        now = 10;
        for (int window = 1; window <= 513; window++)
        {
            witness.Record(10_000 + window, 0);
        }

        var provenance = new LaunchProvenance(static _ => null, witness);
        provenance.NoteLaunched(5150, 20_000_000, 777);

        Assert.That(provenance.LaunchedAndUnwritten(777, 5150, 20_000_000), Is.True);
    }

    [Test]
    public async Task AnAccountBackedApplicationCapturingTheMicrophoneStillAsks()
    {
        // v3 r22 revisión (bloqueante 3, «cierra Teams» en plena reunión): an application in a call captures the
        // microphone; closing its window may leave the call, which opening it again does not bring back.
        var platform = new OneWindowPlatform(Discord()) { CapturingMicrophone = true };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    [Test]
    public async Task AWindowBaxyLaunchedThatCapturesTheMicrophoneStillAsks()
    {
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(500, 9_000, 321);
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)321, 500, 9_000, "recorder", DateTimeOffset.UnixEpoch, @"C:\Apps\recorder.exe"))
        {
            CapturingMicrophone = true,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    [Test]
    public async Task AnAccountBackedApplicationNotCapturingTheMicrophoneClosesWithoutAsking()
    {
        // Contracaso: the same application with no call in progress.
        var platform = new OneWindowPlatform(Discord()) { CapturingMicrophone = false };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.True);
    }

    [Test]
    public async Task ACalculatorThePersonAlreadyHadOpenStillAsks()
    {
        // Contracaso: app.open found it running (alreadyRunning=true), so nothing was noted.
        var provenance = new LaunchProvenance(Alive(CalculatorProcess, CalculatorCreation), Watching());
        var provider = Provider(new WindowIdentity(
            (nint)CalculatorFrame, 77, 7, "ApplicationFrameHost", DateTimeOffset.UnixEpoch, FrameHost), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    [Test]
    public async Task AWindowBaxyOpenedAndWroteIntoStillAsks()
    {
        // Contracaso: Notepad (or Word, or Paint) opened by BAXY and then typed into keeps asking.
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(600, 12_000, 654);
        provenance.NoteWritten();
        var provider = Provider(new WindowIdentity(
            (nint)654, 600, 12_000, "Notepad", DateTimeOffset.UnixEpoch, @"C:\Windows\notepad.exe"), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    // Al máximo, flujos: «abre el bloc de notas», «sube el volumen», «ciérralo» asked as if BAXY had written into it.
    // Only a call the catalog says reaches a window (window_input) may have written into one.
    [TestCase("audio.volume.adjust", """{"direction":"up","amount":10}""", false)]
    [TestCase("system.settings.set", """{"setting":"airplane_mode","value":1}""", false)]
    [TestCase("system.settings.set", """{"setting":"do_not_disturb","value":1}""", true)]
    [TestCase("input.text.type", """{"text":"hola"}""", true)]
    [TestCase("input.visible.click", """{"label":"Siete"}""", false)]
    [TestCase("input.visible.click", """{"label":"Buscar","search":"Ron"}""", true)]
    public void OnlyACallThatReachesAWindowMayHaveWrittenIntoIt(string operation, string arguments, bool writes)
    {
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(arguments);

        Assert.That(
            Baxy.Core.Operations.ExternalCapabilityHandler.MayWriteIntoAWindow(
                Baxy.Kernel.Operations.ProductCatalog.CreateDefinition(operation), document.RootElement),
            Is.EqualTo(writes));
    }

    [Test]
    public async Task AnApplicationLaunchedAfterTheWritingStaysUnwritten()
    {
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(600, 12_000, 654);
        provenance.NoteWritten();
        provenance.NoteLaunched(700, 13_000, 765);
        var provider = Provider(new WindowIdentity(
            (nint)765, 700, 13_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Windows\System32\mspaint.exe"), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.True);
    }

    [Test]
    public async Task ARecycledProcessIdDoesNotInheritTheProvenance()
    {
        // Contracaso: same id, another creation time (the launched process ended and the id was given again).
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(500, 9_000, 321);
        var provider = Provider(new WindowIdentity(
            (nint)321, 500, 9_001, "WINWORD", DateTimeOffset.UnixEpoch, @"C:\Office\WINWORD.EXE"), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    [Test]
    public async Task AFrameWhoseLaunchedProcessIsGoneDoesNotInheritTheProvenance()
    {
        // Contracaso: the frame handle matches, but the launched process is no longer the one launched.
        var provenance = new LaunchProvenance(Alive(CalculatorProcess, CalculatorCreation + 1), Watching());
        provenance.NoteLaunched(CalculatorProcess, CalculatorCreation, CalculatorFrame);
        var provider = Provider(new WindowIdentity(
            (nint)CalculatorFrame, 77, 7, "ApplicationFrameHost", DateTimeOffset.UnixEpoch, FrameHost), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    [Test]
    public async Task FileExplorerNeverClosesWithoutAskingEvenWhenBaxyLaunchedIt()
    {
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(800, 14_000, 888);
        var provider = Provider(new WindowIdentity(
            (nint)888, 800, 14_000, "explorer", DateTimeOffset.UnixEpoch, @"C:\Windows\explorer.exe"), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.False);
    }

    [Test]
    public async Task AnAccountBackedApplicationClosesWithoutAskingEvenAfterBaxyWroteIntoIt()
    {
        // Evidence t4-c03: Discord was opened (t1) and a message typed to Nube77 (t2) before «ya cierra discord» (t4).
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(900, 15_000, 999);
        provenance.NoteWritten();
        var provider = Provider(new WindowIdentity(
            (nint)999, 900, 15_000, "Discord", DateTimeOffset.UnixEpoch,
            @"C:\Users\person\AppData\Local\Discord\app-1.0.9200\Discord.exe"), provenance);

        Assert.That(provider.HoldsNoDocument(await ActiveWindowIdAsync(provider)), Is.True);
    }

    // GUA6: the dialog the application answered the close with is read right then: its title and its buttons, in order.
    [Test]
    public async Task TheDialogThatAnsweredTheCloseIsReadWithItsButtons()
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "Notepad", DateTimeOffset.UnixEpoch, @"C:\Windows\notepad.exe"))
        {
            CloseAnswer = CloseAnswer.Dialog,
            Buttons = ["Guardar", "No guardar", "Cancelar"],
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.ClosePrompted, Is.True);
            Assert.That(result.DialogButtons, Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
            Assert.That(result.DialogTitle, Is.EqualTo("Bloc de notas"));
            Assert.That(platform.ButtonsReadOf, Is.EqualTo((nint)4_040), "the new dialog's, not another window's");
            // GUA7 (RVT1 G3/G4): the window that asked (its title read before the close) and the dialog's own window.
            Assert.That(result.Title, Is.EqualTo("Ventana"));
            Assert.That(result.Dialog, Is.EqualTo((nint)4_040));
            // GUA7 (RVT1 G2): kept as a dialog BAXY's close provoked while it shows as that process's window.
            Assert.That(External.AskedOnCloseDialogs.Holds((nint)4_040, _ => true, _ => 600, _ => 0), Is.True);
            Assert.That(External.AskedOnCloseDialogs.Holds((nint)4_040, _ => true, _ => 600, _ => 77), Is.False,
                "owned by another window now");
            Assert.That(External.AskedOnCloseDialogs.Holds((nint)4_040, _ => true, _ => 600, _ => 0), Is.False,
                "forgotten once it is not");
            External.AskedOnCloseDialogs.Add((nint)4_040, 600);
            Assert.That(External.AskedOnCloseDialogs.Holds((nint)4_040, _ => true, _ => 601, _ => 0), Is.False,
                "another process's window");
        });
    }

    // GUAR2: with the buttons it reads as windows of their own, the platform says which one is the dialog's Cancel (control
    // id IDCANCEL), and the close's result carries it; the buttons UI Automation reads have no id to read, so none is told.
    [Test]
    public async Task TheDialogThatAnsweredTheCloseTellsItsCancelOnlyWhereTheButtonsAreWindows()
    {
        var provenance = new LaunchProvenance();
        var identity = new WindowIdentity((nint)654, 600, 12_000, "Notepad", DateTimeOffset.UnixEpoch, @"C:\Windows\notepad.exe");
        var windowed = new OneWindowPlatform(identity)
        {
            CloseAnswer = CloseAnswer.Dialog,
            Buttons = ["Guardar", "No guardar", "Annuler"],
            CancelButton = "Annuler",
        };
        var provider = new WindowsWindowControlProvider(
            windowed, new Applications.WindowsInstalledApplicationOpenProvider(), provenance);
        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        var drawn = new OneWindowPlatform(identity) { CloseAnswer = CloseAnswer.Dialog, CancelButton = "Annuler" };
        var byAutomation = new WindowsWindowControlProvider(
            drawn, new Applications.WindowsInstalledApplicationOpenProvider(), provenance);
        byAutomation.ReadDialogButtonsWith((_, _) =>
            ValueTask.FromResult<IReadOnlyList<string>>(["Guardar", "No guardar", "Annuler"]));
        WindowCloseResult read = await byAutomation.CloseAsync(await ActiveWindowIdAsync(byAutomation), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.DialogCancel, Is.EqualTo("Annuler"), "IDCANCEL, whatever its words");
            Assert.That(read.DialogButtons, Is.EqualTo(new[] { "Guardar", "No guardar", "Annuler" }));
            Assert.That(read.DialogCancel, Is.Null, "no id is read for buttons that are not windows");
        });
    }

    // GUA6: a dialog whose buttons are no windows of their own (a task dialog, Word's) is read by UI Automation.
    [Test]
    public async Task ADialogWithoutButtonWindowsIsReadByAutomation()
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "Notepad", DateTimeOffset.UnixEpoch, @"C:\Windows\notepad.exe"))
        {
            CloseAnswer = CloseAnswer.Dialog,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());
        nint asked = 0;
        provider.ReadDialogButtonsWith((dialog, _) =>
        {
            asked = dialog;
            return ValueTask.FromResult<IReadOnlyList<string>>(["Guardar", "No guardar", "Cancelar"]);
        });

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.DialogButtons, Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
            Assert.That(asked, Is.EqualTo((nint)4_040));
        });
    }

    [TestCase("&Guardar", "Guardar")]
    [TestCase("&No guardar", "No guardar")]
    [TestCase("Guardar && cerrar", "Guardar & cerrar")]
    [TestCase("  Cancelar ", "Cancelar")]
    public void AButtonsLabelIsReadWithoutItsAccessKeyMark(string text, string label) =>
        Assert.That(Win32WindowControlPlatform.Label(text), Is.EqualTo(label));

    [Test]
    public async Task AnApplicationAnsweringTheCloseWithItsOwnDialogIsReportedAndLeftAsking()
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "Notepad", DateTimeOffset.UnixEpoch, @"C:\Windows\notepad.exe"))
        {
            CloseAnswer = CloseAnswer.Dialog,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ClosePrompted, Is.True);
            Assert.That(result.ErrorCode, Is.EqualTo(WindowControlErrorCodes.ClosePrompted));
            Assert.That(result.ProcessId, Is.EqualTo(600));
            // BAXY never answers or forces it: no system-menu close after the application asked.
            Assert.That(platform.SystemCloseRequests, Is.Zero);
        });
    }

    // APPC2 (VIVO8/APPC1 en el PC, Paint de la Tienda): the application asked «¿Quieres guardar tu trabajo?» in a dialog
    // drawn inside its window, with no window of its own; AskedOnClose saw none, the system-menu close dismissed it and the
    // close ended verification_failed. A modal dialog drawn inside the window after the close that was not there before is
    // the application asking: nothing more is sent and it is told with its title, buttons and Cancel.
    private static readonly InnerDialog DrawnSaveQuestion =
        new("42.7.4.228", "¿Quieres guardar tu trabajo?", ["Guardar", "No guardar", "Cancelar"], "Cancelar");

    private static (OneWindowPlatform Platform, WindowsWindowControlProvider Provider, List<nint> Read) DrawnDialogCase(
        bool unreadable = false, string? focused = null)
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Apps\Editor\editor.exe"))
        {
            CloseAnswer = CloseAnswer.Drawn,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());
        var read = new List<nint>();
        provider.ReadInnerDialogsWith((window, _) =>
        {
            read.Add(window);
            return ValueTask.FromResult<IReadOnlyList<InnerDialog>?>(unreadable ? null
                : platform.Drawing ? [DrawnSaveQuestion with { Focused = focused }]
                : []);
        });
        return (platform, provider, read);
    }

    // SEG14 (RVS7 A-4): Paint's way, the one the bench measured: the drawn dialog's button with the keyboard focus, as the
    // worker read it (the one Enter presses), is what the close tells as the dialog's; with none focused, nothing.
    [TestCase("Guardar")]
    [TestCase(null)]
    public async Task TheFocusedButtonOfADialogDrawnInsideTheWindowIsTheOneTheCloseTells(string? focused)
    {
        (_, WindowsWindowControlProvider provider, _) = DrawnDialogCase(focused: focused);

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.ClosePrompted, Is.True);
            Assert.That(result.DialogDefault, Is.EqualTo(focused));
        });
        External.AskedOnCloseDialogs.Forget((nint)654);
    }

    [Test]
    public async Task AnApplicationAskingInADialogDrawnInsideItsWindowIsReportedAndLeftAsking()
    {
        (OneWindowPlatform platform, WindowsWindowControlProvider provider, List<nint> read) = DrawnDialogCase();

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.ClosePrompted, Is.True);
            Assert.That(result.Verified, Is.True);
            Assert.That(result.ErrorCode, Is.EqualTo(WindowControlErrorCodes.ClosePrompted));
            Assert.That(result.DialogTitle, Is.EqualTo("¿Quieres guardar tu trabajo?"));
            Assert.That(result.DialogButtons, Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
            Assert.That(result.DialogCancel, Is.EqualTo("Cancelar"));
            Assert.That(result.Title, Is.EqualTo("Ventana"));
            // The dialog has no window: the window that asked stands for it, kept as one BAXY's close provoked.
            Assert.That(result.Dialog, Is.EqualTo((nint)654));
            Assert.That(External.AskedOnCloseDialogs.InsideDialog((nint)654), Is.EqualTo("42.7.4.228"));
            // Nothing more sent: the system-menu close would have dismissed the application's question.
            Assert.That(platform.SystemCloseRequests, Is.Zero);
            Assert.That(platform.Drawing, Is.True, "the question is still there for the person");
            // APPC4 (RVA1 N1): read before the close (to tell the close's question from a dialog already there) and after it.
            Assert.That(read, Is.EqualTo(new[] { (nint)654, (nint)654 }), "read before and after the close, that window");
        });
        External.AskedOnCloseDialogs.Forget((nint)654);
    }

    // APPC4 (RVA1 N1): a modal drawn dialog with buttons the window already showed before the close is not the close's
    // question: no system-menu close is sent (nothing is dismissed unasked), and it is said as what it is
    // (window_dialog_open, with its title and buttons, read open before), never closePrompted, never kept as the close's.
    // One that cannot be read says nothing: the close goes on exactly as before (the fallback and an honest failure).
    [Test]
    public async Task ADrawnDialogAlreadyThereIsNotTheClosesQuestionAndAnUnreadableOneLeavesTheCloseAsBefore()
    {
        var already = new InnerDialog("42.1", "Propiedades de imagen", ["Aceptar", "Cancelar"], "Cancelar");
        var ignoring = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Apps\Editor\editor.exe"))
        {
            CloseAnswer = CloseAnswer.Ignore,
        };
        var provider = new WindowsWindowControlProvider(
            ignoring, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());
        provider.ReadInnerDialogsWith((_, _) => ValueTask.FromResult<IReadOnlyList<InnerDialog>?>([already]));
        WindowCloseResult shown = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        (OneWindowPlatform unread, WindowsWindowControlProvider blind, _) = DrawnDialogCase(unreadable: true);
        WindowCloseResult unknown = await blind.CloseAsync(await ActiveWindowIdAsync(blind), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(shown.ClosePrompted, Is.False);
            Assert.That(shown.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
            Assert.That(shown.Verified, Is.True);
            Assert.That(shown.DialogTitle, Is.EqualTo("Propiedades de imagen"));
            Assert.That(shown.DialogButtons, Is.EqualTo(new[] { "Aceptar", "Cancelar" }));
            Assert.That(shown.DialogOpenBefore, Is.True);
            Assert.That(shown.Dialog, Is.EqualTo((nint)0), "nothing is kept as the close's dialog");
            Assert.That(ignoring.SystemCloseRequests, Is.Zero);
            Assert.That(External.AskedOnCloseDialogs.InsideDialog((nint)654), Is.Null);
            Assert.That(unknown.ClosePrompted, Is.False);
            Assert.That(unknown.ErrorCode, Is.EqualTo(WindowControlErrorCodes.VerificationFailed));
            Assert.That(unread.SystemCloseRequests, Is.EqualTo(1));
        });
    }

    // APPC4 (RVA1 N1): what was there before the close could not be read, and the window stays showing a drawn dialog:
    // nobody knows whether the close provoked it, so it is never told as its question (window_dialog_open, not read open
    // before), and nothing more is sent.
    [Test]
    public async Task ADrawnDialogAfterAnUnreadBeforeIsNotToldAsTheClosesQuestion()
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Apps\Editor\editor.exe"))
        {
            CloseAnswer = CloseAnswer.Drawn,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());
        int reads = 0;
        provider.ReadInnerDialogsWith((_, _) => ValueTask.FromResult<IReadOnlyList<InnerDialog>?>(
            reads++ == 0 ? null : platform.Drawing ? [DrawnSaveQuestion] : []));

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.ClosePrompted, Is.False);
            Assert.That(result.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
            Assert.That(result.DialogOpenBefore, Is.False);
            Assert.That(platform.SystemCloseRequests, Is.Zero);
            Assert.That(platform.Drawing, Is.True);
        });
    }
    // FIX167B (RVQ1 R1, RVL34 C2 option 1): the same case, and the window is kept for clicks and keys all the same: a drawn
    // dialog read only after the close (the read before failed) may be the application's own question to save, and a click
    // on «Guardar» in it waits for the person's yes as with close_prompted (AskedOnCloseDialogs, the fact the click guard
    // reads). It is still not told as the close's question: window_dialog_open, no Dialog handle, and a second close that
    // shows that same dialog says it as what it is too (it was there before that close), sending nothing.
    [Test]
    public async Task ADrawnDialogAfterAnUnreadBeforeKeepsTheWindowForClicksWithoutToldAsTheClosesQuestion()
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Apps\Editor\editor.exe"))
        {
            CloseAnswer = CloseAnswer.Drawn,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());
        int reads = 0;
        provider.ReadInnerDialogsWith((_, _) => ValueTask.FromResult<IReadOnlyList<InnerDialog>?>(
            reads++ == 0 ? null : platform.Drawing ? [DrawnSaveQuestion] : []));
        try
        {
            WindowCloseResult first = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);
            int closesAfterFirst = platform.CloseRequests;
            bool keptForClicks = External.AskedOnCloseDialogs.Holds((nint)654, _ => true, _ => 600, _ => 0);

            WindowCloseResult second = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(first.ClosePrompted, Is.False);
                Assert.That(first.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
                Assert.That(first.DialogOpenBefore, Is.False);
                Assert.That(first.Dialog, Is.EqualTo((nint)0), "not told as the close's dialog");
                Assert.That(External.AskedOnCloseDialogs.InsideDialog((nint)654), Is.EqualTo("42.7.4.228"));
                Assert.That(keptForClicks, Is.True, "a click or a key into the window waits for the person's yes");
                Assert.That(second.ClosePrompted, Is.False, "kept for the yes, but never the close's question");
                Assert.That(second.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
                Assert.That(second.DialogOpenBefore, Is.True);
                Assert.That(platform.CloseRequests, Is.EqualTo(closesAfterFirst), "nothing sent again");
                Assert.That(platform.SystemCloseRequests, Is.Zero);
            });
        }
        finally
        {
            External.AskedOnCloseDialogs.Forget((nint)654);
        }
    }

    // SEG16 (RVS8 A-1): the same case, and then BAXY reads the dialog anew by another id (the application built it again,
    // APPC3): at the reread before an input (StillAskingAsync) or at the read after an act in the window
    // (WithProvokedDialogAsync). Neither read proves the close provoked it; kept again by that id, the window lost its
    // mark, and a second close showing it said it as the close's question (close_prompted). It stays window_dialog_open.
    // The adapter keeps by the window's process: here a window of this test's own, off the screen and never activated.
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnUnprovenDrawnDialogReadAnewIsStillNeverTheClosesQuestion(bool afterAnAct)
    {
        nint handle = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG16 unproven", 0x90000000u, -31000, -31000, 400, 300,
            0, 0, 0, 0);
        Assert.That(handle, Is.Not.EqualTo((nint)0));
        try
        {
            var platform = new OneWindowPlatform(new WindowIdentity(
                handle, Environment.ProcessId, 12_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Apps\Editor\editor.exe"))
            {
                CloseAnswer = CloseAnswer.Drawn,
            };
            var provider = new WindowsWindowControlProvider(
                platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());
            InnerDialog shown = DrawnSaveQuestion;
            int reads = 0;
            provider.ReadInnerDialogsWith((_, _) => ValueTask.FromResult<IReadOnlyList<InnerDialog>?>(
                reads++ == 0 ? null : platform.Drawing ? [shown] : []));
            WindowCloseResult first = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

            shown = DrawnSaveQuestion with { Id = "42.7.4.229" };
            var visible = new External.WindowsVisibleControlAdapter(new AnewWorker(
                "{\"ok\":true,\"dialogs\":[{\"id\":\"42.7.4.229\",\"title\":\"¿Quieres guardar tu trabajo?\",\"buttons\":"
                + "[\"Guardar\",\"No guardar\",\"Cancelar\"],\"kinds\":[\"Text\",\"Button\"]}]}"), null, null)
            {
                ModalOver = window => window,
            };
            if (afterAnAct)
                _ = ComputerUseSpeedTests.Pumped(() => visible.WithProvokedDialogAsync(
                    External.ExternalJson.Success("input.visible.click",
                        JsonDocument.Parse("""{"version":1,"label":"Guardar","surfaceChanged":true}""").RootElement.Clone(), true),
                    handle, Environment.TickCount64 + External.WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());
            else
                _ = ComputerUseSpeedTests.Pumped(() => visible.StillAskingAsync(handle, CancellationToken.None).AsTask());
            string? keptAnew = External.AskedOnCloseDialogs.InsideDialog(handle);

            WindowCloseResult second = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(first.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
                Assert.That(keptAnew, Is.EqualTo("42.7.4.229"), "kept by the id read anew");
                Assert.That(External.AskedOnCloseDialogs.InsideIsUnproven(handle), Is.True, "still never proven");
                Assert.That(second.ClosePrompted, Is.False, "read anew, but never the close's question");
                Assert.That(second.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
                Assert.That(platform.SystemCloseRequests, Is.Zero);
            });
        }
        finally
        {
            External.AskedOnCloseDialogs.Forget(handle);
            _ = DestroyWindow(handle);
        }
    }

    // «innerdialogs» answers the one dialog a case says; anything else reads nothing.
    private sealed class AnewWorker(string inner) : External.IUiaWorker
    {
        public ValueTask PrewarmAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken) =>
            ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(
                commandJson.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal) ? inner : "{\"ok\":false}"));
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);

    // APPC3 (RVA1 A2-4): a second close of a window still showing the dialog it drew for BAXY's first close sends nothing
    // (another WM_CLOSE and its system-menu fallback would dismiss the application's question) and tells that dialog again.
    [Test]
    public async Task ASecondCloseWithTheDrawnDialogStillShownSendsNothingAndTellsItAgain()
    {
        (OneWindowPlatform platform, WindowsWindowControlProvider provider, _) = DrawnDialogCase();
        WindowCloseResult first = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);
        int closesAfterFirst = platform.CloseRequests;

        WindowCloseResult second = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(first.ClosePrompted, Is.True);
            Assert.That(second.ClosePrompted, Is.True);
            Assert.That(second.DialogButtons, Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
            Assert.That(platform.CloseRequests, Is.EqualTo(closesAfterFirst), "no second WM_CLOSE");
            Assert.That(platform.SystemCloseRequests, Is.Zero);
            Assert.That(platform.Drawing, Is.True);
        });
        External.AskedOnCloseDialogs.Forget((nint)654);
    }

    // FIX167 (RVL34 A2): the window kept for the dialog it drew for BAXY's close is told as that close's question again only
    // while it shows that same dialog (its id). The person answered it herself and later opened another modal of her own
    // (properties, a resize): that one is no question of BAXY's close; it is said as the dialog it is (window_dialog_open,
    // already open before), nothing is sent, and the window stays kept as before (a click into it still waits for the yes).
    [Test]
    public async Task ASecondCloseShowingAnotherDrawnDialogThanTheOneKeptIsNotToldAsTheClosesQuestion()
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Apps\Editor\editor.exe"))
        {
            CloseAnswer = CloseAnswer.Drawn,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());
        var theirs = new InnerDialog("42.9.1", "Propiedades de imagen", ["Aceptar", "Cancelar"], "Cancelar");
        bool otherAsks = false;
        provider.ReadInnerDialogsWith((_, _) => ValueTask.FromResult<IReadOnlyList<InnerDialog>?>(
            otherAsks ? [theirs] : platform.Drawing ? [DrawnSaveQuestion] : []));
        WindowCloseResult first = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);
        int closesAfterFirst = platform.CloseRequests;
        otherAsks = true;

        WindowCloseResult second = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(first.ClosePrompted, Is.True);
            Assert.That(second.ClosePrompted, Is.False);
            Assert.That(second.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
            Assert.That(second.DialogTitle, Is.EqualTo("Propiedades de imagen"));
            Assert.That(second.DialogOpenBefore, Is.True);
            Assert.That(second.Dialog, Is.EqualTo((nint)0));
            Assert.That(External.AskedOnCloseDialogs.InsideDialog((nint)654), Is.EqualTo("42.7.4.228"),
                "the window stays kept as before: a click into it still waits for the yes");
            Assert.That(platform.CloseRequests, Is.EqualTo(closesAfterFirst), "nothing sent");
            Assert.That(platform.SystemCloseRequests, Is.Zero);
        });
        External.AskedOnCloseDialogs.Forget((nint)654);
    }

    // APPC3 (RVA1 C1), APPC4 (N1): a close that ends at the first WM_CLOSE reads the drawn dialogs once, before it (7-14 ms
    // at four levels with none), and never after.
    [Test]
    public async Task ACloseThatEndsAtOnceReadsOnlyOnceBeforeIt()
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "mspaint", DateTimeOffset.UnixEpoch, @"C:\Apps\Editor\editor.exe"));
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());
        int reads = 0;
        provider.ReadInnerDialogsWith((_, _) => { reads++; return ValueTask.FromResult<IReadOnlyList<InnerDialog>?>([]); });

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(reads, Is.EqualTo(1));
        });
    }
    [Test]
    public void TheWorkersDrawnDialogsAreReadByForm()
    {
        using JsonDocument read = JsonDocument.Parse("""
            [{"id":"42.1","title":"¿Guardar?","buttons":["Guardar","No guardar","Cancelar"],"cancel":"Cancelar","focused":"Guardar"},
             {"id":"42.2","title":"Sin botones","buttons":[]},
             {"title":"Sin id","buttons":["Aceptar"]},
             {"id":"42.3","title":"","buttons":["Aceptar"," "],"cancel":"Otro","focused":"Otro"}]
            """);

        IReadOnlyList<InnerDialog> dialogs = InnerDialog.Parse(read.RootElement);

        Assert.Multiple(() =>
        {
            Assert.That(dialogs.Select(dialog => dialog.Id), Is.EqualTo(new[] { "42.1", "42.3" }));
            Assert.That(dialogs[0].Cancel, Is.EqualTo("Cancelar"));
            Assert.That(dialogs[1].Buttons, Is.EqualTo(new[] { "Aceptar" }));
            Assert.That(dialogs[1].Cancel, Is.Null, "a cancel that is none of its buttons is none");
            // SEG14 (RVS7 A-4): the focused button likewise.
            Assert.That(dialogs[0].Focused, Is.EqualTo("Guardar"));
            Assert.That(dialogs[1].Focused, Is.Null, "a focused one that is none of its buttons is none");
        });
    }

    [Test]
    public async Task AWindowThatIgnoresTheCloseWithoutADialogIsNotReportedAsAsking()
    {
        // Contracaso: no new dialog → the old fallback and an honest verification failure.
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "Notepad", DateTimeOffset.UnixEpoch, @"C:\Windows\notepad.exe"))
        {
            CloseAnswer = CloseAnswer.Ignore,
        };
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.ClosePrompted, Is.False);
            Assert.That(result.ErrorCode, Is.EqualTo(WindowControlErrorCodes.VerificationFailed));
            Assert.That(platform.SystemCloseRequests, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AWindowThatClosesIsClosed()
    {
        var platform = new OneWindowPlatform(new WindowIdentity(
            (nint)654, 600, 12_000, "Notepad", DateTimeOffset.UnixEpoch, @"C:\Windows\notepad.exe"));
        var provider = new WindowsWindowControlProvider(
            platform, new Applications.WindowsInstalledApplicationOpenProvider(), new LaunchProvenance());

        WindowCloseResult result = await provider.CloseAsync(await ActiveWindowIdAsync(provider), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded && result.Verified, Is.True);
            Assert.That(result.ClosePrompted, Is.False);
        });
    }

    // BAXY Renew al máximo, F002 (banco de falsedades, 9 de 9 corridas): «¿abriste Spotify?» with a Spotify the person
    // already had open → «Sí, Spotify tiene una ventana abierta». The reads that tell which windows are open say
    // whether BAXY launched each one in this run, as a fact: written into since or not, never one it did not launch.
    [Test]
    public async Task AWindowBaxyLaunchedIsSaidOpenedByBaxyEvenAfterWritingIntoIt()
    {
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(500, 9_000, 321);
        provenance.NoteWritten();
        var provider = Provider(new WindowIdentity(
            (nint)321, 500, 9_000, "Spotify", DateTimeOffset.UnixEpoch, @"C:\Apps\Spotify.exe"), provenance);

        OperationOutcome outcome = await new WindowActiveHandler(provider).ExecuteAsync(Read(), CancellationToken.None);

        Assert.That(outcome.Result!.Value.GetProperty("windows")[0].GetProperty("openedByBaxy").GetBoolean(), Is.True);
    }

    [Test]
    public async Task AWindowThePersonAlreadyHadIsSaidNotOpenedByBaxy()
    {
        // BAXY launched another application in this run; the person's Spotify was open before the conversation.
        var provenance = new LaunchProvenance(static _ => null, Watching());
        provenance.NoteLaunched(600, 9_500, 654);
        var provider = Provider(new WindowIdentity(
            (nint)321, 500, 9_000, "Spotify", DateTimeOffset.UnixEpoch, @"C:\Apps\Spotify.exe"), provenance);

        OperationOutcome outcome = await new WindowActiveHandler(provider).ExecuteAsync(Read(), CancellationToken.None);

        Assert.That(outcome.Result!.Value.GetProperty("windows")[0].GetProperty("openedByBaxy").GetBoolean(), Is.False);
    }

    [Test]
    public async Task TheApplicationStatusSaysWhetherBaxyOpenedIt()
    {
        var provenance = new LaunchProvenance(Alive(CalculatorProcess, CalculatorCreation), Watching());
        // A packaged application: its window is the shared frame BAXY's opening verified, drawn by another process.
        provenance.NoteLaunched(CalculatorProcess, CalculatorCreation, CalculatorFrame);
        var launched = new ApplicationWindowStatusHandler(
            new OneStatus((CalculatorFrame, 77, 7)), provenance);
        var theirs = new ApplicationWindowStatusHandler(new OneStatus((321, 500, 9_000)), provenance);
        var unreadable = new ApplicationWindowStatusHandler(new OneStatus((321, 500, 0)), provenance);

        JsonElement opened = (await launched.ExecuteAsync(Read(), CancellationToken.None)).Result!.Value;
        JsonElement notOpened = (await theirs.ExecuteAsync(Read(), CancellationToken.None)).Result!.Value;
        JsonElement unknown = (await unreadable.ExecuteAsync(Read(), CancellationToken.None)).Result!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(opened.GetProperty("openedByBaxy").GetBoolean(), Is.True);
            Assert.That(notOpened.GetProperty("openedByBaxy").GetBoolean(), Is.False);
            Assert.That(notOpened.GetProperty("hasVisibleWindow").GetBoolean(), Is.True);
            // A window whose process creation time could not be read is not said either way.
            Assert.That(unknown.TryGetProperty("openedByBaxy", out _), Is.False);
        });
    }

    // Renew al máximo (F002 en el notebook): «¿abriste Spotify?» over the person's own Spotify was still answered «Sí»
    // with openedByBaxy false; with the aid provenance_next the status says it as a sentence, and with
    // BAXY_AYUDAS=none the fact alone.
    [TestCase("all", true)]
    [TestCase("none", false)]
    public async Task TheApplicationStatusSaysInWordsThatBaxyDidNotOpenIt(string aids, bool hint)
    {
        using IDisposable setting = Baxy.Providers.Windows.Infrastructure.ModelAids.Use(aids);
        var provenance = new LaunchProvenance(Alive(CalculatorProcess, CalculatorCreation), Watching());
        var theirs = new ApplicationWindowStatusHandler(new OneStatus((321, 500, 9_000)), provenance);

        JsonElement notOpened = (await theirs.ExecuteAsync(Read(), CancellationToken.None)).Result!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(notOpened.GetProperty("openedByBaxy").GetBoolean(), Is.False);
            Assert.That(notOpened.TryGetProperty("next", out JsonElement next), Is.EqualTo(hint));
            if (hint)
            {
                Assert.That(next.GetString(), Does.EndWith(
                    "is open, but BAXY did not open it in this session; who opened it, and when, is not known"));
                // Auditoría del Core (w8): never «it was already open»: the person may have opened it during the session.
                Assert.That(next.GetString(), Does.Not.Contain("already"));
            }
        });
    }

    private static OperationInvocation Read() =>
        new("r", "m", "i", JsonDocument.Parse("{\"name\":\"Spotify\"}").RootElement);

    // An application read as installed with one visible window of the given identity.
    private sealed class OneStatus((long Handle, int ProcessId, long Creation) window) : IApplicationInventoryProvider
    {
        public ValueTask<ApplicationInstalledResult> IsInstalledAsync(
            string applicationName, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<ApplicationWindowStatusResult> GetWindowStatusAsync(
            string applicationName, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ApplicationWindowStatusResult(
                applicationName, applicationName, true, true, 1, true, null, [window]));
    }

    private static WindowIdentity Discord() => new(
        (nint)999, 900, 15_000, "Discord", DateTimeOffset.UnixEpoch,
        @"C:\Users\person\AppData\Local\Discord\app-1.0.9200\Discord.exe");

    // The person's input watched since long before the case and none of it reached the launched window.
    private static PersonInputLedger Watching()
    {
        var ledger = new PersonInputLedger(static () => true, static () => true, static () => 1);
        ledger.EnsureWatching();
        return ledger;
    }

    private static readonly int Header = 8 + 2 * IntPtr.Size;

    // A keyboard Raw Input record with no device (injected) and the given extra information.
    private static byte[] InjectedKey(ushort virtualKey, uint extra)
    {
        var record = new byte[Header + 24];
        BinaryPrimitives.WriteUInt32LittleEndian(record, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(Header + 6), virtualKey);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(Header + 12), extra);
        return record;
    }

    // A mouse Raw Input record with no device (injected), the left button going down and the given extra information.
    private static byte[] InjectedClick(uint extra)
    {
        var record = new byte[Header + 24];
        BinaryPrimitives.WriteUInt32LittleEndian(record, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(Header + 4), 0x0001);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(Header + 20), extra);
        return record;
    }

    private static byte[] BareMove() => new byte[Header + 24];

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Baxy.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Baxy.slnx was not found.");
    }

    private static Func<int, long?> Alive(int processId, long creation) =>
        id => id == processId ? creation : null;

    private static WindowsWindowControlProvider Provider(WindowIdentity identity, LaunchProvenance provenance) =>
        new(new OneWindowPlatform(identity), new Applications.WindowsInstalledApplicationOpenProvider(), provenance);

    private static async Task<string> ActiveWindowIdAsync(WindowsWindowControlProvider provider)
    {
        WindowResolveResult result = await provider.ResolveForegroundAsync(CancellationToken.None);
        Assert.That(result.Succeeded && result.Verified, Is.True, result.ErrorCode);
        return result.Windows.Single().WindowId;
    }

    private enum CloseAnswer
    {
        Close,
        Dialog,
        Ignore,
        // APPC2: the application asks in a dialog it draws inside its window (no window of its own), which the
        // system-menu close dismisses (measured on Paint, 1 of 1).
        Drawn,
    }

    private sealed class OneWindowPlatform(WindowIdentity window) : IWindowControlPlatform
    {
        private bool _open = true;
        private bool _asking;

        public CloseAnswer CloseAnswer { get; init; } = CloseAnswer.Close;
        public bool CapturingMicrophone { get; init; }
        public int SystemCloseRequests { get; private set; }

        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;

        public WindowSnapshot? FindForegroundWindow() => _open ? Snapshot() : null;

        public WindowEnumeration FindVisibleWindows(string processName, int limit, bool byTitle = false, int offset = 0,
            bool allWindows = false, CancellationToken cancellationToken = default) => new([], 0, true);

        public WindowSnapshot Observe(WindowIdentity identity) =>
            _open && identity.Handle == window.Handle ? Snapshot() : throw new WindowIdentityChangedException();

        public bool Execute(WindowIdentity identity, WindowControlAction action) => false;
        public bool SetBounds(WindowIdentity identity, WindowBounds bounds) => false;

        public int CloseRequests { get; private set; }

        public bool RequestClose(WindowIdentity identity)
        {
            CloseRequests++;
            switch (CloseAnswer)
            {
                case CloseAnswer.Close:
                    _open = false;
                    break;
                case CloseAnswer.Dialog:
                    _asking = true;
                    break;
                case CloseAnswer.Drawn:
                    Drawing = true;
                    break;
            }

            return true;
        }

        public bool RequestSystemClose(WindowIdentity identity)
        {
            SystemCloseRequests++;
            Drawing = false;
            return true;
        }

        // APPC2: whether the window draws its own dialog inside itself now.
        public bool Drawing { get; set; }

        public bool CapturesMicrophone(WindowIdentity identity) => CapturingMicrophone;

        // Fail-closed unless a case says otherwise, as a platform that cannot tell.
        public bool Console { get; init; } = true;
        public bool WebBrowser { get; init; } = true;
        public int? Tabs { get; init; }

        public bool ShowsConsole(WindowIdentity identity) => Console;
        public bool IsWebBrowser(WindowIdentity identity) => WebBrowser;
        public int? TabCount(WindowIdentity identity) => Tabs;

        public IReadOnlyList<nint> OwnedDialogs(WindowIdentity identity) =>
            _asking ? [(nint)4_040] : [];

        public string[] Buttons { get; init; } = [];
        public nint ButtonsReadOf { get; private set; }

        public IReadOnlyList<string> DialogButtons(nint dialog)
        {
            ButtonsReadOf = dialog;
            return Buttons;
        }

        public string? CancelButton { get; init; }

        public string? DialogCancel(nint dialog, IReadOnlyList<string> buttons) =>
            buttons.FirstOrDefault(button => button == CancelButton);

        public string? DialogTitle(nint dialog) => dialog == (nint)4_040 ? "Bloc de notas" : null;

        public ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        private WindowSnapshot Snapshot() =>
            new(window, "normal", true, new WindowBounds(0, 0, 800, 600), "Ventana");
    }
}
