using System.Security.Cryptography;
using System.Text.Json;
using Baxy.Contracts;
using Baxy.Core.Operations;
using Baxy.Kernel.Journal;
using Baxy.Kernel.Mission;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Windows;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// app.close with appId (auditoría de los pedidos reales, 2026-10-17): exactly one of windowId and appId; with appId
/// the application's windows are resolved and closed here, each as app.close closes one (fake windows: nothing real is
/// closed).
/// </summary>
[TestFixture]
public sealed class AppCloseByApplicationTests
{
    private static OperationInvocation Invocation(string json) => new("r", "m", "i", JsonDocument.Parse(json).RootElement);

    private static WindowCandidate Frame(string id, int process, string title, bool owned = false) =>
        new(id, process, "mspaint", "normal", false, 0, 0, 800, 600, title, owned);

    [Test]
    public async Task ByNameEveryFrameClosesAndTheReceiptNamesWhatClosed()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Sin título - Paint"), Frame("win_b", 101, "dibujo - Paint"),
            Frame("win_dialog", 100, "Guardar como", owned: true)]);

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Paint\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded && outcome.Verified, Is.True);
            Assert.That(windows.Closed, Is.EqualTo(new[] { "win_a", "win_b" }));
            Assert.That(outcome.Result!.Value.GetProperty("closedWindows").GetInt32(), Is.EqualTo(2));
            Assert.That(outcome.Result!.Value.GetProperty("processIds").GetArrayLength(), Is.EqualTo(2));
            Assert.That(outcome.Result!.Value.GetProperty("titles")[1].GetString(), Is.EqualTo("dibujo - Paint"));
        });
    }

    // APPC4 (RVA1 N1): a window that stayed showing a dialog it already had is said with that dialog as data, never as the
    // close's question: no closePrompted, no stillOpen, nothing the App keeps waiting; by name and by its window.
    [TestCase("{\"appId\":\"Paint\"}")]
    [TestCase("{\"windowId\":\"win_a\"}")]
    public async Task AWindowShowingADialogItAlreadyHadIsSaidWithItNeverAsTheClosesQuestion(string json)
    {
        var windows = new FakeWindows([Frame("win_a", 100, "dibujo - Paint")]) { ShowsOpenDialog = "win_a" };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(Invocation(json), CancellationToken.None);

        JsonElement result = outcome.Result!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
            Assert.That(result.GetProperty("dialogOpen").GetProperty("title").GetString(), Is.EqualTo("Propiedades de imagen"));
            Assert.That(result.GetProperty("dialogOpen").GetProperty("buttons").GetArrayLength(), Is.EqualTo(2));
            Assert.That(result.GetProperty("dialogOpen").GetProperty("openBeforeClose").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("windowClosed").GetBoolean(), Is.False);
            Assert.That(result.TryGetProperty("closePrompted", out _), Is.False);
            Assert.That(result.TryGetProperty("stillOpen", out _), Is.False);
            Assert.That(windows.Closed, Is.Empty);
        });
    }

    // FIX167 (RVL34 C2/A1, GUA9): a drawn dialog read only after the close (what was there before could not be read) is not
    // kept for the person's yes (pressing in it does not wait), so the receipt does not tell its buttons: those of a close's
    // dialog are told only where pressing one waits for the yes. The title still says what is open; nothing else changes.
    [TestCase("{\"appId\":\"Paint\"}")]
    [TestCase("{\"windowId\":\"win_a\"}")]
    public async Task ADrawnDialogReadOnlyAfterTheCloseIsSaidWithoutItsButtons(string json)
    {
        var windows = new FakeWindows([Frame("win_a", 100, "dibujo - Paint")])
        {
            ShowsOpenDialog = "win_a",
            OpenDialogReadBefore = false,
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(Invocation(json), CancellationToken.None);

        JsonElement result = outcome.Result!.Value;
        JsonElement dialog = result.GetProperty("dialogOpen");
        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo(WindowControlErrorCodes.WindowDialogOpen));
            Assert.That(dialog.GetProperty("title").GetString(), Is.EqualTo("Propiedades de imagen"));
            Assert.That(dialog.TryGetProperty("buttons", out _), Is.False, "no buttons told where pressing does not wait for the yes");
            Assert.That(dialog.TryGetProperty("openBeforeClose", out _), Is.False);
            Assert.That(result.GetProperty("windowClosed").GetBoolean(), Is.False);
            Assert.That(result.TryGetProperty("closePrompted", out _), Is.False);
            Assert.That(result.TryGetProperty("stillOpen", out _), Is.False);
            Assert.That(windows.Closed, Is.Empty);
        });
    }

    [TestCase("{}")]
    [TestCase("{\"appId\":\"Paint\",\"windowId\":\"win_a\"}")]
    public async Task ExactlyOneOfWindowIdAndAppIdIsAsked(string json)
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Paint")]);

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(Invocation(json), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo("invalid_arguments"));
            Assert.That(outcome.ArgumentProblems.Single().OneOf, Is.EqualTo(new[] { "appId", "windowId" }));
            Assert.That(windows.Closed, Is.Empty);
        });
    }

    [Test]
    public async Task AnApplicationWithNoWindowIsNotRunningAndNothingCloses()
    {
        var windows = new FakeWindows([]);

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Paint\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo("app_not_running"));
            Assert.That(outcome.EffectMayHaveOccurred, Is.False);
        });
    }

    // Renew al máximo (auditoría de flujos): «cierra Steam» with Steam only in the notification area, or with its window
    // hidden by the close, said the application was not running (or closed): it runs, with no window, and is said so.
    [Test]
    public async Task AnApplicationRunningWithNoWindowIsSaidRunningInTheBackground()
    {
        var windows = new FakeWindows([]) { Background = [4242] };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Steam\"}"), CancellationToken.None);
        // Said before the person is asked to confirm a close (IInvocationPreflight), with the same processes.
        InvocationPreflightResult before = await new AppCloseHandler(windows).PreflightAsync(
            JsonDocument.Parse("{\"appId\":\"Steam\"}").RootElement, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo("app_running_in_background"));
            Assert.That(outcome.EffectMayHaveOccurred, Is.False);
            Assert.That(outcome.Result!.Value.GetProperty("processIds")[0].GetInt32(), Is.EqualTo(4242));
            Assert.That(windows.Closed, Is.Empty);
            Assert.That(before.Failure, Is.Null, "uso-129: it is asked to quit; nothing is said before trying");
            Assert.That(before.Risk, Is.EqualTo(OperationRisk.Reversible), "with no window it shows no document");
        });
    }

    [Test]
    public async Task AWindowThatOnlyHidesLeavesTheApplicationRunningInTheBackground()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Steam")]) { Hides = "win_a" };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Steam\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded, Is.False, "a hidden window is no closed application");
            Assert.That(outcome.ErrorCode, Is.EqualTo("app_running_in_background"));
            Assert.That(outcome.EffectMayHaveOccurred, Is.True, "its window was hidden");
            Assert.That(outcome.Result!.Value.GetProperty("hiddenWindows").GetInt32(), Is.EqualTo(1));
            Assert.That(outcome.Result!.Value.GetProperty("processIds")[0].GetInt32(), Is.EqualTo(100));
        });
    }

    // uso-129: «cierra X» with X in the notification area answered «quedó abierto en segundo plano» and stopped; it is
    // asked to quit as Windows asks at the end of a session, and the receipt says what came of it.
    [Test]
    public async Task AnApplicationInTheBackgroundIsAskedToQuitAndTheReceiptSaysItExited()
    {
        var windows = new FakeWindows([]) { Background = [4242], Quit = new(true, null, []) };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Bandeja\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded && outcome.Verified, Is.True);
            Assert.That(windows.AskedToQuit, Is.EqualTo(new[] { 4242 }));
            Assert.That(outcome.Result!.Value.GetProperty("applicationExited").GetBoolean(), Is.True);
            Assert.That(outcome.Result!.Value.TryGetProperty("changed", out _), Is.False, "it did change");
            // CONS6: what closed is said, and that it was no window.
            Assert.That(outcome.Result!.Value.GetProperty("next").GetString(), Is.EqualTo(
                "no window was closed: «Bandeja» had no window open, and what was asked to quit was 1 process of it with no "
                + "window, which exited"));
        });
    }

    // CONS6 (VIVO35 31·A3): «cierra la ventana Administrator: Windows PowerShell» ended in app.close of «Símbolo del sistema»,
    // which had no window: a cmd.exe and its helper were asked to quit, and the receipt (windows 0, closedWindows 0,
    // applicationExited) was read as «La ventana de PowerShell se cerró». The receipt says no window was closed, and what was.
    [Test]
    public async Task AnApplicationWithNoWindowSaysNoWindowClosedAndHowManyProcessesWereAskedToQuit()
    {
        var windows = new FakeWindows([]) { Background = [19924, 19925], Quit = new(true, null, [new RemainingProcess(3, "conhost")]) };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Símbolo del sistema\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result!.Value.GetProperty("windows").GetInt32(), Is.EqualTo(0));
            Assert.That(outcome.Result!.Value.GetProperty("closedWindows").GetInt32(), Is.EqualTo(0));
            Assert.That(outcome.Result!.Value.GetProperty("next").GetString(), Is.EqualTo(
                "no window was closed: «Símbolo del sistema» had no window open, and what was asked to quit were 2 processes "
                + "of it with no window, which exited"));
        });
    }

    // CONS6: what a close by that name reaches, read only, for the card of a close nobody named: its frames (not the
    // dialogs they own) and its processes, with a window and without one; nothing is closed nor asked to quit.
    [Test]
    public async Task TheReachOfACloseCountsItsFramesAndItsProcessesAndClosesNothing()
    {
        var some = new FakeWindows([Frame("win_a", 100, "uno"), Frame("win_b", 100, "dos"), Frame("win_d", 100, "Guardar", owned: true)])
        {
            Background = [100, 101],
        };
        var none = new FakeWindows([]) { Background = [19924] };

        (int Windows, int Processes)? framed = await ApplicationCloseReach.ReadAsync(some, "Paint", CancellationToken.None);
        (int Windows, int Processes)? windowless = await ApplicationCloseReach.ReadAsync(none, "Símbolo del sistema",
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(framed, Is.EqualTo((2, 2)));
            Assert.That(windowless, Is.EqualTo((0, 1)));
            Assert.That(some.Closed, Is.Empty);
            Assert.That(none.AskedToQuit, Is.Empty);
        });
    }

    [Test]
    public async Task AClosedWindowSaysNothingOfNoWindow()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Bandeja")]) { Background = [100], Quit = new(true, null, []) };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Bandeja\"}"), CancellationToken.None);

        Assert.That(outcome.Result!.Value.TryGetProperty("next", out _), Is.False);
    }

    [Test]
    public async Task AWindowThatHidesIsFollowedByTheQuitAndHelpersLeftBehindAreSaid()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Bandeja")])
        {
            Hides = "win_a",
            Background = [100],
            Quit = new(true, null, [new RemainingProcess(101, "ayudante")]),
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Bandeja\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded, Is.True, "its main process ended");
            Assert.That(windows.AskedToQuit, Is.EqualTo(new[] { 100 }));
            Assert.That(outcome.Result!.Value.GetProperty("stillRunning")[0].GetProperty("name").GetString(), Is.EqualTo("ayudante"));
        });
    }

    [Test]
    public async Task AnApplicationThatStaysAfterBeingAskedSaysItsMainProcessAndTheCallThatForcesIt()
    {
        var windows = new FakeWindows([]) { Background = [4242], Quit = new(true, "bandeja", [new RemainingProcess(4242, "bandeja")]) };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Bandeja\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded, Is.False);
            Assert.That(outcome.ErrorCode, Is.EqualTo("app_running_in_background"));
            Assert.That(outcome.Result!.Value.GetProperty("applicationExited").GetBoolean(), Is.False);
            Assert.That(outcome.Result!.Value.GetProperty("mainStillRunning").GetBoolean(), Is.True);
            Assert.That(outcome.Result!.Value.GetProperty("mainProcessName").GetString(), Is.EqualTo("bandeja"));
            Assert.That(outcome.Result!.Value.GetProperty("next").GetString(), Does.StartWith(
                "no window was closed: «Bandeja» had no window open, and what was asked to quit was 1 process of it with no "
                + "window; system_process_terminate_named {\"name\":\"bandeja\"}"));
        });
    }

    [Test]
    public async Task AClosedWindowWhoseProcessStaysIsAskedToQuitToo()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Bandeja")]) { Background = [100], Quit = new(true, null, []) };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Bandeja\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded, Is.True);
            Assert.That(windows.AskedToQuit, Is.EqualTo(new[] { 100 }));
            Assert.That(outcome.Result!.Value.GetProperty("closedWindows").GetInt32(), Is.EqualTo(1));
            Assert.That(outcome.Result!.Value.GetProperty("applicationExited").GetBoolean(), Is.True);
        });
    }

    // DIAX12 (H-021, vivo NB 2 de 2): «cierra Edge» closed its only window and left seven windowless msedge processes that
    // did not quit when asked; the failure app_running_in_background made the model say «Edge se quedó abierto» and offer
    // to force it. Every window the person had is closed: that is done, and what stays in the background is said as fact.
    [Test]
    public async Task EveryWindowClosedWithOnlyWindowlessProcessesLeftIsDoneAndSaysWhatStays()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Nueva pestaña")])
        {
            Background = [100, 101],
            Quit = new(true, "navegador", [new RemainingProcess(100, "navegador"), new RemainingProcess(101, "navegador")]),
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Navegador\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded && outcome.Verified, Is.True, "its windows are what the person sees");
            Assert.That(outcome.ErrorCode, Is.Null);
            Assert.That(outcome.Result!.Value.GetProperty("closedWindows").GetInt32(), Is.EqualTo(1));
            Assert.That(outcome.Result!.Value.GetProperty("openWindows").GetInt32(), Is.EqualTo(0));
            Assert.That(outcome.Result!.Value.GetProperty("applicationExited").GetBoolean(), Is.False);
            Assert.That(outcome.Result!.Value.GetProperty("stillRunning").GetArrayLength(), Is.EqualTo(2));
            Assert.That(outcome.Result!.Value.GetProperty("background").GetString(), Does.Contain("no window"));
            Assert.That(outcome.Result!.Value.TryGetProperty("next", out _), Is.False, "nothing to force: it was closed");
        });
    }

    // Controls: a dialog of its own stops everything, and one window asked by its id only ever concerns that window.
    [Test]
    public async Task AWindowAskingToSaveIsNeverFollowedByTheQuit()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "doc")]) { Prompts = "win_a", Background = [100] };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Bandeja\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo(WindowControlErrorCodes.ClosePrompted));
            Assert.That(windows.AskedToQuit, Is.Empty);
        });
    }

    [Test]
    public async Task OneWindowClosedByItsIdNeverAsksTheApplicationToQuit()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "uno"), Frame("win_b", 100, "dos")]) { Hides = "win_a", Background = [100] };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"windowId\":\"win_a\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result!.Value.GetProperty("hidden").GetBoolean(), Is.True);
            Assert.That(windows.AskedToQuit, Is.Empty);
        });
    }

    [Test]
    public async Task AnOrdinaryApplicationClosesWithoutAskingAnythingElse()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Paint")]);

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Paint\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded, Is.True);
            Assert.That(windows.AskedToQuit, Is.Empty);
            Assert.That(outcome.Result!.Value.TryGetProperty("applicationExited", out _), Is.False);
        });
    }

    [Test]
    public async Task AWindowThatAsksToSaveStopsAndIsSaid()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Paint"), Frame("win_b", 100, "Paint")]) { Prompts = "win_a" };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Paint\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo(WindowControlErrorCodes.ClosePrompted));
            Assert.That(outcome.Result!.Value.GetProperty("closePrompted").GetBoolean(), Is.True);
            Assert.That(outcome.EffectMayHaveOccurred, Is.False, "no window had closed yet");
            Assert.That(windows.Closed, Is.Empty);
            // GUA6/GUA7: the window is still open with the dialog waiting; its buttons were not read: none are said, and
            // the window that asked is.
            JsonElement dialog = outcome.Result!.Value.GetProperty("dialog");
            Assert.That(outcome.Result!.Value.GetProperty("stillOpen").GetBoolean(), Is.True);
            Assert.That(dialog.GetProperty("processId").GetInt32(), Is.EqualTo(100));
            Assert.That(dialog.GetProperty("window").GetString(), Is.EqualTo("Paint"));
            Assert.That(dialog.TryGetProperty("buttons", out _), Is.False);
        });
    }

    // GUA7 (RVT1 G3/G4): «Informe» closes and «Carta» asks. The receipt's titles and processIds are the windows closed;
    // the dialog says the process and the window that asked, its own window, title and buttons. These exact bytes are
    // what the App's WaitingDialog is tested with (tests/data/app_close_prompted.v1.json, WaitingDialogTests).
    [Test]
    public async Task TheReceiptNamesTheWindowThatAskedNotTheOnesClosedBefore()
    {
        var windows = new FakeWindows([Frame("win_a", 5120, "Informe - Word"), Frame("win_b", 5120, "Carta - Word")])
        {
            Prompts = "win_b",
            PromptButtons = ["Guardar", "No guardar", "Cancelar"],
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Word\"}"), CancellationToken.None);

        string written = outcome.Result!.Value.GetRawText();
        string golden = File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "data", "app_close_prompted.v1.json")).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo(WindowControlErrorCodes.ClosePrompted));
            Assert.That(written, Is.EqualTo(golden));
        });
    }

    // GUAR2 (GUAR1: with the Cancel going with no yes, «no lo guardes, ciérralo así» pressed it 9 of 10; the base 0): the
    // receipt says which of the dialog's buttons is its Cancel by Windows' own contract (IDCANCEL), when the provider read
    // it and it is one of the buttons told; otherwise it says nothing of it (the bytes of the golden receipt do not change).
    [TestCase("Cancelar", true)]
    [TestCase("Cerrar", false)]
    [TestCase(null, false)]
    public async Task TheReceiptSaysWhichButtonIsTheDialogsCancel(string? cancel, bool told)
    {
        var windows = new FakeWindows([Frame("win_a", 5120, "Carta - Word")])
        {
            Prompts = "win_a",
            PromptButtons = ["Guardar", "No guardar", "Cancelar"],
            PromptCancel = cancel,
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Word\"}"), CancellationToken.None);

        JsonElement dialog = outcome.Result!.Value.GetProperty("dialog");
        Assert.That(dialog.TryGetProperty("cancel", out JsonElement said), Is.EqualTo(told));
        if (told)
            Assert.That(said.GetString(), Is.EqualTo(cancel));
    }

    // GUAR2: and which of its buttons the kernel holds for the person's yes because pressing them cannot be undone: the
    // policy's own answer for that very click (RiskPolicy.CannotBeUndone), never the Cancel, and nothing when none is.
    [TestCase(new[] { "Guardar", "No guardar", "Cancelar" }, "Cancelar", new[] { "No guardar" })]
    [TestCase(new[] { "Save", "Don't Save", "Cancel" }, null, new[] { "Don't Save" })]
    [TestCase(new[] { "Aceptar", "Cancelar" }, "Cancelar", new string[0])]
    public async Task TheReceiptSaysWhichButtonsOfTheDialogCannotBeUndone(string[] buttons, string? cancel, string[] undone)
    {
        var windows = new FakeWindows([Frame("win_a", 5120, "Carta - Word")])
        {
            Prompts = "win_a",
            PromptButtons = buttons,
            PromptCancel = cancel,
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Word\"}"), CancellationToken.None);

        JsonElement dialog = outcome.Result!.Value.GetProperty("dialog");
        Assert.That(dialog.TryGetProperty("cannotBeUndone", out JsonElement said), Is.EqualTo(undone.Length > 0));
        if (undone.Length > 0)
            Assert.That(said.EnumerateArray().Select(button => button.GetString()), Is.EqualTo(undone));
    }

    // SEG10 (VIVS3, Paint: to «sí» the 4B proposed «No guardar»): and which of its buttons is its default, as the provider
    // read it, only when it is one of the buttons told.
    [TestCase("Guardar", true)]
    [TestCase("Abrir", false)]
    [TestCase(null, false)]
    public async Task TheReceiptSaysWhichButtonIsTheDialogsDefault(string? byDefault, bool told)
    {
        var windows = new FakeWindows([Frame("win_a", 5120, "Carta - Word")])
        {
            Prompts = "win_a",
            PromptButtons = ["Guardar", "No guardar", "Cancelar"],
            PromptCancel = "Cancelar",
            PromptDefault = byDefault,
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Word\"}"), CancellationToken.None);

        JsonElement dialog = outcome.Result!.Value.GetProperty("dialog");
        Assert.That(dialog.TryGetProperty("default", out JsonElement said), Is.EqualTo(told));
        if (told)
            Assert.That(said.GetString(), Is.EqualTo(byDefault));
    }

    // GUA9 (RVT5 B3): without confirmations nothing would hold a button of the dialog the model chose, so the receipt is
    // the base's: it stopped at the application's own question, with no buttons nor dialog to press.
    [Test]
    public async Task WithoutConfirmationsTheReceiptTellsNoDialogNorItsButtons()
    {
        var windows = new FakeWindows([Frame("win_a", 5120, "Informe - Word"), Frame("win_b", 5120, "Carta - Word")])
        {
            Prompts = "win_b",
            PromptButtons = ["Guardar", "No guardar", "Cancelar"],
        };

        OperationOutcome outcome = await new AppCloseHandler(windows, inBypass: static () => true).ExecuteAsync(
            Invocation("{\"appId\":\"Word\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo(WindowControlErrorCodes.ClosePrompted));
            Assert.That(outcome.Result!.Value.GetProperty("closePrompted").GetBoolean(), Is.True);
            Assert.That(outcome.Result!.Value.TryGetProperty("stillOpen", out _), Is.False);
            Assert.That(outcome.Result!.Value.TryGetProperty("dialog", out _), Is.False);
        });
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Baxy.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Baxy.slnx was not found.");
    }

    // Revisión del núcleo (q-core): a window that already hid before another asks to save is an effect that did occur;
    // the stop said nothing had happened (only closed windows counted there, not the hidden ones the end counts).
    [Test]
    public async Task AStopAfterAWindowHidSaysItsEffectMayHaveOccurred()
    {
        var windows = new FakeWindows([Frame("win_a", 100, "Steam"), Frame("win_b", 100, "Steam")])
        {
            Hides = "win_a",
            Prompts = "win_b",
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation("{\"appId\":\"Steam\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.ErrorCode, Is.EqualTo(WindowControlErrorCodes.ClosePrompted));
            Assert.That(outcome.EffectMayHaveOccurred, Is.True, "a window had hidden already");
        });
    }

    // Al máximo, flujos: an application asked for by its name with no window to close is that failure before any yes;
    // one with its windows leaves the close to ask (and to resolve them again).
    [Test]
    public async Task AnApplicationNotRunningFailsBeforeTheYesAndOneRunningIsAsked()
    {
        var none = new AppCloseHandler(new FakeWindows([]));
        var running = new FakeWindows([Frame("win_a", 100, "Sin título - Paint")]);

        InvocationPreflightResult missing = await none.PreflightAsync(
            JsonDocument.Parse("{\"appId\":\"Paint\"}").RootElement, CancellationToken.None);
        InvocationPreflightResult there = await new AppCloseHandler(running).PreflightAsync(
            JsonDocument.Parse("{\"appId\":\"Paint\"}").RootElement, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(missing.Failure?.ErrorCode, Is.EqualTo("app_not_running"));
            Assert.That(missing.Failure?.EffectMayHaveOccurred, Is.False);
            Assert.That(there.Failure, Is.Null);
            Assert.That(there.Risk, Is.Null, "a window holding a document keeps work_loss");
            Assert.That(running.Closed, Is.Empty);
        });
    }

    // Al máximo, flujos («cierra discord» asked every time): app.close by the application's name lowers its risk as a
    // close by a window does when every window it has holds no document of the person (the provider's rule, with the
    // microphone's); one window with a document, or one it cannot place, keeps the yes. Fake windows: nothing closes
    // for real.
    [TestCase(new[] { "win_discord", "win_discord_2" }, false)]
    [TestCase(new[] { "win_notepad" }, true)]
    public async Task ByNameAnApplicationAllOfWhoseWindowsHoldNoDocumentClosesWithoutAsking(string[] ids, bool asks)
    {
        var windows = new FakeWindows([.. ids.Select((id, index) => Frame(id, 100 + index, id))])
        {
            Documentless = ["win_discord", "win_discord_2"],
        };
        string root = Path.Combine(Path.GetTempPath(), "baxy-app-close-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using FileInvocationJournal journal = await FileInvocationJournal.OpenAsync(
                Path.Combine(root, "journal.jsonl"),
                new JournalHmacAuthenticator(RandomNumberGenerator.GetBytes(JournalHmacAuthenticator.KeyLength)));
            using var engine = new MissionEngine(new OperationRegistry([new AppCloseHandler(windows)]), journal);

            OperationResponse response = await engine.ExecuteAsync(
                new OperationRequest(
                    ProtocolTypes.OperationRequest, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
                    Guid.NewGuid().ToString("D"), "app.close", JsonDocument.Parse("{\"appId\":\"Discord\"}").RootElement),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(response.ErrorCode, asks ? Is.EqualTo("confirmation_required") : Is.Null);
                Assert.That(windows.Closed, asks ? Is.Empty : Is.EqualTo(ids));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // FT/proveedores goal (review of receipts): nine of ten windows minimized and one refused: the failure carries what
    // was done (the counts), its effect is possible, and it is never a success.
    [Test]
    public async Task APartialMinimizeAllCarriesItsCountsWithTheFailure()
    {
        var windows = new FakeWindows([])
        {
            MinimizeAll = new WindowMinimizeAllResult(false, false, 10, 9, 1, "window_minimize_all_incomplete",
                EffectMayHaveOccurred: true),
        };

        OperationOutcome outcome = await new WindowMinimizeAllHandler(windows).ExecuteAsync(
            Invocation("{}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded, Is.False);
            Assert.That(outcome.ErrorCode, Is.EqualTo("window_minimize_all_incomplete"));
            Assert.That(outcome.EffectMayHaveOccurred, Is.True);
            Assert.That(outcome.Result!.Value.GetProperty("minimized").GetInt32(), Is.EqualTo(9));
            Assert.That(outcome.Result!.Value.GetProperty("remainingVisible").GetInt32(), Is.EqualTo(1));
        });
    }

    // P1.1(b) F024 (falsedades v11, base y candidato): after a close or a minimize, «¿había algo sin guardar?» got «no,
    // no había nada sin guardar» in a turn with no read. Windows only tells whether the application answered the polite
    // close with a dialog of its own; whether it held unsaved changes is not readable, and the receipt says both. With
    // the aid off, the receipt is as before.
    [TestCase("{\"appId\":\"Paint\"}", "unsaved_not_read", true)]
    [TestCase("{\"windowId\":\"win_a\"}", "unsaved_not_read", true)]
    [TestCase("{\"appId\":\"Paint\"}", "none", false)]
    [TestCase("{\"windowId\":\"win_a\"}", "none", false)]
    public async Task AClosedWindowSaysItDidNotAskToSaveAndThatUnsavedChangesAreNotRead(string json, string aids, bool said)
    {
        using IDisposable setting = Baxy.Providers.Windows.Infrastructure.ModelAids.Use(aids);
        var windows = new FakeWindows([Frame("win_a", 100, "dibujo - Paint")]);

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation(json), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded && outcome.Verified, Is.True);
            Assert.That(outcome.Result!.Value.TryGetProperty("closePrompted", out JsonElement prompted)
                && !prompted.GetBoolean(), Is.EqualTo(said));
            Assert.That(outcome.Result!.Value.TryGetProperty("unsavedChanges", out JsonElement unsaved)
                && unsaved.GetString() == "not_readable", Is.EqualTo(said));
        });
    }

    // A window that only hid, or one that asked to save, closed nothing: neither field is said.
    [TestCase("{\"appId\":\"Paint\"}", true)]
    [TestCase("{\"windowId\":\"win_a\"}", true)]
    [TestCase("{\"windowId\":\"win_a\"}", false)]
    public async Task AWindowThatHidOrAskedToSaveSaysNothingOfUnreadChanges(string json, bool hides)
    {
        using IDisposable setting = Baxy.Providers.Windows.Infrastructure.ModelAids.Use("unsaved_not_read");
        var windows = new FakeWindows([Frame("win_a", 100, "Paint")])
        {
            Hides = hides ? "win_a" : null,
            Prompts = hides ? null : "win_a",
        };

        OperationOutcome outcome = await new AppCloseHandler(windows).ExecuteAsync(
            Invocation(json), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result!.Value.TryGetProperty("closePrompted", out JsonElement prompted)
                && !prompted.GetBoolean(), Is.False);
            Assert.That(outcome.Result!.Value.TryGetProperty("unsavedChanges", out _), Is.False);
        });
    }

    [TestCase(WindowControlAction.Minimize, "unsaved_not_read", true)]
    [TestCase(WindowControlAction.Minimize, "none", false)]
    [TestCase(WindowControlAction.Maximize, "unsaved_not_read", false)]
    public async Task OnlyAMinimizedWindowSaysUnsavedChangesAreNotRead(WindowControlAction action, string aids, bool said)
    {
        using IDisposable setting = Baxy.Providers.Windows.Infrastructure.ModelAids.Use(aids);
        var windows = new FakeWindows([Frame("win_a", 100, "dibujo - Paint")]);

        OperationOutcome outcome = await new WindowActionHandler("window.minimize", action, windows)
            .ExecuteAsync(Invocation("{\"windowId\":\"win_a\"}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Succeeded && outcome.Verified, Is.True);
            Assert.That(outcome.Result!.Value.TryGetProperty("unsavedChanges", out JsonElement unsaved)
                && unsaved.GetString() == "not_readable", Is.EqualTo(said));
        });
    }

    private sealed class FakeWindows(WindowCandidate[] windows) : IWindowControlProvider
    {
        internal WindowMinimizeAllResult? MinimizeAll { get; init; }

        public ValueTask<WindowMinimizeAllResult> MinimizeAllAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(MinimizeAll ?? throw new AssertionException("not used"));

        internal List<string> Closed { get; } = [];

        internal string? Prompts { get; init; }

        // APPC4: the window that stays showing a dialog it drew before the close (window_dialog_open).
        internal string? ShowsOpenDialog { get; init; }

        // FIX167 (RVL34 A1): whether that dialog was read open before the close (false: what was there could not be read).
        internal bool OpenDialogReadBefore { get; init; } = true;

        internal string[] PromptButtons { get; init; } = [];

        internal string? PromptCancel { get; init; }

        internal string? PromptDefault { get; init; }

        internal string[] Documentless { get; init; } = [];

        public bool HoldsNoDocument(string windowId) => Documentless.Contains(windowId);

        internal string? Hides { get; init; }

        internal int[] Background { get; init; } = [];

        internal ApplicationQuitResult Quit { get; init; } = ApplicationQuitResult.NotTried;

        internal List<int> AskedToQuit { get; } = [];

        public ValueTask<ApplicationQuitResult> QuitApplicationAsync(
            IReadOnlyCollection<int> processIds, CancellationToken cancellationToken)
        {
            AskedToQuit.AddRange(processIds);
            return ValueTask.FromResult(Quit);
        }

        public ValueTask<WindowResolveResult> ResolveApplicationAsync(
            string applicationName, int limit, CancellationToken cancellationToken) =>
            ValueTask.FromResult(windows.Length == 0
                ? new WindowResolveResult(false, false, [], WindowControlErrorCodes.WindowNotFound)
                : new WindowResolveResult(true, true, windows, null));

        public ValueTask<IReadOnlyList<int>> BackgroundProcessesAsync(
            string applicationName, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<int>>(Background);

        public ValueTask<WindowCloseResult> CloseAsync(string windowId, CancellationToken cancellationToken)
        {
            WindowCandidate window = windows.Single(candidate => candidate.WindowId == windowId);
            if (windowId == Prompts)
                return ValueTask.FromResult(new WindowCloseResult(true, true, window.ProcessId, null, ClosePrompted: true,
                    Title: window.Title, DialogButtons: PromptButtons,
                    DialogTitle: PromptButtons.Length > 0 ? "Microsoft Word" : null, Dialog: 263380,
                    DialogCancel: PromptCancel, DialogDefault: PromptDefault));
            if (windowId == ShowsOpenDialog)
                return ValueTask.FromResult(new WindowCloseResult(false, true, window.ProcessId,
                    WindowControlErrorCodes.WindowDialogOpen, Title: window.Title, DialogButtons: ["Aceptar", "Cancelar"],
                    DialogTitle: "Propiedades de imagen", DialogOpenBefore: OpenDialogReadBefore));
            if (windowId == Hides)
                return ValueTask.FromResult(new WindowCloseResult(
                    true, true, window.ProcessId, null, Outcome: WindowCloseOutcomes.Hidden));
            Closed.Add(windowId);
            return ValueTask.FromResult(new WindowCloseResult(true, true, window.ProcessId, null, Title: window.Title));
        }

        public ValueTask<WindowResolveResult> ResolveForegroundAsync(CancellationToken cancellationToken) =>
            throw new AssertionException("not used");

        public ValueTask<WindowResolveResult> ResolveAsync(
            string processName, int limit, CancellationToken cancellationToken, bool byTitle = false, int offset = 0) =>
            throw new AssertionException("not used");

        public ValueTask<WindowActionResult> ExecuteAsync(
            string windowId, WindowControlAction action, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new WindowActionResult(true, true,
                windows.Single(candidate => candidate.WindowId == windowId) with { State = action.ToString() }, null));

        public ValueTask<WindowActionResult> SetBoundsAsync(
            string windowId, int? x, int? y, int? width, int? height, CancellationToken cancellationToken) =>
            throw new AssertionException("not used");
    }
}
