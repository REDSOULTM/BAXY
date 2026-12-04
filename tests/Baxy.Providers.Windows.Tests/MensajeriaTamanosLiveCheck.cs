using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// Feria 2026-12-02: one cell of the live matrix «messaging at any window size». With the client's window as the caller
/// left it (its size, its place, the screen's resolution), the recipient given by the environment is resolved and the
/// text given by the environment is drafted or sent, by the adapter and the UI Automation worker of the product. What is
/// written down is what the adapter observed: codes, lengths and boxes, never a name or a text. Never runs in a suite:
/// Explicit and BAXY_MENSAJERIA_TAMANOS_LIVE=1; it opens a real chat and, in mode «enviar», sends a real message.
/// </summary>
[TestFixture]
[Explicit("Opens a real chat in the person's client and may send a real message.")]
[Category("LiveDesktop")]
public sealed class MensajeriaTamanosLiveCheck
{
    [Test]
    public async Task UnaCelda()
    {
        if (Environment.GetEnvironmentVariable("BAXY_MENSAJERIA_TAMANOS_LIVE") != "1")
            Assert.Ignore("BAXY_MENSAJERIA_TAMANOS_LIVE=1 is needed to touch the person's client.");
        string channel = Needed("BAXY_LIVE_CANAL");
        string mode = Environment.GetEnvironmentVariable("BAXY_LIVE_MODO") ?? "resolver";
        string recipient = mode == "abrir" ? string.Empty : Needed("BAXY_LIVE_DESTINO");
        string label = Environment.GetEnvironmentVariable("BAXY_LIVE_CELDA") ?? string.Empty;
        string? output = Environment.GetEnvironmentVariable("BAXY_LIVE_SALIDA");

        using var uia = new UiaWorkerHost(Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        await uia.PrewarmAsync(CancellationToken.None);
        var probe = new UiaClientInteractionProbe(uia);
        var automation = new WindowsDesktopMessagingAutomation(probe);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var cell = new Dictionary<string, object?> { ["celda"] = label, ["canal"] = channel, ["modo"] = mode };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // As the adapter does before it looks for anyone: the client is made ready (a client left in the tray is
            // opened the way the person would open it). Mode «abrir» stops here.
            DesktopClientReadiness client = await automation.EnsureClientOpenAsync(channel, limit.Token);
            cell["clientReady"] = client.Ready;
            cell["clientOpened"] = client.Opened;
            cell["clientError"] = client.ErrorCode;
            cell["clientMs"] = clock.ElapsedMilliseconds;
            if (mode == "abrir" || !client.Ready)
            {
                Write(cell, output);
                return;
            }

            clock.Restart();
            // Which window held the front while the recipient was looked for, sampled: keys go to the window in front.
            var fronts = new List<nint>();
            using var sampling = new CancellationTokenSource();
            Task sampler = Task.Run(async () =>
            {
                while (!sampling.IsCancellationRequested)
                {
                    fronts.Add(GetForegroundWindow());
                    await Task.Delay(50, CancellationToken.None);
                }
            });
            DesktopRecipientObservation found = await automation.ResolveAsync(channel, recipient, limit.Token);
            sampling.Cancel();
            await sampler;
            cell["resolveVerified"] = found.Verified;
            cell["resolveError"] = found.ErrorCode;
            cell["resolveStoppedAt"] = found.StoppedAt;
            cell["resolveEffect"] = found.EffectObserved;
            cell["resolveMs"] = clock.ElapsedMilliseconds;
            cell["candidates"] = found.Candidates?.Count;
            cell["frontSamples"] = fronts.Count;
            cell["frontOfClient"] = fronts.Count(front => front == found.WindowHandle);
            cell["frontWindows"] = fronts.Distinct().Count();
            if (found.Verified)
            {
                ScreenBox before = Box(found.WindowHandle);
                double scale = GetDpiForWindow(found.WindowHandle) / 96.0;
                IReadOnlyList<ClientField> fields =
                    await new ContentWindowProbe(probe).EditableFieldsAsync(found.WindowHandle, limit.Token);
                var layout = WindowsDesktopMessagingAutomation.ConversationLayoutOf(channel, before, scale, fields);
                cell["window"] = Text(before);
                cell["scale"] = scale;
                cell["fields"] = fields.Select(field => new Dictionary<string, object?>
                {
                    ["box"] = Text(field.Box with { Left = field.Box.Left - before.Left, Top = field.Box.Top - before.Top }),
                    ["column"] = field.Column is { } column
                        ? Text(column with { Left = column.Left - before.Left, Top = column.Top - before.Top })
                        : null,
                    ["focus"] = field.HasFocus,
                }).ToArray();
                cell["composerFound"] = WindowsDesktopMessagingAutomation.ComposerField(fields, before) is not null;
                cell["layout"] = $"pane {layout.PaneLeft}..{layout.PaneRight} composer {layout.ComposerTextLeft} click {layout.ClickX},{layout.ClickY}";
                // The composer band as the adapter reads it (CaptureRegion), compared only by where it differs.
                System.Reflection.MethodInfo capture = typeof(WindowsDesktopMessagingAutomation).GetMethod(
                    "CaptureRegion", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                byte[] Take() => (byte[])capture.Invoke(null,
                    [found.WindowHandle, WindowsDesktopMessagingAutomation.CaptureArea.Composer, channel,
                     capture.GetParameters()[3].DefaultValue, layout])!;
                if (mode == "banda")
                {
                    // Taken again and again with no input at all: where it changes by itself (columns and rows from
                    // the band's top-left), never what it shows.
                    ScreenBox band = WindowsDesktopMessagingAutomation.CaptureBox(
                        WindowsDesktopMessagingAutomation.CaptureArea.Composer, channel, before.Width, before.Height, scale, layout);
                    cell["band"] = Text(band);
                    var changes = new List<string?>();
                    byte[] last = Take();
                    for (int look = 0; look < 12; look++)
                    {
                        await Task.Delay(250, CancellationToken.None);
                        byte[] next = Take();
                        changes.Add(Changed(last, next));
                        last = next;
                    }

                    cell["bandChanges"] = changes;
                }

                if (mode is "borrador" or "enviar")
                {
                    string text = Needed("BAXY_LIVE_TEXTO");
                    var to = new ResolvedRecipient(channel, recipient, found.Shown!, found.WindowHandle, found.ProcessId);
                    clock.Restart();
                    // Feria 2026-12-02 (Discord, 1 of 7 stopped with composer_has_person_draft before Enter): the band
                    // is watched while the adapter works, every 100 ms, and every change is written down by place and
                    // time (against the read before and against the first one), never by what it shows.
                    byte[] bandFirst = Take();
                    // The typed text's own band (what the adapter reads back with OCR), kept to read it here afterwards.
                    var typed = new List<(long Ms, byte[] Picture)>();
                    byte[] TakeText() => (byte[])capture.Invoke(null,
                        [found.WindowHandle, WindowsDesktopMessagingAutomation.CaptureArea.ComposerText, channel,
                         capture.GetParameters()[3].DefaultValue, layout])!;
                    var watched = new List<string>();
                    using var watching = new CancellationTokenSource();
                    Task watcher = Task.Run(async () =>
                    {
                        byte[] first = bandFirst, last = first;
                        while (!watching.IsCancellationRequested && watched.Count < 120)
                        {
                            await Task.Delay(100, CancellationToken.None);
                            byte[] next = Take();
                            typed.Add((clock.ElapsedMilliseconds, TakeText()));
                            if (Changed(last, next) is { } step)
                                watched.Add($"{clock.ElapsedMilliseconds} ms: {step} | vs first: {Changed(first, next) ?? "same"}");
                            last = next;
                        }
                    });
                    DesktopMessageObservation done = mode == "enviar"
                        ? await automation.SendAsync(to, text, limit.Token)
                        : await automation.DraftAsync(to, text, limit.Token);
                    cell["ms"] = clock.ElapsedMilliseconds;
                    watching.Cancel();
                    await watcher;
                    cell["bandDuring"] = watched;
                    // The test's own text as OCR reads it: every distinct picture of that band (a blinking caret makes
                    // two), newest first and leaving out the last 700 ms (the adapter clearing or giving the window
                    // back), up to four, with how the adapter's TextMatch takes each. A read is written down only when
                    // it shows the test's first word: the empty composer's placeholder names the person.
                    System.Reflection.MethodInfo ocr = typeof(WindowsDesktopMessagingAutomation).GetMethod(
                        "ReadTextAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                    var reads = new List<string>();
                    var seen = new HashSet<string>();
                    string firstWord = WindowsDesktopMessagingAutomation.Fold(text).Split(' ')[0];
                    long end = clock.ElapsedMilliseconds - 700;
                    foreach ((long ms, byte[] picture) in Enumerable.Reverse(typed))
                    {
                        if (ms > end || !seen.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(picture))))
                            continue;
                        var read = await (ValueTask<OcrText>)ocr.Invoke(null, [picture, CancellationToken.None, null])!;
                        string firstLine = read.Text.Split('\n')[0].Trim();
                        reads.Add($"{ms} ms: {WindowsDesktopMessagingAutomation.TextMatch(read, text) ?? "none"} «"
                            + (WindowsDesktopMessagingAutomation.Fold(firstLine).Contains(firstWord, StringComparison.Ordinal) ? firstLine : "(other)")
                            + "»");
                        if (reads.Count == 4)
                            break;
                    }

                    cell["ocrReads"] = reads;
                    cell["verified"] = done.Verified;
                    cell["effectObserved"] = done.EffectObserved;
                    cell["error"] = done.ErrorCode;
                    cell["match"] = done.Match;
                    cell["textLength"] = text.Length;
                    cell["readLength"] = done.Read?.Length;
                    cell["enterPressed"] = done.EnterPressed;
                    cell["stoppedBeforeEnter"] = done.StoppedBeforeEnter;
                    cell["effectMayHaveOccurred"] = done.EffectMayHaveOccurred;
                    cell["readByUiAutomation"] = done.ReadByUiAutomation;
                    if (mode == "borrador" && done.Verified)
                    {
                        // The draft this check typed is its own: it is taken away again so the next cell starts from
                        // the same empty composer.
                        cell["draftRemoved"] = await RemoveOwnDraftAsync(found.WindowHandle, layout);
                        cell["bandAfterRemoval"] = Changed(bandFirst, Take()) ?? "same";
                    }
                }

                if (mode == "limpiar")
                {
                    // Only for a draft this check left behind (a cell stopped before removing its own text).
                    byte[] dirty = Take();
                    cell["draftRemoved"] = await RemoveOwnDraftAsync(found.WindowHandle, layout);
                    cell["bandAfterRemoval"] = Changed(dirty, Take()) ?? "same";
                }

                await Task.Delay(600, CancellationToken.None);
                // A window just resized or switched to another chat may still be building what it exposes: read again.
                IReadOnlyList<ClientField> later =
                    await new ContentWindowProbe(probe).EditableFieldsAsync(found.WindowHandle, limit.Token);
                cell["fieldsLater"] = later.Count;
                ClientField? composerLater = WindowsDesktopMessagingAutomation.ComposerField(later, Box(found.WindowHandle));
                cell["composerFoundLater"] = composerLater is not null;
                cell["composerFocusLater"] = composerLater?.HasFocus;
                cell["focusLater"] = later.Count(field => field.HasFocus);
                ScreenBox after = Box(found.WindowHandle);
                cell["windowAfter"] = Text(after);
                cell["windowRestored"] = after == before;
            }
        }
        catch (Exception exception) when (exception is not IgnoreException)
        {
            cell["exception"] = exception.GetType().Name;
        }

        Write(cell, output);
        Assert.That(cell.ContainsKey("exception"), Is.False);
    }

    private static void Write(Dictionary<string, object?> cell, string? output)
    {
        string line = JsonSerializer.Serialize(cell);
        TestContext.Out.WriteLine(line);
        if (!string.IsNullOrEmpty(output))
            File.AppendAllText(output, line + "\n");
    }

    // Where two captures of one band differ: «cols a..b rows c..d», rows counted from the top; null when they are equal.
    private static string? Changed(byte[] one, byte[] other)
    {
        const int header = 54;
        if (one.Length != other.Length || one.Length < header)
            return "size";
        int width = BitConverter.ToInt32(one, 18);
        int height = Math.Abs(BitConverter.ToInt32(one, 22));
        bool bottomUp = BitConverter.ToInt32(one, 22) > 0;
        int left = int.MaxValue, right = -1, top = int.MaxValue, bottom = -1, count = 0;
        for (int offset = header; offset + 3 < one.Length; offset += 4)
        {
            if (one[offset] == other[offset] && one[offset + 1] == other[offset + 1] && one[offset + 2] == other[offset + 2])
                continue;
            int pixel = (offset - header) / 4;
            int column = pixel % width;
            int row = bottomUp ? height - 1 - pixel / width : pixel / width;
            left = Math.Min(left, column);
            right = Math.Max(right, column);
            top = Math.Min(top, row);
            bottom = Math.Max(bottom, row);
            count++;
        }

        return count == 0 ? null : $"cols {left}..{right} rows {top}..{bottom} px {count}";
    }

    private static string Needed(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(name + " is needed.");

    private static string Text(ScreenBox box) => $"{box.Left},{box.Top} {box.Width}x{box.Height}";

    private static ScreenBox Box(nint handle)
    {
        nint previous = SetThreadDpiAwarenessContext(-4);
        try
        {
            return GetWindowRect(handle, out Rect rectangle)
                ? new ScreenBox(rectangle.Left, rectangle.Top, rectangle.Right - rectangle.Left, rectangle.Bottom - rectangle.Top)
                : default;
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(previous);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint handle, out Rect rectangle);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    // The adapter gives the front back when it is done: the composer is clicked first (its own point in the layout),
    // then select all and delete, only when the client took the front.
    private static async Task<bool> RemoveOwnDraftAsync(nint handle, WindowsDesktopMessagingAutomation.ConversationLayout layout)
    {
        ScreenBox window = Box(handle);
        nint previous = SetThreadDpiAwarenessContext(-4);
        try
        {
            if (!SetCursorPos(window.Left + layout.ClickX, window.Top + layout.ClickY))
                return false;
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(previous);
        }

        mouse_event(0x02, 0, 0, 0, 0);
        mouse_event(0x04, 0, 0, 0, 0);
        await Task.Delay(400, CancellationToken.None);
        if (GetForegroundWindow() != handle)
            return false;
        Key(0x11, false);
        Key(0x41, false);
        Key(0x41, true);
        Key(0x11, true);
        await Task.Delay(150, CancellationToken.None);
        Key(0x2E, false);
        Key(0x2E, true);
        await Task.Delay(400, CancellationToken.None);
        return true;
    }

    private static void Key(byte key, bool up) => keybd_event(key, 0, up ? 2u : 0u, 0);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int x, int y, uint data, nuint extra);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
}
