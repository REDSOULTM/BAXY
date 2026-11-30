using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Baxy.App;

/// <summary>
/// Banco de uso 2026-11-03 (R11, R12): «manda al Grupo de prueba el mensaje …» with a chat application open whose window
/// is «Chat de prueba»: the chat named is a row of the list inside it, and the message refused for a channel not said
/// (NetworkEgress.Unsaid) told the model no window was named, so it asked the person the channel. This reads the visible
/// rows of the lists of the other applications' windows through UI Automation, and keeps only those whose whole name
/// the person said (the comparison given, NetworkEgress.NamesRow): no other row's name leaves this reader.
/// <para>
/// Fuentes: Microsoft Learn, «UI Automation Support for the ListItem Control Type» (a list item's Name comes from its
/// text; IsOffscreen says whether it is scrolled into view) and its DataItem and TreeItem pages; W3C Core-AAM 1.2 (the
/// web's listitem and option map to UIA ListItem, row to DataItem, treeitem to TreeItem, as the chat lists of web-based
/// clients are exposed); «UI Automation Threading Issues» (a client calls UI Automation from a thread of its own);
/// «Caching in UI Automation Clients» (the Name fetched with the search, one cross-process call per window).
/// </para>
/// <para>
/// Encargo 65 (cosecha F2): a request for the newest mail of one sender in a webmail the person named, with that site
/// open in a tab of their browser, read Outlook's newest mail instead. In the same pass this reads the tabs of those windows (TabItem: a tab
/// strip's tab, named by its page's title in Chromium and Gecko browsers, and whether it is the one shown,
/// SelectionItemPattern.IsSelected), shown or scrolled off the strip, and keeps those the second comparison accepts
/// (NetworkEgress.NamesTab). Microsoft Learn, «UI Automation Support for the TabItem Control Type»: a tab item is named
/// by its own text and supports SelectionItemPattern.
/// </para>
/// <para>
/// VROW1 (HANG1, 26-11): against a window whose accessibility did not answer, the managed client's search
/// (System.Windows.Automation has no timeout) never returned: each turn that asked for the rows left one more thread
/// inside it after its budget, and releasing their COM objects stopped the process's finalizer. The read now goes through
/// UI Automation's COM client (CUIAutomation8), whose IUIAutomation2 ConnectionTimeout and TransactionTimeout cut every
/// call at what is left of the budget (Microsoft Learn, «IUIAutomation2::put_TransactionTimeout»: how long a request to a
/// provider is waited for), and a call those timeouts do not reach (the MSAA proxy's) is cancelled (CoCancelCall); the
/// objects it asks for are released by the reader itself, not left to the finalizer (a property's value, UI Automation's
/// own object of this process, excepted); and one read is in flight at a time, as
/// DrawnDialog.Bounded does: a turn that finds the last read still running reads nothing. The windows not read within the
/// budget are said as such (<see cref="RowsRead.NotReadInTime"/>), never as windows with no rows.
/// Not reached (measured, VROW1): once the managed client is loaded in the process (DrawnDialog uses it), UI Automation
/// reads a window that answers through MSAA alone through that client's in-process proxies, which keep COM objects of the
/// window's process that only the finalizer releases: with such a window not answering, the finalizer can still stop
/// there.
/// </para>
/// </summary>
internal static class VisibleRows
{
    /// <summary>How long the rows are read at most; what was read by then is what is said. Encargo 65: a Chrome window
    /// with two local pages took 2.3 s to search (measured 03-11, development PC), past the 1.5 s this was; it is read only when a
    /// rule asks (a message refused, the turn's first call failed or read another application).</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(3000);

    // UI Automation's identifiers (UIAutomationClient.h): properties, control types, tree scopes and the timeout's HRESULT.
    private const int NameProperty = 30005;
    private const int ControlTypeProperty = 30003;
    private const int IsOffscreenProperty = 30022;
    private const int IsSelectedProperty = 30079;
    private const int ListItem = 50007;
    private const int TreeItem = 50024;
    private const int DataItem = 50029;
    private const int TabItem = 50019;
    private const int Descendants = 4;
    private const int Subtree = 7;
    private const int UiaTimeout = unchecked((int)0x80131505);
    private const int CallCanceled = unchecked((int)0x80010002);

    // CUIAutomation8: the client with IUIAutomation2 (the plain CUIAutomation has none).
    private static readonly Guid ClientClass = new("e22ad333-b25f-460c-83d0-0581107395c9");

    private static readonly Lock Gate = new();
    private static Thread? _reader;
    // The reader's thread for COM while it can have a call cancelled (0: none).
    private static uint _readerThread;

    /// <summary>The rows <paramref name="named"/> accepts and the tabs <paramref name="namedTab"/> accepts, of the windows
    /// of other applications on screen, and the programs of those not read in time.</summary>
    internal static RowsRead Read(Func<string, bool> named, Func<string, bool> namedTab) =>
        Read(HeartbeatMoment.OtherWindowHandles(), named, namedTab, Budget);

    internal static RowsRead Read(
        IReadOnlyList<nint> windows, Func<string, bool> named, Func<string, bool> namedTab, TimeSpan budget)
    {
        var reading = new Reading(windows);
        long deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        Thread reader;
        lock (Gate)
        {
            // One read in flight: the last one, still inside a call that has not come back, is not stacked up on; the
            // call it waits in is cancelled again.
            if (_reader is { IsAlive: true })
            {
                Cancel();
                return reading.Close();
            }

            reader = _reader = new Thread(() => Collect(windows, named, namedTab, reading, deadline))
            {
                IsBackground = true,
                Name = "BAXY visible rows",
            };
            reader.SetApartmentState(ApartmentState.MTA);
            reader.Start();
        }

        if (!reader.Join(budget))
        {
            Cancel();
        }

        return reading.Close();
    }

    // The call to another process the reader waits in, if any, cancelled: UI Automation's timeouts do not reach a call
    // made through the MSAA proxy (IAccessible in the window's process: measured with a window of a test's own, VROW1),
    // and COM returns RPC_E_CALL_CANCELED from it (Microsoft Learn, «CoCancelCall»). The reader stops at the next call
    // it would make, the budget being over.
    private static void Cancel()
    {
        uint reader = Volatile.Read(ref _readerThread);
        if (reader != 0)
        {
            _ = CoCancelCall(reader, 0);
        }
    }

    private static void Collect(
        IReadOnlyList<nint> windows, Func<string, bool> named, Func<string, bool> namedTab, Reading reading, long deadline)
    {
        var held = new Held();
        bool cancellable = CoEnableCallCancellation(0) >= 0;
        Volatile.Write(ref _readerThread, cancellable ? GetCurrentThreadId() : 0);
        try
        {
            if (Type.GetTypeFromCLSID(ClientClass) is not { } type
                || held.Keep(Activator.CreateInstance(type)) is not IUIAutomation2 client)
            {
                return;
            }

            ICondition rows = Rows(client, held);
            ICacheRequest request = held.Keep(Answered(client.CreateCacheRequest(out ICacheRequest? made), made));
            Check(request.AddProperty(NameProperty));
            Check(request.AddProperty(ControlTypeProperty));
            Check(request.AddProperty(IsSelectedProperty));
            // AutomationElementMode None: the elements found carry their cached properties and no reference to the provider.
            Check(request.SetAutomationElementMode(0));
            foreach (nint window in windows)
            {
                if (reading.Closed || Environment.TickCount64 >= deadline)
                {
                    return;
                }

                try
                {
                    Window(client, deadline, window, rows, request, named, namedTab, reading);
                }
                catch (TimeoutException)
                {
                    // Not answered within what was left of the budget: the window is not read, and the next one is.
                }
                catch (InvalidOperationException)
                {
                    // A window closed or not readable while it was read gives no rows; one whose call failed once the
                    // budget was over (cancelled at it) was not read in time.
                    if (Environment.TickCount64 < deadline)
                    {
                        reading.Answered(window);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or TimeoutException
            or InvalidCastException or InvalidOperationException)
        {
            // No client, or none that could be set up: nothing is read, and what was not read is said so.
        }
        finally
        {
            // Released while a call can still be cancelled: a release goes to the window's process too.
            held.Release();
            Volatile.Write(ref _readerThread, 0);
            if (cancellable)
            {
                _ = CoDisableCallCancellation(0);
            }
        }
    }

    // Each call to a window's provider is cut at what is left of the budget, the connection to it and the request alike
    // (set again before every call: each would otherwise get the whole of it). The values read back prove the slots; with
    // no time left, or no cut that could be set, the call is not made.
    private static void Cut(IUIAutomation2 client, long deadline)
    {
        long left = deadline - Environment.TickCount64;
        uint milliseconds = (uint)Math.Clamp(left, 0, int.MaxValue);
        if (left <= 0 || client.SetConnectionTimeout(milliseconds) != 0 || client.SetTransactionTimeout(milliseconds) != 0
            || client.GetConnectionTimeout(out uint connection) != 0 || connection != milliseconds
            || client.GetTransactionTimeout(out uint transaction) != 0 || transaction != milliseconds)
        {
            throw new TimeoutException("No time is left of the read's budget.");
        }
    }

    // ListItem, DataItem or TreeItem scrolled into view, or any TabItem.
    private static ICondition Rows(IUIAutomation2 client, Held held)
    {
        ICondition Property(int property, object value) =>
            held.Keep(Answered(client.CreatePropertyCondition(property, value, out ICondition? made), made));
        ICondition Or(ICondition first, ICondition second) =>
            held.Keep(Answered(client.CreateOrCondition(first, second, out ICondition? made), made));
        ICondition And(ICondition first, ICondition second) =>
            held.Keep(Answered(client.CreateAndCondition(first, second, out ICondition? made), made));

        ICondition items = Or(Or(Property(ControlTypeProperty, ListItem), Property(ControlTypeProperty, DataItem)),
            Property(ControlTypeProperty, TreeItem));
        return Or(And(items, Property(IsOffscreenProperty, false)), Property(ControlTypeProperty, TabItem));
    }

    private static void Window(IUIAutomation2 client, long deadline, nint window, ICondition rows, ICacheRequest request,
        Func<string, bool> named, Func<string, bool> namedTab, Reading reading)
    {
        var held = new Held();
        try
        {
            Cut(client, deadline);
            IElement root = held.Keep(Answered(client.ElementFromHandle(window, out IElement? element), element));
            List<IElement> found = Found(client, deadline, root, Descendants, rows, request, held);
            // Opera GX (documentacion/NAVEGADOR_USUARIO.md, «Opera GX»): with its Quick Access page shown, the window's
            // first child is dead and a search from the root finds nothing; its other children are searched one by one.
            if (found.Count == 0 && DeadFirstChild(client, deadline, root, held) is { } children)
            {
                foreach (IElement child in children)
                {
                    try
                    {
                        found.AddRange(Found(client, deadline, child, Subtree, rows, request, held));
                    }
                    catch (InvalidOperationException)
                    {
                        // Another dead child gives nothing; the next is read.
                    }
                }
            }

            string title = HeartbeatMoment.WindowTitle(window);
            (string Name, int Type, bool Selected)[] items = [.. found.Select(static element => (
                (Cached(element, NameProperty) as string)?.Trim() ?? string.Empty,
                Cached(element, ControlTypeProperty) is int type ? type : 0,
                Cached(element, IsSelectedProperty) is true))];
            (string Name, bool Shown)[] tabs = [.. items
                .Where(static item => item.Type == TabItem && item.Name.Length > 0)
                .Select(static item => (item.Name, item.Selected))];
            bool pages = PageStrip(title, tabs);
            bool selection = tabs.Any(static tab => tab.Shown);
            var kept = new List<(string Name, bool Tab, bool Shown)>();
            foreach ((string name, int type, bool selected) in items)
            {
                bool tab = type == TabItem;
                if (name.Length > 0 && (tab ? pages && namedTab(name) : named(name))
                    && !kept.Any(seen => seen.Name == name && seen.Tab == tab))
                {
                    // A strip that says no tab selected (Chrome, measured 03-11) shows the one the window is titled by.
                    kept.Add((name, tab, tab && (selection ? selected : TitledBy(title, name))));
                }
            }

            reading.Add(window, title, HeartbeatMoment.ProcessOf(window), kept);
        }
        finally
        {
            held.Release();
        }
    }

    // The elements under <paramref name="from"/> that the condition accepts, with their cached properties.
    private static List<IElement> Found(
        IUIAutomation2 client, long deadline, IElement from, int scope, ICondition rows, ICacheRequest request, Held held)
    {
        Cut(client, deadline);
        IElementArray array = held.Keep(Answered(from.FindAllBuildCache(scope, rows, request, out IElementArray? found),
            found));
        Check(array.GetLength(out int length));
        var elements = new List<IElement>(length);
        for (int index = 0; index < length; index++)
        {
            elements.Add(held.Keep(Answered(array.GetElement(index, out IElement? element), element)));
        }

        return elements;
    }

    // A property's value is never held: what is not a number, a text or a yes/no is UI Automation's own object of this
    // process (one for all its clients), which Held must not release for the others.
    private static object? Cached(IElement element, int property) =>
        element.GetCachedPropertyValue(property, out object? value) == 0 ? value : null;

    /// <summary>
    /// Encargo 65 (revisión): whether a window's tabs are a strip of pages or documents, the way a browser's (or an
    /// editor's) are: the window's title starts with the first part (before « - », « | », « – », « — ») of the name of the
    /// tab it shows, as every browser titles its window by the page in front. A ribbon's tabs («Inicio» in Word) or a
    /// page's own tabs are never what the window is titled by, so their names are not compared with the person's words.
    /// A strip whose tabs say none is selected (Chrome's, measured 03-11: SelectionItemPattern.IsSelected false on every
    /// tab) is one when the window is titled by any of them.
    /// </summary>
    internal static bool PageStrip(string title, IReadOnlyCollection<(string Name, bool Shown)> tabs)
    {
        bool selection = tabs.Any(static tab => tab.Shown);
        return tabs.Any(tab => (tab.Shown || !selection) && TitledBy(title, tab.Name));
    }

    // The window's title starts with the first part of the tab's name.
    private static bool TitledBy(string title, string tab) =>
        Regex.Split(tab, @"\s+[-|–—]\s+")[0].Trim() is { Length: > 0 } first
        && title.Trim().StartsWith(first, StringComparison.OrdinalIgnoreCase);

    // The window's children, from the last (at most 32), when the first is dead (its properties cannot be read); null
    // when it is alive, there is none, or it could not be asked for.
    private static List<IElement>? DeadFirstChild(IUIAutomation2 client, long deadline, IElement root, Held held)
    {
        ITreeWalker walker = held.Keep(Answered(client.GetRawViewWalker(out ITreeWalker? made), made));
        Cut(client, deadline);
        // Each element a call gives back is held, whether the call answered or failed (a timeout or a cancel gives none).
        bool answered = Answers(walker.GetFirstChildElement(root, out IElement? first));
        if (held.Keep(first) is not { } firstChild || !answered)
        {
            return null;
        }

        Cut(client, deadline);
        if (Answers(firstChild.GetCurrentPropertyValue(ControlTypeProperty, out object? _)))
        {
            return null;
        }

        var children = new List<IElement>();
        Cut(client, deadline);
        answered = Answers(walker.GetLastChildElement(root, out IElement? child));
        while (answered && held.Keep(child) is { } kept && children.Count < 32)
        {
            children.Add(kept);
            Cut(client, deadline);
            answered = Answers(walker.GetPreviousSiblingElement(kept, out child));
        }

        _ = held.Keep(child);
        return children;
    }

    // A call's answer: its result, or a TimeoutException when it was cut by the client's timeouts or cancelled (the window
    // did not answer in time), or an InvalidOperationException for any other failure (an element gone, access refused) or
    // an answer with nothing.
    private static T Answered<T>(int hresult, T? result)
        where T : class
    {
        Check(hresult);
        return result ?? throw new InvalidOperationException("UI Automation answered with no object.");
    }

    private static void Check(int hresult)
    {
        if (hresult is UiaTimeout or CallCanceled)
        {
            throw new TimeoutException("UI Automation did not answer within the read's budget.");
        }

        // Never Marshal.ThrowExceptionForHR: E_ACCESSDENIED (an elevated application's window) would come as an
        // UnauthorizedAccessException, which nothing on the reader's thread catches.
        if (hresult < 0)
        {
            throw new InvalidOperationException($"UI Automation failed (0x{hresult:X8}).");
        }
    }

    // A call that may fail without stopping the read (a dead element): whether it answered; a timeout or a cancel still
    // ends the window's read.
    private static bool Answers(int hresult)
    {
        if (hresult is UiaTimeout or CallCanceled)
        {
            throw new TimeoutException("UI Automation did not answer within the read's budget.");
        }

        return hresult >= 0;
    }

    // The COM objects a read took, released by the read itself (never left to the finalizer, which a provider that does
    // not answer would stop).
    private sealed class Held
    {
        private readonly HashSet<object> _objects = new(ReferenceEqualityComparer.Instance);

        internal T Keep<T>(T value)
        {
            if (value is not null && Marshal.IsComObject(value))
            {
                _ = _objects.Add(value);
            }

            return value;
        }

        internal void Release()
        {
            foreach (object held in _objects)
            {
                _ = Marshal.FinalReleaseComObject(held);
            }

            _objects.Clear();
        }
    }

    // What the reader found until the caller stopped waiting; nothing is added after that.
    private sealed class Reading(IReadOnlyList<nint> windows)
    {
        private readonly List<VisibleRow> _rows = [];
        private readonly HashSet<nint> _answered = [];
        private readonly Lock _gate = new();

        internal bool Closed { get; private set; }

        // A window read, with the rows it kept (none, or some), in one step: never its rows and its being unread at once.
        internal void Add(nint window, string title, string? process, IEnumerable<(string Name, bool Tab, bool Shown)> rows)
        {
            lock (_gate)
            {
                if (!Closed)
                {
                    _rows.AddRange(rows.Select(row => new VisibleRow(title, process, row.Name, row.Tab, row.Shown)));
                    _ = _answered.Add(window);
                }
            }
        }

        internal void Answered(nint window)
        {
            lock (_gate)
            {
                if (!Closed)
                {
                    _ = _answered.Add(window);
                }
            }
        }

        internal RowsRead Close()
        {
            nint[] unread;
            VisibleRow[] rows;
            lock (_gate)
            {
                Closed = true;
                rows = [.. _rows];
                unread = [.. windows.Where(window => !_answered.Contains(window))];
            }

            return new RowsRead(rows, [.. unread.Select(HeartbeatMoment.ProcessOf).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)]);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoEnableCallCancellation(nint reserved);

    [DllImport("ole32.dll")]
    private static extern int CoDisableCallCancellation(nint reserved);

    [DllImport("ole32.dll")]
    private static extern int CoCancelCall(uint threadId, uint timeout);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    // The slots of UI Automation's COM client this reader calls (UIAutomationClient.h, in vtable order); the others only
    // hold their place. IUIAutomation2 repeats IUIAutomation's 55 methods before its own.
    [ComImport, Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation2
    {
        void CompareElements();
        void CompareRuntimeIds();
        void GetRootElement();
        [PreserveSig] int ElementFromHandle(nint window, out IElement? element);
        void ElementFromPoint();
        void GetFocusedElement();
        void GetRootElementBuildCache();
        void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache();
        void GetFocusedElementBuildCache();
        void CreateTreeWalker();
        void GetControlViewWalker();
        void GetContentViewWalker();
        [PreserveSig] int GetRawViewWalker(out ITreeWalker? walker);
        void GetRawViewCondition();
        void GetControlViewCondition();
        void GetContentViewCondition();
        [PreserveSig] int CreateCacheRequest(out ICacheRequest? request);
        void CreateTrueCondition();
        void CreateFalseCondition();
        [PreserveSig] int CreatePropertyCondition(
            int property, [MarshalAs(UnmanagedType.Struct)] object value, out ICondition? condition);
        void CreatePropertyConditionEx();
        [PreserveSig] int CreateAndCondition(ICondition first, ICondition second, out ICondition? condition);
        void CreateAndConditionFromArray();
        void CreateAndConditionFromNativeArray();
        [PreserveSig] int CreateOrCondition(ICondition first, ICondition second, out ICondition? condition);
        void CreateOrConditionFromArray();
        void CreateOrConditionFromNativeArray();
        void CreateNotCondition();
        void AddAutomationEventHandler();
        void RemoveAutomationEventHandler();
        void AddPropertyChangedEventHandlerNativeArray();
        void AddPropertyChangedEventHandler();
        void RemovePropertyChangedEventHandler();
        void AddStructureChangedEventHandler();
        void RemoveStructureChangedEventHandler();
        void AddFocusChangedEventHandler();
        void RemoveFocusChangedEventHandler();
        void RemoveAllEventHandlers();
        void IntNativeArrayToSafeArray();
        void IntSafeArrayToNativeArray();
        void RectToVariant();
        void VariantToRect();
        void SafeArrayToRectNativeArray();
        void CreateProxyFactoryEntry();
        void GetProxyFactoryMapping();
        void GetPropertyProgrammaticName();
        void GetPatternProgrammaticName();
        void PollForPotentialSupportedPatterns();
        void PollForPotentialSupportedProperties();
        void CheckNotSupported();
        void GetReservedNotSupportedValue();
        void GetReservedMixedAttributeValue();
        void ElementFromIAccessible();
        void ElementFromIAccessibleBuildCache();
        void GetAutoSetFocus();
        void SetAutoSetFocus();
        [PreserveSig] int GetConnectionTimeout(out uint milliseconds);
        [PreserveSig] int SetConnectionTimeout(uint milliseconds);
        [PreserveSig] int GetTransactionTimeout(out uint milliseconds);
        [PreserveSig] int SetTransactionTimeout(uint milliseconds);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IElement
    {
        void SetFocus();
        void GetRuntimeId();
        void FindFirst();
        void FindAll();
        void FindFirstBuildCache();
        [PreserveSig] int FindAllBuildCache(int scope, ICondition condition, ICacheRequest request, out IElementArray? found);
        void BuildUpdatedCache();
        [PreserveSig] int GetCurrentPropertyValue(int property, [MarshalAs(UnmanagedType.Struct)] out object? value);
        void GetCurrentPropertyValueEx();
        [PreserveSig] int GetCachedPropertyValue(int property, [MarshalAs(UnmanagedType.Struct)] out object? value);
    }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IElementArray
    {
        [PreserveSig] int GetLength(out int length);
        [PreserveSig] int GetElement(int index, out IElement? element);
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICondition;

    [ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICacheRequest
    {
        [PreserveSig] int AddProperty(int property);
        void AddPattern();
        void Clone();
        void GetTreeScope();
        void SetTreeScope();
        void GetTreeFilter();
        void SetTreeFilter();
        void GetAutomationElementMode();
        [PreserveSig] int SetAutomationElementMode(int mode);
    }

    [ComImport, Guid("4042c624-389c-4afc-a630-9df854a541fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITreeWalker
    {
        void GetParentElement();
        [PreserveSig] int GetFirstChildElement(IElement element, out IElement? first);
        [PreserveSig] int GetLastChildElement(IElement element, out IElement? last);
        void GetNextSiblingElement();
        [PreserveSig] int GetPreviousSiblingElement(IElement element, out IElement? previous);
    }
}

/// <summary>A row of a list (or, <see cref="Tab"/>, a tab of a tab strip, <see cref="Shown"/> when it is the one shown)
/// of another application's window, with that window's title and process.</summary>
internal readonly record struct VisibleRow(string Title, string? Process, string Name, bool Tab = false, bool Shown = false);

/// <summary>VROW1: what a read of the visible rows gave: the rows and tabs kept, and the programs of the windows whose lists
/// were not read within its budget (they did not answer in time, the budget went on another window first, or a read still
/// running took it): of those, whether a row is named is not known.</summary>
internal sealed record RowsRead(IReadOnlyList<VisibleRow> Rows, IReadOnlyList<string> NotReadInTime)
{
    /// <summary>Nothing read and nothing left unread: no window.</summary>
    internal static readonly RowsRead None = new([], []);
}

/// <summary>VROW1 (HANG1): the other applications' windows on screen (title and process) and the reader of the rows of their
/// lists, as a turn's rule reads them.</summary>
internal sealed record OnScreen(
    Func<IReadOnlyList<(string Title, string? Process)>> Windows,
    Func<Func<string, bool>, Func<string, bool>, RowsRead> Rows)
{
    /// <summary>This PC's desktop.</summary>
    internal static readonly OnScreen Desktop = new(HeartbeatMoment.OtherWindows, VisibleRows.Read);

    /// <summary>No window: what a view model built for a test reads.</summary>
    internal static readonly OnScreen Nothing = new(static () => [], static (_, _) => RowsRead.None);
}
