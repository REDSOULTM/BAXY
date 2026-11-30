using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Baxy.Contracts;
using Baxy.Kernel.Operations;

namespace Baxy.App;

internal sealed class CoreProcessClient : IAsyncDisposable
{
    internal const int MaximumProtocolLineLength = 1_048_576;
    private const int MaximumDiagnosticLineLength = 2048;
    private const int MaximumDiagnostics = 64;
    private static readonly TimeSpan PumpReapTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ExitCodeWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultResponseReconciliationTimeout =
        TimeSpan.FromSeconds(70);
    internal static readonly OperationDescriptor[] RequiredInteractiveOperations =
        ProductCatalog.ToolDescriptors
            .Select(static descriptor =>
                ProductCatalog.CreateToolDescriptor(new OperationDefinition(descriptor)))
            .ToArray();
    private readonly ConcurrentDictionary<string, PendingResponse> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _diagnostics = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private Process? _process;
    private LocalJsonlSidecarProcess? _sidecar;
    private CancellationTokenSource? _pumpCancellation;
    private Task? _stdoutPump;
    private Task? _stderrPump;
    private TaskCompletionSource<ProtocolHello>? _helloCompletion;
    private IReadOnlyList<OperationDescriptor> _capabilities = Array.Empty<OperationDescriptor>();
    private ApplicationCatalogSnapshot? _applicationCatalog;
    private GameCatalogSnapshot? _gameCatalog;
    private bool _started;
    private bool _ready;
    private bool _disposed;

    // Tests only (TPV3): the engine's answer to each request, with the token it carried, instead of the sidecar.
    internal Func<PreparedOperation, string?, OperationResponse>? AnswersForTests { get; set; }
    private int _disconnectSignaled;

    public event Action? Disconnected;

    // Ajuste c3 (humos del 31-10): the installed applications the core read after its hello (catalog.applications).
    public event Action<ApplicationCatalogSnapshot>? ApplicationCatalogChanged;

    public bool IsReady => _ready && _process is { HasExited: false };

    public IReadOnlyList<OperationDescriptor> Capabilities => _capabilities;

    public ApplicationCatalogSnapshot? ApplicationCatalog => _applicationCatalog;

    public GameCatalogSnapshot? GameCatalog => _gameCatalog;

    // ARR3C: another executable (with its arguments) in place of baxy-core.exe, so a test starts a core that is slow or ends.
    internal string? ExecutableForTests { get; init; }

    internal IReadOnlyList<string>? ArgumentsForTests { get; init; }

    /// <summary>
    /// Starts the core and waits for its hello. ARR3C: a core still alive is waited for up to
    /// <paramref name="handshakeTimeout"/>; once <paramref name="lateAfter"/> passes without its hello,
    /// <paramref name="late"/> is told (once) that it takes longer than usual. A core that ends before its hello fails
    /// the start when it ends (its exit and the channel's end fail the hello), whatever the budget left.
    /// </summary>
    public async Task StartAsync(
        TimeSpan lateAfter,
        TimeSpan handshakeTimeout,
        Action? late,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(handshakeTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lateAfter, TimeSpan.Zero);

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                throw new InvalidOperationException("El cliente del core ya fue iniciado.");
            }

            var executable = ExecutableForTests ?? ResolveCoreExecutable();
            var sidecar = LocalJsonlSidecarProcess.Start(new LocalJsonlSidecarDefinition(
                "core",
                executable,
                Path.GetDirectoryName(executable)!,
                ArgumentsForTests,
                drainStandardError: false,
                childrenOutside: true));
            Process process = sidecar.Process;
            _process = process;
            _sidecar = sidecar;
            _pumpCancellation = new CancellationTokenSource();
            _helloCompletion = new TaskCompletionSource<ProtocolHello>(TaskCreationOptions.RunContinuationsAsynchronously);
            _started = true;
            // ARR3D (R1): what OnProcessExited reads is set before it can run; a core that ended before this line is seen too.
            process.Exited += OnProcessExited;
            if (process.HasExited)
            {
                OnProcessExited(process, EventArgs.Empty);
            }

            _stdoutPump = PumpStandardOutputAsync(process, _pumpCancellation.Token);
            _stderrPump = PumpStandardErrorAsync(process, _pumpCancellation.Token);

            ProtocolHello hello = await AwaitHelloAsync(
                _helloCompletion.Task, process, lateAfter, handshakeTimeout, late, cancellationToken)
                .ConfigureAwait(false);

            if (hello.Pid != process.Id)
            {
                throw new InvalidDataException("El saludo no pertenece al proceso de core iniciado por BAXY.");
            }

            if (!SupportsInteractiveOperations(hello))
            {
                throw new InvalidDataException(
                    "El core no ofrece todas las operaciones requeridas por la interfaz.");
            }

            _capabilities = hello.Capabilities.ToArray();
            _applicationCatalog = hello.ApplicationCatalog is null
                ? null
                : hello.ApplicationCatalog with
                {
                    Names = hello.ApplicationCatalog.Names.ToArray(),
                };
            _gameCatalog = hello.GameCatalog is null
                ? null
                : hello.GameCatalog with
                {
                    Entries = hello.GameCatalog.Entries.ToArray(),
                };

            if (process.HasExited || Volatile.Read(ref _disconnectSignaled) != 0)
            {
                throw new IOException("El motor local terminó durante el saludo de protocolo.");
            }

            _ready = true;
            if (process.HasExited || Volatile.Read(ref _disconnectSignaled) != 0)
            {
                _ready = false;
                throw new IOException("El motor local terminó durante el saludo de protocolo.");
            }
        }
        catch (Exception exception)
        {
            int? exitCode = exception is IOException ? await ExitCodeWithinAsync(_process).ConfigureAwait(false) : null;
            await StopProcessAsync().ConfigureAwait(false);
            if (StartFailure(exitCode) is { } terminal)
            {
                throw terminal;
            }

            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    // ARR3B (1650, 4 cores, HDD): beside the view and the mind, a healthy hello took up to 8.8 s and one start in three
    // more than 10 s, with the core alive and waiting; killing it there and relaunching it cost 30-60 s more. A live core
    // is waited for; the hello task fails at once if it ends (OnProcessExited, the end of its channel).
    private static async Task<ProtocolHello> AwaitHelloAsync(
        Task<ProtocolHello> hello,
        Process process,
        TimeSpan lateAfter,
        TimeSpan budget,
        Action? late,
        CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        if (lateAfter < budget)
        {
            try
            {
                return await hello.WaitAsync(lateAfter, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A hello that came at the very instant the usual time ended is taken by the wait below.
                if (!hello.IsCompleted && !process.HasExited)
                {
                    late?.Invoke();
                }
            }
        }

        TimeSpan left = budget - Stopwatch.GetElapsedTime(started);
        try
        {
            return await hello.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (hello.IsCompleted)
            {
                return await hello.ConfigureAwait(false);
            }

            throw new TimeoutException("El core no emitió el saludo local a tiempo.");
        }
    }

    /// <summary>
    /// Uso 85: a core that ended before its hello saying its data profile cannot be read or authenticated
    /// (<see cref="CoreExitCodes.ProfileUnreadable"/>) ends the start for good; any other end is a failure to retry.
    /// </summary>
    internal static CoreProfileUnreadableException? StartFailure(int? exitCode) =>
        exitCode == CoreExitCodes.ProfileUnreadable ? new CoreProfileUnreadableException() : null;

    // The channel can close an instant before the process is reaped: its exit code is waited for briefly.
    private static async Task<int?> ExitCodeWithinAsync(Process? process)
    {
        if (process is null)
        {
            return null;
        }

        try
        {
            using var wait = new CancellationTokenSource(ExitCodeWait);
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException
            or Win32Exception)
        {
            return null;
        }
    }

    public async Task<OperationResponse> SendOperationAsync(
        PreparedOperation operation,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? confirmationToken = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        if (!IsReady)
        {
            throw new InvalidOperationException("El motor local no completó el saludo de protocolo.");
        }

        if (AnswersForTests is { } answers)
        {
            return answers(operation, confirmationToken);
        }

        // El envío al Core cubre kernel, provider y verificación de
        // postcondición. Se marca aquí, en el único punto por el que pasan
        // todas las rutas, para que ese tramo no quede fundido con la
        // composición final del mensaje.
        ShellTraceSink.Record(
            ShellTraceScopes.Turn,
            ShellTraceSink.TurnId,
            ShellTraceStages.CoreCallStart,
            operation.OperationName);
        OperationResponse? response = null;
        try
        {
            response = await SendOperationCoreAsync(
                operation,
                timeout,
                confirmationToken,
                cancellationToken).ConfigureAwait(false);
            return response;
        }
        finally
        {
            // M106: an observation cut to fit the message, or left out, is
            // counted here («observed.projected», «observed.omitted»).
            ShellTraceSink.Record(
                ShellTraceScopes.Turn,
                ShellTraceSink.TurnId,
                ShellTraceStages.CoreCallEnd,
                CoreCallEndDetail(response?.Message));
        }
    }

    // M106: an observation cut to fit the message («observed.projected», «observed.omitted»); ronda 22: where a
    // provider says its time went («elapsed.place.120.forecast.640»).
    internal static string? CoreCallEndDetail(string? message)
    {
        string? limit = OperationVisibleFacts.ObservedLimit(message) is { } cut ? "observed." + cut : null;
        string? elapsed = OperationVisibleFacts.ObservedElapsed(message);
        string? detail = limit is null ? elapsed : elapsed is null ? limit : limit + "." + elapsed;
        // A trace label is at most 64 characters; the cut of the observation is the one M106 counts.
        return detail is { Length: > 64 } ? limit : detail;
    }

    private async Task<OperationResponse> SendOperationCoreAsync(
        PreparedOperation operation,
        TimeSpan timeout,
        string? confirmationToken,
        CancellationToken cancellationToken)
    {
        OperationRequest request = operation.CreateRequest(confirmationToken);
        var pending = new PendingResponse(request.MissionId, request.InvocationId);
        if (!_pending.TryAdd(request.RequestId, pending))
        {
            throw new InvalidOperationException("The local request id is already in use.");
        }

        try
        {
            byte[] utf8Line = ProtocolJson.SerializeToUtf8Bytes(request);
            if (utf8Line.Length > MaximumProtocolLineLength)
            {
                throw new InvalidOperationException("The request exceeds the local protocol limit.");
            }

            var process = _process;
            LocalJsonlSidecarProcess? sidecar = _sidecar;
            if (process is null || sidecar is null)
            {
                throw new IOException("El motor local no está disponible.");
            }

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (process.HasExited)
                {
                    throw new IOException("The local engine exited before receiving the request.");
                }

                if ((operation.OperationName is "app.open" or "file.open"
                        && operation.Arguments.ValueKind == JsonValueKind.Object
                        && operation.Arguments.TryGetProperty("foreground", out JsonElement foreground)
                        && foreground.ValueKind == JsonValueKind.True)
                    // BAXY Renew cu (C18, C04, C05): the operations that are an app.open in front by themselves.
                    || operation.OperationName is "clipboard.paste.into" or "game.store.page" or "game.store.search" or "game.launch")
                {
                    // Grant only the trusted core immediately before its serialized
                    // request can be observed, and only for an opening the person
                    // asked to see in front (v3 point 0, arreglo 4: otherwise the
                    // application opens behind the person's window). Final foreground
                    // identity is still independently verified by the provider.
                    _ = ForegroundPermission.AllowSetForegroundWindow(
                        unchecked((uint)process.Id));
                }

                await sidecar.WriteUtf8LineAsync(utf8Line, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            return await AwaitResponseWithReconciliationAsync(
                pending.Completion.Task,
                ResponseBudget(operation.OperationName, timeout),
                DefaultResponseReconciliationTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(request.RequestId, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopProcessAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
            _writeLock.Dispose();
            _lifecycleLock.Dispose();
        }
    }

    private async Task PumpStandardOutputAsync(Process process, CancellationToken cancellationToken)
    {
        var lineReader = new BoundedUtf8LineReader(
            process.StandardOutput.BaseStream,
            MaximumProtocolLineLength);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                BoundedUtf8Line? received = await lineReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (received is null)
                {
                    break;
                }

                if (received.Value.TooLarge || received.Value.Utf8 is not { Length: > 0 } utf8Line)
                {
                    throw new InvalidDataException("El core devolvió una línea de protocolo demasiado grande.");
                }

                string? messageType = ReadProtocolMessageType(utf8Line);
                if (messageType is null)
                {
                    throw new InvalidDataException("El core devolvió un envelope sin tipo.");
                }

                if (string.Equals(messageType, ProtocolTypes.Hello, StringComparison.Ordinal))
                {
                    var hello = ProtocolJson.DeserializeHello(utf8Line);
                    if (_helloCompletion is null || !_helloCompletion.TrySetResult(hello))
                    {
                        throw new InvalidDataException("El core emitió más de un saludo local.");
                    }

                    continue;
                }

                if (string.Equals(messageType, ProtocolTypes.ApplicationCatalogUpdate, StringComparison.Ordinal))
                {
                    ApplicationCatalogSnapshot catalog = ProtocolJson.DeserializeApplicationCatalogUpdate(utf8Line)
                        .ApplicationCatalog;
                    catalog = catalog with { Names = catalog.Names.ToArray() };
                    _applicationCatalog = catalog;
                    ApplicationCatalogChanged?.Invoke(catalog);
                    continue;
                }

                if (string.Equals(messageType, ProtocolTypes.ProtocolError, StringComparison.Ordinal))
                {
                    var protocolError = ProtocolJson.DeserializeError(utf8Line);
                    throw new InvalidDataException(
                        $"El core rechazó un mensaje local ({protocolError.ErrorCode}).");
                }

                if (!string.Equals(messageType, ProtocolTypes.OperationResponse, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("El core devolvió un tipo de mensaje desconocido.");
                }

                var response = ProtocolJson.DeserializeResponse(utf8Line);
                if (!_pending.TryGetValue(response.RequestId, out var pending))
                {
                    continue;
                }

                if (!string.Equals(response.MissionId, pending.MissionId, StringComparison.Ordinal)
                    || !string.Equals(response.InvocationId, pending.InvocationId, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        "The core response does not match the requested mission.");
                }

                pending.Completion.TrySetResult(response);
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                SignalDisconnected(new IOException("El canal local se cerró."));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected while the shell is shutting down.
        }
        catch (Exception exception) when (
            exception is IOException or JsonException or InvalidDataException or DecoderFallbackException)
        {
            SignalDisconnected(exception);
        }
    }

    internal static string? ReadProtocolMessageType(ReadOnlySpan<byte> utf8Line)
    {
        var reader = new Utf8JsonReader(utf8Line);
        if (!reader.Read())
        {
            throw new JsonException("Empty BAXY protocol envelope.");
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            if (reader.Read())
            {
                throw new JsonException("Invalid BAXY protocol envelope.");
            }

            return null;
        }

        string? messageType = null;
        bool reachedEnd = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                reachedEnd = true;
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Invalid BAXY protocol envelope.");
            }

            bool isType = reader.ValueTextEquals("type"u8);
            if (!reader.Read())
            {
                throw new JsonException("Incomplete BAXY protocol envelope.");
            }

            if (isType)
            {
                messageType = reader.TokenType == JsonTokenType.String
                    ? reader.GetString()
                    : null;
            }

            reader.Skip();
        }

        if (!reachedEnd || reader.Read())
        {
            throw new JsonException("Invalid BAXY protocol envelope.");
        }

        return messageType;
    }

    private async Task PumpStandardErrorAsync(Process process, CancellationToken cancellationToken)
    {
        var lineReader = new BoundedUtf8LineReader(
            process.StandardError.BaseStream,
            MaximumDiagnosticLineLength);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                BoundedUtf8Line? received = await lineReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (received is null)
                {
                    break;
                }

                string bounded = received.Value.TooLarge || received.Value.Utf8 is null
                    ? "stderr_line_too_large"
                    : Encoding.UTF8.GetString(received.Value.Utf8);
                _diagnostics.Enqueue(bounded);
                while (_diagnostics.Count > MaximumDiagnostics)
                {
                    _diagnostics.TryDequeue(out _);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected while the shell is shutting down.
        }
        catch (Exception exception) when (exception is IOException or DecoderFallbackException)
        {
            _diagnostics.Enqueue("stderr_unavailable");
        }
    }

    private async Task StopProcessAsync()
    {
        _ready = false;
        var process = _process;
        LocalJsonlSidecarProcess? sidecar = _sidecar;
        _sidecar = null;
        try
        {
            if (process is not null)
            {
                try
                {
                    process.Exited -= OnProcessExited;
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    _diagnostics.Enqueue("core_event_detach_failed");
                }
            }

            if (sidecar is not null)
            {
                await sidecar.StopAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or IOException or Win32Exception)
        {
            _diagnostics.Enqueue("core_cleanup_failed");
        }
        finally
        {
            _pumpCancellation?.Cancel();
            // A program the core launched may inherit the pipes' write ends, so a reader may never see their end: each
            // gets a bounded wait, its stream closed, one more wait, and then the stop goes on without it.
            bool[] reaped = await Task.WhenAll(
                ReapPumpAsync(_stdoutPump, () => CloseQuietly(process, standardError: false), PumpReapTimeout),
                ReapPumpAsync(_stderrPump, () => CloseQuietly(process, standardError: true), PumpReapTimeout))
                .ConfigureAwait(false);
            if (!reaped.All(static done => done))
            {
                _diagnostics.Enqueue("core_reader_abandoned");
            }

            var closed = new IOException("El motor local se cerró.");
            _helloCompletion?.TrySetException(closed);
            FailPending(closed);

            if (sidecar is not null)
            {
                await sidecar.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                process?.Dispose();
            }

            _process = null;
            _pumpCancellation?.Dispose();
            _pumpCancellation = null;
            _stdoutPump = null;
            _stderrPump = null;
            _helloCompletion = null;
            _applicationCatalog = null;
            _gameCatalog = null;
            _started = false;
        }
    }

    private void OnProcessExited(object? sender, EventArgs eventArgs)
    {
        if (_disposed || !_started)
        {
            return;
        }

        SignalDisconnected(new IOException("El motor local terminó inesperadamente."));
    }

    private void SignalDisconnected(Exception exception)
    {
        _ready = false;
        _helloCompletion?.TrySetException(exception);
        FailPending(exception);
        if (Interlocked.Exchange(ref _disconnectSignaled, 1) == 0)
        {
            WriteDisconnectReport(exception);
            Disconnected?.Invoke();
        }
    }

    // Al máximo (notebook, engine_no_answer): a call cut by a disconnect said only «engine_no_answer», whether the
    // core ended, closed its channel or wrote a line the protocol refuses; the core's stderr stayed in memory. With
    // the shell trace on (BAXY_APP_TRACE), why it ended goes beside the trace; nothing else changes.
    private void WriteDisconnectReport(Exception exception)
    {
        string? trace = Environment.GetEnvironmentVariable(ShellTrace.PathEnvironmentVariable);
        if (_disposed || string.IsNullOrWhiteSpace(trace))  // the shell closing it is no disconnect to explain
        {
            return;
        }

        try
        {
            int? exitCode = null;
            if (_process is { HasExited: true } ended)
            {
                exitCode = ended.ExitCode;
            }

            string report = DisconnectReport(DateTimeOffset.Now, exception, exitCode, _diagnostics.ToArray());
            string folder = Path.GetDirectoryName(Path.GetFullPath(trace)) ?? ".";
            File.AppendAllText(Path.Combine(folder, "core-disconnect.jsonl"), report + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException or Win32Exception)
        {
            _diagnostics.Enqueue("disconnect_report_failed");
        }
    }

    internal static string DisconnectReport(
        DateTimeOffset at,
        Exception exception,
        int? exitCode,
        IReadOnlyList<string> stderr) =>
        JsonSerializer.Serialize(new
        {
            at = at.ToString("O"),
            exception = exception.GetType().Name,
            message = exception.Message,
            exitCode,
            stderr,
        });

    private void FailPending(Exception exception)
    {
        foreach (var pending in _pending.Values)
        {
            pending.Completion.TrySetException(exception);
        }
    }

    private static string ResolveCoreExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "baxy-core.exe"),
            Path.Combine(AppContext.BaseDirectory, "core", "baxy-core.exe"),
        };

        foreach (var candidate in candidates)
        {
            var fullPath = Path.GetFullPath(candidate);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        throw new FileNotFoundException("No se encontró baxy-core.exe junto a la aplicación.");
    }

    internal static bool SupportsInteractiveOperations(ProtocolHello hello)
    {
        ArgumentNullException.ThrowIfNull(hello);
        if (hello.Capabilities.Count != RequiredInteractiveOperations.Length)
        {
            return false;
        }

        for (int index = 0; index < RequiredInteractiveOperations.Length; index++)
        {
            OperationDescriptor required = RequiredInteractiveOperations[index];
            OperationDescriptor supplied = hello.Capabilities[index];
            if (!string.Equals(supplied.Name, required.Name, StringComparison.Ordinal)
                || !string.Equals(supplied.Risk, required.Risk, StringComparison.Ordinal)
                || !string.Equals(
                    supplied.ArgumentsSchema.GetRawText(),
                    required.ArgumentsSchema.GetRawText(),
                    StringComparison.Ordinal)
                || !string.Equals(
                    supplied.VerifierContractId,
                    required.VerifierContractId,
                    StringComparison.Ordinal)
                || !string.Equals(
                    supplied.Description,
                    required.Description,
                    StringComparison.Ordinal)
                || !(supplied.Effects ?? []).SequenceEqual(required.Effects ?? [], StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// How long a call is waited for before the margin starts: the caller's time, or the catalog's budget for an
    /// operation whose provider takes longer (al máximo, flujos: every call had 30 + 70 s, and a PDF or Spotify call near
    /// its own 85-90 s budget took the engine down with it, mpv, window ids and provenance included).
    /// </summary>
    internal static TimeSpan ResponseBudget(string operation, TimeSpan timeout) =>
        ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor)
            && descriptor.Budget is { } budget && budget > timeout
                ? budget
                : timeout;

    internal TimeoutException DisconnectForResponseTimeout()
    {
        var exception = new TimeoutException("El motor local agotó el tiempo de respuesta.");
        SignalDisconnected(exception);
        return exception;
    }

    internal async Task<OperationResponse> AwaitResponseWithReconciliationAsync(
        Task<OperationResponse> responseTask,
        TimeSpan responseTimeout,
        TimeSpan reconciliationTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(responseTask);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(responseTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            reconciliationTimeout,
            TimeSpan.Zero);

        using (var responseCancellation = new CancellationTokenSource(responseTimeout))
        using (var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            responseCancellation.Token))
        {
            try
            {
                return await responseTask.WaitAsync(linkedCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                responseCancellation.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                // Keep the exact request registered with the stdout pump.
                // Providers can legitimately exceed the first-response budget
                // (ResponseBudget); a durable terminal response must win over a
                // timeout while the margin keeps the wait bounded.
            }
        }

        using var reconciliationCancellation =
            new CancellationTokenSource(reconciliationTimeout);
        using var reconciliationLinked =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                reconciliationCancellation.Token);
        try
        {
            return await responseTask.WaitAsync(reconciliationLinked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            reconciliationCancellation.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            throw DisconnectForResponseTimeout();
        }
    }

    // Observes a pump within a bound (LocalJsonlSidecarProcess.ReapPumpWithinAsync); a pump failure is observed and
    // never prevents closing the Job Object and the child process. False when the reader was left behind.
    internal static Task<bool> ReapPumpAsync(Task? pump, Action close, TimeSpan timeout) =>
        pump is null ? Task.FromResult(true) : LocalJsonlSidecarProcess.ReapPumpWithinAsync(pump, close, timeout);

    private static void CloseQuietly(Process? process, bool standardError)
    {
        try
        {
            (standardError ? process?.StandardError : process?.StandardOutput)?.Close();
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or IOException or ObjectDisposedException)
        {
        }
    }

    private sealed class PendingResponse(string missionId, string invocationId)
    {
        public string MissionId { get; } = missionId;

        public string InvocationId { get; } = invocationId;

        public TaskCompletionSource<OperationResponse> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static class ForegroundPermission
    {
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AllowSetForegroundWindow(uint processId);
    }

}

/// <summary>The core ended before its hello because the data profile cannot be read or authenticated by this Windows
/// account (<see cref="CoreExitCodes.ProfileUnreadable"/>): terminal until the person decides.</summary>
internal sealed class CoreProfileUnreadableException()
    : IOException("Los datos locales de BAXY no se pueden leer ni autenticar con esta cuenta de Windows.");
