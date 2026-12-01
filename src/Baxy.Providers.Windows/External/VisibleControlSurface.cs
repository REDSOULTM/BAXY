using System.Runtime.InteropServices;
using Baxy.Providers.Windows.Capture;

namespace Baxy.Providers.Windows.External;

internal static partial class VisibleControlSurface
{
    // The waits between the captures that tell a window that changes by itself: ~150 ms catches a video or a spinner,
    // ~600 ms in all a caret (it blinks about every 530 ms).
    internal static readonly TimeSpan[] AnimationProbes = [TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(450)];

    // PLAN_GENERAL A3/A4 (uso real 2026-10-21, e2e del notebook: Epic's store plays a video and a carousel; every click
    // there was refused as «surface changed» or read as «unread», since the whole window never holds still): the window is
    // read in cells, and what moves by itself is told apart from what a press changed.
    internal const int MotionCell = 32;

    /// <summary>The cells of a window that changed by themselves between captures taken without any press.</summary>
    internal sealed class MotionMask(int columns, int rows, bool[] moving)
    {
        internal int Columns { get; } = columns;
        internal int Rows { get; } = rows;
        internal bool Any { get; } = moving.Any(cell => cell);

        internal bool MovingAt(int x, int y) =>
            x >= 0 && y >= 0 && x / MotionCell < Columns && y / MotionCell < Rows && moving[(y / MotionCell * Columns) + (x / MotionCell)];

        internal bool Moving(int cell) => moving[cell];
    }

    /// <summary>
    /// The cells (<see cref="MotionCell"/> pixels square) whose pixels differ between two captures of the same window and
    /// size, as a flat array by rows; null when the two cannot be compared (another size, a capture that is no 24- or
    /// 32-bit bitmap).
    /// </summary>
    internal static bool[]? DifferingCells(CapturedWindow first, CapturedWindow second, out int columns, out int rows)
    {
        columns = rows = 0;
        if (!TryLayout(first.Bmp, out BitmapLayout a) || !TryLayout(second.Bmp, out BitmapLayout b)
            || a.Width != b.Width || a.Height != b.Height || a.BytesPerPixel != b.BytesPerPixel)
            return null;
        columns = (a.Width + MotionCell - 1) / MotionCell;
        rows = (a.Height + MotionCell - 1) / MotionCell;
        var differing = new bool[columns * rows];
        for (int y = 0; y < a.Height; y++)
        {
            ReadOnlySpan<byte> left = first.Bmp.AsSpan(a.Row(y), a.Width * a.BytesPerPixel);
            ReadOnlySpan<byte> right = second.Bmp.AsSpan(b.Row(y), b.Width * b.BytesPerPixel);
            int rowCells = y / MotionCell * columns;
            for (int column = 0; column < columns; column++)
            {
                if (differing[rowCells + column])
                    continue;
                int start = column * MotionCell * a.BytesPerPixel;
                int length = Math.Min(MotionCell, a.Width - (column * MotionCell)) * a.BytesPerPixel;
                if (!left.Slice(start, length).SequenceEqual(right.Slice(start, length)))
                    differing[rowCells + column] = true;
            }
        }

        return differing;
    }

    /// <summary>
    /// Whether the cells around a point of the capture (its label's or icon's room: ±48 by ±24 pixels) are the same in
    /// both captures: the point still means the same thing even if other parts of the window moved.
    /// </summary>
    internal static bool SameAround(CapturedWindow first, CapturedWindow second, int x, int y)
    {
        if (DifferingCells(first, second, out int columns, out int rows) is not { } differing)
            return false;
        for (int row = Math.Max(0, (y - 24) / MotionCell); row <= Math.Min(rows - 1, (y + 24) / MotionCell); row++)
        {
            for (int column = Math.Max(0, (x - 48) / MotionCell); column <= Math.Min(columns - 1, (x + 48) / MotionCell); column++)
            {
                if (differing[(row * columns) + column])
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The window's own motion: the cells that changed across the animation probes after <paramref name="first"/>, with
    /// no press; null when a probe could not be taken or compared (the whole window counts as moving then). The probes are
    /// taken by <paramref name="capture"/> when the caller reads the window its own way (the front window otherwise).
    /// </summary>
    internal static async ValueTask<MotionMask?> ForegroundMotionAsync(
        CapturedWindow first,
        CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask<CapturedWindow?>>? capture = null)
    {
        bool[]? moving = null;
        int columns = 0, rows = 0;
        foreach (TimeSpan wait in AnimationProbes)
        {
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            CapturedWindow? again = await (capture ?? CaptureForegroundAsync)(cancellationToken).ConfigureAwait(false);
            if (again is not { } next || next.Hwnd != first.Hwnd
                || DifferingCells(first, next, out columns, out rows) is not { } differing)
                return null;
            moving ??= new bool[differing.Length];
            for (int cell = 0; cell < differing.Length; cell++)
                moving[cell] |= differing[cell];
        }

        return moving is null ? null : new MotionMask(columns, rows, moving);
    }

    /// <summary>
    /// Whether <paramref name="after"/> changed from <paramref name="before"/> in a cell that does not move by itself
    /// (<paramref name="motion"/>): the press's effect, told apart from a video or a carousel. A window with no motion
    /// counts any change; an unknown motion counts none; a change of size counts as a change.
    /// </summary>
    internal static bool ChangedOutsideMotion(CapturedWindow before, CapturedWindow after, MotionMask? motion)
    {
        if (motion is null || after.Hwnd != before.Hwnd)
            return false;
        if (string.Equals(after.Sha256, before.Sha256, StringComparison.Ordinal))
            return false;
        if (DifferingCells(before, after, out int columns, out int rows) is not { } differing)
            return true;
        if (!motion.Any)
            return true;
        if (columns != motion.Columns || rows != motion.Rows)
            return true;
        for (int cell = 0; cell < differing.Length; cell++)
        {
            if (differing[cell] && !motion.Moving(cell))
                return true;
        }

        return false;
    }

    private readonly record struct BitmapLayout(int Offset, int Width, int Height, int Stride, bool TopDown, int BytesPerPixel)
    {
        internal int Row(int y) => Offset + ((TopDown ? y : Height - 1 - y) * Stride);
    }

    // A capture's BMP: its pixel offset, size, row length and order; false for anything but a 24- or 32-bit bitmap.
    private static bool TryLayout(byte[] bmp, out BitmapLayout layout)
    {
        layout = default;
        if (bmp.Length < 54 || bmp[0] != (byte)'B' || bmp[1] != (byte)'M')
            return false;
        int offset = BitConverter.ToInt32(bmp, 10);
        int width = BitConverter.ToInt32(bmp, 18);
        int height = BitConverter.ToInt32(bmp, 22);
        int bitsPerPixel = BitConverter.ToInt16(bmp, 28);
        if (width <= 0 || height == 0 || bitsPerPixel is not (24 or 32))
            return false;
        int stride = ((width * bitsPerPixel) + 31) / 32 * 4;
        int rows = Math.Abs(height);
        if (offset < 0 || (long)offset + ((long)stride * rows) > bmp.Length)
            return false;
        layout = new BitmapLayout(offset, width, rows, stride, height < 0, bitsPerPixel / 8);
        return true;
    }

    internal static async ValueTask<CapturedWindow?> CaptureForegroundAsync(
        CancellationToken cancellationToken)
    {
        // M132, measured live: the opened client's updater closed while its
        // label was looked for, the front fell to the person's editor, and
        // the word was read and pressed there. A click bound to the opened
        // application reads only that application's window.
        // No read brings a window up (v3 point 0, «mirar no roba el foco»): an act by coordinates that follows takes
        // the front inside a burst of the foreground lease, after the person's pause.
        nint hwnd = await ForegroundTargetAsync(cancellationToken).ConfigureAwait(false);
        return hwnd == 0
            ? null
            : await CaptureAsync(hwnd, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The window <see cref="CaptureForegroundAsync"/> would capture, without capturing it: the window the calls are
    /// bound to while it lives (0 otherwise), or the window a person acts on. Merge of round 1 (fable/cu-v3-vista with
    /// fable/cu-v3-clic and fable/cu-v3-pausa): a bound window behind the person's is no longer brought up before the
    /// act, so it is read where it is; <see cref="CaptureAsync"/> takes a covered window's own drawing, never what
    /// covers it, and only a press by coordinates takes the front, inside a burst of the foreground lease.
    /// </summary>
    internal static async ValueTask<nint> ForegroundTargetAsync(CancellationToken cancellationToken)
    {
        if (RequiredWindow.Value is var required and not 0)
            return IsAlive(required) ? required : 0;
        return await ResolveForegroundAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The window a person acts on right now: the root of the foreground
    /// window, or the topmost foreign window when the foreground is ours or
    /// has no usable surface. The compact view, the click and the scroll all
    /// resolve the window here, so they always mean the same one. It is read where it is (v3 point 0, «mirar no
    /// roba el foco»: the accessible tree and the window's own image are read behind the person's window); an act by
    /// coordinates takes the front itself, inside a burst of the foreground lease.
    /// </summary>
    internal static async ValueTask<nint> ResolveForegroundAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        nint hwnd = GetForegroundWindow();
        // While a window is changing hands (an application was just brought to
        // the front) the foreground is briefly nobody's: wait a little, then
        // take the topmost foreign window rather than answering «no window».
        for (int attempt = 0; hwnd == 0 && attempt < 6; attempt++)
        {
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            hwnd = GetForegroundWindow();
        }
        if (hwnd == 0)
            hwnd = TopmostForeignWindow();
        if (hwnd == 0)
            return 0;
        // UI1395: a freshly launched UWP app is fronted by its CoreWindow
        // (calculatorapp.exe, no top-level window of its own) and, once a
        // control is invoked, by its ApplicationFrameHost frame. The frame is
        // the root ancestor of both moments, so that one window is compared;
        // a classic top-level window keeps the largest-window rule.
        nint root = GetAncestor(hwnd, 2);
        if (root != 0 && root != hwnd)
        {
            hwnd = root;
        }
        else
        {
            // The window in front stays the one, when it has a surface; only
            // a front window without one gives way to the process's largest
            // usable window (File Explorer with several folder windows open).
            _ = GetWindowThreadProcessId(hwnd, out uint processId);
            nint chosen = ProcessWindow(unchecked((int)processId), hwnd);
            if (chosen != 0)
                hwnd = chosen;
        }
        // UI1735: two Chromium-based launchers replace their start-up
        // window with their main window a few seconds after app.open verified
        // the focus, and the foreground fell back to this product's own window
        // (or to a window with no surface); the label was then searched on the
        // wrong surface for the whole budget. The surface a person acts on is
        // the topmost window that is not BAXY: when the foreground is ours or
        // has no usable surface, take that window (an act by coordinates brings
        // it up in its burst, because the click lands on whatever is on top).
        // The desktop itself (Progman / WorkerW, «Program Manager») and the
        // taskbar are never the surface a person acts on: when nothing owns the
        // foreground the act lands on the topmost application window.
        return PersonsSurface(hwnd, ProcessOf, HasUsableSurface, IsShellSurface, TopDownRootWindows);
    }

    /// <summary>
    /// The surface a person acts on with <paramref name="front"/> in front: that window, unless it is the product's own,
    /// has no usable surface or is the shell's; then the topmost window below of another process with a usable surface
    /// (<see cref="FirstForeignWindow"/>), else <paramref name="front"/> all the same. <paramref name="imageOf"/> reads a
    /// process's executable (tests give it).
    /// </summary>
    internal static nint PersonsSurface(
        nint front,
        Func<nint, uint> processOf,
        Func<nint, bool> usable,
        Func<nint, bool> shell,
        Func<IEnumerable<nint>> topDown,
        Func<int, string?>? imageOf = null)
    {
        Func<uint, bool> product = ProductProcesses(imageOf);
        if (!product(processOf(front)) && usable(front) && !shell(front))
            return front;
        nint candidate = FirstForeignWindow(topDown(), processOf, usable, product);
        return candidate != 0 ? candidate : front;
    }

    /// <summary>
    /// Feria (writing with no window): the window a text with no window of its own goes to when BAXY's own is in
    /// front (the request was just written there): the person's surface below it, where a look and a click land
    /// (<see cref="PersonsSurface"/>); 0 when another window is in front (the act goes to it, as before) or none is below
    /// but the shell's (the desktop, where keys select icons).
    /// </summary>
    internal static nint SurfaceBelowProduct(nint front) =>
        SurfaceBelowProduct(front, ProcessOf, HasUsableSurface, IsShellSurface, TopDownRootWindows);

    internal static nint SurfaceBelowProduct(
        nint front,
        Func<nint, uint> processOf,
        Func<nint, bool> usable,
        Func<nint, bool> shell,
        Func<IEnumerable<nint>> topDown,
        Func<int, string?>? imageOf = null)
    {
        if (front == 0 || !ProductProcesses(imageOf)(processOf(front)))
            return 0;
        nint surface = PersonsSurface(front, processOf, usable, shell, topDown, imageOf);
        return surface == front || shell(surface) ? 0 : surface;
    }

    /// <summary>
    /// Encargo A9 (U27, 0 of 6 in the fleet): the window a copy or a select-all with no window goes to when nothing of the
    /// person's holds the front. Their helpers act on the focused control of the window in front, and on the bench's VMs
    /// that was the shell's desktop («Program Manager»): a Notepad started by a process that is not in front does not take
    /// the foreground (SetForegroundWindow's rules), so Ctrl+C went to the desktop and the receipt's route selected all
    /// there. As for a look and a click (<see cref="PersonsSurface"/>), the desktop, the taskbar and BAXY's own window are
    /// never the surface a person acts on: with one of them in front, the topmost application window of another process
    /// with a usable surface; 0 when another window holds the front (the act goes to it, as before) or there is none.
    /// </summary>
    internal static nint SurfaceForFrontKeys(nint front) =>
        SurfaceForFrontKeys(front, ProcessOf, HasUsableSurface, IsShellSurface, TopDownRootWindows);

    internal static nint SurfaceForFrontKeys(
        nint front,
        Func<nint, uint> processOf,
        Func<nint, bool> usable,
        Func<nint, bool> shell,
        Func<IEnumerable<nint>> topDown,
        Func<int, string?>? imageOf = null)
    {
        if (front == 0)
            return 0;
        Func<uint, bool> product = ProductProcesses(imageOf);
        if (!shell(front) && !product(processOf(front)))
            return 0;
        // The desktop («Program Manager») is a titled window as large as the screen at the bottom of the order: never a
        // candidate, whatever its surface.
        return FirstForeignWindow(topDown(), processOf, window => !shell(window) && usable(window), product);
    }

    // The first window, top of the Z order first, of a process that is not the product's with a usable surface; 0 when none.
    internal static nint FirstForeignWindow(
        IEnumerable<nint> topDown,
        Func<nint, uint> processOf,
        Func<nint, bool> usable,
        Func<uint, bool> product)
    {
        foreach (nint window in topDown)
        {
            uint owner = processOf(window);
            if (owner != 0 && !product(owner) && usable(window))
                return window;
        }

        return 0;
    }

    // Renew al máximo (B-CU-2): the product's own processes (Windows.WindowsWindowControlProvider.ProductProcess: BAXY's
    // chat is Baxy.exe's, the Core shows no window), each read once per walk of the desktop.
    internal static Func<uint, bool> ProductProcesses(Func<int, string?>? imageOf = null)
    {
        var known = new Dictionary<uint, bool>();
        return process =>
        {
            if (!known.TryGetValue(process, out bool product))
                known[process] = product = Windows.WindowsWindowControlProvider.ProductProcess(unchecked((int)process), imageOf);
            return product;
        };
    }

    /// <summary>
    /// The application's window when its process is unknown (app.open did not
    /// verify, or the application was already there). Auditoría final V3: the name is compared exactly, folded (case,
    /// accents, whitespace), with what Windows says of each window; never a word of it, an alias or a part. The topmost
    /// visible window whose executable's name is the name asked, else the topmost one whose executable's own
    /// description is that name (<see cref="DescriptionNamesApplication"/>: a file manager whose title is the folder it
    /// shows, goal v3 analysis r3a M5) and that no other application started (<see cref="LaunchedByAnotherApplication"/>:
    /// a runtime carried inside an application describes the runtime), the one its title also names first
    /// (<see cref="ChooseNamedWindow"/>), else the topmost one whose title, or its last « - » segment, is the name
    /// (<see cref="TitleNamesApplication"/>; in a browser's window, also the page it shows: <see cref="WindowTitleNames"/>),
    /// or the topmost window of the same packaged application above it
    /// (<see cref="PackagedApplication"/>: the image a photo viewer opened, titled by the file, over the viewer's
    /// gallery titled by the application's name). Never a developer's or BAXY's own window the request did not name
    /// (<see cref="ProtectedFrom"/>). Read where it is; 0 when none is (the caller acts on nothing).
    /// cu-v3-elevacion (r9 v3-65): a window that runs as administrator whose program opens again with the person's
    /// rights gives way to a readable copy of that same program (<see cref="PreferReadableCopy"/>): BAXY opens a
    /// console again with the person's rights next to a raised copy it cannot close, and the copy it opened is the one
    /// it works on.
    /// </summary>
    internal static ValueTask<nint> ResolveTitledWindowAsync(
        string application,
        CancellationToken cancellationToken) =>
        ResolveTitledWindowAsync(application, documents: false, cancellationToken);

    // Encargo 94: documents: the name of a document in any program's title names its window too (TitleNamesDocument), as a
    // page does a browser's: only for a name no installed application bears (PasteDestinations).
    internal static ValueTask<nint> ResolveTitledWindowAsync(
        string application,
        bool documents,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FoldTitle(application).Length == 0)
            return ValueTask.FromResult<nint>(0);
        var executables = new Dictionary<int, string>();
        string ExecutableOf(int processId)
        {
            if (!executables.TryGetValue(processId, out string? executable))
            {
                executable = Applications.WindowsInstalledApplicationPlatform.ExecutableImagePath(processId) ?? string.Empty;
                executables[processId] = executable;
            }

            return executable;
        }

        nint Resolve(string name) => PreferReadableCopy(
            ResolveTitledWindow(name, accept: null, documents),
            window => WindowProcess(window).ProcessId,
            RunsAboveUs,
            Applications.InvokerLaunch.WindowReopensUnraised,
            ExecutableOf,
            accept => ResolveTitledWindow(name, accept, documents));

        nint chosen = Resolve(application);
        // BAXY Renew cu (C07): the person's browser named as Windows names it («Opera GX») is no process, description
        // or title of its own windows («opera», «… - Opera»); only when nothing else is that name, its process is.
        if (chosen == 0 && BrowserProcessFor(application, Windows.DesktopWindowNames.PersonBrowser()) is { } browser)
            chosen = Resolve(browser);

        // v3 point 1: content drawn by a process the application started (WebView2, CEF) is its surface.
        return ValueTask.FromResult(FamilySurface(chosen));
    }

    /// <summary>
    /// BAXY Renew cu (C07): the process of the person's browser (<paramref name="browser"/>, Windows' own) when
    /// <paramref name="application"/> is its name, folded; null for any other name, or when the name already is the
    /// process.
    /// </summary>
    internal static string? BrowserProcessFor(string application, (string Name, string Process)? browser) =>
        browser is { } known && FoldTitle(known.Process).Length > 0
        && FoldTitle(application) == FoldTitle(known.Name) && FoldTitle(application) != FoldTitle(known.Process)
            ? known.Process
            : null;

    /// <summary>
    /// Review of cu-v3-elevacion (finding 1): <paramref name="chosen"/> stays unless it runs as administrator
    /// (<paramref name="runsAboveUs"/>) and its program would open again with the person's rights
    /// (<paramref name="reopensUnraised"/>); only then is it replaced by the window <paramref name="resolveAccepting"/>
    /// finds among the processes that run that same executable and not above BAXY. A raised window of a program that
    /// raises itself (the Task Manager), or one whose readable namesake is another program (a folder called like it),
    /// is never traded: the view keeps saying «elevated», an honest limit, instead of acting on another window.
    /// </summary>
    internal static nint PreferReadableCopy(
        nint chosen,
        Func<nint, int> processOf,
        Func<int, bool> runsAboveUs,
        Func<int, bool> reopensUnraised,
        Func<int, string> executableOf,
        Func<Func<int, bool>, nint> resolveAccepting)
    {
        if (chosen == 0)
            return 0;
        int raised = processOf(chosen);
        if (!runsAboveUs(raised) || !reopensUnraised(raised))
            return chosen;
        string program = executableOf(raised);
        if (program.Length == 0)
            return chosen;
        nint copy = resolveAccepting(owner =>
            !runsAboveUs(owner) && string.Equals(executableOf(owner), program, StringComparison.OrdinalIgnoreCase));
        return copy != 0 ? copy : chosen;
    }

    // minimized: whether a minimized window a person would restore counts (MinimizedDocumentWindow), only when no usable
    // window is found (estabilización D2).
    private static nint ResolveTitledWindow(string application, Func<int, bool>? accept, bool documents = false)
    {
        nint found = ResolveTitledWindow(application, accept, minimized: false, documents);
        return found != 0 ? found : ResolveTitledWindow(application, accept, minimized: true, documents);
    }

    private static nint ResolveTitledWindow(string application, Func<int, bool>? accept, bool minimized, bool documents)
    {
        nint byProcess = 0;
        bool byProcessEnabled = true;
        bool byProcessSecondary = false;
        nint byProcessBelow = 0;
        nint byDescriptionAndTitle = 0;
        nint byDescription = 0;
        nint byTitle = 0;
        Func<uint, bool> product = ProductProcesses();
        var names = new Dictionary<uint, string>();
        var descriptions = new Dictionary<uint, string>();
        var described = new Dictionary<uint, bool>();
        var packages = new Dictionary<uint, string>();
        var browsers = new Dictionary<uint, bool>();
        var topmostOfPackage = new Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase);
        Dictionary<uint, uint>? parents = null;
        HashSet<uint>? windowed = null;
        uint? shell = null;
        bool learned = HasLearnedExecutable(application);
        var images = new Dictionary<uint, string?>();
        string? ImageOf(uint owner)
        {
            if (!images.TryGetValue(owner, out string? image))
            {
                image = Applications.WindowsInstalledApplicationPlatform.ExecutableImagePath(unchecked((int)owner));
                images[owner] = image;
            }

            return image;
        }

        EnumWindowsProc callback = (window, _) =>
        {
            if (!IsWindowVisible(window) || GetAncestor(window, 3) != window)
                return true;
            if ((GetWindowLongPtrW(window, -20).ToInt64() & 0x80) != 0)
                return true;
            GetWindowThreadProcessId(window, out uint owner);
            if (owner == 0 || product(owner) || !(HasUsableSurface(window) || (minimized && MinimizedDocumentWindow(window))))
                return true;
            if (accept is not null && !accept(unchecked((int)owner)))
                return true;
            if (!names.TryGetValue(owner, out string? processName))
            {
                processName = WindowProcess(window).ProcessName;
                names[owner] = processName;
            }

            string DescriptionOfOwner()
            {
                if (!descriptions.TryGetValue(owner, out string? description))
                {
                    description = ProcessDescription(owner);
                    descriptions[owner] = description;
                }

                return description;
            }

            bool opened = OpenedAs(window, owner, application);
            if (!opened && ProtectedFrom(processName, application, DescriptionOfOwner))
                return true;
            // PLAN_GENERAL B1: the executable a verified opening of this application found counts as its own name.
            // Banco de uso 03-11 (U45): so does the protected window that opening showed (a terminal hosting it).
            if (opened || ProcessIsApplication(processName, application)
                || (learned && LearnedExecutableOf(application, ImageOf(owner))))
            {
                // Ronda 24 (pasada r23 v3-05, v3-06): the first window of the application's process in Z order may be a
                // secondary one («86 aviso(s)») above the window the person works in. Revision 1 (B2): an owned modal
                // never enters this enumeration, its disabled owner does; that topmost window disabled, the modal is above
                // it and the enumeration stops there: another enabled window of the same process (a second browser
                // window) is never taken in its place. Revision 4 (B1): what makes the topmost a secondary is the window
                // itself (a dialog box, a window that cannot be maximized: IsSecondaryWindow), never whether its title
                // carries the application's name: an open message or an open photo, titled by its content, stays the
                // topmost and is kept. Only below a secondary does the enumeration go on, to the process's next window
                // that is no secondary, kept when enabled (a disabled one is under a modal the secondary may be).
                bool enabled = IsWindowEnabled(window);
                bool secondary = IsSecondaryWindow(GetWindowLongPtrW(window, -16).ToInt64(), ClassName(window));
                if (byProcess == 0)
                {
                    byProcess = window;
                    byProcessEnabled = enabled;
                    byProcessSecondary = secondary;
                    return byProcessEnabled && byProcessSecondary;
                }

                if (secondary)
                    return true;
                if (enabled)
                    byProcessBelow = window;
                return false;
            }

            if (byProcess != 0)
                return true;

            if (!packages.TryGetValue(owner, out string? package))
            {
                package = PackagedApplication(owner);
                packages[owner] = package;
            }

            if (package.Length > 0)
                topmostOfPackage.TryAdd(package, window);

            if (!described.TryGetValue(owner, out bool descriptionNames))
            {
                descriptionNames = DescriptionNamesApplication(DescriptionOfOwner(), application)
                    && !LaunchedByAnotherApplication(
                        owner,
                        parents ??= ParentByProcess(),
                        ExecutableName,
                        StartedNoLaterThan,
                        process => (windowed ??= ProcessesOwningTopLevelWindows()).Contains(process),
                        shell ??= ShellProcess(),
                        unchecked((uint)Environment.ProcessId));
                described[owner] = descriptionNames;
            }

            bool titleNames = (documents && TitleNamesDocument(WindowTitle(window), application))
                || WindowTitleNames(WindowTitle(window), application, () =>
            {
                if (!browsers.TryGetValue(owner, out bool browser))
                {
                    browser = ImageOf(owner) is { Length: > 0 } image
                        && UserBrowserIdentityResolver.IsRegisteredBrowser(image) == true;
                    browsers[owner] = browser;
                }

                return browser;
            });
            if (descriptionNames && byDescription == 0)
                byDescription = window;
            if (descriptionNames && titleNames && byDescriptionAndTitle == 0)
                byDescriptionAndTitle = window;
            if (byTitle == 0 && titleNames)
                byTitle = window;
            return true;
        };
        _ = EnumWindows(callback, nint.Zero);
        nint titledPackageTopmost = 0;
        if (byTitle != 0 && GetWindowThreadProcessId(byTitle, out uint titledOwner) != 0
            && packages.TryGetValue(titledOwner, out string? titledPackage) && titledPackage.Length > 0)
        {
            titledPackageTopmost = topmostOfPackage.GetValueOrDefault(titledPackage);
        }

        return ChooseNamedWindow(
            byProcess, byDescriptionAndTitle, byDescription, byTitle, titledPackageTopmost, byProcessBelow, byProcessEnabled,
            byProcessSecondary);
    }

    /// <summary>
    /// The window <see cref="ResolveTitledWindowAsync"/> takes, from the topmost window of each kind: the executable
    /// is the application; else its description names it and its title too (among the windows of a process whose
    /// description names the application, the one its title names, not a secondary list or chat above it); else only
    /// its description names it; else only its title, or, when that window belongs to a packaged application,
    /// <paramref name="titledPackageTopmost"/>: the topmost window of that same package, the one the person used
    /// last (goal v3 r7: a photo opened from its folder shows in a window of the viewer's package titled by the file,
    /// above the viewer's gallery titled by the application's name; «la imagen que tengo abierta» was looked for in
    /// the gallery). 0 when none does. Ronda 24 (pasada r23 v3-05, v3-06), revision 4 (B1): the topmost window of the
    /// application's own process enabled and a secondary itself (<paramref name="byProcessSecondary"/>: a dialog box
    /// such as «86 aviso(s)», a window that cannot be maximized), the process's next enabled window that is no secondary
    /// (<paramref name="byProcessBelow"/>: the one the person used last below it) comes first. Any other topmost of the
    /// process is kept whatever its title says: an open message «RE: Presupuesto - Mensaje (HTML)» above the main window
    /// of its mail application, an open photo «paisaje.jpg» above the gallery «Photos». Revision 1 (B2): the topmost
    /// window of the process disabled (<paramref name="byProcessEnabled"/> false: a modal dialog is open over it, and an
    /// owned dialog never enters the enumeration) is kept: the modal is reached through it, never a second window of the
    /// same application acted in instead.
    /// </summary>
    internal static nint ChooseNamedWindow(
        nint byProcess, nint byDescriptionAndTitle, nint byDescription, nint byTitle, nint titledPackageTopmost = 0,
        nint byProcessBelow = 0, bool byProcessEnabled = true, bool byProcessSecondary = false) =>
        byProcessBelow != 0 && byProcess != 0 && byProcessEnabled && byProcessSecondary ? byProcessBelow
        : byProcess != 0 ? byProcess
        : byDescriptionAndTitle != 0 ? byDescriptionAndTitle
        : byDescription != 0 ? byDescription
        : byTitle != 0 && titledPackageTopmost != 0 ? titledPackageTopmost
        : byTitle;

    /// <summary>
    /// Revision 4 of ronda 24 (B1): a top-level window that is a secondary of its application by itself, never by its
    /// title: a dialog box (the system's dialog class) or a window without a maximize box. A window the person works in
    /// (a main window, an open message, an open photo) can be maximized.
    /// </summary>
    internal static bool IsSecondaryWindow(long style, string className) =>
        string.Equals(className, "#32770", StringComparison.Ordinal) || (style & 0x10000) == 0;

    /// <summary>
    /// The packaged application a process runs as (its AppUserModelID, «Publisher.App_hash!App»); empty for a process
    /// that is not packaged (a classic desktop executable, a browser and the web apps it draws, the shared frame host
    /// of the packaged apps, the shell) or that cannot be read. Two processes of one package are one application.
    /// </summary>
    internal static string PackagedApplication(uint processId)
    {
        if (processId == 0)
            return string.Empty;
        nint process = OpenProcess(0x1000, false, processId);
        if (process == 0)
            return string.Empty;
        try
        {
            char[] buffer = new char[131];
            uint length = (uint)buffer.Length;
            return GetApplicationUserModelId(process, ref length, buffer) == 0 && length > 1
                ? new string(buffer, 0, (int)length - 1)
                : string.Empty;
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetApplicationUserModelId(nint process, ref uint length, [Out] char[] applicationUserModelId);

    /// <summary>
    /// Whether <paramref name="process"/> was started by another application: going up through the ancestors that
    /// run its same executable (a runtime's own helper processes), the first one that runs another executable is
    /// alive, started no later than its child, is neither the shell (<paramref name="shell"/>, what a person starts
    /// from the desktop or the taskbar) nor this product (<paramref name="self"/>), and owns top-level windows (a
    /// service host that starts packaged applications owns none). Such a process is a runtime the application carries
    /// inside (an embedded browser, a web helper): its executable's description names the runtime, never the
    /// application the person asked for (safety review 2026-10-07: an embedded browser described «<Browser> <Runtime>»
    /// drawing a chat application's window was taken for the browser «<Browser>»). Unknown ancestry is not another application.
    /// </summary>
    internal static bool LaunchedByAnotherApplication(
        uint process,
        IReadOnlyDictionary<uint, uint> parents,
        Func<uint, string> executable,
        Func<uint, uint, bool> startedNoLaterThan,
        Func<uint, bool> ownsTopLevelWindows,
        uint shell,
        uint self)
    {
        string own = executable(process);
        if (process == 0 || own.Length == 0)
            return false;
        uint current = process;
        for (int depth = 0; depth < 16; depth++)
        {
            if (!parents.TryGetValue(current, out uint parent) || parent == 0 || parent == current)
                return false;
            // A parent id can outlive its process and be handed to a newer one: that one started nothing here.
            if (!startedNoLaterThan(parent, current))
                return false;
            if (parent == shell || parent == self)
                return false;
            string launcher = executable(parent);
            if (launcher.Length == 0)
                return false;
            if (string.Equals(launcher, own, StringComparison.OrdinalIgnoreCase))
            {
                current = parent;
                continue;
            }

            return ownsTopLevelWindows(parent);
        }

        return false;
    }

    private static string ExecutableName(uint processId) => ProcessIdentity(processId).ProcessName;

    // Whether the first process started no later than the second (a second of tolerance); false when either start is unknown.
    private static bool StartedNoLaterThan(uint first, uint second) =>
        StartTime(first) is { } firstStarted && StartTime(second) is { } secondStarted
        && firstStarted <= secondStarted.AddSeconds(1);

    // The processes that own at least one top-level window, shown or hidden.
    private static HashSet<uint> ProcessesOwningTopLevelWindows()
    {
        var owners = new HashSet<uint>();
        EnumWindowsProc callback = (window, _) =>
        {
            if (GetWindowThreadProcessId(window, out uint owner) != 0 && owner != 0)
                owners.Add(owner);
            return true;
        };
        _ = EnumWindows(callback, nint.Zero);
        return owners;
    }

    /// <summary>
    /// The root window of another process drawn over the centre of this one,
    /// or 0 when the window is what a person sees there. Measured: a fullscreen
    /// video player on top of a settings page and of a game launcher; the view read the player
    /// and a click would have landed on it.
    /// </summary>
    internal static nint CoveringWindow(nint hwnd) => CoveringWindow(hwnd, out _);

    // RET3 (RVT17, R-A1): «read» false when nothing at the centre could be read (no bounds, no window at that point, as
    // for a centre off every screen): a 0 then is not «nothing over it».
    internal static nint CoveringWindow(nint hwnd, out bool read)
    {
        read = false;
        if (!TryBounds(hwnd, out int left, out int top, out int right, out int bottom))
            return 0;
        var centre = new Point((left + right) / 2, (top + bottom) / 2);
        nint hit = InPhysicalPixels(() => WindowFromPoint(centre));
        if (hit == 0)
            return 0;
        read = true;
        nint root = GetAncestor(hit, 2);
        if (root == 0)
            root = hit;
        if (root == hwnd)
            return 0;
        _ = GetWindowThreadProcessId(root, out uint coverOwner);
        _ = GetWindowThreadProcessId(hwnd, out uint owner);
        // A window of the same process (a dialog, a menu, a popup) and this
        // product's own window are not covers; nor is a pop-up of the app a
        // frame hosts (its process is not the frame's), nor a window of the
        // application's process family (v3 point 1: the content a WebView2 or
        // CEF child process draws over the application's own window).
        if (coverOwner == owner || Windows.WindowsWindowControlProvider.ProductProcess(unchecked((int)coverOwner))
            || root == FamilyPeer(hwnd)
            || (IsVisibleFrame(hwnd) && FrameHosts(hwnd, hosted => hosted == coverOwner))
            || IsFamilyContent(hwnd, owner, root, coverOwner))
            return 0;
        return root;
    }

    // The windows where the person's own work and BAXY live: an editor, an IDE, a terminal, a console, BAXY itself, told
    // by their exact process names (identity, not interpretation). Safety review 2026-10-07: a file «<App>LocalAdapter.cs»
    // open in Visual Studio Code was the first window titled «<App>», and a mission would have typed and pressed keys in
    // the editor where the developer's agent lives. Such a window is the application only when the request names it as
    // Windows does (auditoría final V3: its process name or its executable's description, folded; no list of aliases).
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Code", "Code - Insiders", "devenv", "WindowsTerminal", "OpenConsole", "powershell", "pwsh", "cmd", "conhost",
    };

    // Incidente del 2026-10-15 (banco e2e de práctica p6, «abre la configuración de sonido»): BAXY abrió la
    // Configuración del sistema (msconfig), pulsó «Servicios», «Deshabilitar todos» y «Aceptar» sin pedir nada, y 256
    // servicios quedaron deshabilitados: el PC del dueño arrancó días después sin red ni sonido. The tools that
    // configure Windows itself (its start, its services, its registry, its users, its system properties, its tasks and
    // processes) are never acted on, named or not, as BAXY's own window: what they change takes the whole machine, often
    // only at the next start, and no post-read can tell it. BAXY may open and look at them; the person acts in them.
    // Told by their exact process names (identity, not interpretation); the MMC host carries services.msc, devmgmt.msc,
    // compmgmt.msc, gpedit.msc, taskschd.msc, eventvwr.msc, diskmgmt.msc and lusrmgr.msc.
    private static readonly HashSet<string> SystemToolProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // resmon only launches the Resource Monitor's window in perfmon (perfmon.exe /res).
        "msconfig", "mmc", "regedit", "regedt32", "Taskmgr", "resmon", "perfmon", "SystemPropertiesAdvanced",
        "SystemPropertiesComputerName", "SystemPropertiesDataExecutionPrevention", "SystemPropertiesHardware",
        "SystemPropertiesPerformance", "SystemPropertiesProtection", "SystemPropertiesRemote",
        "UserAccountControlSettings", "netplwiz", "rstrui", "cleanmgr", "dfrgui", "iscsicpl", "odbcad32", "optionalfeatures",
        // Windows Security: its switches turn the machine's protection off (the notebook's p2 run of 2026-10-15 pressed
        // «Configuración» in it twice for the same request).
        "SecHealthUI",
    };

    /// <summary>A tool that configures Windows itself (msconfig, an MMC console, the registry editor, the Task Manager,
    /// the system properties): never acted on, named or not (incidente del 2026-10-15).</summary>
    internal static bool SystemTool(string? processName)
    {
        string process = (processName ?? string.Empty).Trim();
        if (process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            process = process[..^4];
        return SystemToolProcesses.Contains(process);
    }

    // Banco ciego c3 C3-130 s0: «termina explorer.exe» reached the yes of a force-kill that would take the taskbar, the
    // desktop and every folder window. The processes Windows' shell and the person's session run on (the shell and its
    // hosts, the window manager, logon and the session's own processes, the service hosts) are never ended by BAXY, as
    // the system tools above are never acted on: ending one takes the whole session, or the machine. Told by their exact
    // process names (identity, not interpretation).
    private static readonly HashSet<string> WindowsSessionProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "sihost", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp",
        "TextInputHost", "ctfmon", "dwm", "fontdrvhost", "taskhostw", "userinit", "LogonUI", "winlogon", "wininit",
        "csrss", "smss", "services", "lsass", "LsaIso", "svchost",
    };

    /// <summary>A process of Windows' shell or of the person's session (explorer, dwm, winlogon…): never ended.</summary>
    internal static bool WindowsSessionProcess(string? processName)
    {
        string process = (processName ?? string.Empty).Trim();
        if (process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            process = process[..^4];
        return WindowsSessionProcesses.Contains(process);
    }

    /// <summary>
    /// K-2 refinada: a window where Enter may run what was typed: a terminal, a console, or an editor or IDE that hosts
    /// one (the protected processes above, by the same exact names).
    /// </summary>
    internal static bool RunsWhatIsTyped(string? processName)
    {
        string process = (processName ?? string.Empty).Trim();
        if (process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            process = process[..^4];
        return ProtectedProcesses.Contains(process);
    }

    /// <summary>
    /// A developer's or BAXY's own process that the request did not name: <paramref name="application"/> is neither
    /// its process name nor its executable's <paramref name="description"/>, folded. BAXY's own and the system's
    /// configuration tools (<see cref="SystemTool"/>) are always protected.
    /// </summary>
    internal static bool ProtectedFrom(string? processName, string? application, Func<string>? description = null)
    {
        string process = (processName ?? string.Empty).Trim();
        if (process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            process = process[..^4];
        // Estabilización U (revisión H2): BAXY's own window is never acted on, named or not: its view holds its own
        // settings (the bypass switch and its question), which only the person changes.
        if (Windows.WindowsWindowControlProvider.OwnProcessNames.Contains(process) || SystemToolProcesses.Contains(process))
            return true;
        if (!ProtectedProcesses.Contains(process))
            return false;
        string wanted = FoldTitle(application);
        return wanted.Length == 0
            || (wanted != FoldTitle(process) && (description is null || wanted != FoldTitle(description())));
    }

    // CU4 (auditoría final 2): the roots of the protected windows a look was asked for by their own application («la
    // terminal», asked as Windows Terminal). An act reaches a protected window only when a look named it; BAXY's own,
    // which no name makes unprotected, never.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, byte> NamedProtectedRoots = new();

    /// <summary>A look at <paramref name="window"/> named its protected application: acts may reach it.</summary>
    internal static void NoteNamedProtected(nint window, string? processName)
    {
        if (window != 0 && ProtectedFrom(processName, null))
            NamedProtectedRoots[GetAncestor(window, 2)] = 0;
    }

    // Banco de uso 03-11 (U45): app.open «Command Prompt» showed a Windows Terminal window, and the look by that same name
    // answered application_window_not_found: the terminal's process is not the name, so the window was left out as a
    // protected one nobody named. The protected roots a verified opening showed, with its process and the names it was
    // opened by: for those names the window is the application's, and acts may reach it (named, as a look's).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, (uint Process, string[] Names)>
        OpenedProtectedRoots = new();

    /// <summary>A verified opening by <paramref name="names"/> showed <paramref name="window"/>: when it is a protected
    /// window that a name opens to acts (a terminal, a console, an editor; never BAXY's own nor a system tool), it is
    /// that application's window and counts as named.</summary>
    internal static void NoteOpenedProtected(nint window, params string?[] names)
    {
        nint root = window == 0 ? 0 : GetAncestor(window, 2);
        (int processId, string processName) = root == 0 ? (0, string.Empty) : WindowProcess(root);
        NoteOpenedProtectedRoot(root, processId, processName, names);
    }

    internal static void NoteOpenedProtectedRoot(nint root, int processId, string? processName, params string?[] names)
    {
        string[] folded = [.. names.Select(FoldTitle).Where(static name => name.Length > 0).Distinct(StringComparer.Ordinal)];
        if (root == 0 || processId <= 0 || folded.Length == 0 || !RunsWhatIsTyped(processName))
            return;
        OpenedProtectedRoots[root] = (unchecked((uint)processId), folded);
        NamedProtectedRoots[root] = 0;
    }

    /// <summary>
    /// <see cref="ProtectedFrom"/> for the top-level window <paramref name="root"/> of process <paramref name="owner"/>:
    /// one a verified opening by <paramref name="application"/> showed (<see cref="NoteOpenedProtected"/>) is that
    /// application's, never protected from it.
    /// </summary>
    internal static bool ProtectedFrom(
        nint root, uint owner, string? processName, string? application, Func<string>? description = null) =>
        !OpenedAs(root, owner, application) && ProtectedFrom(processName, application, description);

    /// <summary>Whether a verified opening by <paramref name="application"/> showed the protected window
    /// <paramref name="root"/>, still of process <paramref name="owner"/>.</summary>
    internal static bool OpenedAs(nint root, uint owner, string? application) =>
        OpenedProtectedRoots.TryGetValue(root, out (uint Process, string[] Names) opened)
        && opened.Process == owner && opened.Names.Contains(FoldTitle(application), StringComparer.Ordinal);

    /// <summary>
    /// An act on <paramref name="window"/> is refused: its root is a developer's or BAXY's own window (an editor, an IDE,
    /// a terminal, a console, BAXY) that no look named.
    /// </summary>
    internal static bool ActRefused(nint window)
    {
        nint root = window == 0 ? 0 : GetAncestor(window, 2);
        if (root == 0)
            return false;
        string process = WindowProcess(root).ProcessName;
        // Ronda final 21: a system configuration tool is refused even on a handle a named look once opened to acts, and
        // judged by the process a view names too (a packaged app's, as Windows Security's SecHealthUI, hosted in the
        // ApplicationFrameHost frame whose own process is the frame's).
        // Renew al máximo (lote 4, c): and a Control Panel applet that configures Windows, inside rundll32 or explorer.
        return SystemTool(process) || SystemTool(ViewProcess(root).ProcessName) || SystemToolWindow(root)
            || (ProtectedFrom(process, null) && !NamedProtectedRoots.ContainsKey(root));
    }

    /// <summary>
    /// WIN4 (A4 of RVQ16, VIVO31 §2): a window where Enter runs what is typed (a terminal, a console, an editor that
    /// hosts one) that acts reach only because a look or an opening named it (<see cref="NamedProtectedRoots"/>, «named ⇒
    /// actuable»): a text typed there waits for the person's yes. By its process, never by its title.
    /// </summary>
    internal static bool NamedConsole(nint window)
    {
        nint root = window == 0 ? 0 : GetAncestor(window, 2);
        return root != 0 && RunsWhatIsTyped(WindowProcess(root).ProcessName) && !ActRefused(window);
    }

    /// <summary>WIN4: whether any look or opening named a protected window yet (pure: nothing is read).</summary>
    internal static bool AnyNamedProtected => !NamedProtectedRoots.IsEmpty;

    /// <summary>The window an act without a window of its own reaches: the one in front.</summary>
    internal static nint FrontWindow() => GetForegroundWindow();

    /// <summary>The window under the pointer, where a click or a wheel turn of the pointer lands.</summary>
    internal static nint PointerWindow() => CursorNow() is { } cursor ? WindowFromPoint(new Point(cursor.X, cursor.Y)) : 0;

    /// <summary>SEG1: the root window of <paramref name="window"/> (a control's top-level window, GA_ROOT).</summary>
    internal static nint RootOf(nint window) => GetAncestor(window, 2);

    /// <summary>WIN4: the top-level window that owns <paramref name="window"/> (GA_ROOTOWNER): an application's own dialog
    /// (Save as, Find, a message box) and the window it belongs to have the same one.</summary>
    internal static nint RootOwnerOf(nint window) => GetAncestor(window, 3);

    /// <summary>The root window under the pointer as «title (process)», or its process alone (the desktop, the taskbar);
    /// null when none can be read.</summary>
    internal static string? UnderPointer()
    {
        nint at = PointerWindow();
        nint root = at == 0 ? 0 : GetAncestor(at, 2);
        if (root == 0)
            return null;
        string process = ViewProcess(root).ProcessName;
        string title = WindowTitle(root);
        return title.Length > 0 ? $"{title} ({process})" : process.Length > 0 ? process : null;
    }

    /// <summary>The executable is the application: its name, folded, is the name asked («Spotify», «chrome»).</summary>
    internal static bool ProcessIsApplication(string? processName, string? application)
    {
        string process = FoldTitle(processName);
        if (process.EndsWith(".exe", StringComparison.Ordinal))
            process = process[..^4];
        return process.Length > 0 && process == FoldTitle(application);
    }

    /// <summary>
    /// The executable's own description (its FileDescription, «7-Zip File Manager») is the name asked, folded. A
    /// description that only starts with it or shares a word with it never is.
    /// </summary>
    internal static bool DescriptionNamesApplication(string? description, string? application)
    {
        string named = FoldTitle(description);
        return named.Length > 0 && named == FoldTitle(application);
    }

    /// <summary>The FileDescription of a process's executable; empty when it cannot be read (an elevated process).</summary>
    internal static string ProcessDescription(uint processId)
    {
        if (processId == 0)
            return string.Empty;
        nint process = OpenProcess(0x1000, false, processId);
        if (process == 0)
            return string.Empty;
        try
        {
            char[] buffer = new char[1024];
            int length = buffer.Length;
            if (!QueryFullProcessImageNameW(process, 0, buffer, ref length) || length <= 0)
                return string.Empty;
            string path = new(buffer, 0, length);
            return System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() ?? string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return string.Empty;
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(nint process, uint flags, [Out] char[] path, ref int length);

    /// <summary>
    /// The title is the application's name, folded: the whole title («Calculadora») or its last « - » segment, where
    /// windows put their own name («Nube77 - Discord», «Nueva pestaña - Google Chrome»). «<App>LocalAdapter.cs - BAXY -
    /// Visual Studio Code» names Visual Studio Code, never «<App>».
    /// </summary>
    internal static bool TitleNamesApplication(string? title, string? application)
    {
        string wanted = FoldTitle(application);
        string folded = FoldTitle(title);
        return wanted.Length > 0 && (folded == wanted || TitleSeparator().Split(folded)[^1] == wanted);
    }

    /// <summary>
    /// Uso real 03-11 (G8): a web page open in a browser is named by the person as the page, never as the browser
    /// («en el traductor de Google» for «Traductor de Google - Opera»): the window's title, or its last « - » segment,
    /// names the application (<see cref="TitleNamesApplication"/>); else, only when the window is a browser's
    /// (<paramref name="isBrowser"/>, read only then), the page does: <see cref="PageNamesApplication"/>. A document of any
    /// other program titled like an application («Steam - Bloc de notas») still names only that program.
    /// </summary>
    internal static bool WindowTitleNames(string? title, string? application, Func<bool> isBrowser) =>
        TitleNamesApplication(title, application) || (PageNamesApplication(title, application) && isBrowser());

    /// <summary>
    /// Uso real 03-11 (G8): the page a browser's title shows before its own last segment, where the browser puts its
    /// name («Traductor de Google - Opera», «Pizarra - Perfil 1: Microsoft Edge»): the whole page or one whole « - »
    /// segment of it («Recetas de pan - YouTube» is YouTube's page), folded and compared exactly, as every name is; never
    /// a word of it. False for a title with no segment of the browser's own.
    /// </summary>
    internal static bool PageNamesApplication(string? title, string? application)
    {
        string wanted = FoldTitle(application);
        string folded = FoldTitle(title);
        System.Text.RegularExpressions.MatchCollection separators = TitleSeparator().Matches(folded);
        if (wanted.Length == 0 || separators.Count == 0)
            return false;
        string page = folded[..separators[^1].Index];
        return page == wanted || TitleSeparator().Split(page).Contains(wanted, StringComparer.Ordinal);
    }

    /// <summary>
    /// Encargo 94: a document open in any program named by its whole name, only for a name no installed application bears
    /// (PasteDestinations): the part before the program's own, after the last \u00ab - \u00bb or \u00ab: \u00bb (Windows 11's Notepad titles
    /// \u00abnota.txt: Bloc de notas\u00bb), or one whole \u00ab - \u00bb segment of it; with or without its file's extension and a \u00ab*\u00bb of
    /// unsaved. Folded and compared exactly, as every name is; never a word of it.
    /// </summary>
    internal static bool TitleNamesDocument(string? title, string? name)
    {
        string wanted = FoldTitle(name);
        string folded = FoldTitle(title);
        if (wanted.Length == 0)
            return false;
        System.Text.RegularExpressions.MatchCollection separators = DocumentSeparator().Matches(folded);
        if (separators.Count == 0)
            return false;
        string document = folded[..separators[^1].Index].TrimStart('*');
        return TitleSeparator().Split(document).Prepend(document)
            .Any(part => part == wanted || FileExtension().Replace(part, string.Empty) == wanted);
    }

    /// <summary>
    /// WIN2 (P4, VIVO25 H-078/H-082): a name said without its file's extension («vivo25-chat») is the window titled
    /// «vivo25-chat.txt». The whole title, or the part before the program's own after its last separator
    /// (<see cref="TitleNamesDocument"/> reads the same part), folded, without the «*» of unsaved, equals the name, with or
    /// without the extension. Compared exactly as every name is: never a word of the title, never a segment of it.
    /// </summary>
    internal static bool TitleNamesWholeDocument(string? title, string? name)
    {
        string wanted = FoldTitle(name);
        if (wanted.Length == 0)
            return false;
        string folded = FoldTitle(title).TrimStart('*');
        System.Text.RegularExpressions.MatchCollection separators = DocumentSeparator().Matches(folded);
        string[] wholes = separators.Count == 0 ? [folded] : [folded, folded[..separators[^1].Index].TrimStart('*')];
        return wholes.Any(whole => whole == wanted || FileExtension().Replace(whole, string.Empty) == wanted);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+[-\u2013\u2014|]\s+|:\s+", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex DocumentSeparator();

    [System.Text.RegularExpressions.GeneratedRegex(@"\.[\p{L}\p{N}]{1,5}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex FileExtension();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+[-\u2013\u2014|]\s+", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex TitleSeparator();

    internal static string FoldTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        string decomposed = value.Normalize(System.Text.NormalizationForm.FormD);
        var builder = new System.Text.StringBuilder(decomposed.Length);
        bool pendingSpace = false;
        foreach (char character in decomposed)
        {
            // A format character (Edge writes «Microsoft\u200b Edge» in its titles) is no letter of the name.
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character)
                is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.Format)
            {
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Encargo 83: whether a window is a surface of Windows' own settings, by the identity of the process a view names as
    /// its window's: its image under the Windows folder, which holds the Settings and the classic panels and not the
    /// installed applications. The Explorer is one only in its dialogs (properties, options), not in its file windows or
    /// its taskbar. The worker reads the control's own process the same way (Test-SystemSurface).
    /// </summary>
    internal static bool IsSystemSurface(nint window)
    {
        if (window == 0)
            return false;
        (int processId, string name) = ViewProcess(window);
        if (processId <= 0)
            return false;
        nint process = OpenProcess(0x1000, false, (uint)processId);
        if (process == 0)
            return false;
        try
        {
            char[] buffer = new char[1024];
            int length = buffer.Length;
            if (!QueryFullProcessImageNameW(process, 0, buffer, ref length) || length <= 0)
                return false;
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
            return new string(buffer, 0, length).StartsWith(windows, StringComparison.OrdinalIgnoreCase)
                && (!string.Equals(name, "explorer", StringComparison.OrdinalIgnoreCase) || ClassName(window) == "#32770");
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }

    /// <summary>
    /// The process a visible ApplicationFrameHost frame hosts; 0 when the window is no such frame or hosts nothing.
    /// Review 2026-10-07: the frame's own process is one ApplicationFrameHost shared by every packaged app on screen
    /// (Settings, the Store, the Calculator); a look bound to it could take another app's frame the next time.
    /// </summary>
    internal static uint HostedProcess(nint frame)
    {
        if (!IsVisibleFrame(frame))
            return 0;
        uint found = 0;
        _ = FrameHosts(frame, owner =>
        {
            found = owner;
            return true;
        });
        return found;
    }

    /// <summary>
    /// The process a view names as its window's: the hosted app's for an ApplicationFrameHost frame (the shared host
    /// is never the process a look names), else the window's own.
    /// </summary>
    internal static (int ProcessId, string ProcessName) ViewProcess(nint hwnd)
    {
        uint hosted = HostedProcess(hwnd);
        return hosted == 0 ? WindowProcess(hwnd) : ProcessIdentity(hosted);
    }

    /// <summary>
    /// The processes that draw a window: its own and those of its child windows (a frame's hosted app, an embedded web
    /// view), at most eight. A pop-up such as a tooltip belongs to the process that drew the part under the cursor.
    /// </summary>
    internal static IReadOnlyList<int> DrawingProcesses(nint window)
    {
        var owners = new List<int>();
        if (window == 0)
            return owners;
        _ = GetWindowThreadProcessId(window, out uint own);
        if (own != 0)
            owners.Add((int)own);
        EnumWindowsProc children = (child, unused) =>
        {
            GetWindowThreadProcessId(child, out uint owner);
            if (owner != 0 && !owners.Contains((int)owner))
                owners.Add((int)owner);
            return owners.Count < 8;
        };
        _ = EnumChildWindows(window, children, nint.Zero);
        return owners;
    }

    /// <summary>Every visible frame by the process it hosts, read in one pass over the desktop.</summary>
    internal static Dictionary<uint, nint> HostedFrames()
    {
        var frames = new Dictionary<uint, nint>();
        EnumWindowsProc callback = (window, outerParameter) =>
        {
            if (!IsVisibleFrame(window))
                return true;
            _ = FrameHosts(window, owner =>
            {
                frames.TryAdd(owner, window);
                return false;
            });
            return true;
        };
        _ = EnumWindows(callback, nint.Zero);
        return frames;
    }

    private static bool IsVisibleFrame(nint window) =>
        IsWindowVisible(window) && ClassName(window) == "ApplicationFrameWindow"
        && !(DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0);

    private static bool FrameHosts(nint frame, Func<uint, bool> hosted)
    {
        _ = GetWindowThreadProcessId(frame, out uint host);
        bool hosts = false;
        EnumWindowsProc children = (child, innerParameter) =>
        {
            GetWindowThreadProcessId(child, out uint owner);
            if (owner != host && hosted(owner))
            {
                hosts = true;
                return false;
            }

            return true;
        };
        _ = EnumChildWindows(frame, children, nint.Zero);
        return hosts;
    }

    internal static bool IsShellSurface(nint window)
    {
        string className = ClassName(window);
        return className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    /// <summary>
    /// Uso real 2026-10-21 (artifacts/renew/uso/PLAN_GENERAL.md, outside the repository, A1): the toolkit a window is
    /// built with, read from its
    /// own class and its child windows' classes as each toolkit names them, which says what its accessibility can give.
    /// «chromium» (Chromium, Electron, WebView2: a tree built on demand), «cef» (Chromium embedded in another program,
    /// whose tree that program decides: Steam's three nodes), «unreal» (Slate, with any web view painted onto a texture:
    /// no tree at all, Epic's 0 names), «qt», «flutter» (providers built on demand), «java» (Java Access Bridge, not UIA);
    /// empty for a native window or one not told apart. Measured on the development PC: Epic UnrealWindow with no children, Steam
    /// SDL_app with CefBrowserWindow, Spotify, Opera, Discord and VS Code Chrome_WidgetWin_1.
    /// </summary>
    internal static string Toolkit(nint window)
    {
        var children = new HashSet<string>(StringComparer.Ordinal);
        EnumWindowsProc collect = (child, unused) =>
        {
            children.Add(ClassName(child));
            return children.Count < 64;
        };
        _ = EnumChildWindows(window, collect, nint.Zero);
        return Toolkit(ClassName(window), children);
    }

    internal static string Toolkit(string own, IReadOnlyCollection<string> children) =>
        children.Contains("CefBrowserWindow") ? "cef"
        : own.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal) || children.Contains("Chrome_RenderWidgetHostHWND")
            ? "chromium"
        : own == "UnrealWindow" ? "unreal"
        : own.StartsWith("Qt", StringComparison.Ordinal) && own.Contains("QWindow", StringComparison.Ordinal) ? "qt"
        : own == "FLUTTER_RUNNER_WIN32_WINDOW" ? "flutter"
        : own is "SunAwtFrame" or "SunAwtDialog" ? "java"
        : string.Empty;

    internal static string ClassName(nint window)
    {
        var buffer = new char[128];
        int copied = GetClassNameW(window, buffer, buffer.Length);
        return copied <= 0 ? string.Empty : new string(buffer, 0, copied);
    }

    /// <summary>
    /// Brings a window to the front the way the messaging adapter does: attached
    /// to the input of the thread that owns the foreground, so Windows accepts
    /// the request from this background process (a plain SetForegroundWindow is
    /// refused and the typed keys would go elsewhere).
    /// </summary>
    internal static bool BringToFront(nint window)
    {
        // The front is taken on purpose: a guard handing back a front an opened application took stops here.
        Applications.ForegroundHandBack.NoteFrontTaken();
        nint foreground = GetForegroundWindow();
        uint foregroundThread = GetWindowThreadProcessId(foreground, out _);
        uint currentThread = GetCurrentThreadId();
        bool attached = foregroundThread != 0
            && currentThread != foregroundThread
            && AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            // uso-108 A9 (measured): BringWindowToTop (a SetWindowPos) blocked past 40 s on a window that stopped pumping
            // right after the check before it, holding the lease's FrontGate; a cancellation cannot reach inside the call.
            // The async forms post the request to the window's thread (MS docs, SWP_ASYNCWINDOWPOS, ShowWindowAsync;
            // agent-desktop window_activate.rs:68,81-98): SetForegroundWindow returned in 0 ms on that window, and the front
            // is what is read back below.
            if (IsIconic(window))
                ShowAndSettle(window, 9);
            _ = SetWindowPos(window, 0, 0, 0, 0, 0, NoSizeNoMove | AsyncWindowPos);
            _ = SetForegroundWindow(window);
            if (GetForegroundWindow() == window)
                return true;
        }
        finally
        {
            if (attached)
                _ = AttachThreadInput(currentThread, foregroundThread, false);
        }

        // e2e 2026-10-19: refused with an invisible window of a service in front (GameInputSvc's), so the typed text
        // never reached the window asked for (input_window_not_in_front); the front is then won as a hand-back is.
        return ForegroundRight.Give(window).Held && GetForegroundWindow() == window;
    }

    private static readonly AsyncLocal<nint> RequiredWindow = new();

    // Binds the reads and presses of the calls made inside the scope to one window: while it is not the one in
    // front, nothing is captured, so nothing is read or pressed elsewhere.
    internal static IDisposable RequireWindow(nint window)
    {
        nint previous = RequiredWindow.Value;
        RequiredWindow.Value = window;
        return new RequiredWindowScope(previous);
    }

    /// <summary>The window the calls of this scope are bound to (<see cref="RequireWindow"/>), or 0.</summary>
    internal static nint BoundWindow => RequiredWindow.Value;

    // The window in front is this one (or a window inside it), or its family peer (v3 point 1: the application's
    // window and the content a process it started draws over it hold the front for each other, never another process).
    internal static bool ForegroundIs(nint window)
    {
        nint foreground = GetForegroundWindow();
        if (foreground == 0 || window == 0)
            return false;
        nint root = GetAncestor(foreground, 2);
        nint front = root == 0 ? foreground : root;
        return front == window || (FamilyPeer(window) is var peer and not 0 && front == peer)
            || HeldByItsOwner(window, front, static hwnd => GetWindow(hwnd, 4), AppWindow, TakesActivation, ProcessOf);
    }

    /// <summary>
    /// The window in front is this one, a window inside it, or a window it owns (its own dialog or pop-up). Another
    /// top-level window of the same process is not: a second folder window, the taskbar of the shell, another
    /// browser window are the person's, and keys or a lease meant for this window never count them as it. Ronda 24
    /// (t-menu-4): a pop-up is part of its owner, so the owner in front holds it too (<see cref="HeldByItsOwner"/>).
    /// </summary>
    internal static bool ForegroundIsOrOwnedBy(nint window) => IsOrOwnedBy(window, GetForegroundWindow());

    // ForegroundIsOrOwnedBy on a front already read (BAXY Renew, notebook: app.open names the very front it judged).
    internal static bool IsOrOwnedBy(nint window, nint foreground)
    {
        if (IsOrOwnedByFamily(window, FamilyPeer(window), foreground,
                static hwnd => GetAncestor(hwnd, 2), static hwnd => GetWindow(hwnd, 4)))
            return true;
        nint root = foreground == 0 ? 0 : GetAncestor(foreground, 2);
        return HeldByItsOwner(
            window, root == 0 ? foreground : root, static hwnd => GetWindow(hwnd, 4), AppWindow, TakesActivation, ProcessOf);
    }

    /// <summary>
    /// Ronda 24 (t-menu-4): whether <paramref name="window"/> is a pop-up of the window in front (<paramref name="front"/>,
    /// a root): owned by it (GW_OWNER), of its very process, no window of its own on the taskbar (no
    /// WS_EX_APPWINDOW), and one that never takes the activation itself (<see cref="TakesActivation(long, long)"/>). A
    /// menu or a list a window shows lives in such a window while its owner keeps the activation, and the keys reach it
    /// through its owner. Review 1 of ronda 24 (finding 1): a modeless dialog with a title bar (a find and replace a
    /// click opened) takes the activation itself, so its owner in front never holds it: the keys meant for it would
    /// land in the person's document. Contracases: such a dialog, a window of another process, a window with a taskbar
    /// button of its own (a second main window the first owns), and an owner that is not the one in front are never held.
    /// </summary>
    internal static bool HeldByItsOwner(
        nint window,
        nint front,
        Func<nint, nint> owner,
        Func<nint, bool> appWindow,
        Func<nint, bool> takesActivation,
        Func<nint, uint> process)
    {
        if (window == 0 || front == 0 || window == front || owner(window) != front || appWindow(window)
            || takesActivation(window))
            return false;
        uint own = process(window);
        return own != 0 && own == process(front);
    }

    private static bool AppWindow(nint window) => (GetWindowLongPtrW(window, -20).ToInt64() & 0x40000) != 0;

    private static bool TakesActivation(nint window) =>
        TakesActivation(GetWindowLongPtrW(window, -16).ToInt64(), GetWindowLongPtrW(window, -20).ToInt64());

    /// <summary>
    /// Review 1 of ronda 24 (finding 1): whether a top-level window with these styles takes the activation itself.
    /// Never one marked WS_EX_NOACTIVATE, nor a pop-up (WS_POPUP) without a title bar (no full WS_CAPTION): a menu, a
    /// list, a suggestions drop-down. Any other does: a dialog with its title bar, an overlapped window.
    /// </summary>
    internal static bool TakesActivation(long style, long exStyle)
    {
        const long popup = 0x80000000L, caption = 0x00C00000L, noActivate = 0x08000000L;
        if ((exStyle & noActivate) != 0)
            return false;
        return (style & popup) == 0 || (style & caption) == caption;
    }

    /// <summary>
    /// Whether the window Windows shows at a point of the screen (physical pixels; the one a press or the wheel there
    /// reaches) is this window, a window inside it, a window it owns, or its family peer. Safety review r10a: the window
    /// holding the front and the point lying in its rectangle do not say it, since a window of another application kept
    /// always on top (a video or call picture-in-picture, a sticky note) may cover that point.
    /// </summary>
    internal static bool PointShows(nint window, int screenX, int screenY)
    {
        nint shown = InPhysicalPixels(() => WindowFromPoint(new Point(screenX, screenY)));
        return IsOrOwnedByFamily(window, FamilyPeer(window), shown,
            static hwnd => GetAncestor(hwnd, 2), static hwnd => GetWindow(hwnd, 4));
    }

    /// <summary>
    /// As <see cref="PointShows"/>, but true when it cannot be told: no window at the point, or the point could not be
    /// read in physical pixels. For the lease's question whether the person's input may have reached a window (review
    /// r2 of interrupcion-fantasma), where a doubt counts as reached; a click's guard keeps <see cref="PointShows"/>.
    /// </summary>
    internal static bool PointMayShow(nint window, int screenX, int screenY)
    {
        nint previous = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
        nint shown;
        try
        {
            shown = WindowFromPoint(new Point(screenX, screenY));
        }
        finally
        {
            if (previous != 0)
                _ = SetThreadDpiAwarenessContext(previous);
        }

        return MayShow(window, FamilyPeer(window), shown, physical: previous != 0,
            static hwnd => GetAncestor(hwnd, 2), static hwnd => GetWindow(hwnd, 4));
    }

    /// <summary>
    /// The judgement of <see cref="PointMayShow"/>: whether <paramref name="shown"/> (the window at the point, 0 for
    /// none) may be the window or its family peer; true when nothing was found or the point was not physical.
    /// </summary>
    internal static bool MayShow(
        nint window, nint peer, nint shown, bool physical, Func<nint, nint> root, Func<nint, nint> owner) =>
        !physical || shown == 0 || IsOrOwnedByFamily(window, peer, shown, root, owner);

    /// <summary>
    /// <see cref="IsOrOwnedBy"/> for the window or its family peer (v3 point 1, <see cref="FamilyPeer"/>: the
    /// application's window and the content a process it started draws over it); 0 for no peer.
    /// </summary>
    internal static bool IsOrOwnedByFamily(
        nint window, nint peer, nint foreground, Func<nint, nint> root, Func<nint, nint> owner) =>
        IsOrOwnedBy(window, foreground, root, owner) || (peer != 0 && IsOrOwnedBy(peer, foreground, root, owner));

    /// <summary>
    /// Whether <paramref name="foreground"/> is <paramref name="window"/>, inside it (same root) or owned by it,
    /// following the owner chain of the foreground's root a few steps.
    /// </summary>
    internal static bool IsOrOwnedBy(nint window, nint foreground, Func<nint, nint> root, Func<nint, nint> owner)
    {
        if (window == 0 || foreground == 0)
            return false;
        nint current = root(foreground);
        if (current == 0)
            current = foreground;
        for (int step = 0; step < 8 && current != 0; step++)
        {
            if (current == window)
                return true;
            current = owner(current);
        }

        return false;
    }

    private sealed class RequiredWindowScope(nint previous) : IDisposable
    {
        public void Dispose() => RequiredWindow.Value = previous;
    }

    // The window as drawn now, held in memory: what the view, a click and a scroll compare and read is never written.
    // A window nothing covers is copied from the screen (the fast way); one behind another window draws itself
    // (WindowsScreenshotProvider.CaptureCoveredWindowImage), so a look behind the person's window reads that window,
    // never what covers it (v3 point 0). The caller says when it already knows a cover is there (one always on top,
    // which the Z-order walk leaves out).
    // An image compared with an earlier one is taken the same way (selfDrawn: the earlier one's SelfDrawn): the
    // screen copy and the window's own drawing of an unchanged window differ (the caption, what covers it), and a
    // click or a scroll that did nothing would read as a changed surface.
    internal static ValueTask<CapturedWindow?> CaptureAsync(
        nint hwnd,
        CancellationToken cancellationToken,
        bool covered = false,
        bool? selfDrawn = null,
        bool justShown = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (hwnd == 0)
            return ValueTask.FromResult<CapturedWindow?>(null);
        bool shown = ShowBehind(hwnd) || justShown;
        if (!TryBounds(hwnd, out int left, out int top, out _, out _))
            return ValueTask.FromResult<CapturedWindow?>(null);
        // F46 (uso real 05-11: the look at a minimized client gave BAXY's own panel as the client's text): a window just shown
        // has not been drawn or put under the person's yet, and the product's own window on top shows on a copy of the screen.
        bool drawsItself = selfDrawn ?? (covered || shown || CoveredFromAbove(hwnd, ProductProcesses()));
        WindowImage image = !drawsItself
            ? WindowsScreenshotProvider.CaptureWindowImage(hwnd)
            : shown
                ? SettledDrawing(() => WindowsScreenshotProvider.CaptureCoveredWindowImage(hwnd), Thread.Sleep, () => Environment.TickCount64)
                : WindowsScreenshotProvider.CaptureCoveredWindowImage(hwnd);
        return ValueTask.FromResult<CapturedWindow?>(
            new CapturedWindow(hwnd, image.Bmp, left, top, image.Width, image.Height, image.Sha256)
            {
                SelfDrawn = drawsItself,
            });
    }

    // F46: a window just shown hands over its drawing a moment later. Measured on a real Chromium window, a first copy at 30-50 ms
    // read no text in 10 looks of 12 and the frame was final by 94 ms: the same drawing twice, 100 ms apart, within a bound. A
    // window that keeps changing (a video) is taken as it is at the bound; one that gives no frame fails as it did.
    internal static WindowImage SettledDrawing(Func<WindowImage> draw, Action<int> sleep, Func<long> nowMs)
    {
        const int FirstFrameMs = 150, NextFrameMs = 100, BoundMs = 600;
        long began = nowMs();
        WindowImage? image = null;
        sleep(FirstFrameMs);
        while (true)
        {
            WindowImage? next = null;
            bool last = nowMs() - began >= BoundMs;
            try
            {
                next = draw();
            }
            catch (IOException) when (!last || image is not null)
            {
            }

            if (next is not null && (last || next.Sha256 == image?.Sha256))
                return next;
            if (last && image is not null)
                return image;
            image = next ?? image;
            sleep(NextFrameMs);
        }
    }

    /// <summary>
    /// A minimized window draws nothing (no capture gets it) and its accessible tree shrinks: it is shown at its
    /// place without being activated, right behind the window the person has in front, which keeps the front and
    /// the keyboard (v3 point 0). Nothing happens to a window that is not minimized. Ronda final 22 (regla 3): true when
    /// it was minimized and is shown now, so the look says it (it stays shown).
    /// </summary>
    internal static bool ShowBehind(nint hwnd)
    {
        if (hwnd == 0 || !IsIconic(hwnd))
            return false;
        nint foreground = GetForegroundWindow();
        nint root = foreground == 0 ? 0 : GetAncestor(foreground, 2);
        // SW_SHOWNOACTIVATE (4); then below the person's window: SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE. uso-108 A9: the
        // async forms (BringToFront), for a look at a minimized window that does not respond.
        ShowAndSettle(hwnd, 4);
        if (root != 0 && root != hwnd)
            _ = SetWindowPos(hwnd, root, 0, 0, 0, 0, NoSizeNoMove | 0x0010 | AsyncWindowPos);
        return !IsIconic(hwnd);
    }

    private const uint NoSizeNoMove = 0x0001 | 0x0002;
    private const uint AsyncWindowPos = 0x4000;
    private const int IconicSettleMs = 300;

    // ShowWindowAsync returns before the window is shown; what follows it (the front, its tree) expects it shown, as
    // ShowWindow left it: a window that pumps takes it within a few ms; one that does not is left at the bound.
    private static void ShowAndSettle(nint window, int command)
    {
        _ = ShowWindowAsync(window, command);
        long began = Environment.TickCount64;
        while (IsIconic(window) && Environment.TickCount64 - began < IconicSettleMs)
            Thread.Sleep(5);
    }

    /// <summary>The refusal of a point located on a surface that changed while the person's pause was waited for.</summary>
    internal const string SurfaceChangedWhileWaiting = "visible_surface_changed_while_waiting";
    // Ronda final 18: the window could not be read again before the press (a black copy, a window gone).
    internal const string SurfaceUnread = "visible_surface_unread";

    /// <summary>
    /// The same window, at the same place and size, drawn the same: a point located on one capture still means the
    /// same thing on the other.
    /// </summary>
    internal static bool SameSurface(CapturedWindow located, CapturedWindow again) =>
        located.Hwnd == again.Hwnd
        && located.Left == again.Left
        && located.Top == again.Top
        && located.Width == again.Width
        && located.Height == again.Height
        && string.Equals(located.Sha256, again.Sha256, StringComparison.Ordinal);

    /// <summary>
    /// Review of fable/cu-v3-pausa: a point is located on a capture taken before the wait for the person's pause, and
    /// that wait (up to the lease's ceiling) happens exactly while the person is active. Once the burst is granted the
    /// window is captured again: the new capture is the baseline of the post-read, and <see cref="Moved"/> says that
    /// the window moved or was resized (no located point holds then), while <see cref="Redrawn"/> says only its
    /// drawing changed (a caller that can locate again does so on the new capture; one that cannot refuses).
    /// </summary>
    internal readonly record struct SurfaceAfterWait(CapturedWindow? Again, bool Moved, bool Redrawn)
    {
        internal bool Same => Again is not null && !Moved && !Redrawn;
    }

    internal static async ValueTask<SurfaceAfterWait> SurfaceAfterWaitAsync(
        CapturedWindow located,
        Func<nint, CancellationToken, ValueTask<CapturedWindow?>> capture,
        CancellationToken cancellationToken)
    {
        CapturedWindow? again = await capture(located.Hwnd, cancellationToken).ConfigureAwait(false);
        if (again is not { } seen)
            return new SurfaceAfterWait(null, true, false);
        bool moved = seen.Hwnd != located.Hwnd
            || seen.Left != located.Left
            || seen.Top != located.Top
            || seen.Width != located.Width
            || seen.Height != located.Height;
        return new SurfaceAfterWait(seen, moved, !moved && !SameSurface(located, seen));
    }

    internal const int StableSurfacePauseMs = 150;
    internal const int StableSurfaceReads = 10;

    /// <summary>
    /// PLAN_GENERAL A3 (uso real 2026-10-20: Steam's store refused four clicks, «visible_surface_changed_while_waiting»,
    /// its page still animating): a surface that changed is captured again after short pauses until two captures in a
    /// row are the same surface (Playwright's «stable»: the same box on two frames), within a bound; that still capture,
    /// or null when it never settled or could not be read.
    /// </summary>
    internal static async ValueTask<CapturedWindow?> StableSurfaceAsync(
        CapturedWindow latest,
        Func<nint, CancellationToken, ValueTask<CapturedWindow?>> capture,
        Func<int, CancellationToken, Task> delay,
        CancellationToken cancellationToken)
    {
        CapturedWindow previous = latest;
        for (int read = 0; read < StableSurfaceReads; read++)
        {
            await delay(StableSurfacePauseMs, cancellationToken).ConfigureAwait(false);
            CapturedWindow? next = await capture(previous.Hwnd, cancellationToken).ConfigureAwait(false);
            if (next is not { } seen)
                return null;
            if (SameSurface(previous, seen))
                return seen;
            previous = seen;
        }

        return null;
    }

    // M132 (owner script t36 «abre … y ve a la biblioteca», launched cold): the opening was verified on the
    // client's updater window (400×129, its own process) and the click looked at the front window for its whole
    // budget, but the main window came seconds later from a helper process the client started, and the front had
    // gone back to whatever was there before. What a click right after an opening acts on is the application that
    // was opened: its process or one it started, the largest usable window of them, brought to the front.
    private static readonly object OpenedGate = new();
    private static OpenedApplication? _opened;
    private static DateTime? _lastOpenedUtc;

    // PLAN_GENERAL B1: the executables verified openings found, by the folded name the application was asked by.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> LearnedExecutables =
        new(StringComparer.Ordinal);

    /// <summary>
    /// PLAN_GENERAL B1 (uso real 2026-10-21: «Epic Games Launcher» opened and verified, then its look found no window:
    /// titled «Iniciador de Epic Games», run by EpicGamesLauncher.exe described «EpicGamesLauncher»): what a verified
    /// opening of <paramref name="application"/> found running it is the identity a look by that name keeps, for the
    /// life of this process. Only BAXY's own verified record, never a word of the name.
    /// </summary>
    internal static void NoteApplicationExecutable(string? application, string? executablePath)
    {
        string name = FoldTitle(application);
        if (name.Length == 0 || string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath))
            return;
        LearnedExecutables[name] = Path.GetFullPath(executablePath);
    }

    /// <summary>Whether <paramref name="executablePath"/> is the executable a verified opening of
    /// <paramref name="application"/> found (<see cref="NoteApplicationExecutable"/>).</summary>
    internal static bool LearnedExecutableOf(string? application, string? executablePath) =>
        !string.IsNullOrWhiteSpace(executablePath)
        && LearnedExecutables.TryGetValue(FoldTitle(application), out string? learned)
        && string.Equals(learned, executablePath, StringComparison.OrdinalIgnoreCase);

    // C2040: the verified openings by name, with their executable and when, for a look that finds no window a moment after.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Executable, DateTime NotedUtc)>
        VerifiedOpenings = new(StringComparer.Ordinal);

    private static readonly TimeSpan OpeningFreshness = TimeSpan.FromMinutes(2);

    /// <summary>A verified opening of <paramref name="application"/> just found <paramref name="executablePath"/> running it.</summary>
    internal static void NoteVerifiedOpening(string? application, string? executablePath)
    {
        string name = FoldTitle(application);
        if (name.Length > 0 && !string.IsNullOrWhiteSpace(executablePath) && Path.IsPathFullyQualified(executablePath))
            VerifiedOpenings[name] = (Path.GetFullPath(executablePath), DateTime.UtcNow);
    }

    /// <summary>Whether the program of <paramref name="application"/>, opened by that name a moment ago, runs; null when no
    /// verified opening by that name is that recent.</summary>
    internal static bool? OpeningRuns(string application)
    {
        if (!VerifiedOpenings.TryGetValue(FoldTitle(application), out (string Executable, DateTime NotedUtc) opening)
            || DateTime.UtcNow - opening.NotedUtc > OpeningFreshness)
        {
            return null;
        }

        System.Diagnostics.Process[] running = System.Diagnostics.Process.GetProcessesByName(
            Path.GetFileNameWithoutExtension(opening.Executable));
        try
        {
            return running.Any(process => string.Equals(
                Applications.WindowsInstalledApplicationPlatform.ExecutableImagePath(process.Id),
                opening.Executable, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            foreach (System.Diagnostics.Process process in running)
                process.Dispose();
        }
    }

    internal static bool HasLearnedExecutable(string? application) =>
        LearnedExecutables.ContainsKey(FoldTitle(application));

    internal static void NoteOpened(int processId, bool launched, long window = 0, params string?[] names)
    {
        if (processId <= 0)
            return;
        DateTime started;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            started = process.StartTime.ToUniversalTime();
        }
        catch (Exception exception) when (exception is ArgumentException
            or InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            return;
        }

        DateTime noted = DateTime.UtcNow;
        lock (OpenedGate)
        {
            _opened = new OpenedApplication(processId, started, noted, LaunchedNow(started, noted, launched), (nint)window)
            {
                Names = [.. names.Select(FoldTitle).Where(static name => name.Length > 0).Distinct(StringComparer.Ordinal)],
            };
            _lastOpenedUtc = noted;
        }
    }

    // A process this opening started, against a new window of one already running: File Explorer opens its folder
    // window inside the shell's explorer.exe (v2-s04, measured: the click then took the largest window of every
    // program the shell ever started, the desktop among them, waited 41 s for its label and covered the folder
    // window with the person's editor). A window of a running process is drawn as it shows.
    private static readonly TimeSpan LaunchWindow = TimeSpan.FromMinutes(1);

    internal static bool LaunchedNow(DateTime processStartedUtc, DateTime notedUtc, bool launched) =>
        launched && notedUtc - processStartedUtc < LaunchWindow;

    internal static OpenedApplication? TakeOpened(TimeSpan freshness)
    {
        lock (OpenedGate)
        {
            OpenedApplication? opened = _opened;
            _opened = null;
            return opened is { } value && DateTime.UtcNow - value.NotedUtc <= freshness ? value : null;
        }
    }

    internal static OpenedApplication? PeekOpened(TimeSpan freshness)
    {
        lock (OpenedGate)
        {
            return _opened is { } value && DateTime.UtcNow - value.NotedUtc <= freshness ? value : null;
        }
    }

    // Revisión R2 (H1): when the last opening was noted, though it was taken or went stale since.
    internal static DateTime? LastOpenedUtc()
    {
        lock (OpenedGate)
        {
            return _lastOpenedUtc;
        }
    }

    // The opened application's largest usable window, and whether it looks drawn; no window while it has none yet
    // (an updater or splash only, or nothing). Measured on a cold client launch: its main window came up with the
    // navigation bar over a black page (one colour on 76–96 % of the window) for about three seconds, and a click on
    // the bar then was undone when the client loaded its start page; once the page is drawn, one colour covers about
    // a third. A pop-up of the same application over the main window (a chat) is not what a person opening the
    // application acts on: with bringToFront the main window is brought back in front. Neither a look nor a click
    // asks for it any more (v3 point 0, fix 1): both reach the window where it is, behind the person's own, and only
    // the pointer, last, takes the front inside a burst of the foreground lease.
    internal static async ValueTask<OpenedSurface> FrontOpenedAsync(
        OpenedApplication opened,
        bool judgeDrawn,
        CancellationToken cancellationToken,
        bool bringToFront = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // An application that was running already is the window the opening verified while it is still on screen;
        // only one launched now is followed through the processes it starts (its main window replaces a splash).
        nint target;
        if (!opened.Launched && opened.Window != 0 && IsAlive(opened.Window)
            && HasUsableSurface(opened.Window) && !IsShellSurface(opened.Window))
        {
            target = opened.Window;
        }
        else
        {
            // Ronda final 25: an application that was running already is followed only through its own process (the
            // Explorer or Steam reused are the parents of much the person started: a closed or minimized Explorer
            // window must not hand the click to their Chrome); the family counts only for one launched now.
            HashSet<uint> family = opened.Launched ? ProcessFamily(opened) : [unchecked((uint)opened.ProcessId)];
            if (family.Count == 0)
                return default;
            target = LargestUsableWindow(family);
        }

        if (target == 0)
            return default;
        nint foreground = GetForegroundWindow();
        nint root = foreground == 0 ? 0 : GetAncestor(foreground, 2);
        // Measured: the chat pop-up came up over the main window without taking the focus, so the main window was
        // the foreground and still covered where its navigation is.
        if (bringToFront && ((root == 0 ? foreground : root) != target || CoveredFromAbove(target)))
        {
            BringToFront(target);
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        if (!judgeDrawn)
            return new OpenedSurface(target, Drawn: true);
        double? share = await DominantColourShareAsync(target, cancellationToken).ConfigureAwait(false);
        return new OpenedSurface(target, Drawn: share is not { } measured || measured < BlankShare);
    }

    // One colour over this share of a window is a page still to be drawn (black, white or a spinner on a plain
    // background); a drawn page measured about a third.
    private const double BlankShare = 0.7;

    private static async ValueTask<double?> DominantColourShareAsync(
        nint window,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CaptureAsync(window, cancellationToken).ConfigureAwait(false) is { } capture
                ? DominantColourShare(capture.Bmp)
                : null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // 32-bit BGRA bitmap (the capture's own encoding): the share of sampled pixels in the commonest colour, each
    // channel quantised to sixteen levels.
    internal static double? DominantColourShare(byte[] bmp)
    {
        const int header = 54;
        if (bmp.Length <= header || bmp[0] != (byte)'B' || bmp[1] != (byte)'M'
            || BitConverter.ToInt16(bmp, 28) != 32)
        {
            return null;
        }
        int pixels = (bmp.Length - header) / 4;
        if (pixels == 0)
            return null;
        int step = Math.Max(1, pixels / 40_000);
        var counts = new int[4096];
        int sampled = 0;
        int best = 0;
        for (int index = 0; index < pixels; index += step)
        {
            int offset = header + index * 4;
            int bin = ((bmp[offset + 2] >> 4) << 8) | ((bmp[offset + 1] >> 4) << 4) | (bmp[offset] >> 4);
            best = Math.Max(best, ++counts[bin]);
            sampled++;
        }
        return (double)best / sampled;
    }

    internal static HashSet<uint> ProcessFamily(OpenedApplication opened)
    {
        var family = new HashSet<uint>();
        Dictionary<uint, List<uint>> children = ChildrenByParent();
        var pending = new Queue<uint>();
        pending.Enqueue(unchecked((uint)opened.ProcessId));
        while (pending.Count > 0)
        {
            uint current = pending.Dequeue();
            if (!family.Add(current) || !children.TryGetValue(current, out List<uint>? started))
                continue;
            foreach (uint child in started)
            {
                // A parent id can outlive its process and be handed to another one; a child that is older than
                // the opened process was not started by it.
                if (StartedAfter(child, opened.StartedUtc))
                    pending.Enqueue(child);
            }
        }

        if (!ProcessAlive(opened))
            family.Remove(unchecked((uint)opened.ProcessId));
        return family;
    }

    private static bool StartedAfter(uint processId, DateTime startedUtc)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(unchecked((int)processId));
            return process.StartTime.ToUniversalTime() >= startedUtc.AddSeconds(-1);
        }
        catch (Exception exception) when (exception is ArgumentException
            or InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Holdout v5 V5E021: whether the opened application still runs: its process, or for one launched now any
    /// process its launch started (<see cref="ProcessFamily"/>, as <see cref="FrontOpenedAsync"/> follows it).</summary>
    internal static bool OpenedAlive(OpenedApplication opened) =>
        opened.Launched ? ProcessFamily(opened).Count > 0 : ProcessAlive(opened);

    private static bool ProcessAlive(OpenedApplication opened)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(opened.ProcessId);
            return !process.HasExited
                && Math.Abs((process.StartTime.ToUniversalTime() - opened.StartedUtc).TotalSeconds) < 1;
        }
        catch (Exception exception) when (exception is ArgumentException
            or InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            return false;
        }
    }

    private static Dictionary<uint, List<uint>> ChildrenByParent()
    {
        var children = new Dictionary<uint, List<uint>>();
        foreach ((uint process, uint parent) in ParentByProcess())
        {
            if (!children.TryGetValue(parent, out List<uint>? list))
                children[parent] = list = [];
            list.Add(process);
        }

        return children;
    }

    /// <summary>Each running process with the process that started it (one Toolhelp snapshot).</summary>
    internal static unsafe Dictionary<uint, uint> ParentByProcess()
    {
        var parents = new Dictionary<uint, uint>();
        nint snapshot = CreateToolhelp32Snapshot(0x00000002, 0);
        if (snapshot == -1 || snapshot == 0)
            return parents;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)sizeof(ProcessEntry32) };
            if (!Process32FirstW(snapshot, ref entry))
                return parents;
            do
            {
                if (entry.ProcessId != 0 && entry.ParentProcessId != entry.ProcessId)
                    parents[entry.ProcessId] = entry.ParentProcessId;
                entry.Size = (uint)sizeof(ProcessEntry32);
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            _ = CloseHandle(snapshot);
        }

        return parents;
    }

    private static nint LargestUsableWindow(HashSet<uint> family)
    {
        nint best = 0;
        long bestArea = 0;
        EnumWindowsProc callback = (window, unused) =>
        {
            if (GetAncestor(window, 3) != window || (GetWindowLongPtrW(window, -20).ToInt64() & 0x80) != 0)
                return true;
            _ = GetWindowThreadProcessId(window, out uint owner);
            // A packaged app opened is drawn inside the frame that hosts it (its own process has no top-level window).
            bool owned = family.Contains(owner) || (IsVisibleFrame(window) && FrameHosts(window, family.Contains));
            if (!owned || !HasUsableSurface(window) || IsShellSurface(window))
                return true;
            if (!TryBounds(window, out int left, out int top, out int right, out int bottom))
                return true;
            // An updater or splash (measured 500×161) is not the application's surface yet.
            if (right - left < 300 || bottom - top < 200)
                return true;
            long area = (long)(right - left) * (bottom - top);
            if (area > bestArea)
            {
                bestArea = area;
                best = window;
            }
            return true;
        };
        _ = EnumWindows(callback, nint.Zero);
        return best;
    }

    // A visible, uncloaked window that is not always-on-top and sits above the target in the Z order over part
    // of it (always-on-top windows stay above whatever is brought forward, so they are not counted), and that is not a
    // pop-up the target shows (CoversItsCapture). An always-on-top window countedOnTop names is counted all the same.
    private static bool CoveredFromAbove(nint target, Func<uint, bool>? countedOnTop = null)
    {
        if (!TryBounds(target, out int left, out int top, out int right, out int bottom))
            return false;
        bool covered = false;
        EnumWindowsProc callback = (window, unused) =>
        {
            if (window == target)
                return false;
            if (!IsWindowVisible(window)
                || ((GetWindowLongPtrW(window, -20).ToInt64() & 0x8) != 0 && countedOnTop?.Invoke(ProcessOf(window)) != true))
                return true;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            if (!TryBounds(window, out int otherLeft, out int otherTop, out int otherRight, out int otherBottom))
                return true;
            if (CoversItsCapture(window, target,
                    otherLeft < right && otherRight > left && otherTop < bottom && otherBottom > top,
                    static hwnd => GetWindow(hwnd, 4), AppWindow, TakesActivation, ProcessOf))
            {
                covered = true;
                return false;
            }
            return true;
        };
        _ = EnumWindows(callback, nint.Zero);
        return covered;
    }

    /// <summary>
    /// Ajuste c4 (C3-050/051/053/054): whether a window above the target over part of it covers what a copy of the
    /// screen there shows of the target. A menu, a list or a drop-down the target itself shows is part of it, never a
    /// cover: its pop-up, held by the target as <see cref="HeldByItsOwner"/> tells (owned by it, of its very process, no
    /// taskbar button of its own, never taking the activation), or a submenu held so by such a pop-up. Counted as a
    /// cover, Writer's open «Herramientas» sent the capture to the frame's own drawing, which has no menu, so neither the
    /// OCR nor the vision found «Opciones» in it. Any other window covers: another document window of the same process,
    /// a dialog with its title bar, a window of another process.
    /// </summary>
    internal static bool CoversItsCapture(
        nint window,
        nint target,
        bool overlaps,
        Func<nint, nint> owner,
        Func<nint, bool> appWindow,
        Func<nint, bool> takesActivation,
        Func<nint, uint> process)
    {
        if (!overlaps)
            return false;
        nint link = window;
        for (int step = 0; step < 8 && link != 0; step++)
        {
            nint up = owner(link);
            if (!HeldByItsOwner(link, up, owner, appWindow, takesActivation, process))
                return true;
            if (up == target)
                return false;
            link = up;
        }

        return true;
    }

    // A click bound to the opened application lands only while its window is still the one in front.
    internal static bool MayPress() =>
        RequiredWindow.Value == 0 || ForegroundIs(RequiredWindow.Value);

    /// <summary>
    /// A left click on a point of the screen, only inside a burst of the foreground lease that may still act (the
    /// person paused and has not touched anything since); whether it was sent. The caller restores the burst.
    /// </summary>
    internal static bool Click(IInputBurst burst, int screenX, int screenY, nint window = 0)
    {
        if (!PointAt(burst, screenX, screenY))
            return false;
        // Right before the press: the point still shows the window it is meant for (safety review r10a; a window
        // kept always on top may have come over it since the check).
        if (window != 0 && !PointShows(window, screenX, screenY))
            return false;
        (uint down, uint up) = LeftButtonEvents(GetSystemMetrics(SwapButtonMetric) != 0);
        mouse_event(down, 0, 0, 0, BaxyInputMark.Value);
        mouse_event(up, 0, 0, 0, BaxyInputMark.Value);
        return true;
    }

    private const int SwapButtonMetric = 23;

    /// <summary>
    /// The events of a click that an application reads as its left button. Row C3 (FlaUI's Mouse.cs, SwapButtonIfNeeded;
    /// MS docs of mouse_event: "the left and right button events refer to the physical buttons"): with the buttons swapped
    /// in Windows' settings (SM_SWAPBUTTON), MOUSEEVENTF_LEFTDOWN arrives as a right click, and the receipt said delivered
    /// over an open context menu. The right physical button is the left logical one there.
    /// </summary>
    internal static (uint Down, uint Up) LeftButtonEvents(bool swapped) =>
        swapped ? (0x0008u, 0x0010u) : (0x0002u, 0x0004u);

    /// <summary>
    /// The cursor placed on a point of the screen in physical pixels, the unit of every point the views hold (the
    /// capture, the window bounds from the compositor, the accessible tree's rectangles). This process is not DPI
    /// aware: a point set without a per-monitor context is scaled by the monitor's factor (measured 2026-10-07 at
    /// 125 %: a word read at y=440 in a folder window's side list was clicked at y=550, three rows lower, and the
    /// window opened another folder). The cursor moves only inside a burst of the foreground lease that may still act.
    /// </summary>
    internal static bool PointAt(IInputBurst burst, int screenX, int screenY) =>
        burst.MayAct && InPhysicalPixels(() => SetCursorPos(screenX, screenY));

    internal static T InPhysicalPixels<T>(Func<T> act)
    {
        nint previous = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
        try
        {
            return act();
        }
        finally
        {
            if (previous != 0)
                _ = SetThreadDpiAwarenessContext(previous);
        }
    }

    private static readonly nint PerMonitorAwareV2 = -4;

    /// <summary>
    /// Whether a window's process runs with more rights than this one (an elevated app such as Task Manager):
    /// Windows refuses UI Automation patterns and input from a lower process (UIPI), so nothing can be done there.
    /// Measured: Task Manager showed four controls and every click failed.
    /// </summary>
    internal static bool RunsAboveUs(int processId)
    {
        if (processId <= 0 || Elevated(Environment.ProcessId) == true)
            return false;
        return Elevated(processId) != false;
    }

    internal static bool? Elevated(int processId)
    {
        nint process = OpenProcess(0x1000, false, unchecked((uint)processId));
        if (process == 0)
            return null;
        try
        {
            if (!OpenProcessToken(process, 0x0008, out nint token))
                return null;
            try
            {
                return GetTokenInformation(token, 20, out int elevation, sizeof(int), out _) ? elevation != 0 : null;
            }
            finally
            {
                _ = CloseHandle(token);
            }
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint token, int informationClass, out int information, int length, out int returned);

    internal static bool IsAlive(nint hwnd) => hwnd != 0 && IsWindow(hwnd) && IsWindowVisible(hwnd);

    /// <summary>
    /// Goal v3 point 2 (modal surface): a window that a modal dialog of its own disabled («Guardar como», «Cambiar
    /// tamaño», «Fuente») is acted on through that dialog, as a person does: the enabled pop-up Windows names for it
    /// (GW_ENABLEDPOPUP), of the same process and visible, followed while that one is disabled by another. An enabled
    /// window, or one without such a pop-up, is itself. Ajuste c3 (live on the notebook, 31-10: Paint's «Guardar como»):
    /// the pop-up Windows names may be a tooltip the dialog owns, which takes no input (<see cref="TakesInput"/>); the
    /// window that owns it is the surface then.
    /// </summary>
    internal static nint ModalSurface(nint window) => ModalSurface(
        window,
        IsWindowEnabled,
        hwnd => GetWindow(hwnd, 6),
        IsAlive,
        hwnd => GetWindowThreadProcessId(hwnd, out uint process) == 0 ? 0 : process,
        TakesInput,
        hwnd => GetWindow(hwnd, 4));

    /// <summary>Whether a window takes a person's input: one transparent to the mouse (WS_EX_TRANSPARENT) or never
    /// activated (WS_EX_NOACTIVATE), as a tooltip, does not.</summary>
    internal static bool TakesInput(nint hwnd) => (GetWindowLongPtrW(hwnd, -20).ToInt64() & (0x20 | 0x08000000)) == 0;

    internal static nint ModalSurface(
        nint window, Func<nint, bool> enabled, Func<nint, nint> enabledPopup, Func<nint, bool> alive, Func<nint, uint> process,
        Func<nint, bool>? takesInput = null, Func<nint, nint>? owner = null)
    {
        nint surface = window;
        for (int depth = 0; depth < 4 && surface != 0 && !enabled(surface); depth++)
        {
            nint popup = enabledPopup(surface);
            // A pop-up that takes no input (a tooltip) stands for the window that owns it.
            for (int up = 0; up < 4 && popup != 0 && popup != surface && takesInput is not null && !takesInput(popup); up++)
                popup = owner?.Invoke(popup) ?? 0;
            if (popup == 0 || popup == surface || !alive(popup) || process(popup) != process(window))
                break;
            surface = popup;
        }

        return surface;
    }

    internal static string WindowTitle(nint hwnd)
    {
        int length = GetWindowTextLengthW(hwnd);
        if (length <= 0)
            return string.Empty;
        var buffer = new char[Math.Min(length, 512) + 1];
        int copied = GetWindowTextW(hwnd, buffer, buffer.Length);
        return copied <= 0 ? string.Empty : new string(buffer, 0, copied);
    }

    internal static (int ProcessId, string ProcessName) WindowProcess(nint hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out uint processId);
        return ProcessIdentity(processId);
    }

    private static (int ProcessId, string ProcessName) ProcessIdentity(uint processId)
    {
        if (processId == 0)
            return (0, string.Empty);
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(unchecked((int)processId));
            return (unchecked((int)processId), process.ProcessName);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return (unchecked((int)processId), string.Empty);
        }
    }

    internal static bool TryBounds(nint hwnd, out int left, out int top, out int right, out int bottom)
    {
        left = top = right = bottom = 0;
        if (DwmGetWindowAttribute(hwnd, 9, out Rect rect, Marshal.SizeOf<Rect>()) != 0
            && !GetWindowRect(hwnd, out rect))
        {
            return false;
        }
        left = rect.Left;
        top = rect.Top;
        right = rect.Right;
        bottom = rect.Bottom;
        return right > left && bottom > top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// A top-level window as the choice of a process's window reads it; <paramref name="Minimized"/>: a minimized window
    /// a person would restore (<see cref="MinimizedDocumentWindow"/>), which has no usable surface while minimized.
    /// </summary>
    internal readonly record struct TopLevelWindow(nint Window, uint ProcessId, bool Usable, long Area, bool Minimized = false);

    /// <summary>
    /// The window of <paramref name="processId"/> a person acts on: the one in
    /// front (<paramref name="front"/>, a root window) when it is the
    /// process's and usable, else the process's largest usable window; 0 when
    /// it has none. Usable is visible, titled, uncloaked, of a real size and
    /// not a shell surface. Measured live: explorer.exe holds the desktop, the
    /// taskbar and a cloaked untitled frame larger than its folder windows,
    /// and with two folder windows open the largest is not
    /// necessarily the one the person is looking at.
    /// Estabilización D2 (banco h1, s11 and u1: a chat client and a music player already running and minimized; the
    /// view read the person's editor in their place): a process with no usable window but a minimized one a person would restore has
    /// that one, the topmost; the look shows it behind the person's window without activating it
    /// (<see cref="ShowBehind"/>) and an act brings it up restored.
    /// </summary>
    internal static nint ChooseProcessWindow(IEnumerable<TopLevelWindow> windows, uint processId, nint front)
    {
        nint best = 0;
        long bestArea = 0;
        nint minimized = 0;
        foreach (TopLevelWindow window in windows)
        {
            if (window.ProcessId == processId && window.Minimized && minimized == 0)
                minimized = window.Window;
            if (window.ProcessId != processId || !window.Usable)
                continue;
            if (front != 0 && window.Window == front)
                return window.Window;
            if (window.Area > bestArea)
            {
                bestArea = window.Area;
                best = window.Window;
            }
        }
        return best != 0 ? best : minimized;
    }

    internal static nint ProcessWindow(int processId, nint front) =>
        ChooseProcessWindow(TopLevelWindowsOf(unchecked((uint)processId)), unchecked((uint)processId), front);

    private static List<TopLevelWindow> TopLevelWindowsOf(uint processId)
    {
        var windows = new List<TopLevelWindow>();
        EnumWindowsProc callback = (window, _) =>
        {
            if (!IsWindowVisible(window))
                return true;
            GetWindowThreadProcessId(window, out uint owner);
            if (owner != processId)
                return true;
            Rect rect = default;
            bool usable = !IsShellSurface(window) && HasUsableSurface(window) && GetWindowRect(window, out rect);
            long area = usable
                ? (long)Math.Max(0, rect.Right - rect.Left) * Math.Max(0, rect.Bottom - rect.Top)
                : 0;
            windows.Add(new TopLevelWindow(window, owner, usable, area, !usable && MinimizedDocumentWindow(window)));
            return true;
        };
        _ = EnumWindows(callback, nint.Zero);
        return windows;
    }

    /// <summary>
    /// FT/proveedores goal (E6, the application minimized): the opened application's minimized window a person would
    /// restore (<see cref="MinimizedDocumentWindow"/>), of the same processes <see cref="FrontOpenedAsync"/> follows; 0
    /// for none. Minimized, it has no usable surface, so the keyboard act did not reach it and the text went to the
    /// front (measured live, 2026-10-18).
    /// </summary>
    internal static nint MinimizedOpenedWindow(OpenedApplication opened)
    {
        HashSet<uint> family = opened.Launched ? ProcessFamily(opened) : [unchecked((uint)opened.ProcessId)];
        if (family.Count == 0)
            return 0;
        nint found = 0;
        EnumWindowsProc callback = (window, unused) =>
        {
            if (GetAncestor(window, 3) != window)
                return true;
            GetWindowThreadProcessId(window, out uint owner);
            if (!family.Contains(owner) || !MinimizedDocumentWindow(window))
                return true;
            found = window;
            return false;
        };
        _ = EnumWindows(callback, nint.Zero);
        GC.KeepAlive(callback);
        return found;
    }

    // A minimized top-level window a person would restore: titled, uncloaked, no shell surface.
    private static bool MinimizedDocumentWindow(nint window) =>
        IsIconic(window) && GetWindowTextLengthW(window) > 0 && !IsShellSurface(window)
        && !(DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0);

    /// <summary>The process of a window; 0 when it cannot be told.</summary>
    internal static uint ProcessOf(nint window) =>
        window != 0 && GetWindowThreadProcessId(window, out uint process) != 0 ? process : 0;

    internal static bool HasUsableSurface(nint window)
    {
        if (!IsWindowVisible(window) || GetWindowTextLengthW(window) == 0)
            return false;
        if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;
        if (!TryBounds(window, out int left, out int top, out int right, out int bottom))
            return false;
        return right - left >= 200 && bottom - top >= 150;
    }

    // EnumWindows walks top-level windows from the top of the Z order down:
    // the first visible, titled, uncloaked, non-tool window of another
    // process with a real surface is what the person sees in front.
    private static nint TopmostForeignWindow() =>
        FirstForeignWindow(TopDownRootWindows(), ProcessOf, HasUsableSurface, ProductProcesses());

    // The visible root windows that are no tool windows, top of the Z order first.
    private static List<nint> TopDownRootWindows()
    {
        var found = new List<nint>();
        EnumWindowsProc callback = (window, _) =>
        {
            if (IsWindowVisible(window) && GetAncestor(window, 3) == window
                && (GetWindowLongPtrW(window, -20).ToInt64() & 0x80) == 0)
                found.Add(window);
            return true;
        };
        _ = EnumWindows(callback, nint.Zero);
        GC.KeepAlive(callback);
        return found;
    }

    /// <summary>WIN5 (A3 of RVQ22): the top-level windows shown now whose top-level owner (GA_ROOTOWNER) is
    /// <paramref name="owner"/>: an application's dialogs, or every window of a program under a hidden common owner.</summary>
    internal static IReadOnlyCollection<nint> ShownUnderOwner(nint owner)
    {
        var found = new List<nint>();
        if (owner == 0)
            return found;
        EnumWindowsProc callback = (window, _) =>
        {
            if (IsWindowVisible(window) && GetAncestor(window, 3) == owner)
                found.Add(window);
            return true;
        };
        _ = EnumWindows(callback, nint.Zero);
        GC.KeepAlive(callback);
        return found;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool EnumWindowsProc(nint window, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowTextLengthW(nint hwnd);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetClassNameW(nint hwnd, [Out] char[] text, int count);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindowAsync(nint hwnd, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetWindowTextW(nint hwnd, [Out] char[] text, int count);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowLongPtrW(nint hwnd, int index);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(
        nint hwnd, int attribute, out int value, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(Point point);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hwnd, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint hwnd, uint command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowEnabled(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out Rect rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial void mouse_event(
        uint flags, uint dx, uint dy, uint data, nuint extra);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(
        nint hwnd, int attribute, out Rect rect, int size);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        public fixed ushort ExeFile[260];
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(nint snapshot, ref ProcessEntry32 entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(nint snapshot, ref ProcessEntry32 entry);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    internal readonly record struct OpenedSurface(nint Window, bool Drawn);

    internal readonly record struct OpenedApplication(
        int ProcessId,
        DateTime StartedUtc,
        DateTime NotedUtc,
        bool Launched,
        nint Window = 0)
    {
        /// <summary>RCB1: the names the opening was asked by, folded (<see cref="FoldTitle"/>); none when it named none
        /// (a page the person's browser showed).</summary>
        public IReadOnlyList<string> Names { get; init; } = [];
    }

    internal readonly record struct CapturedWindow(
        nint Hwnd,
        byte[] Bmp,
        int Left,
        int Top,
        int Width,
        int Height,
        string Sha256)
    {
        // Drawn by the window itself (PrintWindow) rather than copied from the screen.
        internal bool SelfDrawn { get; init; }
    }
}
