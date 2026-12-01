using System.Runtime.InteropServices;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices.Marshalling;
using System.Security.Cryptography;
using System.Text;
using Baxy.Contracts;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.SystemStatus;

namespace Baxy.Providers.Windows.Audio;

internal interface IWindowsAudioEndpoint : IDisposable
{
    string EndpointId { get; }

    string? ReadDisplayName();

    float ReadVolumeScalar();

    bool ReadMuted();

    void SetVolumeScalar(float scalar, Guid eventContext);

    void SetMuted(bool muted, Guid eventContext);
}

internal interface IWindowsAudioPlatform
{
    DateTimeOffset UtcNow { get; }

    IWindowsAudioEndpoint OpenDefaultOutput();
}

internal sealed class AudioPlatformException : Exception
{
    public AudioPlatformException(string errorCode)
        : base("The Windows audio endpoint operation failed.")
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}

internal static class AudioEndpointIdentity
{
    private const int MaximumEndpointIdUtf8Bytes = 8 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string Hash(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)
            || endpointId.Any(static character => character == '\0')
            || StrictUtf8.GetByteCount(endpointId) > MaximumEndpointIdUtf8Bytes)
        {
            throw new AudioPlatformException(AudioControlErrorCodes.EndpointUnavailable);
        }

        return Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(endpointId)));
    }
}

internal sealed partial class WindowsCoreAudioPlatform : IWindowsAudioPlatform
{
    private const uint ClsctxAll = 0x17;
    private const uint CoinitMultithreaded = 0;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const int ENotFound = unchecked((int)0x80070490);
    private const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    private const int AudclntEServiceNotRunning = unchecked((int)0x88890010);
    private const int EDataFlowRender = 0;
    private const int EDataFlowCapture = 1;
    private const int ERoleMultimedia = 1;

    private static readonly Guid ClsidMmDeviceEnumerator =
        new("bcde0395-e52f-467c-8e3d-c4579291692e");
    private static readonly Guid IidMmDeviceEnumerator =
        new("a95664d2-9614-4f35-a746-de8db63617e6");
    private static readonly Guid IidAudioEndpointVolume =
        new("5cdf2c82-841e-4546-9722-0cf74078229a");
    private static readonly StrategyBasedComWrappers ComWrappers = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public IWindowsAudioEndpoint OpenDefaultOutput() =>
        OpenDefaultEndpoint(EDataFlowRender, AudioControlErrorCodes.NoDefaultOutput);

    internal static IWindowsAudioEndpoint OpenDefaultInput() =>
        OpenDefaultEndpoint(EDataFlowCapture, AudioControlErrorCodes.NoDefaultInput);

    private static WindowsCoreAudioEndpoint OpenDefaultEndpoint(
        int dataFlow,
        string missingEndpointError)
    {
        ComInitialization initialization = InitializeCom();
        IDisposable? enumeratorLease = null;
        IDisposable? deviceLease = null;
        IDisposable? volumeLease = null;
        try
        {
            int result = CoCreateInstance(
                in ClsidMmDeviceEnumerator,
                0,
                ClsctxAll,
                in IidMmDeviceEnumerator,
                out nint enumeratorPointer);
            ReleaseOnFailure(result, enumeratorPointer);
            ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
            IMmDeviceEnumerator enumerator = WrapUnique<IMmDeviceEnumerator>(
                enumeratorPointer,
                out enumeratorLease);

            result = enumerator.GetDefaultAudioEndpoint(
                dataFlow,
                ERoleMultimedia,
                out nint devicePointer);
            ReleaseOnFailure(result, devicePointer);
            ThrowForHResult(result, missingEndpointError);
            IMmDevice device = WrapUnique<IMmDevice>(devicePointer, out deviceLease);

            string endpointId = ReadEndpointId(device);
            result = device.Activate(
                in IidAudioEndpointVolume,
                ClsctxAll,
                0,
                out nint volumePointer);
            ReleaseOnFailure(result, volumePointer);
            ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
            IAudioEndpointVolume volume = WrapUnique<IAudioEndpointVolume>(
                volumePointer,
                out volumeLease);

            WindowsCoreAudioEndpoint endpoint = new(
                endpointId,
                device,
                volume,
                volumeLease,
                deviceLease,
                enumeratorLease,
                initialization);
            volumeLease = null;
            deviceLease = null;
            enumeratorLease = null;
            initialization = default;
            return endpoint;
        }
        catch
        {
            volumeLease?.Dispose();
            deviceLease?.Dispose();
            enumeratorLease?.Dispose();
            initialization.Dispose();
            throw;
        }
    }

    private static ComInitialization InitializeCom()
    {
        int result = CoInitializeEx(0, CoinitMultithreaded);
        if (result < 0 && result != RpcEChangedMode)
        {
            ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
        }

        return new ComInitialization(result is 0 or SFalse);
    }

    private static unsafe string ReadEndpointId(IMmDevice device)
    {
        int result = device.GetId(out nint pointer);
        if (result < 0 && pointer != 0)
        {
            CoTaskMemFree(pointer);
        }

        ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
        if (pointer == 0)
        {
            throw new AudioPlatformException(AudioControlErrorCodes.EndpointUnavailable);
        }

        try
        {
            string endpointId = new((char*)pointer);
            _ = AudioEndpointIdentity.Hash(endpointId);
            return endpointId;
        }
        finally
        {
            CoTaskMemFree(pointer);
        }
    }

    private static T WrapUnique<T>(nint pointer, out IDisposable lease)
        where T : class
    {
        if (pointer == 0)
        {
            throw new AudioPlatformException(AudioControlErrorCodes.EndpointUnavailable);
        }

        object wrapper;
        try
        {
            wrapper = ComWrappers.GetOrCreateObjectForComInstance(
                pointer,
                CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            ReleaseIUnknown(pointer);
        }

        if (wrapper is not T typed || wrapper is not ComObject comObject)
        {
            (wrapper as ComObject)?.FinalRelease();
            throw new AudioPlatformException(AudioControlErrorCodes.EndpointUnavailable);
        }

        lease = new ComObjectLease(comObject);
        return typed;
    }

    private static unsafe string? ReadEndpointDisplayName(IMmDevice device)
    {
        // Core Audio exposes the endpoint label through a read-only property
        // store. It is display data, separate from the private endpoint ID.
        int result = device.OpenPropertyStore(0, out nint storePointer);
        ReleaseOnFailure(result, storePointer);
        ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
        IAudioPropertyStore store = WrapUnique<IAudioPropertyStore>(storePointer, out IDisposable lease);
        using (lease)
        {
            AudioPropertyKey key = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
            // PROPVARIANT occupies 24 bytes on 64-bit Windows (16 on 32-bit).
            // Allocate the larger size with native alignment; VT_LPWSTR's
            // pointer is at byte offset 8 on both architectures.
            ulong* value = stackalloc ulong[3];
            new Span<ulong>(value, 3).Clear();
            try
            {
                result = store.GetValue(in key, (nint)value);
                ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
                ushort variantType = *(ushort*)value;
                if (variantType == 0)
                {
                    return null; // S_OK + VT_EMPTY means the property is absent.
                }

                if (variantType != 31)
                {
                    throw new AudioPlatformException(AudioControlErrorCodes.EndpointUnavailable);
                }

                nint textPointer = *(nint*)((byte*)value + 8);
                string? name = textPointer == 0 ? null : Marshal.PtrToStringUni(textPointer);
                return string.IsNullOrWhiteSpace(name) || name.Length > 512 || name.Any(char.IsControl)
                    ? null
                    : name;
            }
            finally
            {
                _ = PropVariantClear((nint)value);
            }
        }
    }

    private static unsafe void ReleaseIUnknown(nint pointer)
    {
        nint vtable = *(nint*)pointer;
        nint releasePointer = *((nint*)vtable + 2);
        delegate* unmanaged[Stdcall]<nint, uint> release =
            (delegate* unmanaged[Stdcall]<nint, uint>)releasePointer;
        _ = release(pointer);
    }

    private static void ReleaseOnFailure(int result, nint pointer)
    {
        if (result < 0 && pointer != 0)
        {
            ReleaseIUnknown(pointer);
        }
    }

    private sealed class ComObjectLease(ComObject comObject) : IDisposable
    {
        private ComObject? _comObject = comObject;

        public void Dispose()
        {
            ComObject? current = Interlocked.Exchange(ref _comObject, null);
            current?.FinalRelease();
        }
    }

    private static void ThrowForHResult(int result, string fallbackErrorCode)
    {
        if (result >= 0)
        {
            return;
        }

        string errorCode = result switch
        {
            ENotFound => fallbackErrorCode,
            AudclntEServiceNotRunning => AudioControlErrorCodes.AudioServiceUnavailable,
            AudclntEDeviceInvalidated => AudioControlErrorCodes.EndpointUnavailable,
            _ => fallbackErrorCode,
        };
        throw new AudioPlatformException(errorCode);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial int PropVariantClear(nint value);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid classId,
        nint outer,
        uint classContext,
        in Guid interfaceId,
        out nint instance);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint pointer);

    private struct ComInitialization(bool uninitialize) : IDisposable
    {
        private bool _uninitialize = uninitialize;

        public void Dispose()
        {
            if (_uninitialize)
            {
                _uninitialize = false;
                CoUninitialize();
            }
        }
    }

    private sealed class WindowsCoreAudioEndpoint(
        string endpointId,
        IMmDevice device,
        IAudioEndpointVolume volume,
        IDisposable volumeLease,
        IDisposable deviceLease,
        IDisposable enumeratorLease,
        ComInitialization initialization) : IWindowsAudioEndpoint
    {
        private IDisposable? _volumeLease = volumeLease;
        private IDisposable? _deviceLease = deviceLease;
        private IDisposable? _enumeratorLease = enumeratorLease;
        private ComInitialization _initialization = initialization;

        public string EndpointId { get; } = endpointId;

        public string? ReadDisplayName()
        {
            ObjectDisposedException.ThrowIf(_deviceLease is null, this);
            return ReadEndpointDisplayName(device);
        }

        public float ReadVolumeScalar()
        {
            ObjectDisposedException.ThrowIf(_volumeLease is null, this);
            int result = volume.GetMasterVolumeLevelScalar(out float scalar);
            ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
            if (!float.IsFinite(scalar) || scalar is < 0f or > 1f)
            {
                throw new AudioPlatformException(AudioControlErrorCodes.EndpointUnavailable);
            }

            return scalar;
        }

        public bool ReadMuted()
        {
            ObjectDisposedException.ThrowIf(_volumeLease is null, this);
            int result = volume.GetMute(out int muted);
            ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
            if (muted is not (0 or 1))
            {
                throw new AudioPlatformException(AudioControlErrorCodes.EndpointUnavailable);
            }

            return muted != 0;
        }

        public void SetVolumeScalar(float scalar, Guid eventContext)
        {
            ObjectDisposedException.ThrowIf(_volumeLease is null, this);
            if (!float.IsFinite(scalar) || scalar is < 0f or > 1f)
            {
                throw new ArgumentOutOfRangeException(nameof(scalar));
            }

            int result = volume.SetMasterVolumeLevelScalar(scalar, in eventContext);
            ThrowForHResult(result, AudioControlErrorCodes.OperationFailed);
        }

        public void SetMuted(bool muted, Guid eventContext)
        {
            ObjectDisposedException.ThrowIf(_volumeLease is null, this);
            int result = volume.SetMute(muted ? 1 : 0, in eventContext);
            ThrowForHResult(result, AudioControlErrorCodes.OperationFailed);
        }

        public void Dispose()
        {
            IDisposable? currentVolume = Interlocked.Exchange(ref _volumeLease, null);
            IDisposable? currentDevice = Interlocked.Exchange(ref _deviceLease, null);
            IDisposable? currentEnumerator = Interlocked.Exchange(ref _enumeratorLease, null);
            currentVolume?.Dispose();
            currentDevice?.Dispose();
            currentEnumerator?.Dispose();
            _initialization.Dispose();
        }
    }
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("a95664d2-9614-4f35-a746-de8db63617e6")]
internal partial interface IMmDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(int dataFlow, uint stateMask, out nint devices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(int dataFlow, int role, out nint endpoint);

    [PreserveSig]
    int GetDevice(nint endpointId, out nint device);

    [PreserveSig]
    int RegisterEndpointNotificationCallback(nint callback);

    [PreserveSig]
    int UnregisterEndpointNotificationCallback(nint callback);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("d666063f-1587-4e43-81f1-b948e807363f")]
internal partial interface IMmDevice
{
    [PreserveSig]
    int Activate(
        in Guid interfaceId,
        uint classContext,
        nint activationParameters,
        out nint instance);

    [PreserveSig]
    int OpenPropertyStore(uint accessMode, out nint propertyStore);

    [PreserveSig]
    int GetId(out nint endpointId);

    [PreserveSig]
    int GetState(out uint state);
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct AudioPropertyKey(Guid formatId, uint propertyId)
{
    public readonly Guid FormatId = formatId;
    public readonly uint PropertyId = propertyId;
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
internal partial interface IAudioPropertyStore
{
    [PreserveSig]
    int GetCount(out uint count);

    [PreserveSig]
    int GetAt(uint index, out AudioPropertyKey key);

    [PreserveSig]
    int GetValue(in AudioPropertyKey key, nint value);

    [PreserveSig]
    int SetValue(in AudioPropertyKey key, nint value);

    [PreserveSig]
    int Commit();
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("5cdf2c82-841e-4546-9722-0cf74078229a")]
internal partial interface IAudioEndpointVolume
{
    [PreserveSig]
    int RegisterControlChangeNotify(nint callback);

    [PreserveSig]
    int UnregisterControlChangeNotify(nint callback);

    [PreserveSig]
    int GetChannelCount(out uint channelCount);

    [PreserveSig]
    int SetMasterVolumeLevel(float levelDb, in Guid eventContext);

    [PreserveSig]
    int SetMasterVolumeLevelScalar(float scalar, in Guid eventContext);

    [PreserveSig]
    int GetMasterVolumeLevel(out float levelDb);

    [PreserveSig]
    int GetMasterVolumeLevelScalar(out float scalar);

    [PreserveSig]
    int SetChannelVolumeLevel(uint channel, float levelDb, in Guid eventContext);

    [PreserveSig]
    int SetChannelVolumeLevelScalar(uint channel, float scalar, in Guid eventContext);

    [PreserveSig]
    int GetChannelVolumeLevel(uint channel, out float levelDb);

    [PreserveSig]
    int GetChannelVolumeLevelScalar(uint channel, out float scalar);

    [PreserveSig]
    int SetMute(int muted, in Guid eventContext);

    [PreserveSig]
    int GetMute(out int muted);

    [PreserveSig]
    int GetVolumeStepInfo(out uint step, out uint stepCount);

    [PreserveSig]
    int VolumeStepUp(in Guid eventContext);

    [PreserveSig]
    int VolumeStepDown(in Guid eventContext);

    [PreserveSig]
    int QueryHardwareSupport(out uint hardwareSupportMask);

    [PreserveSig]
    int GetVolumeRange(out float minimumDb, out float maximumDb, out float incrementDb);
}

/// <summary>
/// AUDIO1787 «subí el volumen de spotify»: one application's audio sessions on the
/// default output endpoint, adjusted together and re-read (Core Audio session
/// volumes, the per-app sliders of the Windows volume mixer). Changed (round A): some session's level read back
/// differs from its own level before. The levels are the loudest session's, so they can stay equal while a quieter
/// session moved (sessions at 40 and 20 set to 40: only the second one changes).
/// </summary>
internal sealed record ApplicationSessionAdjustment(
    string ProcessName,
    int SessionCount,
    int BaselineLevel,
    int Level,
    bool Muted,
    string EndpointId,
    bool Changed,
    IReadOnlyList<ApplicationSessionProcess>? Processes = null);

/// <summary>
/// W3 (R6-3: «discord y spotify» muted both and the receipt named only Discord): one process whose sessions a call
/// changed, with its session count and whether every one of them was muted when read after.
/// </summary>
internal sealed record ApplicationSessionProcess(string ProcessName, int SessionCount, bool Muted);

/// <summary>
/// Uso 81: an application with an audio session on the default output: its process name (what app takes) and the name
/// Windows shows for it (the session's display name or its executable's description), null when it has none.
/// </summary>
internal sealed record AudioSessionProgram(string Process, string? Name);

internal sealed partial class WindowsCoreAudioPlatform
{
    private static readonly Guid IidAudioSessionManager2 =
        new("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f");
    private static readonly Guid IidAudioSessionControl2 =
        new("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d");
    private static readonly Guid IidSimpleAudioVolume =
        new("87ce5498-68d6-44e5-9215-6da47ef883d8");

    /// <summary>
    /// Adjust every audio session that belongs to the named application by a
    /// signed percentage delta from its own current level; null when the
    /// application has no audio session on the default output.
    /// </summary>
    /// <summary>
    /// Fase 8 (D18) audio.app.volume.set: every session of the application is set to
    /// one absolute level (0–100), paused sessions included; same post-read as the
    /// relative adjustment.
    /// </summary>
    internal static ApplicationSessionAdjustment? SetApplicationSessions(
        string applicationName,
        int level,
        Func<CancellationToken>? beforeEffect = null,
        CancellationToken cancellationToken = default) =>
        AdjustApplicationSessions(applicationName, 0, beforeEffect, Math.Clamp(level, 0, 100), cancellationToken);

    internal static ApplicationSessionAdjustment? AdjustApplicationSessions(
        string applicationName,
        int delta,
        Func<CancellationToken>? beforeEffect = null,
        CancellationToken cancellationToken = default) =>
        AdjustApplicationSessions(applicationName, delta, beforeEffect, null, cancellationToken);

    /// <summary>
    /// W2 audio.mute with scope app: every session of the application gets the same muting state (the per-session mute
    /// of the volume mixer, ISimpleAudioVolume::SetMute), its levels untouched; null when the application has no audio
    /// session on the default output, so nothing is muted. Muted is the state read after.
    /// </summary>
    internal static ApplicationSessionAdjustment? MuteApplicationSessions(
        string applicationName,
        bool muted,
        Func<CancellationToken>? beforeEffect = null,
        CancellationToken cancellationToken = default) =>
        WithDefaultOutputSessions((sessions, endpointId) => AdjustMatchingSessions(
            sessions,
            applicationName,
            0,
            endpointId,
            beforeEffect,
            null,
            muted,
            cancellationToken));

    private static ApplicationSessionAdjustment? AdjustApplicationSessions(
        string applicationName,
        int delta,
        Func<CancellationToken>? beforeEffect,
        int? absoluteLevel,
        CancellationToken cancellationToken) =>
        WithDefaultOutputSessions((sessions, endpointId) => AdjustMatchingSessions(
            sessions,
            applicationName,
            delta,
            endpointId,
            beforeEffect,
            absoluteLevel,
            null,
            cancellationToken));

    /// <summary>
    /// Renew al máximo (auditoría de flujos): the applications with an audio session on the default output (the system
    /// sounds session left out), in the enumerator's order; a read only. Uso 81: each with the name Windows shows for it
    /// (<see cref="SessionShownName"/>).
    /// </summary>
    internal static IReadOnlyList<AudioSessionProgram> ApplicationSessionPrograms() =>
        WithDefaultOutputSessions(static (sessions, _) =>
        {
            ThrowForHResult(sessions.GetCount(out int count), AudioControlErrorCodes.EndpointUnavailable);
            var names = new List<AudioSessionProgram>();
            for (int index = 0; index < count; index++)
            {
                int result = sessions.GetSession(index, out nint sessionPointer);
                ReleaseOnFailure(result, sessionPointer);
                if (result < 0 || sessionPointer == 0)
                {
                    continue;
                }

                nint controlPointer;
                try
                {
                    if (Marshal.QueryInterface(sessionPointer, in IidAudioSessionControl2, out controlPointer) < 0)
                    {
                        continue;
                    }
                }
                finally
                {
                    ReleaseIUnknown(sessionPointer);
                }

                IAudioSessionControl2 control = WrapUnique<IAudioSessionControl2>(controlPointer, out IDisposable lease);
                using (lease)
                {
                    // S_OK from IsSystemSoundsSession: the system sounds session belongs to no application.
                    if (control.IsSystemSoundsSession() != 0
                        && control.GetProcessId(out uint processId) >= 0 && processId != 0
                        && ProcessNameOf(processId) is { } processName)
                    {
                        names.Add(new AudioSessionProgram(processName, SessionShownName(control, processId)));
                    }
                }
            }

            return (IReadOnlyList<AudioSessionProgram>)names;
        });

    // MSES1 (LIMITES fila 1): AudioSessionStateActive (audiosessiontypes.h): the session has a stream running.
    private const int AudioSessionStateActive = 1;
    // MSES1: the peak meter is read this many times, this far apart: a sound with a short silence still reads as sound
    // (MED3 R1 read 4 times 50 ms apart: 0.2 s on a laptop with nothing sounding).
    private const int SoundingReads = 4;
    private static readonly TimeSpan SoundingReadInterval = TimeSpan.FromMilliseconds(50);
    private static readonly Guid IidAudioMeterInformation =
        new("c02216f6-8c67-4b5b-9d00-d008e73e0064");

    /// <summary>
    /// MSES1 (LIMITES fila 1; MED3 punto 1b): the applications whose audio session on the default output sounds now: the
    /// session is active and its peak meter (IAudioMeterInformation, asked of the session's control) reads above zero in
    /// one of <see cref="SoundingReads"/> reads. The system sounds session and this process's own are left out. A read
    /// only; each with the name Windows shows for it, as <see cref="ApplicationSessionPrograms"/>.
    /// </summary>
    internal static IReadOnlyList<AudioSessionProgram> SoundingApplicationPrograms() =>
        OutsideBaxy(SoundingSessions(), BaxyProcessIds(Environment.ProcessId, WindowsModelResourceReader.ProcessParents()));

    /// <summary>
    /// MSES2 (RVL14 A-3): the sounding sessions without BAXY's own. BAXY's voice leaves through the mind's Python process,
    /// not through the .NET one, so excluding this process alone left the voice of BAXY counted as «something sounds».
    /// <paramref name="baxy"/> are the process ids of BAXY (<see cref="BaxyProcessIds"/>).
    /// </summary>
    internal static IReadOnlyList<AudioSessionProgram> OutsideBaxy(
        IReadOnlyList<(uint ProcessId, AudioSessionProgram Program)> sounding, IReadOnlySet<uint> baxy) =>
        sounding.Where(item => !baxy.Contains(item.ProcessId)).Select(static item => item.Program).ToArray();

    /// <summary>
    /// The process ids that are BAXY's, given the process table (process id → parent id). This process is the core, which
    /// the App started; the App also started the mind, whose Python process speaks (<c>voice_output.py</c>), so BAXY's
    /// tree is this process, its parent (the App) and the subtrees of the parent's other children (the mind and what it
    /// started). MSES3 (RVL24 B1): what this process starts is not BAXY's: it opens applications for the person (a video
    /// with its associated application, the browser with its UIA flag), and those must still count as what sounds. With no
    /// parent in the table (it ended, or is not readable) it is this process alone. I171 (A3 of RVL26): Windows keeps a
    /// process's parent id after that parent ended, and ids are reused soon, so a process is taken for a child only if it
    /// started after the process now holding its parent's id (the usual check of a process table): a program of the
    /// person whose old parent's id is now BAXY's is not BAXY's, and a parent that started after this process is not
    /// the App that started it.
    /// </summary>
    internal static IReadOnlySet<uint> BaxyProcessIds(
        int ownId, IReadOnlyDictionary<int, (int Parent, DateTime Started)> parentOf)
    {
        bool ChildOf(int id, int parent) =>
            parentOf.TryGetValue(id, out (int Parent, DateTime Started) child) && child.Parent == parent
            && parentOf.TryGetValue(parent, out (int Parent, DateTime Started) of) && of.Started <= child.Started;

        int root = parentOf.TryGetValue(ownId, out (int Parent, DateTime Started) own) && ChildOf(ownId, own.Parent)
            ? own.Parent
            : ownId;
        var tree = new HashSet<int> { root, ownId };
        var queue = new Queue<int>(tree);
        while (queue.TryDequeue(out int next))
        {
            if (next == ownId)
            {
                continue;
            }

            foreach (int id in parentOf.Keys)
            {
                if (id != ownId && ChildOf(id, next) && tree.Add(id))
                {
                    queue.Enqueue(id);
                }
            }
        }

        return tree.Select(static id => (uint)id).ToHashSet();
    }

    /// <summary>
    /// RVW15 (D1): the program of a session of the default output that may sound, or null for the system sounds and for a
    /// session that is not active. A session whose process cannot be named (it ended, or Windows will not say) is kept, with
    /// no process name and no shown name: it sounds all the same, and an empty list must mean that nothing sounds
    /// («not_read» is what the key's receipt says when only such a session sounds, WriteSound).
    /// </summary>
    internal static AudioSessionProgram? SoundingProgram(
        bool isSystemSounds, bool active, Func<string?> processName, Func<string?> shownName) =>
        isSystemSounds || !active ? null
        : processName() is not { } name ? new AudioSessionProgram(string.Empty, null)
        : new AudioSessionProgram(name, shownName());

    private static IReadOnlyList<(uint ProcessId, AudioSessionProgram Program)> SoundingSessions() =>
        WithDefaultOutputSessions(static (sessions, _) =>
        {
            ThrowForHResult(sessions.GetCount(out int count), AudioControlErrorCodes.EndpointUnavailable);
            var meters = new List<(IAudioMeterInformation Meter, IDisposable Lease, uint ProcessId, AudioSessionProgram Program)>();
            try
            {
                for (int index = 0; index < count; index++)
                {
                    int result = sessions.GetSession(index, out nint sessionPointer);
                    ReleaseOnFailure(result, sessionPointer);
                    if (result < 0 || sessionPointer == 0)
                    {
                        continue;
                    }

                    nint controlPointer;
                    nint meterPointer = 0;
                    try
                    {
                        if (Marshal.QueryInterface(sessionPointer, in IidAudioSessionControl2, out controlPointer) < 0)
                        {
                            continue;
                        }

                        if (Marshal.QueryInterface(sessionPointer, in IidAudioMeterInformation, out meterPointer) < 0)
                        {
                            meterPointer = 0;
                        }
                    }
                    finally
                    {
                        ReleaseIUnknown(sessionPointer);
                    }

                    AudioSessionProgram? program = null;
                    uint sessionProcess = 0;
                    IAudioSessionControl2 control = WrapUnique<IAudioSessionControl2>(controlPointer, out IDisposable lease);
                    using (lease)
                    {
                        // A process id that cannot be read, or is 0, is a session with no process name (SoundingProgram).
                        uint processId = control.GetProcessId(out uint read) >= 0 ? read : 0;
                        if (control.GetState(out int state) >= 0
                            && SoundingProgram(control.IsSystemSoundsSession() == 0, state == AudioSessionStateActive,
                                () => processId != 0 ? ProcessNameOf(processId) : null,
                                () => SessionShownName(control, processId)) is { } found)
                        {
                            program = found;
                            sessionProcess = processId;
                        }
                    }

                    if (meterPointer == 0)
                    {
                        continue;
                    }

                    if (program is null)
                    {
                        ReleaseIUnknown(meterPointer);
                        continue;
                    }

                    IAudioMeterInformation meter = WrapUnique<IAudioMeterInformation>(meterPointer, out IDisposable meterLease);
                    meters.Add((meter, meterLease, sessionProcess, program));
                }

                var peaks = meters.Select(static _ => new List<float>(SoundingReads)).ToArray();
                for (int read = 0; read < SoundingReads && meters.Count > 0; read++)
                {
                    if (read > 0)
                    {
                        Thread.Sleep(SoundingReadInterval);
                    }

                    for (int index = 0; index < meters.Count; index++)
                    {
                        if (meters[index].Meter.GetPeakValue(out float peak) >= 0)
                        {
                            peaks[index].Add(peak);
                        }
                    }
                }

                return (IReadOnlyList<(uint ProcessId, AudioSessionProgram Program)>)meters
                    .Where((_, index) => Sounds(peaks[index]))
                    .Select(static item => (item.ProcessId, item.Program))
                    .ToArray();
            }
            finally
            {
                foreach ((IAudioMeterInformation Meter, IDisposable Lease, uint ProcessId, AudioSessionProgram Program) item in meters)
                {
                    item.Lease.Dispose();
                }
            }
        });

    /// <summary>MSES1: an active session sounds when one of its peak reads is above zero (silence reads exactly 0).</summary>
    internal static bool Sounds(IReadOnlyList<float> peaks) => peaks.Any(static peak => peak > 0f);

    /// <summary>
    /// Uso 81: the name Windows shows for a session's application: the session's own display name
    /// (IAudioSessionControl::GetDisplayName, set by the application; an indirect «@dll,-id» resource string is left
    /// out), else its executable's description (the product name the volume mixer shows for it); null when neither.
    /// </summary>
    private static string? SessionShownName(IAudioSessionControl2 control, uint processId)
    {
        string? display = null;
        int result = control.GetDisplayName(out nint pointer);
        if (pointer != 0)
        {
            try
            {
                display = result >= 0 ? Marshal.PtrToStringUni(pointer) : null;
            }
            finally
            {
                CoTaskMemFree(pointer);
            }
        }

        if (!string.IsNullOrWhiteSpace(display) && !display.StartsWith('@'))
            return ShownName(display);
        return ShownName(External.VisibleControlSurface.ProcessDescription(processId))
            ?? AppsFolderName(External.VisibleControlSurface.PackagedApplication(processId));
    }

    /// <summary>
    /// Encargo 82 (vivo del 81): the name Windows shows for a packaged application, the one the person says: its item in
    /// the Apps folder (shell:AppsFolder\&lt;application id&gt;, Microsoft Learn «Find the Application User Model ID»), read
    /// as the shell reads it. Such an application's executable has no description and its session no name. Null when the
    /// process is not packaged or the shell does not know it.
    /// </summary>
    internal static string? AppsFolderName(string applicationId)
    {
        const int NormalDisplay = 0; // SIGDN_NORMALDISPLAY
        if (string.IsNullOrWhiteSpace(applicationId))
            return null;
        Guid item = typeof(IShellItem).GUID;
        if (SHCreateItemFromParsingName("shell:AppsFolder\\" + applicationId, 0, in item, out nint pointer) < 0 || pointer == 0)
            return null;
        IShellItem shell = WrapUnique<IShellItem>(pointer, out IDisposable lease);
        using (lease)
        {
            if (shell.GetDisplayName(NormalDisplay, out nint name) < 0 || name == 0)
                return null;
            try
            {
                return ShownName(Marshal.PtrToStringUni(name));
            }
            finally
            {
                CoTaskMemFree(name);
            }
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string path, nint bindContext, in Guid interfaceId, out nint item);

    /// <summary>
    /// Uso 81 (privacy review): a name the application itself writes, as the model may read it: no control characters,
    /// at most 64 characters; null when nothing is left.
    /// </summary>
    internal static string? ShownName(string? name)
    {
        string clean = new string([.. (name ?? string.Empty).Where(static character => !char.IsControl(character))]).Trim();
        if (clean.Length > 64)
            clean = clean[..(char.IsHighSurrogate(clean[63]) ? 63 : 64)].TrimEnd();
        return clean.Length == 0 ? null : clean;
    }

    private static T WithDefaultOutputSessions<T>(Func<IAudioSessionEnumerator, string, T> use)
    {
        using ComInitialization initialization = InitializeCom();
        int result = CoCreateInstance(
            in ClsidMmDeviceEnumerator,
            0,
            ClsctxAll,
            in IidMmDeviceEnumerator,
            out nint enumeratorPointer);
        ReleaseOnFailure(result, enumeratorPointer);
        ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
        IMmDeviceEnumerator enumerator = WrapUnique<IMmDeviceEnumerator>(
            enumeratorPointer,
            out IDisposable enumeratorLease);
        using (enumeratorLease)
        {
            result = enumerator.GetDefaultAudioEndpoint(
                EDataFlowRender,
                ERoleMultimedia,
                out nint devicePointer);
            ReleaseOnFailure(result, devicePointer);
            ThrowForHResult(result, AudioControlErrorCodes.NoDefaultOutput);
            IMmDevice device = WrapUnique<IMmDevice>(devicePointer, out IDisposable deviceLease);
            using (deviceLease)
            {
                string endpointId = ReadEndpointId(device);
                result = device.Activate(
                    in IidAudioSessionManager2,
                    ClsctxAll,
                    0,
                    out nint managerPointer);
                ReleaseOnFailure(result, managerPointer);
                ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
                IAudioSessionManager2 manager = WrapUnique<IAudioSessionManager2>(
                    managerPointer,
                    out IDisposable managerLease);
                using (managerLease)
                {
                    result = manager.GetSessionEnumerator(out nint sessionsPointer);
                    ReleaseOnFailure(result, sessionsPointer);
                    ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
                    IAudioSessionEnumerator sessions = WrapUnique<IAudioSessionEnumerator>(
                        sessionsPointer,
                        out IDisposable sessionsLease);
                    using (sessionsLease)
                    {
                        return use(sessions, endpointId);
                    }
                }
            }
        }
    }

    internal delegate int QueryInterfaceCall(nint unknown, in Guid iid, out nint pointer);

    /// <summary>
    /// Revisión nb-q-apps2: a session's control and volume interfaces, both or neither. A session that gave its control
    /// but not its volume (rare) kept the control's reference for good; it is released.
    /// </summary>
    internal static bool QuerySessionInterfaces(
        nint session,
        QueryInterfaceCall query,
        Action<nint> release,
        out nint control,
        out nint volume)
    {
        volume = 0;
        if (query(session, in IidAudioSessionControl2, out control) < 0 || control == 0)
        {
            control = 0;
            return false;
        }

        if (query(session, in IidSimpleAudioVolume, out volume) < 0 || volume == 0)
        {
            release(control);
            control = 0;
            volume = 0;
            return false;
        }

        return true;
    }

    private static ApplicationSessionAdjustment? AdjustMatchingSessions(
        IAudioSessionEnumerator sessions,
        string applicationName,
        int delta,
        string endpointId,
        Func<CancellationToken>? beforeEffect,
        int? absoluteLevel,
        bool? mute,
        CancellationToken cancellationToken)
    {
        int result = sessions.GetCount(out int count);
        ThrowForHResult(result, AudioControlErrorCodes.EndpointUnavailable);
        var found = new List<(ISimpleAudioVolume Volume, IDisposable Lease, string ProcessName, uint ProcessId)>();
        try
        {
            for (int index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result = sessions.GetSession(index, out nint sessionPointer);
                ReleaseOnFailure(result, sessionPointer);
                if (result < 0 || sessionPointer == 0)
                {
                    continue;
                }

                nint controlPointer;
                nint volumePointer;
                try
                {
                    if (!QuerySessionInterfaces(
                            sessionPointer, Marshal.QueryInterface, ReleaseIUnknown, out controlPointer, out volumePointer))
                    {
                        continue;
                    }
                }
                finally
                {
                    ReleaseIUnknown(sessionPointer);
                }

                string? processName = null;
                uint processId = 0;
                IAudioSessionControl2 control = WrapUnique<IAudioSessionControl2>(
                    controlPointer,
                    out IDisposable controlLease);
                controlPointer = 0;
                using (controlLease)
                {
                    if (control.IsSystemSoundsSession() == 0)
                    {
                        // S_OK: the system sounds session belongs to no application.
                        ReleaseIUnknown(volumePointer);
                        continue;
                    }
                    if (control.GetProcessId(out processId) >= 0 && processId != 0)
                    {
                        processName = ProcessNameOf(processId);
                    }
                }

                if (processName is null)
                {
                    ReleaseIUnknown(volumePointer);
                    continue;
                }

                ISimpleAudioVolume volume = WrapUnique<ISimpleAudioVolume>(
                    volumePointer,
                    out IDisposable volumeLease);
                found.Add((volume, volumeLease, processName, processId));
            }

            (string Name, string Process)? browser = null;
            bool browserRead = false;
            IReadOnlyList<int> named = NamedSessions(
                [.. found.Select(static session => session.ProcessName)],
                applicationName,
                index =>
                {
                    if (!browserRead)
                    {
                        browser = Windows.DesktopWindowNames.PersonBrowser();
                        browserRead = true;
                    }
                    return ProductNamesOf(found[index].ProcessName, found[index].ProcessId, browser);
                });
            var volumes = named.Select(index => found[index]).ToList();
            if (volumes.Count == 0)
            {
                return null;
            }

            // The application's level is the level of its loudest session. A relative change moves each session by
            // the delta from its own level (clamped at 0 and 100); an absolute one sets every session to the level,
            // so sessions at different levels end at the same one. Each session is read before and after.
            var before = new List<int>(volumes.Count);
            var mutesBefore = new List<bool>(volumes.Count);
            foreach ((ISimpleAudioVolume volume, _, _, _) in volumes)
            {
                ThrowForHResult(volume.GetMasterVolume(out float scalar), AudioControlErrorCodes.EndpointUnavailable);
                ThrowForHResult(volume.GetMute(out int sessionMuted), AudioControlErrorCodes.EndpointUnavailable);
                before.Add(Percent(scalar));
                mutesBefore.Add(sessionMuted != 0);
            }

            beforeEffect?.Invoke().ThrowIfCancellationRequested();
            foreach ((ISimpleAudioVolume volume, _, _, _) in volumes)
            {
                Guid context = Guid.NewGuid();
                if (mute is { } muting)
                {
                    ThrowForHResult(volume.SetMute(muting ? 1 : 0, in context), AudioControlErrorCodes.EndpointUnavailable);
                    continue;
                }
                ThrowForHResult(volume.GetMasterVolume(out float scalar), AudioControlErrorCodes.EndpointUnavailable);
                int requested = absoluteLevel ?? Math.Clamp(Percent(scalar) + delta, 0, 100);
                ThrowForHResult(volume.SetMasterVolume(requested / 100f, in context), AudioControlErrorCodes.EndpointUnavailable);
            }

            var after = new List<int>(volumes.Count);
            var mutesAfter = new List<bool>(volumes.Count);
            foreach ((ISimpleAudioVolume volume, _, _, _) in volumes)
            {
                ThrowForHResult(volume.GetMasterVolume(out float scalar), AudioControlErrorCodes.EndpointUnavailable);
                ThrowForHResult(volume.GetMute(out int sessionMuted), AudioControlErrorCodes.EndpointUnavailable);
                after.Add(Percent(scalar));
                mutesAfter.Add(sessionMuted != 0);
            }

            return new ApplicationSessionAdjustment(
                volumes[0].ProcessName,
                volumes.Count,
                before.Max(),
                after.Max(),
                MutedAfter(mute, mutesBefore, mutesAfter),
                endpointId,
                Changed: !before.SequenceEqual(after) || (mute is not null && !mutesBefore.SequenceEqual(mutesAfter)),
                SessionsByProcess([.. volumes.Select(static session => session.ProcessName)], mutesAfter));
        }
        finally
        {
            foreach ((_, IDisposable lease, _, _) in found)
            {
                lease.Dispose();
            }
        }
    }

    /// <summary>
    /// A level change says muted only when every session was muted before and after; a mute says the state after: muted
    /// when every session is, and (W3, R6-6) an unmute says muted while any session still is, so an unmute that left one
    /// session muted is not taken as done.
    /// </summary>
    internal static bool MutedAfter(bool? mute, IReadOnlyList<bool> before, IReadOnlyList<bool> after) => mute switch
    {
        null => after.All(static m => m) && before.All(static m => m),
        true => after.All(static m => m),
        false => after.Any(static m => m),
    };

    /// <summary>
    /// W3 (R6-3): the sessions changed, by process in the enumerator's order: a name said can match several
    /// applications, and the receipt names every one.
    /// </summary>
    internal static IReadOnlyList<ApplicationSessionProcess> SessionsByProcess(
        IReadOnlyList<string> processNames,
        IReadOnlyList<bool> mutedAfter) =>
        [.. Enumerable.Range(0, processNames.Count)
            .GroupBy(index => processNames[index], StringComparer.OrdinalIgnoreCase)
            .Select(group => new ApplicationSessionProcess(
                processNames[group.First()],
                group.Count(),
                group.All(index => mutedAfter[index])))];

    /// <summary>
    /// W3 (R6-1: «quítale el mute» after an application was muted unmuted the whole PC, and the application stayed
    /// silent): the applications with an audio session on the default output whose own mute is on (the per-session mute
    /// of the volume mixer, ISimpleAudioVolume::GetMute), in the enumerator's order; a read only. Microsoft Learn, Audio
    /// Sessions: a rendering session's mute persists across restarts by default, and the PC's own mute does not show it.
    /// </summary>
    internal static IReadOnlyList<string> MutedApplicationSessions() =>
        WithDefaultOutputSessions(static (sessions, _) =>
        {
            ThrowForHResult(sessions.GetCount(out int count), AudioControlErrorCodes.EndpointUnavailable);
            var names = new List<string>();
            for (int index = 0; index < count; index++)
            {
                int result = sessions.GetSession(index, out nint sessionPointer);
                ReleaseOnFailure(result, sessionPointer);
                if (result < 0 || sessionPointer == 0)
                {
                    continue;
                }

                nint controlPointer;
                nint volumePointer;
                try
                {
                    if (!QuerySessionInterfaces(
                            sessionPointer, Marshal.QueryInterface, ReleaseIUnknown, out controlPointer, out volumePointer))
                    {
                        continue;
                    }
                }
                finally
                {
                    ReleaseIUnknown(sessionPointer);
                }

                IAudioSessionControl2 control = WrapUnique<IAudioSessionControl2>(controlPointer, out IDisposable controlLease);
                ISimpleAudioVolume volume = WrapUnique<ISimpleAudioVolume>(volumePointer, out IDisposable volumeLease);
                using (controlLease)
                using (volumeLease)
                {
                    // S_OK from IsSystemSoundsSession: the system sounds session belongs to no application.
                    if (control.IsSystemSoundsSession() != 0
                        && control.GetProcessId(out uint processId) >= 0 && processId != 0
                        && volume.GetMute(out int muted) >= 0 && muted != 0
                        && ProcessNameOf(processId) is { } processName
                        && !names.Contains(processName, StringComparer.OrdinalIgnoreCase))
                    {
                        names.Add(processName);
                    }
                }
            }

            return (IReadOnlyList<string>)names;
        });

    // Encargo 17: the names a session's program has besides its process: its executable's own description (the product
    // name Windows shows for it) and, for the person's browser, the name Windows gives it.
    private static IEnumerable<string> ProductNamesOf(string processName, uint processId, (string Name, string Process)? browser)
    {
        if (External.VisibleControlSurface.ProcessDescription(processId) is { Length: > 0 } description)
            yield return description;
        if (AppsFolderName(External.VisibleControlSurface.PackagedApplication(processId)) is { } packaged)
            yield return packaged;
        if (browser is { } known && string.Equals(known.Process, processName, StringComparison.OrdinalIgnoreCase))
            yield return known.Name;
    }

    /// <summary>
    /// Encargo 17 (banco uso-cf8d, R09: «edge» said no session while msedge held one): the sessions of the application
    /// named, by index. A process named by a word of the name (<see cref="ApplicationSessionMatches"/>) is it; with none,
    /// the program one of whose own names (<paramref name="productNames"/>: its product name, the browser's Windows name)
    /// is the name, ends with it as whole words («Microsoft Edge» for «edge», never «Microsoft Edge WebView2») or has it
    /// among its abbreviations in the data (<see cref="ApplicationAliases"/>), only when that is one program.
    /// </summary>
    internal static IReadOnlyList<int> NamedSessions(
        IReadOnlyList<string> processNames,
        string applicationName,
        Func<int, IEnumerable<string>> productNames)
    {
        int[] byProcess = [.. Enumerable.Range(0, processNames.Count)
            .Where(index => ApplicationSessionMatches(processNames[index], applicationName))];
        if (byProcess.Length > 0)
            return byProcess;

        string[] said = CatalogNames.Normalize(applicationName).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (said.Sum(static word => word.Length) < 3)
            return [];
        var programs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        int[] byProduct = [.. Enumerable.Range(0, processNames.Count).Where(index =>
        {
            if (!programs.TryGetValue(processNames[index], out bool names))
            {
                names = productNames(index).Any(name => EndsWithWords(name, said)
                    || ApplicationAliases.Names(applicationName, name));
                programs[processNames[index]] = names;
            }
            return names;
        })];
        return byProduct.Select(index => processNames[index]).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
            ? byProduct
            : [];
    }

    private static bool EndsWithWords(string name, string[] said)
    {
        string[] words = CatalogNames.Normalize(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length >= said.Length && words.AsSpan(words.Length - said.Length).SequenceEqual(said);
    }

    private static string? ProcessNameOf(uint processId)
    {
        try
        {
            using Process process = Process.GetProcessById(checked((int)processId));
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// «Spotify» ↔ spotify.exe, «Google Chrome» ↔ chrome.exe, «Opera GX» ↔ opera.exe:
    /// a folded word of the application's name (three letters or more) is the process
    /// name, exactly. A prefix is another application («Windows Media Player» is not
    /// WindowsTerminal; BAXY Renew audit 2026-10-15). Encargo 82 (vivo del 81): the whole name said is the process too,
    /// folded: a process named like a package (dots in its name) has no word of its name that is it, so the call that
    /// named it exactly failed.
    /// </summary>
    internal static bool ApplicationSessionMatches(string processName, string applicationName)
    {
        string process = FoldToken(processName);
        if (process.Length == 0)
        {
            return false;
        }
        if (process.Length >= 3 && FoldToken(applicationName) == process)
        {
            return true;
        }
        foreach (string raw in applicationName.Split(
            [' ', '-', '_', '.', ',', '(', ')'],
            StringSplitOptions.RemoveEmptyEntries))
        {
            string token = FoldToken(raw);
            if (token.Length < 3)
            {
                continue;
            }
            if (token == process)
            {
                return true;
            }
        }
        return false;
    }

    internal static string FoldToken(string value)
    {
        string decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (char character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
        }
        return builder.ToString();
    }

    private static int Percent(float scalar) =>
        Math.Clamp((int)Math.Round(scalar * 100f, MidpointRounding.AwayFromZero), 0, 100);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
internal partial interface IShellItem
{
    [PreserveSig]
    int BindToHandler(nint bindContext, in Guid handler, in Guid interfaceId, out nint result);

    [PreserveSig]
    int GetParent(out nint parent);

    [PreserveSig]
    int GetDisplayName(int form, out nint name);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f")]
internal partial interface IAudioSessionManager2
{
    [PreserveSig]
    int GetAudioSessionControl(nint sessionGuid, uint streamFlags, out nint sessionControl);

    [PreserveSig]
    int GetSimpleAudioVolume(nint sessionGuid, uint streamFlags, out nint audioVolume);

    [PreserveSig]
    int GetSessionEnumerator(out nint sessionEnumerator);

    [PreserveSig]
    int RegisterSessionNotification(nint sessionNotification);

    [PreserveSig]
    int UnregisterSessionNotification(nint sessionNotification);

    [PreserveSig]
    int RegisterDuckNotification(nint sessionId, nint duckNotification);

    [PreserveSig]
    int UnregisterDuckNotification(nint duckNotification);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("e2f5bb11-0570-40ca-acdd-3aa01277dee8")]
internal partial interface IAudioSessionEnumerator
{
    [PreserveSig]
    int GetCount(out int sessionCount);

    [PreserveSig]
    int GetSession(int sessionIndex, out nint session);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
internal partial interface IAudioSessionControl2
{
    [PreserveSig]
    int GetState(out int state);

    [PreserveSig]
    int GetDisplayName(out nint displayName);

    [PreserveSig]
    int SetDisplayName(nint displayName, nint eventContext);

    [PreserveSig]
    int GetIconPath(out nint iconPath);

    [PreserveSig]
    int SetIconPath(nint iconPath, nint eventContext);

    [PreserveSig]
    int GetGroupingParam(out Guid groupingParam);

    [PreserveSig]
    int SetGroupingParam(nint groupingParam, nint eventContext);

    [PreserveSig]
    int RegisterAudioSessionNotification(nint notification);

    [PreserveSig]
    int UnregisterAudioSessionNotification(nint notification);

    [PreserveSig]
    int GetSessionIdentifier(out nint sessionIdentifier);

    [PreserveSig]
    int GetSessionInstanceIdentifier(out nint sessionInstanceIdentifier);

    [PreserveSig]
    int GetProcessId(out uint processId);

    [PreserveSig]
    int IsSystemSoundsSession();

    [PreserveSig]
    int SetDuckingPreference(int optOut);
}

/// <summary>MSES1: a session's peak meter (endpointvolume.h), asked of the session's control by QueryInterface.</summary>
[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("c02216f6-8c67-4b5b-9d00-d008e73e0064")]
internal partial interface IAudioMeterInformation
{
    [PreserveSig]
    int GetPeakValue(out float peak);

    [PreserveSig]
    int GetMeteringChannelCount(out uint channelCount);

    [PreserveSig]
    int GetChannelsPeakValues(uint channelCount, nint peakValues);

    [PreserveSig]
    int QueryHardwareSupport(out uint hardwareSupportMask);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("87ce5498-68d6-44e5-9215-6da47ef883d8")]
internal partial interface ISimpleAudioVolume
{
    [PreserveSig]
    int SetMasterVolume(float level, in Guid eventContext);

    [PreserveSig]
    int GetMasterVolume(out float level);

    [PreserveSig]
    int SetMute(int muted, in Guid eventContext);

    [PreserveSig]
    int GetMute(out int muted);
}
