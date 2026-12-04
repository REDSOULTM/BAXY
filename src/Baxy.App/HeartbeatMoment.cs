using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Baxy.App;

/// <summary>
/// What the heartbeat sees of the moment, observed with generic signals and no list of applications: the time, what the
/// person is doing (in a call when another program holds the microphone, playing or watching when a window fills the
/// screen, with the GPU busy or not, otherwise away when idle), the window in front and the other open ones, and the
/// state of the PC. The model reads it as it is (<c>beat_message</c> in the mind); nothing here decides for it.
/// </summary>
internal static class HeartbeatMoment
{
    internal const string Free = "libre";
    internal const string Away = "ausente";
    internal const string InCall = "llamada";
    internal const string Playing = "jugando";
    internal const string Watching = "viendo";
    // Auditoría final (regla 3): with no reading of the last input the person is not «libre»; as the mind already says.
    internal const string Unknown = "desconocido";

    /// <summary>
    /// Where a heartbeat's words go (owner, 2026-10-16): aloud whatever the person does, except while they are away,
    /// play, are in a call or watch something, or their activity was not read, when they are only a notification on
    /// screen. The heartbeat of their return (<see cref="AwayWatch"/>) follows the same rule: aloud when they come back
    /// to anything else.
    /// </summary>
    /// <para>The owner may let BAXY speak while they play, are in a call or watch something (design v4, Proposals: «No me
    /// interrumpas durante…»): <paramref name="quietDuring"/> says, for those three, whether to keep quiet (always, by
    /// default).</para>
    internal static bool Speaks(string activity, Func<string, bool>? quietDuring = null) =>
        activity is not (Away or Unknown)
        && !(activity is Playing or InCall or Watching && (quietDuring?.Invoke(activity) ?? true));

    internal static string Activity(out bool? fullscreen, out bool? gpuBusy)
    {
        gpuBusy = GpuBusy();
        string activity = Presence(out fullscreen);
        return activity == Watching && gpuBusy == true ? Playing : activity;
    }

    /// <summary>What the person is doing, as far as no GPU reading is needed (a window filling the screen is watching).</summary>
    internal static string Presence(out bool? fullscreen)
    {
        bool? fills = ForegroundFillsTheScreen();
        fullscreen = fills;
        // A call or a film goes on without the person's input: they are read before the idle time, or ten minutes into
        // one the person would read as away and a heartbeat would only notify of what it saw.
        bool? microphone = MicrophoneHeldByAnotherProgram();
        if (microphone == true)
        {
            return InCall;
        }

        if (fills == true)
        {
            return Watching;
        }

        // Auditoría final (regla 3): a reading that failed (the microphone's record, the window's or the monitor's
        // bounds, the last input) leaves the person's activity not known, never «libre».
        if (microphone is null || fills is null)
        {
            return Unknown;
        }

        return ReadIdleTime() is not { } idle ? Unknown : idle >= AwayWatch.After ? Away : Free;
    }

    internal static JsonObject Observe(
        IEnumerable<string> events, IReadOnlyList<ConversationMessage> recent, string? connectivity)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        bool english = UiLanguage.IsEnglish;
        string activity = Activity(out bool? fullscreen, out bool? gpuBusy);
        var context = new JsonObject
        {
            ["now"] = now.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            ["weekday"] = Weekday(now, english),
            ["owner_activity"] = activity,
        };
        nint front = GetForegroundWindow();
        if (Describe(front) is { } frontWindow)
        {
            // Auditoría final (regla 3): written only when the window's and the monitor's bounds were read.
            if (fullscreen is bool fills)
                frontWindow["fullscreen"] = fills;
            context["foreground"] = frontWindow;
        }

        // Ronda final 6 (regla 3): every open window is listed; a list cut short would read as all of them. Ronda
        // final 8: a window DWM cloaks (on another virtual desktop, or a suspended packaged app) is not on screen, so it
        // is not listed with them, and the list says how many were left out that way.
        var windows = new JsonArray();
        int cloaked = 0;
        IReadOnlyList<nint>? listed = TopLevelWindows();
        foreach (nint window in (listed ?? []).Where(window => window != front))
        {
            if (IsCloaked(window))
            {
                cloaked++;
            }
            else if (Describe(window) is { } described)
            {
                windows.Add(described);
            }
        }

        if (cloaked > 0)
        {
            windows.Add(CloakedNote(cloaked, english));
        }

        if (listed is null)
        {
            windows.Add(UnreadWindowsNote(english));
        }

        context["windows"] = windows;
        context["pc"] = Machine(gpuBusy, connectivity);
        context["events"] = new JsonArray(events.Select(static e => (JsonNode?)JsonValue.Create(e)).ToArray());
        History(context, recent, now, english);
        return context;
    }

    /// <summary>FIXW11 (blind review, C2): the moment's words of the conversation read again, as they are now, in a moment
    /// that has them.</summary>
    internal static void Reread(JsonObject moment, IReadOnlyList<ConversationMessage> recent)
    {
        if (moment.ContainsKey("history"))
        {
            moment.Remove("history_omitted");
            History(moment, recent, DateTimeOffset.Now, UiLanguage.IsEnglish);
        }
    }

    private static void History(JsonObject context, IReadOnlyList<ConversationMessage> recent, DateTimeOffset now,
        bool english)
    {
        var history = new JsonArray();
        foreach (ConversationMessage message in recent.TakeLast(6))
        {
            history.Add(new JsonObject
            {
                ["role"] = message.IsUser ? "user" : "assistant",
                ["content"] = Shown(message.Body, english),
                ["ago_min"] = (int)Math.Max(0, (now - message.CreatedAt).TotalMinutes),
            });
        }

        context["history"] = history;
        if (recent.Count > 6)
            context["history_omitted"] = recent.Count - 6;
    }

    // ING6 (owner's decision of 2026-11-13: choosing the language puts all the model reads in it): the moment's own
    // words below follow the language in use; in Spanish each is the one of always.

    /// <summary>The weekday of the moment, in words («sábado», «Saturday»).</summary>
    internal static string Weekday(DateTimeOffset now, bool english) =>
        now.ToString("dddd", UiLanguage.CultureOf(english));

    /// <summary>The row that says how many windows were left out of the list because Windows cloaks them.</summary>
    internal static JsonObject CloakedNote(int cloaked, bool english) => new()
    {
        ["title"] = UiLanguage.Say(
            english,
            $"y {cloaked} más que Windows oculta (encubiertas: no se ven en la pantalla)",
            $"and {cloaked} more that Windows hides (cloaked: they are not seen on the screen)"),
        ["process"] = UiLanguage.Say(english, "sin leer", "not read"),
    };

    /// <summary>The row that says Windows could not enumerate the windows.</summary>
    internal static JsonObject UnreadWindowsNote(bool english) => new()
    {
        ["title"] = UiLanguage.Say(english, "las ventanas no se pudieron leer", "the windows could not be read"),
        ["process"] = UiLanguage.Say(english, "sin leer", "not read"),
    };

    /// <summary>Ronda final 7 (regla 3): a message cut at 200 characters says it was cut.</summary>
    internal static string Shown(string body, bool english) =>
        body.Length > 200 ? body[..200] + UiLanguage.Say(english, "… (cortado)", "… (cut off)") : body;

    /// <summary>
    /// The moment as the model reads it. What the person is doing is a key of the App's (<see cref="Speaks"/>, the
    /// settings' «No me interrumpas durante…», the view's chip) and also the word the mind shows the model as it comes
    /// («la persona está: jugando»): in Spanish the moment goes as it is, the same object; in English a copy goes with
    /// that word in English, as the mind's rule and the English view say it («gaming», «on a call»), and the App keeps
    /// reading its own. An activity that is none of the App's is left as it came.
    /// </summary>
    internal static JsonObject AsTheModelReadsIt(JsonObject moment, bool english)
    {
        ArgumentNullException.ThrowIfNull(moment);
        string? said = !english ? null : (string?)moment["owner_activity"] switch
        {
            Free => "free",
            Away => "away",
            InCall => "on a call",
            Playing => "gaming",
            Watching => "watching",
            Unknown => "unknown",
            _ => null,
        };
        if (said is null)
        {
            return moment;
        }

        var read = (JsonObject)moment.DeepClone();
        read["owner_activity"] = said;
        return read;
    }

    /// <param name="connectivity">Windows' internet check (internet, constrained, local, none); left out when unread.</param>
    /// <param name="gpuBusy">Left out when nvidia-smi was not read (ronda final: «gpu_busy=False» was said unread).</param>
    internal static JsonObject Machine(bool? gpuBusy, string? connectivity)
    {
        var pc = new JsonObject();
        if (gpuBusy is { } busy)
        {
            pc["gpu_busy"] = busy;
        }

        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref memory))
        {
            pc["ram_pct"] = (int)memory.MemoryLoad;
        }

        if (GetSystemPowerStatus(out PowerStatus power) && power.BatteryLifePercent <= 100)
        {
            pc["battery_pct"] = (int)power.BatteryLifePercent;
            // Ronda final: ACLineStatus 255 is «unknown»: the plug is said only when Windows read it (0 or 1).
            if (power.ACLineStatus is 0 or 1)
            {
                pc["plugged"] = power.ACLineStatus == 1;
            }
        }

        try
        {
            var system = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
            pc["disk_free_gb"] = (int)(system.AvailableFreeSpace / (1L << 30));
        }
        catch (IOException)
        {
            // The disk's free space is left out when it cannot be read.
        }

        if (connectivity is not null)
        {
            pc["internet"] = connectivity;
        }

        // Ronda final: left out when Windows did not say when the last input was (as gpu_busy and plugged).
        if (ReadIdleTime() is { } idle)
        {
            pc["idle_min"] = (int)idle.TotalMinutes;
        }
        return pc;
    }

    /// <summary>The process that owns a window, or null when it is gone.</summary>
    internal static string? ProcessOf(nint window)
    {
        _ = GetWindowThreadProcessId(window, out uint processId);
        // Ronda final 8 (regla 3): a window gone before its process was read (pid 0 is «Idle») has no process.
        if (processId == 0)
        {
            return null;
        }

        try
        {
            using Process process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static JsonObject? Describe(nint window)
    {
        if (window == 0)
        {
            return null;
        }

        string title = WindowTitle(window);
        _ = GetWindowThreadProcessId(window, out uint processId);
        if (processId == 0)
        {
            return null;
        }

        try
        {
            using Process process = Process.GetProcessById((int)processId);
            return new JsonObject { ["process"] = process.ProcessName, ["title"] = title };
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The visible top-level windows; null when Windows could not enumerate them (ronda final 30: never an
    /// empty list, which a heartbeat would read as every application closed and then opened again).</summary>
    internal static IReadOnlyList<nint>? TopLevelWindows()
    {
        var windows = new List<nint>();
        bool read = EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && GetWindow(window, 4) == 0 && WindowTitle(window).Length > 0
                && !IsToolWindow(window))
            {
                windows.Add(window);
            }

            return true;
        }, 0);
        return read ? windows : null;
    }

    /// <summary>Encargo 119 (from encargo 46): the window the person has in front, title and process: the foreground window
    /// when it is not BAXY's nor the shell's desktop, else the topmost visible window of another process (the one under
    /// BAXY's when they typed into it); null when there is none.</summary>
    internal static (string Title, string? Process)? PersonFront()
    {
        nint front = GetForegroundWindow();
        if (front != 0 && front != GetShellWindow() && GetWindowThreadProcessId(front, out uint processId) != 0
            && processId != (uint)Environment.ProcessId && WindowTitle(front).Length > 0 && !IsCloaked(front))
        {
            return Named(front);
        }

        nint shell = GetShellWindow();
        nint[] others = [.. OtherWindowHandles().Where(window => window != shell)];
        return others.Length == 0 ? null : Named(others[0]);
    }

    /// <summary>I13 (R5's review of I12, R5-1): a window as the person's front names it, its title and the program a view
    /// names it by (a packaged app's own, never its frame host ApplicationFrameHost), as every receipt names it: with the
    /// frame's own process, «abre la calculadora» and then «escribe 2+2» was held, the app_open result naming another
    /// process.</summary>
    internal static (string Title, string? Process) Named(nint window) =>
        (WindowTitle(window), Baxy.Providers.Windows.External.WindowViewName.ProcessOf(window));

    /// <summary>The visible windows of other processes on screen, title and process (NativeTurnLoop.Host.Windows); empty
    /// when Windows could not enumerate them.</summary>
    internal static IReadOnlyList<(string Title, string? Process)> OtherWindows() =>
        [.. OtherWindowHandles().Select(static window => (WindowTitle(window), ProcessOf(window)))];

    /// <summary>The visible top-level windows on screen (not cloaked) of other processes than BAXY's.</summary>
    internal static IReadOnlyList<nint> OtherWindowHandles()
    {
        uint own = (uint)Environment.ProcessId;
        return [.. (TopLevelWindows() ?? []).Where(window => !IsCloaked(window)
                && GetWindowThreadProcessId(window, out uint processId) != 0 && processId != own)];
    }

    internal static string WindowTitle(nint window)
    {
        int length = GetWindowTextLength(window);
        if (length <= 0)
        {
            return string.Empty;
        }

        char[] buffer = new char[length + 1];
        int read = GetWindowText(window, buffer, buffer.Length);
        return new string(buffer, 0, Math.Max(0, read));
    }

    private static bool IsToolWindow(nint window) => (GetWindowLongPtr(window, -20) & 0x80) != 0;

    // Ronda final 7 (regla 3): DWMWA_CLOAKED (14), a window the shell hides (a suspended packaged app, another virtual
    // desktop's) is visible to Win32 and not on screen, as WindowsInstalledApplicationOpenProvider reads it.
    private static bool IsCloaked(nint window) =>
        DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    internal static TimeSpan? ReadIdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info)
            ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time))
            : null;
    }

    // True or false as read; null when the window's or the monitor's bounds could not be read. No window in front at all
    // is read as no window filling the screen.
    private static bool? ForegroundFillsTheScreen()
    {
        nint front = GetForegroundWindow();
        if (front == 0)
        {
            return false;
        }

        if (!GetWindowRect(front, out Rect window))
        {
            return null;
        }

        nint monitor = MonitorFromWindow(front, 2);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return null;
        }

        string className = ClassName(front);
        return className is not ("Progman" or "WorkerW")
            && window.Left <= info.Monitor.Left && window.Top <= info.Monitor.Top
            && window.Right >= info.Monitor.Right && window.Bottom >= info.Monitor.Bottom;
    }

    // Windows records which program holds the microphone (Settings > Privacy > Microphone shows it as «in use»): an
    // entry whose last use has started and not stopped. BAXY's own listening (the mind's Python) is not a call.
    // True or false as read; null when Windows' record of the microphone could not be read.
    // Ronda final 36 (regla 3): the mind's python is the venv's launcher, but the interpreter that opens the microphone is
    // the base one its pyvenv.cfg names («executable»), and Windows records that one: both are BAXY's own listening.
    private static string[] OwnInterpreters(string? launcher)
    {
        if (string.IsNullOrWhiteSpace(launcher))
        {
            return [];
        }

        var own = new List<string> { launcher };
        try
        {
            string? scripts = Path.GetDirectoryName(launcher);
            string? venv = scripts is null ? null : Path.GetDirectoryName(scripts);
            string config = venv is null ? string.Empty : Path.Combine(venv, "pyvenv.cfg");
            if (File.Exists(config))
            {
                foreach (string line in File.ReadAllLines(config))
                {
                    int equals = line.IndexOf('=');
                    if (equals > 0 && line[..equals].Trim().Equals("executable", StringComparison.OrdinalIgnoreCase))
                    {
                        own.Add(line[(equals + 1)..].Trim());
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return [.. own];
    }

    internal static bool? MicrophoneHeldByAnotherProgram()
    {
        const string store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        string[] ownPython = OwnInterpreters(Environment.GetEnvironmentVariable(MindSidecarClient.PythonEnvironmentVariable));
        long bootFileTime = DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64).ToFileTimeUtc();
        HashSet<string>? running = null;
        try
        {
            using RegistryKey? root = Registry.CurrentUser.OpenSubKey(store);
            if (root is null)
            {
                return false;
            }

            foreach (string name in root.GetSubKeyNames())
            {
                using RegistryKey? entry = root.OpenSubKey(name);
                if (entry is null)
                {
                    continue;
                }

                // Each program's key under NonPackaged is opened, read and disposed one at a time.
                bool held = name == "NonPackaged"
                    ? AnyChildHeld<RegistryKey>(
                        entry.GetSubKeyNames(),
                        child => entry.OpenSubKey(child),
                        (user, key) => Held(user, key, nonPackaged: true))
                    : Held(name, entry, nonPackaged: false);
                if (held)
                {
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or IOException
            or UnauthorizedAccessException)
        {
            return null;
        }

        return false;

        bool Held(string user, RegistryKey key, bool nonPackaged)
        {
            string executable = user.Replace('#', '\\');
            bool own = ownPython.Contains(executable, StringComparer.OrdinalIgnoreCase);
            return !own && key.GetValue("LastUsedTimeStart") is long started && started > 0
                && key.GetValue("LastUsedTimeStop") is long stopped && stopped == 0
                && MicrophoneUse.StillHeld(started, bootFileTime, nonPackaged ? executable : null,
                    path => (running ??= RunningExecutables()).Contains(path));
        }
    }

    // The executables running now, by full path (a process whose image cannot be read is left out).
    private static HashSet<string> RunningExecutables()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is { } path)
                        paths.Add(path);
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                    or InvalidOperationException or NotSupportedException)
                {
                }
            }
        }

        return paths;
    }

    // What a read gave within its limit; null when it failed or did not end in time (it is left to end on its own).
    internal static string? ReadWithin(Task<string> read, TimeSpan limit)
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            if (read.Wait(limit))
            {
                return read.Result;
            }
        }
        catch (AggregateException)
        {
            return null;
        }

        _ = read.ContinueWith(
            static abandoned => _ = abandoned.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return null;
    }

    // Whether any child key holds the microphone; every key opened is disposed, the one that answers and the ones a
    // check fails on too.
    internal static bool AnyChildHeld<TKey>(IEnumerable<string> names, Func<string, TKey?> open, Func<string, TKey, bool> held)
        where TKey : class, IDisposable
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(held);
        foreach (string name in names)
        {
            using TKey? key = open(name);
            if (key is not null && held(name, key))
            {
                return true;
            }
        }

        return false;
    }

    // The GPU is busy with something else (a game) when its load is high while BAXY is not deciding.
    private static bool? GpuBusy()
    {
        try
        {
            using var smi = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                "--query-gpu=utilization.gpu --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (smi is null)
            {
                return null;
            }

            // ReadToEnd waited as long as nvidia-smi kept its pipe open, whatever WaitForExit's 2 s said after it.
            if (ReadWithin(smi.StandardOutput.ReadToEndAsync(), TimeSpan.FromSeconds(2)) is not { } output)
            {
                try
                {
                    smi.Kill();
                }
                catch (Exception exception) when (exception is InvalidOperationException
                    or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }

                return null;
            }

            smi.WaitForExit(2000);
            return int.TryParse(output.Split('\n')[0].Trim(), out int load) ? load >= 40 : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static string ClassName(nint window)
    {
        char[] buffer = new char[256];
        int read = GetClassName(window, buffer, buffer.Length);
        return new string(buffer, 0, Math.Max(0, read));
    }

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, [Out] char[] text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, [Out] char[] text, int count);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);
}
