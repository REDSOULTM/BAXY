using System.Diagnostics;
using System.Text.Json;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

[TestFixture]
public sealed class DesktopMessagingAdapterTests
{
    [TestCase("Hola", "Hola", true)]
    [TestCase("Tú: Hola", "Hola", true)]
    [TestCase("ecHola", "Hola", false)]
    [TestCase("HolaMundo", "Hola", false)]
    [TestCase("Hóla", "hola", true)]
    public void VisibleEvidenceRequiresACompleteFoldedPhrase(
        string source,
        string expected,
        bool result) =>
        Assert.That(
            WindowsDesktopMessagingAutomation.ContainsPhrase(source, expected),
            Is.EqualTo(result));

    // Auditoría final: a shown name (a header line, a chat-list row) names the recipient only when it is the recipient,
    // folded; more words around it make another name.
    [TestCase("Nube77", "ron", false)]
    [TestCase("Juana", "ana", false)]
    [TestCase("@Nube77", "nube77", true)]
    [TestCase("Nube77 Fan", "Nube77", false)]
    [TestCase("Ana María", "ana maria", true)]
    [TestCase("María Ana", "ana maria", false)]
    [TestCase("Mario", "Maria", false)]
    [TestCase("Nube77", "!!!", false)]
    public void ARecipientIsNamedOnlyByItsWholeName(string shown, string recipient, bool named) =>
        Assert.That(WindowsDesktopMessagingAutomation.NamesRecipient(shown, recipient), Is.EqualTo(named));

    // Discord's title: with the client's own part taken away, the one part left is the recipient.
    [TestCase("Discord | @Nube77", "nube77", true)]
    [TestCase("Nube77 - Discord", "Nube77", true)]
    [TestCase("Discord | @Nube77 Fan", "Nube77", false)]
    [TestCase("#general | BAXY - Discord", "BAXY", false)]
    [TestCase("Discord", "Discord", false)]
    public void ADiscordTitleNamesTheRecipientOnlyAsItsConversation(string title, string recipient, bool named) =>
        Assert.That(WindowsDesktopMessagingAutomation.TitleNamesRecipient(title, recipient), Is.EqualTo(named));

    // A quick-switcher row writes the account after the name. DEMA1 (FALLOS #4: chats of people whose name only began as
    // the one asked were opened): it is opened only when its own name, the account set aside, is the recipient, as the
    // title must be; a longer name of the same first words is someone else's and is not pressed.
    [TestCase("Nube77 .brindlemar.7310", "Nube77", true)]
    [TestCase("Ana, usuario, ana.91", "Ana", true)]
    [TestCase("Ronaldo", "Ron", false)]
    [TestCase("Nube77 Fan", "Nube77", false)]
    [TestCase("Nube77 Fan .ronfan_2", "Nube77", false)]
    [TestCase("Ana Pérez, usuario, anap", "Ana", false)]
    [TestCase("Ana Pérez (mensaje directo)", "Ana", false)]
    [TestCase("Ana Pérez (mensaje directo)", "ana perez", true)]
    // DEMA2 (RVQ de dema1-bc): a last word is an account only when the switcher writes it as one, after a space and with a dot
    // before it; «v2», «22», «p.» or «3b» close a name (a group, a person) and set nothing aside.
    [TestCase("Equipo v2", "Equipo", false)]
    [TestCase("Ana 22", "Ana", false)]
    [TestCase("Juan p.", "Juan", false)]
    [TestCase("Grupo de clase 3b", "Grupo de clase", false)]
    [TestCase("Ana 22, usuario, ana22", "Ana", false)]
    [TestCase("Equipo v2", "Equipo v2", true)]
    [TestCase("Nora Bustos .norab_7", "Nora Bustos", true)]
    [TestCase("Nora Bustos .norab_7", "Nora", false)]
    // Ronda final 30: a voice channel's row is never opened (it could join the call); a text channel's is.
    [TestCase("Sala de Pedro, Canal de voz, Amigos", "Pedro", false)]
    [TestCase("Pedro's room, Voice channel, Friends", "Pedro", false)]
    [TestCase("pedro, Canal de texto, Amigos", "Pedro", true)]
    public void ASwitcherRowIsOpenedOnlyWhenItsOwnNameIsTheRecipient(string row, string recipient, bool named) =>
        Assert.That(WindowsDesktopMessagingAutomation.RowNamesRecipient(row, recipient), Is.EqualTo(named));

    // Auditoría final: the WhatsApp chat list is read before anything is opened; only a row that is the recipient,
    // apart from the time at its right end, is a hit. A preview that begins with the name is not.
    [Test]
    public void TheChatListRowThatIsTheRecipientIsTheOnlyHit()
    {
        static WindowsVisibleOcrLocator.LayoutLine Line(params (string Text, double X)[] words) => new(
            string.Join(' ', words.Select(word => word.Text)), words[0].X, 200, 300, 16,
            [.. words.Select(word => new WindowsVisibleOcrLocator.LayoutWord(word.Text, word.X, 200, word.Text.Length * 8, 16))]);
        WindowsVisibleOcrLocator.LayoutLine[] rows =
        [
            Line(("Juan", 140), ("Pérez", 180), ("12:30", 340)),
            Line(("Juan", 140), ("Pérez:", 180), ("hola", 232)),
            Line(("Juan", 140), ("Pérez", 180), ("Soto", 224), ("ayer", 340)),
        ];
        IReadOnlyList<(double X, double Y)> hits = WindowsDesktopMessagingAutomation.RowsNamingRecipient(rows, "juan perez");
        Assert.Multiple(() =>
        {
            Assert.That(hits, Has.Count.EqualTo(1));
            Assert.That(hits[0].X, Is.EqualTo(180).Within(1));
            Assert.That(hits[0].Y, Is.EqualTo(208).Within(1));
        });
    }

    // Uso real 2026-11-02: the search showed the chat whose name is the recipient plus an emoji, another whose name
    // starts the same, and a group and messages whose lines begin with the recipient as their author («Nora 😀: …»).
    // The OCR drops the emoji and its gap set the author apart as if it were a row: three hits, «ambiguous», nothing
    // written. A name followed by its colon or by the words of a message is a message's author, not a chat's row.
    [Test]
    public void AMessagesAuthorIsNotAChatRow()
    {
        WindowsVisibleOcrLocator.LayoutLine[] rows =
        [
            Line(200, ("Nora", 140), ("23:10", 340)),
            Line(222, ("Tú:", 140), ("nos", 168), ("vemos", 196)),
            Line(260, ("Noracita", 140), ("ayer", 340)),
            Line(320, ("Amigas", 140), ("lunes", 340)),
            Line(342, ("Nora", 140), (":", 200), ("jajaja", 210)),
            Line(400, ("Amigas", 140), ("10/10/2026", 300)),
            Line(422, ("Nora", 140), ("trae", 200), ("pan", 236)),
        ];

        IReadOnlyList<(double X, double Y)> hits = WindowsDesktopMessagingAutomation.RowsNamingRecipient(rows, "nora");

        Assert.That(hits, Has.Count.EqualTo(1));
        Assert.That(hits[0].Y, Is.EqualTo(208).Within(1));
    }

    // Uso real 2026-11-03: the search showed one chat named the recipient and, under a section header further left, groups
    // whose second line says the recipient is also a member; the client paints the matched name in another colour and
    // the OCR read it as a line of its own, so each group's second line looked like a row: «varios chats», nothing sent.
    // A line right under another line of the same column is a row's second line, never a row.
    [Test]
    public void ARowsSecondLineIsNotARow()
    {
        WindowsVisibleOcrLocator.LayoutLine[] rows =
        [
            Line(200, ("Zarvo", 140), ("0:47", 440)),
            Line(222, ("hola", 140)),
            Line(270, ("Grupos", 40), ("en", 96), ("común", 116)),
            Line(310, ("Taller", 140), ("lunes", 440)),
            Line(332, ("Zarvo", 140)),
            Line(332, ("también", 200), ("está", 264), ("aquí", 300)),
            Line(380, ("Asado", 140), ("ayer", 440)),
            Line(402, ("~Zarvo", 140)),
        ];

        IReadOnlyList<(double X, double Y)> hits = WindowsDesktopMessagingAutomation.RowsNamingRecipient(rows, "zarvo");

        Assert.That(hits, Has.Count.EqualTo(1));
        Assert.That(hits[0].Y, Is.EqualTo(208).Within(1));
    }

    // Uso real 2026-11-03: the same name was also the title of a result in a later section (the messages found), under
    // its own header: the client ranks its sections, so the one row of the first section that holds the name is the
    // chat; two rows of the same section are still ambiguous.
    [Test]
    public void TheOneRowOfTheFirstSectionThatHoldsTheNameIsTheChat()
    {
        WindowsVisibleOcrLocator.LayoutLine[] ranked =
        [
            Line(200, ("Zarvo", 140), ("ayer", 440)),
            Line(222, ("hola", 160)),
            Line(260, ("Zarvocito", 140), ("ayer", 440)),
            Line(330, ("Mensajes", 40)),
            Line(370, ("Zarvo", 140), ("22/10", 420)),
            Line(392, ("Zarvo", 160)),
        ];
        WindowsVisibleOcrLocator.LayoutLine[] same =
        [
            Line(200, ("Zarvo", 140), ("ayer", 440)),
            Line(260, ("Zarvo", 140), ("lunes", 440)),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(WindowsDesktopMessagingAutomation.RowsNamingRecipient(ranked, "zarvo").Select(static hit => hit.Y),
                Is.EqualTo(new[] { 208.0 }).Within(1));
            Assert.That(WindowsDesktopMessagingAutomation.RowsNamingRecipient(same, "zarvo"), Has.Count.EqualTo(2));
        });
    }

    // The rows a list really holds under the recipient's name stay ambiguous, and the result names them (their lines),
    // never the other lines of the list (a name that only starts the same is no candidate): the model asks «¿a cuál?».
    [Test]
    public void AnAmbiguousSearchNamesTheRowsThatAreTheRecipient()
    {
        WindowsVisibleOcrLocator.LayoutLine[] rows =
        [
            Line(200, ("Nora", 140), ("23:10", 340)),
            Line(260, ("Noracita", 140), ("ayer", 340)),
            Line(320, ("Nora", 140), ("11:10", 300), ("p.", 344), ("m.", 360)),
        ];

        DesktopRecipientObservation unresolved = WindowsDesktopMessagingAutomation.UnresolvedChatList(42, 7, rows, "nora");

        Assert.Multiple(() =>
        {
            Assert.That(unresolved.ErrorCode, Is.EqualTo("recipient_ambiguous"));
            Assert.That(unresolved.EffectObserved, Is.True);
            Assert.That(unresolved.Candidates, Is.EqualTo(new[] { "Nora 23:10", "Nora 11:10 p. m." }));
            Assert.That(unresolved.CandidateCount, Is.EqualTo(2));
        });
    }

    private static WindowsVisibleOcrLocator.LayoutLine Line(double y, params (string Text, double X)[] words) => new(
        string.Join(' ', words.Select(word => word.Text)), words[0].X, y, 300, 16,
        [.. words.Select(word => new WindowsVisibleOcrLocator.LayoutWord(word.Text, word.X, y, word.Text.Length * 8, 16))]);

    // C2: the header line that names the recipient is what is said, with no letter of tolerance.
    [Test]
    public void TheHeaderLineThatNamesTheRecipientIsTheOneSaid()
    {
        Assert.Multiple(() =>
        {
            Assert.That(WindowsDesktopMessagingAutomation.HeaderLine("Misica\nMúsica  \nMusica", "Música"), Is.EqualTo("Música"));
            Assert.That(WindowsDesktopMessagingAutomation.HeaderLine("Misica\nMarios", "Música"), Is.Null);
            Assert.That(WindowsDesktopMessagingAutomation.HeaderLine("Mario\nMario", "Maria"), Is.Null);
        });
    }

    // C3: a search whose rows never named the recipient is «recipient_not_found» with the row it showed; text that may
    // have reached a composer keeps its possible effect and code. Ronda final 12: the switcher opened, typed into and
    // closed is an effect either way.
    [Test]
    public void ASearchThatNamedNobodySaysTheRowItShowed()
    {
        DesktopRecipientObservation untouched = WindowsDesktopMessagingAutomation.NotNamedInSearch(
            WindowsDesktopMessagingAutomation.UnverifiedChat(42, 7, composerUntouched: true), "Ronaldo");
        DesktopRecipientObservation touched = WindowsDesktopMessagingAutomation.NotNamedInSearch(
            WindowsDesktopMessagingAutomation.UnverifiedChat(42, 7, composerUntouched: false), null);
        Assert.Multiple(() =>
        {
            Assert.That(untouched.ErrorCode, Is.EqualTo(WindowsDesktopMessagingAutomation.RecipientNotFound));
            Assert.That(untouched.EffectObserved, Is.True);
            Assert.That(untouched.Shown, Is.EqualTo("Ronaldo"));
            Assert.That(touched.ErrorCode, Is.EqualTo("recipient_identity_not_verified"));
            Assert.That(touched.EffectObserved, Is.True);
            Assert.That(touched.Shown, Is.Null);
        });
    }

    [Test]
    public async Task AFailedLookupCarriesTheRowItSaw()
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(false, false, (nint)42, 7, "recipient_not_found", "Ronaldo"),
            new DesktopMessageObservation(true, true, "hash", null));
        using var adapter = new DesktopMessagingAdapter(automation);

        ExternalCapabilityReceipt resolved = await adapter.InvokeAsync(
            "message.draft",
            Json("""{"channel":"discord","recipient":"Ron","text":"hola"}"""),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.Verified, Is.False);
            Assert.That(resolved.ErrorCode, Is.EqualTo("recipient_not_found"));
            Assert.That(resolved.Result?.GetProperty("observed").GetString(), Is.EqualTo("Ronaldo"));
        });
    }

    // C4: a delivery read says whether it matched exactly or only with the OCR tolerance.
    [TestCase("Tú: hola test 15:32", "hola test", "exact")]
    [TestCase("Holatest 15:32", "hola test", "tolerant")]
    [TestCase("probanda", "probando", "tolerant")]
    [TestCase("otra cosa", "probando", null)]
    // FT/proveedores goal (review of receipts): a short word the draft lacks is not a match; joined to its neighbour
    // by a lost space it still is.
    [TestCase("quiero ir mañana", "no quiero ir mañana", null)]
    [TestCase("noquiero ir manana", "no quiero ir mañana", "tolerant")]
    // One letter misread in the whole text stays the OCR tolerance (SpacelessMatches).
    [TestCase("no quiero lr mañana", "no quiero ir mañana", "tolerant")]
    public void ADeliveryReadSaysHowItMatched(string observed, string expected, string? match) =>
        Assert.That(WindowsDesktopMessagingAutomation.TextMatch(observed, expected), Is.EqualTo(match));

    // Renew al máximo (w8): «exact» is one OCR pass showing the phrase whole, never a phrase made of two passes joined;
    // what the joined passes show is still the tolerant match, so what verifies is unchanged.
    [TestCase(new[] { "hola" , "hola" }, "hola hola", "tolerant")]
    [TestCase(new[] { "hola hola", "" }, "hola hola", "exact")]
    [TestCase(new[] { "nada", "otra" }, "hola", null)]
    public void AnExactMatchIsOnePassShowingTheWholePhrase(string[] passes, string expected, string? match) =>
        Assert.That(WindowsDesktopMessagingAutomation.TextMatch(new OcrText(string.Join('\n', passes), passes), expected),
            Is.EqualTo(match));

    // C5: the send and the draft read the composer before typing and never clear it first; the read (a select-all
    // whose picture shows text) deletes nothing and stops on the person's draft.
    [TestCase("SendInBurstAsync(")]
    [TestCase("DraftInBurstAsync(")]
    public void TheComposerIsReadBeforeTypingAndNeverClearedFirst(string flow)
    {
        string source = AdapterSource();
        int start = source.IndexOf("private static async ValueTask<DesktopMessageObservation> " + flow, StringComparison.Ordinal);
        int typed = source.IndexOf("SendText(text);", Math.Max(start, 0), StringComparison.Ordinal);
        int read = source.IndexOf("private static async ValueTask<bool> ComposerHoldsTextAsync(", StringComparison.Ordinal);
        int readEnd = source.IndexOf("\n    }\n", Math.Max(read, 0), StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(start, Is.GreaterThan(0));
            Assert.That(read, Is.GreaterThan(0));
            Assert.That(source[start..typed], Does.Contain("ComposerHoldsTextAsync("));
            Assert.That(source[start..typed], Does.Contain("return new(false, false, string.Empty, ComposerHasPersonDraft) { EffectMayHaveOccurred = true, StoppedBeforeEnter = \""));
            Assert.That(source[start..typed], Does.Not.Contain("VirtualKeyBack"));
            Assert.That(source[read..readEnd], Does.Not.Contain("VirtualKeyBack"));
        });
    }

    // Uso-128 (cosecha 18:45): the band's picture under Discord's switcher saw its backdrop fading, with the focus in the
    // switcher's own field: no composer gets those keys, so the read that stops on a person's draft does not run.
    [Test]
    public void TheSwitchersFocusSparesTheDraftRead()
    {
        string source = AdapterSource();
        int retried = source.IndexOf("AfterSearchWait(input, retried: true) == SearchStep.Refuse", StringComparison.Ordinal);
        int read = source.IndexOf("ComposerHoldsTextAsync(", Math.Max(retried, 0), StringComparison.Ordinal);
        Assert.That(retried, Is.GreaterThan(0));
        Assert.That(source[retried..read], Does.Contain("Focused is not { InDialog: true }"));
    }

    // C7: every flow that resizes the person's window to the normalized layout runs inside InNormalizedWindowAsync,
    // which gives the window its size back in a finally.
    [Test]
    public void EveryResizedFlowGivesThePersonsWindowItsSizeBack()
    {
        string source = AdapterSource();
        int wrapper = source.IndexOf("private static async ValueTask<T> InNormalizedWindowAsync<T>(", StringComparison.Ordinal);
        int wrapperEnd = source.IndexOf("\n    }\n", Math.Max(wrapper, 0), StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(wrapper, Is.GreaterThan(0));
            Assert.That(source[wrapper..wrapperEnd], Does.Contain("finally"));
            Assert.That(source[wrapper..wrapperEnd], Does.Contain("ResizeWindow(handle, size);"));
            Assert.That(source, Does.Contain("flow => ResolveInBurstAsync("));
            Assert.That(source, Does.Contain("flow => SendInBurstAsync("));
            Assert.That(source, Does.Contain("flow => DraftInBurstAsync("));
            Assert.That(source.Split("NormalizeWindow(channel, handle)").Length - 1, Is.EqualTo(1));
        });
    }

    private static string AdapterSource()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Baxy.slnx")))
        {
            root = root.Parent;
        }

        Assert.That(root, Is.Not.Null, "Baxy.slnx was not found.");
        return File.ReadAllText(Path.Combine(
            root!.FullName, "src", "Baxy.Providers.Windows", "External", "DesktopMessagingAdapter.cs"));
    }

    // G1 (2026-10-11): the typed draft is read only once the composer band's
    // content changed; a blinking caret (one or two columns) is not a change, so
    // it never starts an OCR pass that holds the CPU the client needs to draw.
    [Test]
    public void CaretBlinkIsNotAContentChange()
    {
        byte[] before = Band(static (_, _) => false);
        byte[] caret = Band(static (x, y) => x is 40 or 41 && y is > 5 and < 25);

        Assert.Multiple(() =>
        {
            Assert.That(WindowsDesktopMessagingAutomation.ContentChanged(before, caret), Is.False);
            Assert.That(WindowsDesktopMessagingAutomation.ContentChanged(before, before), Is.False);
        });
    }

    // Uso real 2026-10-21 (e2e del notebook, 125 %): Discord's caret blinking off changed 5 columns of an empty composer.
    [Test]
    public void AScaledCaretBlinkingIsNoContentChange()
    {
        byte[] shown = Band(static (x, y) => x is >= 40 and < 45 && y is > 5 and < 25);
        byte[] hidden = Band(static (x, y) => false);
        Assert.That(WindowsDesktopMessagingAutomation.ContentChanged(shown, hidden), Is.False);
    }

    // Feria 2026-12-03 (notebook, Discord at half the screen, 125 %): a typed draft has two pictures, caret shown and caret
    // hidden, and OCR read one of them right and the other wrong (a short token with figures). Only the first picture
    // that held still was read; its caret twin was never tried and the draft failed 5 of 5 (message_draft_not_verified)
    // with the text on screen. A picture already read is not read again, its caret twin is, and nothing that has not
    // held still or still matches the empty composer.
    [Test]
    public void TheCaretTwinOfATypedDraftIsReadAgainButNotTheSamePicture()
    {
        byte[] empty = Band(static (x, y) => x is 2 && y is > 5 and < 25);
        byte[] caretShown = Band(static (x, y) => (x is >= 10 and < 40 && y is > 8 and < 20) || (x is 41 && y is > 5 and < 25));
        byte[] caretHidden = Band(static (x, y) => x is >= 10 and < 40 && y is > 8 and < 20);
        byte[] landing = Band(static (x, y) => x is >= 10 and < 25 && y is > 8 and < 20);
        var read = new List<byte[]> { caretShown };

        Assert.Multiple(() =>
        {
            Assert.That(WindowsDesktopMessagingAutomation.TypedFrameToRead(empty, caretShown, caretHidden, false, read), Is.True);
            Assert.That(WindowsDesktopMessagingAutomation.TypedFrameToRead(empty, caretHidden, caretShown, false, read), Is.False);
            Assert.That(WindowsDesktopMessagingAutomation.TypedFrameToRead(empty, caretShown, caretShown, true, read), Is.False);
            Assert.That(WindowsDesktopMessagingAutomation.TypedFrameToRead(empty, landing, caretHidden, false, []), Is.False);
            Assert.That(WindowsDesktopMessagingAutomation.TypedFrameToRead(empty, landing, caretHidden, true, []), Is.True);
            Assert.That(WindowsDesktopMessagingAutomation.TypedFrameToRead(empty, empty, empty, false, []), Is.False);
            Assert.That(WindowsDesktopMessagingAutomation.TypedFrameToRead(empty, null, caretHidden, false, []), Is.False);
        });
    }

    [Test]
    public void TypedGlyphsAreAContentChange()
    {
        byte[] before = Band(static (x, y) => x is 40 && y is > 5 and < 25);
        byte[] typed = Band(static (x, y) => x is >= 40 and < 52 && y is > 8 and < 20);
        byte[] resized = WindowsDesktopMessagingAutomation.EncodeBmp(100, 31, new byte[100 * 31 * 4]);

        Assert.Multiple(() =>
        {
            Assert.That(WindowsDesktopMessagingAutomation.ContentChanged(before, typed), Is.True);
            Assert.That(WindowsDesktopMessagingAutomation.ContentChanged(before, resized), Is.True);
        });
    }

    // Feria 02-12-2026: «composer_has_person_draft» left message.send from the lookup (with the focus in the search) and
    // from the send itself (before typing), and «recipient_identity_not_verified» from WhatsApp's header or Discord's
    // title, all with the same receipt: where it stopped could not be told. Every such exit names its own stage, Discord's
    // two before the name is typed too (the focus not read as it is, the switcher not opened).
    [TestCase("search_composer_check")]
    [TestCase("switcher_composer_check")]
    [TestCase("composer_check")]
    [TestCase("draft_composer_check")]
    [TestCase("header_check")]
    [TestCase("title_check")]
    [TestCase("search_results")]
    [TestCase("switcher_focus_check")]
    [TestCase("switcher_open")]
    public void EachExitOfAPersonDraftOrAnUnverifiedChatNamesItsOwnStage(string stage)
    {
        string source = AdapterSource();
        int first = source.IndexOf($" = \"{stage}\"", StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.GreaterThan(0), $"no exit names the stage {stage}");
            Assert.That(source.IndexOf($" = \"{stage}\"", first + 1, StringComparison.Ordinal), Is.EqualTo(-1),
                $"the stage {stage} names more than one exit");
        });
    }

    [Test]
    public void EveryPersonDraftExitNamesAStage()
    {
        string[] exits = AdapterSource().Split("return new(", StringSplitOptions.None)[1..]
            .Select(rest => rest[..rest.IndexOf(';', StringComparison.Ordinal)])
            .Where(exit => exit.Contains(", ComposerHasPersonDraft)", StringComparison.Ordinal))
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(exits, Has.Length.EqualTo(4));
            foreach (string exit in exits)
                Assert.That(exit, Does.Contain("StoppedAt = \"").Or.Contain("StoppedBeforeEnter = \""));
        });
    }

    [Test]
    public async Task APersonDraftFoundBeforeTypingSaysItsStage()
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"),
            new DesktopMessageObservation(false, false, string.Empty, WindowsDesktopMessagingAutomation.ComposerHasPersonDraft)
            {
                EffectMayHaveOccurred = true,
                StoppedBeforeEnter = "composer_check",
            });
        string destinations = TestDestinations("""{"discord":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
                "message.send", Json("""{"channel":"discord","recipient":"Letras","text":"ya voy"}"""), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(receipt.ErrorCode, Is.EqualTo(WindowsDesktopMessagingAutomation.ComposerHasPersonDraft));
                Assert.That(receipt.Result!.Value.TryGetProperty("stoppedAt", out JsonElement stage), Is.True);
                Assert.That(stage.ValueKind == JsonValueKind.String ? stage.GetString() : null, Is.EqualTo("composer_check"));
                Assert.That(receipt.Result.Value.TryGetProperty("text", out _), Is.False);
                Assert.That(receipt.Result.Value.TryGetProperty("displayName", out _), Is.False);
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    [Test]
    public async Task AHeaderThatDidNotNameTheRecipientSaysItsStage()
    {
        var automation = new StubAutomation(
            WindowsDesktopMessagingAutomation.NotNamedInHeader((nint)42, 7, new OcrText("", ["Otra fila\n"]), "Otra fila"),
            new DesktopMessageObservation(true, true, string.Empty, null));

        using var adapter = new DesktopMessagingAdapter(automation);
        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "message.send", Json("""{"channel":"whatsapp","recipient":"Letras","text":"ya voy"}"""), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("recipient_identity_not_verified"));
            Assert.That(receipt.Result!.Value.TryGetProperty("stoppedAt", out JsonElement stage), Is.True);
            Assert.That(stage.ValueKind == JsonValueKind.String ? stage.GetString() : null, Is.EqualTo("header_check"));
        });
    }

    private static byte[] Band(Func<int, int, bool> lit)
    {
        const int width = 100;
        const int height = 30;
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (lit(x, y))
                {
                    pixels.AsSpan((y * width + x) * 4, 3).Fill(220);
                }
            }
        }

        return WindowsDesktopMessagingAutomation.EncodeBmp(width, height, pixels);
    }

    [Test]
    public async Task RedirectedOcrProcessDrainsStandardErrorConcurrently()
    {
        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/s");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add(
            "(for /L %i in (1,1,8192) do @echo 012345678901234567890123456789 1>&2)"
            + " & @echo expected");
        using Process process = Process.Start(start)
            ?? throw new IOException("Test process did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        string output =
            await WindowsDesktopMessagingAutomation.ReadRedirectedOutputAsync(
                process,
                timeout.Token);

        Assert.That(output.Trim(), Is.EqualTo("expected"));
    }

    [Test]
    public async Task ATestSendCarriesWhatTheClientShowedAndHowTheDeliveryMatched()
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Discord | @CbaYeah"),
            new DesktopMessageObservation(true, true, "evidence_hash", null, "Holatest 15:32", "tolerant"));
        string destinations = TestDestinations("""{"discord":"CbaYeah"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt sent = await adapter.InvokeAsync(
                "message.send.test",
                Json("""{"channel":"discord","requestedRecipient":"Lucas","text":"Hola"}"""),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                // C2: what the client showed is said, next to what was asked for.
                Assert.That(sent.Result?.GetProperty("displayName").GetString(), Is.EqualTo("Discord | @CbaYeah"));
                Assert.That(sent.Result?.GetProperty("requestedRecipient").GetString(), Is.EqualTo("Lucas"));
                Assert.That(sent.Verified, Is.True);
                Assert.That(sent.EffectObserved, Is.True);
                // C4: the text read and how it matched travel with the receipt.
                Assert.That(sent.Result?.GetProperty("deliveryRead").GetString(), Is.EqualTo("Holatest 15:32"));
                Assert.That(sent.Result?.GetProperty("deliveryMatch").GetString(), Is.EqualTo("tolerant"));
                Assert.That(automation.SentRecipient?.Name, Is.EqualTo("CbaYeah"));
                Assert.That(automation.SentText, Is.EqualTo("Hola"));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // Uso real 2026-10-21 (decisión del dueño): «mándale» sends, to the person named (not a test destination).
    [Test]
    public async Task ASendGoesToThePersonNamedAndSaysItWasReadBack()
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Vicho"),
            new DesktopMessageObservation(true, true, "evidence_hash", null, "Voy en camino 15:32", "exact"));
        using var adapter = new DesktopMessagingAdapter(automation, Path.Combine(Path.GetTempPath(), "no-such-destinations.json"));

        ExternalCapabilityReceipt sent = await adapter.InvokeAsync(
            "message.send",
            Json("""{"channel":"whatsapp","recipient":"Vicho","text":"Voy en camino"}"""),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(sent.Verified, Is.True);
            Assert.That(sent.Result?.GetProperty("sent").GetBoolean(), Is.True);
            Assert.That(sent.Result?.GetProperty("recipient").GetString(), Is.EqualTo("Vicho"));
            Assert.That(sent.Result?.GetProperty("deliveryMatch").GetString(), Is.EqualTo("exact"));
            Assert.That(automation.SentRecipient?.Name, Is.EqualTo("Vicho"));
            Assert.That(automation.SentText, Is.EqualTo("Voy en camino"));
        });
    }

    // Uso real 2026-10-21 (e2e del notebook): a 1620 px Discord window at 125 % had its list up to about 470 physical px.
    [Test]
    public void TheDiscordComposerBandStartsPastAWidenedList() =>
        Assert.That(WindowsDesktopMessagingAutomation.DiscordComposerBandLeft(1620), Is.GreaterThan(470).And.LessThan(600));

    // Uso real 2026-10-21 (e2e del notebook): a contact without a photo shows its initial left of the name.
    [TestCase("A Abuela", "Abuela", "Abuela")]
    [TestCase("+ A Abuela", "Abuela", "Abuela")]
    [TestCase("Abuela", "Abuela", "Abuela")]
    [TestCase("B Abuela", "Abuela", null)]
    [TestCase("A Abuelo", "Abuela", null)]
    [TestCase("A Maria Jose", "Maria", null)]
    [TestCase("M Mario", "Maria", null)]
    public void TheHeaderSetsAsideOnlyALetteredAvatar(string read, string recipient, string? expected) =>
        Assert.That(WindowsDesktopMessagingAutomation.HeaderLine(read, recipient), Is.EqualTo(expected));

    // Uso real 2026-10-21 (e2e del notebook): in the normalized 1280 px window this WhatsApp's chat list ends at about
    // 452 logical px and the conversation's avatar starts at about 468: the composer band starts between them.
    [Test]
    public void TheWhatsAppComposerBandStartsPastTheChatList() =>
        Assert.That(WindowsDesktopMessagingAutomation.WhatsAppComposerBandLeftAt96Dpi, Is.InRange(453, 467 + 3));

    [Test]
    public async Task AmbiguousPostSendEvidencePreservesPossibleEffect()
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"),
            new DesktopMessageObservation(
                false,
                true,
                "ambiguous_hash",
                "message_delivery_not_verified"));
        string destinations = TestDestinations("""{"whatsapp":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt sent = await adapter.InvokeAsync(
                "message.send.test",
                Json("""{"channel":"whatsapp","requestedRecipient":"Letras","text":"Hola"}"""),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(sent.Verified, Is.False);
                Assert.That(sent.EffectObserved, Is.True);
                Assert.That(sent.ErrorCode, Is.EqualTo("message_delivery_not_verified"));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // Renew al máximo (w8): a send that failed after Enter says Enter was pressed and the message may be in the chat,
    // with what was read there; before, its result was null and «not verified» read as «not sent».
    [TestCase("message.send", """{"channel":"whatsapp","recipient":"Letras","text":"Hola"}""")]
    [TestCase("message.send.test", """{"channel":"whatsapp","requestedRecipient":"Letras","text":"Hola"}""")]
    public async Task ASendNotVerifiedAfterEnterSaysTheMessageMayBeInTheChat(string operation, string arguments)
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"),
            new DesktopMessageObservation(false, true, "hash", "message_delivery_not_verified", "Hol", null)
            {
                EnterPressed = true,
                RecipientStillShown = true,
            });
        string destinations = TestDestinations("""{"whatsapp":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt;
            using (Baxy.Providers.Windows.Infrastructure.ModelAids.Use("all"))
            {
                receipt = await adapter.InvokeAsync(operation, Json(arguments), CancellationToken.None);
            }

            Assert.Multiple(() =>
            {
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.EffectObserved, Is.True);
                Assert.That(receipt.ErrorCode, Is.EqualTo("message_delivery_not_verified"));
                Assert.That(receipt.Result, Is.Not.Null);
                Assert.That(receipt.Result!.Value.GetProperty("enterPressed").GetBoolean(), Is.True);
                Assert.That(receipt.Result.Value.GetProperty("sent").GetString(), Is.EqualTo("unknown"));
                Assert.That(receipt.Result.Value.GetProperty("deliveryRead").GetString(), Is.EqualTo("Hol"));
                Assert.That(receipt.Result.Value.GetProperty("recipientStillShown").GetBoolean(), Is.True);
                Assert.That(receipt.Result.Value.GetProperty("next").GetString(), Does.Contain("may send it twice"));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // Renew al máximo (w9): the recipient was checked only before typing, never again before Enter. Enter is pressed
    // only while the chat's header still names the recipient, read just before it.
    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public async Task EnterIsPressedOnlyWhileTheChatStillNamesTheRecipient(bool shown, int presses)
    {
        int pressed = 0;

        bool sent = await WindowsDesktopMessagingAutomation.PressEnterInVerifiedChatAsync(
            _ => ValueTask.FromResult(shown), () => pressed++, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(shown));
            Assert.That(pressed, Is.EqualTo(presses));
        });
    }

    [Test]
    public void TheSendReadsTheRecipientAgainRightBeforeEnter()
    {
        string source = AdapterSource();
        int send = source.IndexOf("private static async ValueTask<DesktopMessageObservation> SendInBurstAsync(", StringComparison.Ordinal);
        int sendEnd = source.IndexOf("\n    }\n", Math.Max(send, 0), StringComparison.Ordinal);
        string body = source[send..sendEnd];
        Assert.Multiple(() =>
        {
            Assert.That(send, Is.GreaterThan(0));
            Assert.That(body, Does.Contain("PressEnterInVerifiedChatAsync("));
            Assert.That(body, Does.Not.Contain("SendKey(VirtualKeyReturn);"));
        });
    }

    [TestCase("message.send", """{"channel":"whatsapp","recipient":"Letras","text":"Hola"}""")]
    [TestCase("message.send.test", """{"channel":"whatsapp","requestedRecipient":"Letras","text":"Hola"}""")]
    public async Task ASendStoppedBeforeEnterSaysTheTextWasTypedAndNotSent(string operation, string arguments)
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"),
            new DesktopMessageObservation(false, false, string.Empty,
                WindowsDesktopMessagingAutomation.RecipientChangedBeforeEnter)
            {
                EffectMayHaveOccurred = true,
                StoppedBeforeEnter = "chat_check_before_enter",
            });
        string destinations = TestDestinations("""{"whatsapp":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(operation, Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.EffectObserved, Is.False);
                Assert.That(receipt.EffectMayHaveOccurred, Is.True);
                Assert.That(receipt.ErrorCode, Is.EqualTo("message_recipient_changed_before_enter"));
                Assert.That(receipt.Result!.Value.GetProperty("messageWritten").GetBoolean(), Is.True);
                Assert.That(receipt.Result.Value.GetProperty("enterPressed").GetBoolean(), Is.False);
                Assert.That(receipt.Result.Value.GetProperty("sent").GetBoolean(), Is.False);
                Assert.That(receipt.Result.Value.GetProperty("displayName").GetString(), Is.EqualTo("Letras"));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // The flows that press Enter mark it on the observation they return.
    [Test]
    public void EveryReadBackAfterEnterSaysEnterWasPressed()
    {
        string source = AdapterSource();
        int readBack = source.IndexOf("internal static async ValueTask<DesktopMessageObservation> SentReadBackAsync(", StringComparison.Ordinal);
        int after = source.IndexOf("private static async ValueTask<DesktopMessageObservation> ReadBackAfterEnterAsync(", StringComparison.Ordinal);
        int afterEnd = source.IndexOf("\n    }\n", Math.Max(after, 0), StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(readBack, Is.GreaterThan(0));
            Assert.That(after, Is.GreaterThan(0));
            Assert.That(source[readBack..after], Does.Contain("EnterPressed = true"));
            Assert.That(source[after..afterEnd], Does.Contain("EnterPressed = true"));
        });
    }

    // Ronda B: a draft typed and not seen in the composer is cleared; the keys reached it, so the send and the draft
    // both say an effect may have occurred (never a clean failure, never an observed effect).
    [TestCase("message.send.test", """{"channel":"whatsapp","requestedRecipient":"Letras","text":"Hola"}""")]
    [TestCase("message.send", """{"channel":"whatsapp","recipient":"Letras","text":"Hola"}""")]
    [TestCase("message.draft", """{"channel":"whatsapp","recipient":"Letras","text":"Hola"}""")]
    public async Task ADraftTypedAndNotSeenSaysAnEffectMayHaveOccurred(string operation, string arguments)
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"),
            DesktopMessageObservation.DraftNotVerified());
        string destinations = TestDestinations("""{"whatsapp":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(operation, Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.EffectObserved, Is.False);
                Assert.That(receipt.EffectMayHaveOccurred, Is.True);
                Assert.That(receipt.ErrorCode, Is.EqualTo("message_draft_not_verified"));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // Uso real 2026-11-03 (F1, 17:21 «Envíalo.» en Discord): the send failed at the draft check, before Enter, and its
    // receipt said only effectUncertain; the model told «le mandé el mensaje». A send that stopped before Enter says in
    // typed fields that Enter was not pressed, nothing was sent and the step where it stopped.
    [TestCase("draft_check", "message_draft_not_verified", false)]
    [TestCase("chat_check", "recipient_identity_changed", false)]
    [TestCase("composer_focus", "message_composer_not_focused", false)]
    [TestCase("chat_check_before_enter", "message_recipient_changed_before_enter", true)]
    public async Task ASendThatStoppedBeforeEnterSaysWhereAndThatNothingWasSent(string step, string error, bool written)
    {
        DesktopMessageObservation stopped = step switch
        {
            "draft_check" => DesktopMessageObservation.DraftNotVerified(),
            _ => new DesktopMessageObservation(false, false, string.Empty, error)
            {
                EffectMayHaveOccurred = step != "chat_check",
                StoppedBeforeEnter = step,
            },
        };
        var automation = new StubAutomation(new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"), stopped);
        string destinations = TestDestinations("""{"discord":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
                "message.send", Json("""{"channel":"discord","recipient":"Letras","text":"ya voy"}"""), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.ErrorCode, Is.EqualTo(error));
                Assert.That(receipt.Result, Is.Not.Null);
                Assert.That(receipt.Result!.Value.GetProperty("sent").GetBoolean(), Is.False);
                Assert.That(receipt.Result.Value.GetProperty("enterPressed").GetBoolean(), Is.False);
                Assert.That(receipt.Result.Value.GetProperty("stoppedAt").GetString(), Is.EqualTo(step));
                Assert.That(receipt.Result.Value.GetProperty("messageWritten").GetBoolean(), Is.EqualTo(written));
                Assert.That(receipt.Result.Value.GetProperty("displayName").GetString(), Is.EqualTo("Letras"));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // F1, 17:20: the draft before it was not seen, cleared, and told «le dejé escrito…» over effectUncertain alone.
    [Test]
    public async Task ADraftNotSeenSaysItWasNotLeftWritten()
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"), DesktopMessageObservation.DraftNotVerified());
        string destinations = TestDestinations("""{"discord":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
                "message.draft", Json("""{"channel":"discord","recipient":"Letras","text":"ya voy"}"""), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(receipt.ErrorCode, Is.EqualTo("message_draft_not_verified"));
                Assert.That(receipt.EffectMayHaveOccurred, Is.True);
                Assert.That(receipt.Result!.Value.GetProperty("messageWritten").GetBoolean(), Is.False);
                Assert.That(receipt.Result.Value.GetProperty("sent").GetBoolean(), Is.False);
                Assert.That(receipt.Result.Value.GetProperty("stoppedAt").GetString(), Is.EqualTo("draft_check"));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // Every way the send flow ends before Enter (its returns ahead of the read-back) names its step; the person's draft
    // has a receipt of its own (StoppedAtPersonDraft).
    [Test]
    public void EveryStopOfTheSendBeforeEnterNamesItsStep()
    {
        string source = AdapterSource();
        int send = source.IndexOf("public async ValueTask<DesktopMessageObservation> SendAsync(", StringComparison.Ordinal);
        int readBack = source.IndexOf("return await SentReadBackAsync(", Math.Max(send, 0), StringComparison.Ordinal);
        string beforeEnter = source[send..readBack];
        string[] stops = beforeEnter.Split("return new(false, false, string.Empty, ", StringSplitOptions.None)[1..]
            .Where(stop => !stop.StartsWith("ComposerHasPersonDraft", StringComparison.Ordinal))
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(send, Is.GreaterThan(0));
            Assert.That(stops, Has.Length.GreaterThanOrEqualTo(4));
            foreach (string stop in stops)
            {
                string statement = stop[..stop.IndexOf(';', StringComparison.Ordinal)];
                Assert.That(statement, Does.Contain("StoppedBeforeEnter = "), statement);
            }

            Assert.That(source, Does.Contain("""new(false, false, string.Empty, "message_draft_not_verified") { EffectMayHaveOccurred = true, StoppedBeforeEnter = """));
        });
    }

    // Uso real 2026-11-03 (F1, el PC): Discord maximized on a 1920 px screen at 125 % (1936 px, DPI 120). The composer
    // band started at a third of the window (638 px), past where Discord's typed text starts (about 466 px, its 36 % of
    // the 1296 px window the third was fitted on: the server column, the list and the attach button do not grow with
    // the window), so the start of every message was cut off the read and no draft verified, twice in a row. The typed
    // text is read from the conversation pane's edge; the band that looks for a person's draft by its picture keeps
    // the third (past the list's foot, whose panel changes).
    [TestCase(1936, 120)]
    [TestCase(1296, 120)]
    [TestCase(1296, 96)]
    [TestCase(2560, 96)]
    public void TheTypedTextIsReadFromWhereDiscordsTextStarts(int windowWidth, int dpi)
    {
        double scale = dpi / 96.0;
        const int TextStartsAt = 466;

        int typed = WindowsDesktopMessagingAutomation.ComposerBandLeft("discord", typedText: true, windowWidth, scale);
        int picture = WindowsDesktopMessagingAutomation.ComposerBandLeft("discord", typedText: false, windowWidth, scale);

        Assert.Multiple(() =>
        {
            Assert.That(typed, Is.LessThanOrEqualTo(TextStartsAt));
            Assert.That(picture, Is.GreaterThanOrEqualTo(WindowsDesktopMessagingAutomation.DiscordComposerBandLeft(windowWidth)));
        });
    }

    // Uso real 2026-12-01 (el PC, WhatsApp 2.2646 maximized on a 1920 px screen at 125 %): in the normalized window
    // (1600×1000 physical px) the chat list ended at about 420 px and the typed text started at about 550 px, while the
    // band read from 470 logical px (587 px): the first three letters were cut off every read (a question
    // read without its first word), no draft verified and nothing was ever sent from that PC (eight sends, 30-11 and 01-12). On the
    // notebook at 100 % the list ended at about 452 and the text started at about 556. The typed text is read from the
    // conversation pane's edge, as Discord's; the band that looks for a person's draft by its picture keeps its start
    // past the list.
    [TestCase(1600, 120, 550)]
    [TestCase(1280, 96, 556)]
    public void TheTypedTextIsReadFromWhereWhatsAppsTextStarts(int windowWidth, int dpi, int textStartsAt)
    {
        double scale = dpi / 96.0;

        int typed = WindowsDesktopMessagingAutomation.ComposerBandLeft("whatsapp", typedText: true, windowWidth, scale);
        int picture = WindowsDesktopMessagingAutomation.ComposerBandLeft("whatsapp", typedText: false, windowWidth, scale);

        Assert.Multiple(() =>
        {
            Assert.That(typed, Is.LessThan(textStartsAt));
            Assert.That(picture, Is.EqualTo((int)(WindowsDesktopMessagingAutomation.WhatsAppComposerBandLeftAt96Dpi * scale)));
        });
    }

    [TestCase("SendInBurstAsync(")]
    [TestCase("DraftInBurstAsync(")]
    public void BothFlowsReadTheTypedDraftFromTheTextBand(string flow)
    {
        string source = AdapterSource();
        int start = source.IndexOf("private static async ValueTask<DesktopMessageObservation> " + flow, StringComparison.Ordinal);
        int observe = source.IndexOf("private static async ValueTask<MessageVisualObservation> ObserveTypedDraftAsync(", StringComparison.Ordinal);
        int observeEnd = source.IndexOf("\n    }\n", Math.Max(observe, 0), StringComparison.Ordinal);
        int typed = source.IndexOf("SendText(text);", Math.Max(start, 0), StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(start, Is.GreaterThan(0));
            Assert.That(source[start..typed], Does.Contain("CaptureArea.ComposerText"));
            Assert.That(source[observe..observeEnd], Does.Contain("CaptureArea.ComposerText"));
            Assert.That(source[observe..observeEnd], Does.Not.Contain("CaptureArea.Composer,"));
        });
    }

    [TestCase("SendInBurstAsync(")]
    [TestCase("DraftInBurstAsync(")]
    public void BothFlowsClearAnUnseenDraftWithThePossibleEffect(string flow)
    {
        string source = AdapterSource();
        int start = source.IndexOf("private static async ValueTask<DesktopMessageObservation> " + flow, StringComparison.Ordinal);
        int cleared = source.IndexOf("SendKey(VirtualKeyBack);", Math.Max(start, 0), StringComparison.Ordinal);
        int returned = source.IndexOf("return ", Math.Max(cleared, 0), StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(start, Is.GreaterThan(0));
            Assert.That(cleared, Is.GreaterThan(start));
            Assert.That(source[returned..], Does.StartWith("return DesktopMessageObservation.DraftNotVerified();"));
        });
    }

    // Renew al máximo (auditoría de flujos): Enter was already pressed; a read-back that fails after it (a black capture,
    // the window gone, the turn cancelled) says the message may be out, never a bare provider failure.
    [TestCase(false)]
    [TestCase(true)]
    public async Task AReadBackThatFailsAfterEnterSaysTheMessageMayBeOut(bool cancelled)
    {
        DesktopMessageObservation observed = await WindowsDesktopMessagingAutomation.SentReadBackAsync(
            _ => cancelled ? throw new OperationCanceledException() : throw new IOException("Messaging evidence capture came back black."),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(observed.Verified, Is.False);
            Assert.That(observed.EffectObserved, Is.True);
            Assert.That(observed.ErrorCode, Is.EqualTo("message_delivery_not_verified"));
        });
    }

    // Renew al máximo (auditoría de flujos): every OCR pass of a chat (its header, composer, last messages, chat list)
    // was written to %TEMP% as a bitmap for Tesseract; the picture now goes through the process's standard input and
    // no capture of a chat touches the disk (as B-CU-5 took away the debug path that kept them).
    [Test]
    public void AChatCaptureIsReadWithoutTouchingTheDisk()
    {
        string source = AdapterSource();
        int start = source.IndexOf("private static async ValueTask<string> RunTesseractAsync(", StringComparison.Ordinal);
        int end = source.IndexOf("\n    }\n", Math.Max(start, 0), StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(start, Is.GreaterThan(0));
            Assert.That(source[start..end], Does.Not.Contain("File.Write"));
            Assert.That(source[start..end], Does.Not.Contain("GetTempPath"));
            Assert.That(source[start..end], Does.Contain("\"stdin\""));
        });
    }

    [Test]
    public async Task TheOcrProcessIsFedThroughItsStandardInput()
    {
        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("more");
        using Process process = Process.Start(start)
            ?? throw new IOException("Test process did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        string output = await WindowsDesktopMessagingAutomation.ReadRedirectedOutputAsync(
            process, timeout.Token, System.Text.Encoding.ASCII.GetBytes("hola test\r\n"));

        Assert.That(output.Trim(), Is.EqualTo("hola test"));
    }

    // An engine that fails before reading its input (a missing language) answers nothing, as it did when the picture was
    // a file: no broken-pipe exception escapes the read.
    [Test]
    public async Task AnOcrProcessThatExitsUnfedReadsNothing()
    {
        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("exit");
        start.ArgumentList.Add("1");
        using Process process = Process.Start(start)
            ?? throw new IOException("Test process did not start.");
        await process.WaitForExitAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        string output = await WindowsDesktopMessagingAutomation.ReadRedirectedOutputAsync(
            process, timeout.Token, new byte[4 * 1024 * 1024]);

        Assert.That(output, Is.Empty);
    }

    // Renew al máximo (auditoría de flujos): messaging looked for Tesseract only on PATH and in Program Files, not where
    // the product's assets declare it (BAXY_TESSERACT_EXE, BAXYRuntime), as ocr.read finds it.
    [Test]
    [NonParallelizable]
    public void MessagingFindsTheOcrEngineTheProductDeclares()
    {
        string directory = Path.Combine(Path.GetTempPath(), "baxy-messaging-ocr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string executable = Path.Combine(directory, "tesseract.exe");
        File.WriteAllBytes(executable, [0x4d, 0x5a]);
        string? previous = Environment.GetEnvironmentVariable("BAXY_TESSERACT_EXE");
        try
        {
            Environment.SetEnvironmentVariable("BAXY_TESSERACT_EXE", executable);
            Assert.That(WindowsDesktopMessagingAutomation.FindTesseract(), Is.EqualTo(executable));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAXY_TESSERACT_EXE", previous);
            Directory.Delete(directory, recursive: true);
        }
    }

    // Renew al máximo (auditoría de flujos): with no OCR engine every flow typed into the person's chat (Discord's title
    // needs none), never saw the text, cleared it and said «message_draft_not_verified». It stops before the client is
    // even opened, with its cause.
    [Test]
    public async Task WithoutAnOcrEngineNothingIsOpenedOrTyped()
    {
        var probe = new SilentProbe();
        var automation = new WindowsDesktopMessagingAutomation(probe, lease: null, ocrEngine: () => null);

        DesktopClientReadiness readiness = await automation.EnsureClientOpenAsync("discord", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(readiness.Ready, Is.False);
            Assert.That(readiness.Opened, Is.False);
            Assert.That(readiness.ErrorCode, Is.EqualTo(WindowsDesktopMessagingAutomation.OcrUnavailable));
            Assert.That(probe.Reads, Is.Zero);
        });
    }

    private sealed class SilentProbe : IClientInteractionProbe
    {
        internal int Reads { get; private set; }

        public void Prewarm()
        {
        }

        public ValueTask<ClientInteraction> ReadAsync(nint handle, bool content, CancellationToken cancellationToken)
        {
            Reads++;
            return ValueTask.FromResult(ClientInteraction.Unanswered);
        }
    }

    // Renew al máximo (w8): a text with no letter or digit cannot be verified in the chat (the OCR reads only those): it
    // is refused before the client is opened or anything typed, never typed and cleared as a draft not verified.
    [TestCase("message.draft", "recipient", "👍")]
    [TestCase("message.send", "recipient", "?!")]
    [TestCase("message.send.test", "requestedRecipient", "🙂 🎉")]
    public async Task AMessageWithNoLetterOrDigitIsRefusedBeforeAnythingIsOpened(
        string operation, string recipientField, string text)
    {
        string arguments = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["channel"] = "whatsapp",
            [recipientField] = "Letras",
            ["text"] = text,
        });
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"),
            DesktopMessageObservation.DraftNotVerified());
        string destinations = TestDestinations("""{"whatsapp":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(operation, Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(automation.Calls, Is.Zero);
                Assert.That(receipt.ErrorCode, Is.EqualTo("message_text_not_verifiable"));
                Assert.That(receipt.EffectObserved || receipt.EffectMayHaveOccurred, Is.False);
                Assert.That(receipt.Result?.GetProperty("messageWritten").GetBoolean(), Is.False);
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // Renew al máximo (auditoría de flujos): a line break or a tab typed into a chat is a key of its own (WM_CHAR 13 is
    // what Enter types, and whether a client sends on it cannot be read), as input.text.type already rules: a message
    // with a control character is refused before the client is opened or anything typed, and says which it held.
    [TestCase("message.draft", "recipient", "hola\nchao", 1, "U+000A")]
    [TestCase("message.send", "recipient", "hola\r\nchao\t.", 3, "U+000D")]
    [TestCase("message.send.test", "requestedRecipient", "a\u0007b", 1, "U+0007")]
    public async Task AMessageWithAControlCharacterIsRefusedBeforeAnythingIsOpened(
        string operation, string recipientField, string text, int count, string first)
    {
        string arguments = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["channel"] = "whatsapp",
            [recipientField] = "Letras",
            ["text"] = text,
        });
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"),
            new DesktopMessageObservation(true, true, "hash", null, "hola chao", "exact"));
        string destinations = TestDestinations("""{"whatsapp":"Letras"}""");
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(operation, Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.EffectObserved, Is.False);
                Assert.That(receipt.EffectMayHaveOccurred, Is.False);
                Assert.That(receipt.ErrorCode, Is.EqualTo("message_text_has_control_characters"));
                Assert.That(automation.Calls, Is.Zero);
                Assert.That(receipt.Result?.GetProperty("messageWritten").GetBoolean(), Is.False);
                Assert.That(receipt.Result?.GetProperty("controlCharacterCount").GetInt32(), Is.EqualTo(count));
                Assert.That(receipt.Result?.GetProperty("controlCharacters")[0].GetString(), Is.EqualTo(first));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // Renew al máximo (auditoría de flujos): the name typed into the client's chat search follows the same rule (an Enter
    // there opens a result): a recipient, or the owner's test destination a test send types, holding a control character
    // is refused before anything is opened.
    [TestCase("message.draft", "Le\ntras", "Letras", "U+000A")]
    [TestCase("message.send", "Letras\r", "Letras", "U+000D")]
    [TestCase("message.send.test", "Letras", "Le\ttras", "U+0009")]
    public async Task ARecipientWithAControlCharacterIsRefusedBeforeAnythingIsOpened(
        string operation, string recipient, string destination, string first)
    {
        string arguments = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["channel"] = "whatsapp",
            [operation == "message.send.test" ? "requestedRecipient" : "recipient"] = recipient,
            ["text"] = "hola",
        });
        var automation = new StubAutomation(
            new DesktopRecipientObservation(true, true, (nint)42, 7, null, "Letras"),
            new DesktopMessageObservation(true, true, "hash", null, "hola", "exact"));
        string destinations = TestDestinations(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["whatsapp"] = destination,
        }));
        try
        {
            using var adapter = new DesktopMessagingAdapter(automation, destinations);

            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(operation, Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.EffectObserved, Is.False);
                Assert.That(receipt.EffectMayHaveOccurred, Is.False);
                Assert.That(receipt.ErrorCode, Is.EqualTo("message_recipient_has_control_characters"));
                Assert.That(automation.Calls, Is.Zero);
                Assert.That(receipt.Result?.GetProperty("messageWritten").GetBoolean(), Is.False);
                Assert.That(receipt.Result?.GetProperty("controlCharacterCount").GetInt32(), Is.EqualTo(1));
                Assert.That(receipt.Result?.GetProperty("controlCharacters")[0].GetString(), Is.EqualTo(first));
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    // message.send.test by mail: a run that ended with no verdict (PowerShell gone before its last line, after Send may
    // have run) was said as outlook_mail_send_failed with no effect, so a model sent the mail again. Only the script's
    // own «nothing was sent» is a failure before the effect.
    [Test]
    public async Task ATestMailThatEndedWithNoVerdictMayHaveBeenSent()
    {
        var automation = new StubAutomation(
            new DesktopRecipientObservation(false, false, 0, 0, "unused"),
            DesktopMessageObservation.DraftNotVerified());
        string destinations = TestDestinations("""{"email":"prueba@example.com"}""");
        try
        {
            var silent = new MailRunner(string.Empty);
            var refused = new MailRunner("{\"ok\":false,\"effectObserved\":false,\"error\":\"outlook_mail_send_failed\"}");
            using var adapter = new DesktopMessagingAdapter(automation, destinations, silent);
            using var refusing = new DesktopMessagingAdapter(automation, destinations, refused);

            ExternalCapabilityReceipt unknown = await adapter.InvokeAsync(
                "message.send.test",
                Json("""{"channel":"email","requestedRecipient":"Lucas","text":"Hola"}"""),
                CancellationToken.None);
            ExternalCapabilityReceipt failed = await refusing.InvokeAsync(
                "message.send.test",
                Json("""{"channel":"email","requestedRecipient":"Lucas","text":"Hola"}"""),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(silent.Calls, Is.EqualTo(1));
                Assert.That(unknown.Verified, Is.False);
                Assert.That(unknown.ErrorCode, Is.EqualTo("message_delivery_not_verified"));
                Assert.That(unknown.EffectMayHaveOccurred, Is.True);
                Assert.That(failed.Verified, Is.False);
                Assert.That(failed.ErrorCode, Is.EqualTo("outlook_mail_send_failed"));
                Assert.That(failed.EffectObserved || failed.EffectMayHaveOccurred, Is.False);
                Assert.That(automation.Calls, Is.Zero);
            });
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(destinations)!, recursive: true);
        }
    }

    private sealed class MailRunner(string output) : IExternalProcessRunner
    {
        internal int Calls { get; private set; }

        public ValueTask<ExternalProcessResult> RunAsync(
            string executable, IReadOnlyList<string> arguments, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return ValueTask.FromResult(new ExternalProcessResult(output.Length == 0 ? 1 : 0, output, ""));
        }
    }

    // C6: the owner's test destinations, a private file the adapter is pointed at.
    private static string TestDestinations(string json)
    {
        string directory = Path.Combine(Path.GetTempPath(), "baxy-messaging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "test-destinations.v1.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static JsonElement Json(string value) =>
        JsonDocument.Parse(value).RootElement.Clone();

    private sealed class StubAutomation(
        DesktopRecipientObservation resolve,
        DesktopMessageObservation send) : IDesktopMessagingAutomation
    {
        internal ResolvedRecipient? SentRecipient { get; private set; }
        internal string? SentText { get; private set; }
        internal int Calls { get; private set; }

        public ValueTask<DesktopClientReadiness> EnsureClientOpenAsync(
            string channel,
            CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(DesktopClientReadiness.AlreadyOpen);
        }

        public ValueTask<DesktopMessageObservation> DraftAsync(
            ResolvedRecipient recipient,
            string text,
            CancellationToken cancellationToken)
        {
            Calls++;
            SentText = text;
            return ValueTask.FromResult(send);
        }

        public ValueTask<DesktopRecipientObservation> ResolveAsync(
            string channel,
            string recipient,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return ValueTask.FromResult(resolve);
        }

        public ValueTask<DesktopRecipientObservation> OpenConversationAsync(
            string channel, string name, string? server, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(resolve);
        }

        public ValueTask<DesktopMessageObservation> SendAsync(
            ResolvedRecipient recipient,
            string text,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            SentRecipient = recipient;
            SentText = text;
            return ValueTask.FromResult(send);
        }
    }

    // DEMA2 (RVQ de dema1-bc): the names the window is said to show are the names as it writes them: «Equipo v2» is not
    // «Equipo», and two people whose rows differ only by their accounts are two rows.
    [Test]
    public void TheNamesCloseToTheOneAskedAreWrittenAsTheRowsHoldThem()
    {
        Assert.Multiple(() =>
        {
            Assert.That(WindowsDesktopMessagingAutomation.AlikeNames("Ekipo", ["Equipo v2", "Zeta"]), Is.EqualTo(new[] { "Equipo v2" }));
            Assert.That(WindowsDesktopMessagingAutomation.AlikeNames("Rocío", ["Rocío Valdés .rociov_2"]), Is.EqualTo(new[] { "Rocío Valdés" }));
        });
    }
}
