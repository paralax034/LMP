using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Versioning;
using LMP.Core.Audio.Helpers;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Normalization;
using LMP.Core.Exceptions;

namespace LMP.Core.Audio.Backends;

/// <summary>
/// Hardware audio output backend based on Windows Audio Session API (WASAPI) in Shared Paced Zero-Copy mode.
/// </summary>
/// <remarks>
/// <para><b>Architectural Invariants:</b></para>
/// <list type="bullet">
///   <item><b>Strict Thread Affinity (Single MTA Thread):</b> All COM interfaces (<c>IMMDeviceEnumerator</c>, <c>IAudioClient</c>, <c>IAudioRenderClient</c>) are created, consumed, and released strictly within a single dedicated <c>WASAPI-ProAudio</c> thread.</item>
///   <item><b>Zero-Alloc COM Interop:</b> Direct virtual method table calls (Raw VTable + <c>delegate* unmanaged[MemberFunction]</c>) without creating RCW/CCW wrappers or throwing <c>COMException</c>.</item>
///   <item><b>Zero-Copy Rendering:</b> Writing PCM samples from <see cref="AudioPipeline"/> and <see cref="GainProcessor"/> directly into the OS audio engine memory (<c>IAudioRenderClient::GetBuffer</c> → <see cref="Span{T}"/>).</item>
///   <item><b>Dynamic Latency Horizon (~30 CS/sec steady, ~8ms interactive):</b> In steady-state mode, the buffer fills to 60 ms with a 30 ms sleep step. During active volume changes or Seek, the horizon shrinks to 24 ms with instant wake-up via <see cref="_wakeControlEvent"/>.</item>
///   <item><b>Seamless Seek Continuity:</b> Does not drop volume to zero during rapid Seeks, allowing <see cref="AudioPipeline"/> to perform a 20-millisecond wave-to-wave crossfade on top of the live stream.</item>
///   <item><b>Seamless Endpoint Routing:</b> Transparently reopens the default audio device when switching headphones/speakers without losing decoded frames in the ring buffer.</item>
/// </list>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WinAudioBackend : IPlaybackBackend
{
    #region WASAPI Constants & HRESULTs

    private const uint COINIT_MULTITHREADED = 0x0;
    private const uint CLSCTX_ALL = 0x17;

    private const int EDataFlow_eRender = 0;
    private const int ERole_eMultimedia = 1;

    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    private const int AUDCLNT_E_NOT_INITIALIZED = unchecked((int)0x88890001);
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const int AUDCLNT_E_ENDPOINT_CREATE_FAILED = unchecked((int)0x8889000F);
    private const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);

    private const ushort WAVE_FORMAT_IEEE_FLOAT = 0x0003;
    private const uint INFINITE = 0xFFFFFFFF;
    private const long HnsPerMillisecond = 10_000;

    #endregion

    #region Engine Tuning Constants

    /// <summary>
    /// WASAPI hardware ring buffer capacity (100 ms).
    /// </summary>
    private const int BufferDurationMs = 100;

    /// <summary>Buffer fill horizon in steady-state mode (75 ms) — guarantees a > 40 ms margin even with 2 Windows scheduler sleep quanta (31.25 ms).</summary>
    private const int SteadyTargetBufferMs = 75;

    /// <summary>WASAPI thread sleep step in steady-state mode (20 ms) — completely eliminates padBefore dropping to 0.</summary>
    private const uint SteadySleepMs = 15;

    /// <summary>Compressed buffer fill horizon during active volume changes or micro-fade (40 ms — prevents buffer underrun to 0 during OS micro-delays).</summary>
    private const int InteractiveTargetBufferMs = 40;

    /// <summary>WASAPI thread sleep step in interactive mode (8 ms).</summary>
    private const uint InteractiveSleepMs = 8;

    /// <summary>Duration to hold low-latency interactive mode after volume changes or Seek (ms).</summary>
    private const long InteractiveHoldDurationMs = 350;

    /// <summary>Timeout when waiting for the playback thread to terminate on stop (ms).</summary>
    private const int PlaybackThreadJoinTimeoutMs = 1000;
    private const int PlaybackThreadInitTimeoutMs = 2000;

    /// <summary>Duration of smooth micro-fade during Play/Pause (960 frames = 20 ms at 48 kHz).</summary>
    private const int FadeFrames = 960;

    /// <summary>Threshold of consecutive empty ticks for a log warning.</summary>
    private const int UnderrunLogThreshold = 50;

    /// <summary>Threshold of consecutive empty ticks (~1.5 sec) to signal Starvation.</summary>
    private const int StarvationThreshold = 150;

    /// <summary>Tick threshold in closed gate before stopping the WASAPI hardware thread (~300 ms).</summary>
    private const int IdleTicksBeforeHardwareStop = 15;

    /// <summary>Number of fast retry attempts for seamless switching to a new default device.</summary>
    private const int HotSwapMaxRetries = 3;

    /// <summary>Pause between seamless hot-swap attempts (ms).</summary>
    private const int HotSwapRetryDelayMs = 60;

    /// <summary>Delay during full recovery after losing all devices (ms).</summary>
    private const int DeviceRecoveryDelayMs = 250;

    /// <summary>Maximum retry attempts during full device recreation.</summary>
    private const int DeviceRecoveryMaxRetries = 3;

    /// <summary>Polling interval for audio subsystem readiness after full device disconnection (ms).</summary>
    private const int DeviceWatchIntervalMs = 1500;

    #endregion

    #region Nested Types

    /// <summary>
    /// Micro-fade envelope state during Play / Pause transitions.
    /// </summary>
    internal enum FadeState : byte
    {
        None = 0,
        FadingIn = 1,
        FadingOut = 2
    }

    #endregion

    #region Static COM GUIDs

    private static readonly Guid CLSID_MMDeviceEnumerator = new(0xBCDE0395, 0xE52F, 0x467C, 0x8E, 0x3D, 0xC4, 0x57, 0x92, 0x91, 0x69, 0x2E);
    private static readonly Guid IID_IMMDeviceEnumerator = new(0xA95664D2, 0x9614, 0x4F35, 0xA7, 0x46, 0xDE, 0x8D, 0xB6, 0x36, 0x17, 0xE6);
    private static readonly Guid IID_IAudioClient = new(0x1CB9AD4C, 0xDBFA, 0x4C32, 0xB1, 0x78, 0xC2, 0xF5, 0x68, 0xA7, 0x03, 0xB2);
    private static readonly Guid IID_IAudioRenderClient = new(0xF294ACFC, 0x3146, 0x4483, 0xA7, 0xBF, 0xAD, 0xDC, 0xA7, 0xC2, 0x60, 0xE2);

    #endregion

    #region Native Structs & LibraryImports

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out void* ppv);

    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateEventW(nint lpEventAttributes, int bManualReset, int bInitialState, nint lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateWaitableTimerExW(nint lpTimerAttributes, nint lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetWaitableTimer(nint hTimer, in long lpDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, int fResume);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForMultipleObjects(uint nCount, nint* lpHandles, int bWaitAll, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int CloseHandle(nint hObject);

    [LibraryImport("avrt.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint AvSetMmThreadCharacteristicsW(string taskName, out uint taskIndex);

    [LibraryImport("avrt.dll")]
    private static partial int AvRevertMmThreadCharacteristics(nint avrtHandle);

    #endregion

    #region Zero-Alloc Raw VTable Wrappers

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SafeRelease(ref void* comPtr)
    {
        void* p = comPtr;
        if (p != null)
        {
            comPtr = null;
            void** vtbl = *(void***)p;
            ((delegate* unmanaged[MemberFunction]<void*, uint>)vtbl[2])(p);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EnumeratorGetDefaultEndpoint(void* enumerator, int dataFlow, int role, out void* endpoint)
    {
        void* pEndpoint = null;
        void** vtbl = *(void***)enumerator;
        int hr = ((delegate* unmanaged[MemberFunction]<void*, int, int, void**, int>)vtbl[4])(
            enumerator, dataFlow, role, &pEndpoint);
        endpoint = pEndpoint;
        return hr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DeviceActivate(void* device, in Guid iid, uint clsCtx, out void* iface)
    {
        void* pIface = null;
        void** vtbl = *(void***)device;
        fixed (Guid* pIid = &iid)
        {
            int hr = ((delegate* unmanaged[MemberFunction]<void*, Guid*, uint, nint, void**, int>)vtbl[3])(
                device, pIid, clsCtx, 0, &pIface);
            iface = pIface;
            return hr;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AudioClientInitialize(
        void* audioClient,
        int shareMode,
        uint streamFlags,
        long hnsBufferDuration,
        long hnsPeriodicity,
        in WAVEFORMATEX format)
    {
        void** vtbl = *(void***)audioClient;
        fixed (WAVEFORMATEX* pFormat = &format)
        {
            return ((delegate* unmanaged[MemberFunction]<void*, int, uint, long, long, WAVEFORMATEX*, Guid*, int>)vtbl[3])(
                audioClient, shareMode, streamFlags, hnsBufferDuration, hnsPeriodicity, pFormat, null);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AudioClientGetBufferSize(void* audioClient, out uint bufferFrameCount)
    {
        uint count = 0;
        void** vtbl = *(void***)audioClient;
        int hr = ((delegate* unmanaged[MemberFunction]<void*, uint*, int>)vtbl[4])(audioClient, &count);
        bufferFrameCount = count;
        return hr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AudioClientGetCurrentPadding(void* audioClient, out uint numPaddingFrames)
    {
        uint padding = 0;
        void** vtbl = *(void***)audioClient;
        int hr = ((delegate* unmanaged[MemberFunction]<void*, uint*, int>)vtbl[6])(audioClient, &padding);
        numPaddingFrames = padding;
        return hr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AudioClientStart(void* audioClient)
    {
        void** vtbl = *(void***)audioClient;
        return ((delegate* unmanaged[MemberFunction]<void*, int>)vtbl[10])(audioClient);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AudioClientStop(void* audioClient)
    {
        void** vtbl = *(void***)audioClient;
        return ((delegate* unmanaged[MemberFunction]<void*, int>)vtbl[11])(audioClient);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AudioClientReset(void* audioClient)
    {
        void** vtbl = *(void***)audioClient;
        return ((delegate* unmanaged[MemberFunction]<void*, int>)vtbl[12])(audioClient);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AudioClientGetService(void* audioClient, in Guid riid, out void* ppv)
    {
        void* pService = null;
        void** vtbl = *(void***)audioClient;
        fixed (Guid* pRiid = &riid)
        {
            int hr = ((delegate* unmanaged[MemberFunction]<void*, Guid*, void**, int>)vtbl[14])(
                audioClient, pRiid, &pService);
            ppv = pService;
            return hr;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RenderClientGetBuffer(void* renderClient, uint numFramesRequested, out byte* ppData)
    {
        byte* pData = null;
        void** vtbl = *(void***)renderClient;
        int hr = ((delegate* unmanaged[MemberFunction]<void*, uint, byte**, int>)vtbl[3])(
            renderClient, numFramesRequested, &pData);
        ppData = pData;
        return hr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RenderClientReleaseBuffer(void* renderClient, uint numFramesWritten, uint dwFlags)
    {
        void** vtbl = *(void***)renderClient;
        return ((delegate* unmanaged[MemberFunction]<void*, uint, uint, int>)vtbl[4])(
            renderClient, numFramesWritten, dwFlags);
    }

    #endregion

    #region Fields

    // COM pointers belong EXCLUSIVELY to the WasapiPlaybackLoop thread
    private void* _deviceEnumerator;
    private void* _device;
    private void* _audioClient;
    private void* _renderClient;

    private nint _wakeControlEvent;
    private nint _highResWaitableTimer;
    private uint _bufferFrameCount;

    // Only the lifecycle owner may start, replace or forget a render thread.
    private readonly Lock _threadLifecycleLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private Thread? _playbackThread;

    private volatile bool _playbackRunning;
    private volatile bool _sessionInitialized;

    private AudioDataCallback? _callback;
    private readonly GainProcessor _gainProcessor = new();

    private int _channels;
    private int _sampleRate;
    private int _sourceSampleRate;
    private volatile int _bufferedSamples;

    /// <summary>Source samples retrieved from <see cref="_callback"/>; modified only under <see cref="_stateLock"/>.</summary>
    private long _clockPulledSamples;

    /// <summary>
    /// Source samples submitted to the device (retrieved minus pending in resampler); monotonic, read via <see cref="Volatile"/>.
    /// </summary>
    private long _clockRenderedSamples;

    /// <summary>Render clock: sole writer is the WASAPI thread after <c>ReleaseBuffer</c>.</summary>
    private readonly RenderClock _renderClock = new();

    /// <summary>Total frames committed to the device buffer over all time (source and silence); WASAPI thread only.</summary>
    private long _deviceFramesCommitted;

    /// <summary>Start of the last silence range on the <see cref="_deviceFramesCommitted"/> scale; WASAPI thread only.</summary>
    private long _silenceRunStart;

    /// <summary>End of the last silence range on the <see cref="_deviceFramesCommitted"/> scale; WASAPI thread only.</summary>
    private long _silenceRunEnd;

    // Polyphase 32-tap Blackman-Harris Windowed-Sinc resampler (<= -92 dB stopband, zero-alloc SIMD)
    private const int SincTaps = 64;
    private const int SincHalfTaps = SincTaps / 2;
    private const int SincPhases = 256;

    private readonly float[] _resampleSourceBuf = new float[4096 * 8];
    private readonly float[] _resampleHistory = new float[SincTaps * 8 * 2];
    private float[]? _sincStereoTable;
    private float[]? _sincScalarTable;
    private int _sincTableSrcRate;
    private int _sincTableDstRate;
    private int _sincPrimeCount;
    private int _sincHistPos;
    private int _resampleSourceValidFrames;
    private int _resampleSourceCursor;
    private double _resampleFracPhase;
    private bool _resampleHistoryPrimed;

    private volatile bool _gateOpen;
    private volatile bool _deviceLost;
    private int _disposeState;
    private bool IsDisposed => Volatile.Read(ref _disposeState) != 0;

    /// <summary>
    /// Protects gate state transitions AND synchronizes calling <c>_callback</c> with <see cref="Flush"/>,
    /// guaranteeing that <c>LockFreeRingBuffer.Clear()</c> in <c>AudioPipeline.Flush()</c> is never invoked
    /// concurrently with <c>LockFreeRingBuffer.Read()</c> on the WASAPI thread.
    /// </summary>
    private readonly Lock _stateLock = new();
    private FadeState _fadeState;
    private float _fadeGain;
    private bool _isFlushSeamless;
    private float _lastWasapiL;
    private float _lastWasapiR;
    private float _prevWasapiL;
    private float _prevWasapiR;

    private const int CrossfadeFrames = 576; // 12 ms @ 48 kHz
    private readonly float[] _crossfadeTail = new float[CrossfadeFrames * 8];
    private int _crossfadeTailOffset;
    private int _crossfadeTotalFrames;
    private int _crossfadeTailFrames;

    private long _interactiveUntilTick64;

    private int _consecutiveUnderrunCount;

    private Action? _onDeviceLost;
    private Action? _onDeviceAvailable;
    private Action? _onStarvation;
    private Timer? _deviceWatchTimer;

    #endregion

    #region Properties

    /// <inheritdoc/>
    public string Name => "WASAPI-ZeroCopy";

    /// <inheritdoc/>
    public float Volume
    {
        get;
        set => field = Math.Clamp(value, 0f, 1f);
    } = 1.0f;

    /// <inheritdoc/>
    public bool IsPlaying
    {
        get
        {
            lock (_stateLock)
            {
                return _gateOpen && _fadeState != FadeState.FadingOut;
            }
        }
    }

    /// <inheritdoc/>
    public bool IsDeviceLost => _deviceLost;

    /// <inheritdoc/>
    public int BufferedSamples
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (!_gateOpen) return 0;
            int raw = _bufferedSamples;
            int srcRate = _sourceSampleRate;
            int dstRate = _sampleRate;
            return (srcRate > 0 && dstRate > 0 && srcRate != dstRate)
                ? (int)((long)raw * srcRate / dstRate)
                : raw;
        }
    }

    /// <inheritdoc/>
    public int BufferedBytes => BufferedSamples * sizeof(float);

    /// <inheritdoc/>
    public long RenderedSamples => Volatile.Read(ref _clockRenderedSamples);

    /// <inheritdoc/>
    public int DeviceSampleRate => _sampleRate;

    /// <inheritdoc/>
    public RenderClockSnapshot ReadRenderClock() => _renderClock.Read();

    #endregion

    #region Initialize / Reinitialize

    /// <inheritdoc/>
    public void Initialize(int sampleRate, int channels, AudioDataCallback dataCallback)
    {
        lock (_threadLifecycleLock)
            InitializeUnderLock(sampleRate, channels, dataCallback);
    }

    private void InitializeUnderLock(int sampleRate, int channels, AudioDataCallback dataCallback)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(dataCallback);

        // A stopped flag is not an ownership transfer: a previous MTA must actually exit
        // before any shared callback, format, pointer or event belongs to a new generation.
        try { StopPlaybackThread(); }
        catch (TimeoutException ex) { throw DeviceInitializationFailure(ex); }

        _callback = dataCallback;
        _channels = channels > 0 ? channels : AudioConstants.DefaultChannels;
        _gainProcessor.SetChannels(_channels);
        _sourceSampleRate = sampleRate > 0 ? sampleRate : AudioConstants.DefaultSampleRate;
        // Lock the WASAPI hardware session to the canonical sample rate of 48000 Hz,
        // so that switching between 44.1 kHz (AAC) and 48 kHz (Opus) tracks never stops IAudioClient!
        _sampleRate = AudioConstants.DefaultSampleRate;

        lock (_stateLock)
        {
            if (_sourceSampleRate != _sampleRate)
                EnsureSincTablesUnderLock(_sourceSampleRate, _sampleRate);
            ResetResamplerStateUnderLock();
            _isFlushSeamless = false;
            _crossfadeTailFrames = 0;
            _crossfadeTailOffset = 0;
            _crossfadeTotalFrames = 0;
            _gateOpen = false;
            _fadeState = FadeState.None;
            _fadeGain = 0f;
            _bufferedSamples = 0;
        }

        bool wasDeviceLost = _deviceLost;
        int maxAttempts = wasDeviceLost ? DeviceRecoveryMaxRetries : 0;

        for (int attempt = 0; attempt <= maxAttempts; attempt++)
        {
            if (wasDeviceLost && attempt > 0)
            {
                int delay = DeviceRecoveryDelayMs * attempt;
                Log.Info($"[WinAudioBackend] WASAPI recovery attempt {attempt + 1}/{maxAttempts + 1}, waiting {delay}ms");
                if (_disposeCts.Token.WaitHandle.WaitOne(delay))
                    throw new ObjectDisposedException(nameof(WinAudioBackend));
            }

            ObjectDisposedException.ThrowIf(IsDisposed, this);
            try
            {
                StartPlaybackThreadAndWaitInit(WasapiPlaybackLoop, PlaybackThreadInitTimeoutMs);
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                break;
            }
            catch (Exception ex)
            {
                Log.Warn($"[WinAudioBackend] WASAPI init attempt {attempt + 1} failed: {ex.Message}");
                try { StopPlaybackThread(); }
                catch (TimeoutException stopError) { throw DeviceInitializationFailure(stopError); }

                ObjectDisposedException.ThrowIf(IsDisposed, this);
                if (attempt >= maxAttempts)
                    throw DeviceInitializationFailure(ex);
            }
        }

        _deviceLost = false;
        StopDeviceWatcher();
        Log.Info($"[WinAudioBackend] Initialized WASAPI Shared Paced Zero-Copy: engine={_sampleRate}Hz (source={_sourceSampleRate}Hz), {_channels}ch, buffer={_bufferFrameCount} frames (~{_bufferFrameCount * 1000 / Math.Max(1, _sampleRate)}ms)");
    }

    private AudioDeviceException DeviceInitializationFailure(Exception error)
    {
        _deviceLost = true;
        StartDeviceWatcher();
        Log.Error($"[WinAudioBackend] Failed to initialize WASAPI: {error.Message}");
        return new AudioDeviceException("Error_NoAudioDevice", error);
    }

    /// <inheritdoc/>
    public void Reinitialize(int sampleRate, int channels, AudioDataCallback dataCallback)
    {
        lock (_threadLifecycleLock)
            ReinitializeUnderLock(sampleRate, channels, dataCallback);
    }

    private void ReinitializeUnderLock(int sampleRate, int channels, AudioDataCallback dataCallback)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(dataCallback);

        int normalizedSourceRate = sampleRate > 0 ? sampleRate : AudioConstants.DefaultSampleRate;
        int normalizedCh = channels > 0 ? channels : AudioConstants.DefaultChannels;

        if (!_sessionInitialized || _deviceLost || !_playbackRunning || normalizedCh != _channels)
        {
            InitializeUnderLock(normalizedSourceRate, normalizedCh, dataCallback);
            return;
        }

        lock (_stateLock)
        {
            // If Flush() hasn't captured the tail of the outgoing track yet, capture it with the old _sourceSampleRate before replacing _callback!
            bool capturedTail = _crossfadeTailFrames > 0;
            if (!capturedTail && (_gateOpen || MathF.Abs(_lastWasapiL) > 0.0001f || MathF.Abs(_lastWasapiR) > 0.0001f))
            {
                CaptureCrossfadeTailUnderLock();
                capturedTail = _crossfadeTailFrames > 0;
            }

            _callback = dataCallback;
            _sourceSampleRate = normalizedSourceRate;
            _gainProcessor.SetChannels(normalizedCh);
            if (_sourceSampleRate != _sampleRate)
                EnsureSincTablesUnderLock(_sourceSampleRate, _sampleRate);
            ResetResamplerStateUnderLock();
            _isFlushSeamless = capturedTail;
            _crossfadeTailOffset = 0;
            _crossfadeTotalFrames = 0;
            _gateOpen = false;
            _fadeState = FadeState.None;
            _fadeGain = 0f;
            _bufferedSamples = 0;
        }

        Volatile.Write(ref _consecutiveUnderrunCount, 0);

        Log.Info($"[WinAudioBackend] WASAPI Reinit fast path: source={normalizedSourceRate}Hz -> engine={_sampleRate}Hz, {normalizedCh}ch");
    }

    /// <inheritdoc/>
    public void SetDeviceLostCallback(Action? callback) => _onDeviceLost = callback;

    /// <inheritdoc/>
    public void SetStarvationCallback(Action? callback) => _onStarvation = callback;

    /// <inheritdoc/>
    public void SetDeviceAvailableCallback(Action? callback)
    {
        _onDeviceAvailable = callback;
        if (callback != null && _deviceLost && !IsDisposed)
            StartDeviceWatcher();
        else if (callback == null)
            StopDeviceWatcher();
    }

    #endregion

    #region Thread-Affine WASAPI Session Management

    private static WAVEFORMATEX BuildWaveFormat(int sampleRate, int channels)
    {
        ushort ch = (ushort)(channels > 0 ? channels : 2);
        uint rate = (uint)(sampleRate > 0 ? sampleRate : 48000);
        ushort blockAlign = (ushort)(ch * sizeof(float));

        return new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_IEEE_FLOAT,
            nChannels = ch,
            nSamplesPerSec = rate,
            nAvgBytesPerSec = rate * blockAlign,
            nBlockAlign = blockAlign,
            wBitsPerSample = 32,
            cbSize = 0
        };
    }

    private void StartPlaybackThreadAndWaitInit(Action<TaskCompletionSource<Exception?>> body, int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_playbackThread is { IsAlive: true })
            throw new InvalidOperationException("The previous WASAPI render thread is still alive.");

        // Per-generation readiness: a late native initialization can only complete its own handshake.
        // No event is disposed while the original render thread can still signal it.
        var startup = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _playbackRunning = true;
        _playbackThread = new Thread(() => body(startup))
        {
            Name = "WASAPI-ProAudio",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _playbackThread.Start();

        if (!startup.Task.Wait(timeoutMs, _disposeCts.Token))
            throw new TimeoutException("Timed out waiting for WASAPI initialization.");
        if (startup.Task.GetAwaiter().GetResult() is { } error)
            throw error;
    }

    private void InitializeEventsAndEndpointOnRenderThread()
    {
        if (_wakeControlEvent == 0)
        {
            _wakeControlEvent = CreateEventW(0, bManualReset: 0, bInitialState: 0, 0);
            if (_wakeControlEvent == 0)
                throw new InvalidOperationException("CreateEventW for control event failed");
        }

        if (_highResWaitableTimer == 0)
        {
            _highResWaitableTimer = CreateWaitableTimerExW(0, 0, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        }

        OpenDefaultEndpointOnRenderThread(_sampleRate, _channels);
        _sessionInitialized = true;
    }

    private void OpenDefaultEndpointOnRenderThread(int sampleRate, int channels)
    {
        ReleaseEndpointInterfacesOnRenderThread();

        if (_deviceEnumerator == null)
        {
            int hrEnum = CoCreateInstance(
                in CLSID_MMDeviceEnumerator,
                0,
                CLSCTX_ALL,
                in IID_IMMDeviceEnumerator,
                out _deviceEnumerator);

            if (hrEnum < 0 || _deviceEnumerator == null)
                throw new InvalidOperationException($"CoCreateInstance(MMDeviceEnumerator) failed: 0x{hrEnum:X8}");
        }

        int hr = EnumeratorGetDefaultEndpoint(_deviceEnumerator, EDataFlow_eRender, ERole_eMultimedia, out _device);
        if (hr < 0 || _device == null)
            throw new InvalidOperationException($"GetDefaultAudioEndpoint failed: 0x{hr:X8}");

        hr = DeviceActivate(_device, in IID_IAudioClient, CLSCTX_ALL, out _audioClient);
        if (hr < 0 || _audioClient == null)
            throw new InvalidOperationException($"IMMDevice::Activate(IAudioClient) failed: 0x{hr:X8}");

        var wfx = BuildWaveFormat(sampleRate, channels);
        long hnsBufferDuration = BufferDurationMs * HnsPerMillisecond;

        const uint streamFlags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                               | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

        hr = AudioClientInitialize(
            _audioClient,
            AUDCLNT_SHAREMODE_SHARED,
            streamFlags,
            hnsBufferDuration,
            0,
            in wfx);

        if (hr < 0)
            throw new InvalidOperationException($"IAudioClient::Initialize failed: 0x{hr:X8}");

        hr = AudioClientGetBufferSize(_audioClient, out _bufferFrameCount);
        if (hr < 0 || _bufferFrameCount == 0)
            throw new InvalidOperationException($"IAudioClient::GetBufferSize failed: 0x{hr:X8}");

        hr = AudioClientGetService(_audioClient, in IID_IAudioRenderClient, out _renderClient);
        if (hr < 0 || _renderClient == null)
            throw new InvalidOperationException($"IAudioClient::GetService(IAudioRenderClient) failed: 0x{hr:X8}");

        _bufferedSamples = 0;
    }

    private bool TryHotSwapEndpointOnRenderThread(ref bool wasapiStarted)
    {
        wasapiStarted = false;

        for (int attempt = 0; attempt < HotSwapMaxRetries; attempt++)
        {
            if (IsDisposed || !_playbackRunning)
                return false;

            if (attempt > 0)
                Thread.Sleep(HotSwapRetryDelayMs);

            try
            {
                OpenDefaultEndpointOnRenderThread(_sampleRate, _channels);

                bool shouldStart;
                lock (_stateLock)
                {
                    shouldStart = _gateOpen || _fadeState == FadeState.FadingOut;
                }

                if (shouldStart)
                {
                    int hrStart = AudioClientStart(_audioClient);
                    if (hrStart < 0)
                        continue;

                    wasapiStarted = true;
                }

                Log.Info($"[WinAudioBackend] Seamless WASAPI endpoint hot-swap succeeded on attempt {attempt + 1}");
                return true;
            }
            catch
            {
                // Windows audio graph transient state — retrying
            }
        }

        return false;
    }

    private void ReleaseEndpointInterfacesOnRenderThread()
    {
        SafeRelease(ref _renderClient);
        SafeRelease(ref _audioClient);
        SafeRelease(ref _device);
        _bufferedSamples = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ResetLastWasapiSamples()
    {
        _prevWasapiL = 0f;
        _prevWasapiR = 0f;
        _lastWasapiL = 0f;
        _lastWasapiR = 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteHermiteRampToZero(
        Span<float> span,
        int rampFrames,
        int channels,
        float startL,
        float startR)
    {
        span.Clear();
        if (rampFrames <= 0 || channels <= 0) return;

        float inv = 1.0f / rampFrames;
        for (int f = 0; f < rampFrames; f++)
        {
            float t = (f + 1) * inv;
            float w = 1.0f - (t * t * (3.0f - 2.0f * t));
            int bIdx = f * channels;
            span[bIdx] = startL * w;
            if (channels >= 2)
                span[bIdx + 1] = startR * w;
        }
    }

    private void CleanupAllResourcesOnRenderThread(bool wasapiStarted)
    {
        _sessionInitialized = false;

        if (_audioClient != null && wasapiStarted)
        {
            // Before stopping the hardware client (for example, when channel count changes),
            // smoothly fade the last sample to 0 and allow the buffer to gently drain without an AudioClientStop pop!
            if (_renderClient != null && (MathF.Abs(_lastWasapiL) > 0.0005f || MathF.Abs(_lastWasapiR) > 0.0005f))
            {
                if (AudioClientGetCurrentPadding(_audioClient, out uint pad) >= 0)
                {
                    uint avail = _bufferFrameCount > pad ? _bufferFrameCount - pad : 0;
                    uint rampFrames = Math.Min(avail, 256u);
                    if (rampFrames > 0 && RenderClientGetBuffer(_renderClient, rampFrames, out byte* pData) >= 0 && pData != null)
                    {
                        Span<float> span = new((float*)pData, (int)(rampFrames * (uint)_channels));
                        WriteHermiteRampToZero(span, (int)rampFrames, _channels, _lastWasapiL, _lastWasapiR);
                        _ = RenderClientReleaseBuffer(_renderClient, rampFrames, 0);
                        int waitMs = Math.Clamp((int)((pad + rampFrames) * 1000 / Math.Max(1, _sampleRate)), 1, 35);
                        Thread.Sleep(waitMs);
                    }
                }
            }

            _ = AudioClientStop(_audioClient);
        }

        ResetLastWasapiSamples();

        ReleaseEndpointInterfacesOnRenderThread();
        SafeRelease(ref _deviceEnumerator);

        if (_highResWaitableTimer != 0)
        {
            _ = CloseHandle(_highResWaitableTimer);
            _highResWaitableTimer = 0;
        }

        if (_wakeControlEvent != 0)
        {
            _ = CloseHandle(_wakeControlEvent);
            _wakeControlEvent = 0;
        }
    }

    #endregion

    #region Zero-Copy WASAPI Render Loop

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ResetResamplerStateUnderLock()
    {
        _resampleSourceValidFrames = 0;
        _resampleSourceCursor = 0;
        _resampleFracPhase = 0.0;
        _resampleHistoryPrimed = false;
        _sincPrimeCount = 0;
        _sincHistPos = 0;
        _resampleHistory.AsSpan().Clear();

        // Samples left in the resampler were dropped and will not play: render counter catches up with read samples
        Volatile.Write(ref _clockRenderedSamples, _clockPulledSamples);
    }

    private void EnsureSincTablesUnderLock(int srcRate, int dstRate)
    {
        if (srcRate <= 0 || dstRate <= 0 || srcRate == dstRate)
            return;

        if (_sincTableSrcRate == srcRate && _sincTableDstRate == dstRate && _sincStereoTable != null && _sincScalarTable != null)
            return;

        if (_sincTableSrcRate != 0)
            ResetResamplerStateUnderLock();

        _sincStereoTable ??= new float[(SincPhases + 1) * SincTaps * 2];
        _sincScalarTable ??= new float[(SincPhases + 1) * SincTaps];

        double ratio = Math.Min(1.0, (double)dstRate / srcRate);
        double fc = (srcRate > dstRate ? 0.84 : 0.92) * ratio;
        Span<double> raw = stackalloc double[SincTaps];

        for (int p = 0; p <= SincPhases; p++)
        {
            double mu = (double)p / SincPhases;
            double sum = 0.0;

            for (int t = 0; t < SincTaps; t++)
            {
                int k = t - (SincHalfTaps - 1);
                double d = mu - k;
                double u = Math.Clamp((d + SincHalfTaps) / SincTaps, 0.0, 1.0);
                double win = 0.35875
                           - 0.48829 * Math.Cos(2.0 * Math.PI * u)
                           + 0.14128 * Math.Cos(4.0 * Math.PI * u)
                           - 0.01168 * Math.Cos(6.0 * Math.PI * u);
                double x = Math.PI * fc * d;
                double sinc = Math.Abs(x) < 1e-8 ? 1.0 : Math.Sin(x) / x;
                double val = win * sinc;
                raw[t] = val;
                sum += val;
            }

            double invSum = sum != 0.0 ? 1.0 / sum : 1.0;
            int scalarBase = p * SincTaps;
            int stereoBase = scalarBase * 2;
            for (int t = 0; t < SincTaps; t++)
            {
                float w = (float)(raw[t] * invSum);
                _sincScalarTable[scalarBase + t] = w;
                _sincStereoTable[stereoBase + t * 2] = w;
                _sincStereoTable[stereoBase + t * 2 + 1] = w;
            }
        }

        _sincTableSrcRate = srcRate;
        _sincTableDstRate = dstRate;
    }

    /// <summary>
    /// Recalculates the counter of samples passed to the device: read via callback minus those not yet consumed by the resampler.
    /// Must be called strictly under <see cref="_stateLock"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateRenderedSamplesUnderLock(int ch)
    {
        long pending = (long)Math.Max(0, _resampleSourceValidFrames - _resampleSourceCursor) * ch;
        Volatile.Write(ref _clockRenderedSamples, _clockPulledSamples - pending);
    }

    /// <summary>
    /// Accounts for a commit to the device buffer. Consecutive commits without source data (underrun silence, ramp to zero)
    /// are merged into a segment that render clocks do not extrapolate. Called only by the WASAPI thread.
    /// </summary>
    /// <param name="frames">Number of committed device frames.</param>
    /// <param name="fromSource">Frames contain samples pulled from <see cref="_callback"/>.</param>
    private void TrackDeviceCommit(uint frames, bool fromSource)
    {
        if (frames == 0)
            return;

        long start = _deviceFramesCommitted;
        _deviceFramesCommitted = start + frames;

        if (fromSource)
            return;

        if (_silenceRunEnd != start)
            _silenceRunStart = start;

        _silenceRunEnd = start + frames;
    }

    /// <summary>
    /// Publishes a render clock snapshot after committing to the device. Called only by the WASAPI thread.
    /// </summary>
    /// <param name="queuedDeviceFrames">Device frames pending playback (padding after commit).</param>
    private void PublishRenderClock(uint queuedDeviceFrames)
    {
        int ch = Math.Clamp(_channels, 1, 8);
        int srcRate = _sourceSampleRate;
        int dstRate = _sampleRate;

        // Playback head in commit scale: queued underrun silence is not considered an active source
        long committed = _deviceFramesCommitted;
        long head = committed - queuedDeviceFrames;
        long silenceQueued = Math.Max(0L, Math.Min(committed, _silenceRunEnd) - Math.Max(head, _silenceRunStart));
        long sourceQueued = Math.Max(0L, queuedDeviceFrames - silenceQueued);

        // Extrapolation is only allowed for the source segment that the device will play continuously until the nearest silence
        long contiguous = head < _silenceRunStart
            ? Math.Min(sourceQueued, _silenceRunStart - head)
            : head < _silenceRunEnd ? 0L : sourceQueued;

        long contiguousSamples = ToSourceSamples(contiguous, ch, srcRate, dstRate);
        long played = Volatile.Read(ref _clockRenderedSamples) - ToSourceSamples(sourceQueued, ch, srcRate, dstRate);

        _renderClock.Publish(
            played + contiguousSamples,
            (int)Math.Min(contiguousSamples, int.MaxValue),
            System.Diagnostics.Stopwatch.GetTimestamp(),
            Math.Max(1, srcRate) * ch);
    }

    /// <summary>Converts device frames to source samples taking resampling into account.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ToSourceSamples(long deviceFrames, int ch, int srcRate, int dstRate)
    {
        long samples = deviceFrames * ch;
        return srcRate > 0 && dstRate > 0 && srcRate != dstRate ? samples * srcRate / dstRate : samples;
    }

    /// <summary>
    /// Reads frames from <see cref="_callback"/> and, if the source sample rate (e.g., 44100 Hz AAC)
    /// differs from the WASAPI engine sample rate (48000 Hz), performs 32-tap Blackman-Harris Windowed-Sinc polyphase resampling with 0 B allocations.
    /// Inter-sample peaks generated by interpolation on top of the limiter's guarantee are pushed back
    /// under its ceiling frame-by-frame via <see cref="TruePeakLimiter.SoftCeilingScale"/> with stereo channel linking.
    /// Must be called strictly under <see cref="_stateLock"/>.
    /// </summary>
    private int ReadCallbackWithResamplingUnderLock(Span<float> targetSpan, int requestedOutFrames)
    {
        if (_callback == null || requestedOutFrames <= 0)
            return 0;

        int ch = Math.Clamp(_channels, 1, 8);
        int srcRate = _sourceSampleRate;
        int dstRate = _sampleRate;

        if (srcRate == dstRate || srcRate <= 0 || dstRate <= 0)
        {
            int directFrames = _callback(targetSpan[..(requestedOutFrames * ch)]);
            if (directFrames > 0)
                _clockPulledSamples += (long)directFrames * ch;

            Volatile.Write(ref _clockRenderedSamples, _clockPulledSamples);
            return directFrames;
        }

        EnsureSincTablesUnderLock(srcRate, dstRate);

        double step = (double)srcRate / dstRate;
        int outFrame = 0;
        Span<float> srcBuf = _resampleSourceBuf.AsSpan();
        int maxPullFrames = _resampleSourceBuf.Length / ch;

        if (ch == 2)
        {
            ref float srcRef = ref MemoryMarshal.GetArrayDataReference(_resampleSourceBuf);
            ref float dstRef = ref MemoryMarshal.GetReference(targetSpan);
            ref float histRef = ref MemoryMarshal.GetArrayDataReference(_resampleHistory);
            ref float tableRef = ref MemoryMarshal.GetArrayDataReference(_sincStereoTable!);

            int cursor = _resampleSourceCursor;
            int validFrames = _resampleSourceValidFrames;
            double fracPhase = _resampleFracPhase;
            bool primed = _resampleHistoryPrimed;
            int primeCount = _sincPrimeCount;
            int histPos = _sincHistPos;
            const int stereoRingStride = SincTaps * 2;

            while (outFrame < requestedOutFrames)
            {
                while (!primed || fracPhase >= 1.0)
                {
                    if (cursor >= validFrames)
                    {
                        int neededInFrames = Math.Clamp(
                            (int)Math.Ceiling((requestedOutFrames - outFrame) * step) + SincHalfTaps + 4,
                            64,
                            maxPullFrames);

                        int readIn = _callback(srcBuf[..(neededInFrames * 2)]);
                        if (readIn <= 0)
                        {
                            _resampleSourceCursor = cursor;
                            _resampleSourceValidFrames = validFrames;
                            _resampleFracPhase = fracPhase;
                            _resampleHistoryPrimed = primed;
                            _sincPrimeCount = primeCount;
                            _sincHistPos = histPos;
                            UpdateRenderedSamplesUnderLock(2);
                            return outFrame;
                        }

                        _clockPulledSamples += (long)readIn * 2;
                        validFrames = readIn;
                        cursor = 0;
                    }

                    int inIdx = cursor * 2;
                    float sL = Unsafe.Add(ref srcRef, inIdx);
                    float sR = Unsafe.Add(ref srcRef, inIdx + 1);
                    cursor++;

                    if (!primed)
                    {
                        if (primeCount == 0)
                        {
                            for (int k = 0; k < SincHalfTaps; k++)
                            {
                                int off = k * 2;
                                Unsafe.Add(ref histRef, off) = sL;
                                Unsafe.Add(ref histRef, off + 1) = sR;
                                Unsafe.Add(ref histRef, stereoRingStride + off) = sL;
                                Unsafe.Add(ref histRef, stereoRingStride + off + 1) = sR;
                            }
                            primeCount = SincHalfTaps;
                        }
                        else
                        {
                            int off = primeCount * 2;
                            Unsafe.Add(ref histRef, off) = sL;
                            Unsafe.Add(ref histRef, off + 1) = sR;
                            Unsafe.Add(ref histRef, stereoRingStride + off) = sL;
                            Unsafe.Add(ref histRef, stereoRingStride + off + 1) = sR;
                            primeCount++;
                        }

                        if (primeCount >= SincTaps)
                        {
                            primed = true;
                            histPos = 0;
                            fracPhase = 0.0;
                        }
                    }
                    else
                    {
                        int off = histPos * 2;
                        Unsafe.Add(ref histRef, off) = sL;
                        Unsafe.Add(ref histRef, off + 1) = sR;
                        Unsafe.Add(ref histRef, stereoRingStride + off) = sL;
                        Unsafe.Add(ref histRef, stereoRingStride + off + 1) = sR;
                        histPos = (histPos + 1) & (SincTaps - 1);
                        fracPhase -= 1.0;
                    }
                }

                double scaledPhase = fracPhase * SincPhases;
                int phaseIdx = (int)scaledPhase;
                if ((uint)phaseIdx >= SincPhases) phaseIdx = SincPhases - 1;
                float phaseFrac = (float)(scaledPhase - phaseIdx);

                ref float sBase = ref Unsafe.Add(ref histRef, histPos * 2);
                ref float w0Base = ref Unsafe.Add(ref tableRef, phaseIdx * stereoRingStride);
                ref float w1Base = ref Unsafe.Add(ref w0Base, stereoRingStride);

                float outL, outR;
                if (Vector128.IsHardwareAccelerated)
                {
                    Vector128<float> acc0 = Vector128<float>.Zero;
                    Vector128<float> acc1 = Vector128<float>.Zero;

                    for (int t = 0; t < stereoRingStride; t += 4)
                    {
                        Vector128<float> vS = Vector128.LoadUnsafe(ref sBase, (nuint)t);
                        Vector128<float> vW0 = Vector128.LoadUnsafe(ref w0Base, (nuint)t);
                        Vector128<float> vW1 = Vector128.LoadUnsafe(ref w1Base, (nuint)t);
                        if (Fma.IsSupported)
                        {
                            acc0 = Fma.MultiplyAdd(vS, vW0, acc0);
                            acc1 = Fma.MultiplyAdd(vS, vW1, acc1);
                        }
                        else
                        {
                            acc0 += vS * vW0;
                            acc1 += vS * vW1;
                        }
                    }

                    Vector128<float> vRes = acc0 + (acc1 - acc0) * Vector128.Create(phaseFrac);
                    Vector128<float> vPair = vRes + Vector128.Shuffle(vRes, Vector128.Create(2, 3, 0, 1));
                    outL = vPair.GetElement(0);
                    outR = vPair.GetElement(1);
                }
                else
                {
                    float l0 = 0f, r0 = 0f, l1 = 0f, r1 = 0f;
                    for (int t = 0; t < stereoRingStride; t += 2)
                    {
                        float sL = Unsafe.Add(ref sBase, t);
                        float sR = Unsafe.Add(ref sBase, t + 1);
                        float w0 = Unsafe.Add(ref w0Base, t);
                        float w1 = Unsafe.Add(ref w1Base, t);
                        l0 += sL * w0;
                        r0 += sR * w0;
                        l1 += sL * w1;
                        r1 += sR * w1;
                    }
                    outL = l0 + (l1 - l0) * phaseFrac;
                    outR = r0 + (r1 - r0) * phaseFrac;
                }

                float absL = MathF.Abs(outL);
                float absR = MathF.Abs(outR);
                float framePeak = absL > absR ? absL : absR;
                float guardScale = TruePeakLimiter.SoftCeilingScale(framePeak);
                if (guardScale < 1.0f)
                {
                    outL *= guardScale;
                    outR *= guardScale;
                }

                int outBase = outFrame * 2;
                Unsafe.Add(ref dstRef, outBase) = outL;
                Unsafe.Add(ref dstRef, outBase + 1) = outR;

                outFrame++;
                fracPhase += step;
            }

            _resampleSourceCursor = cursor;
            _resampleSourceValidFrames = validFrames;
            _resampleFracPhase = fracPhase;
            _resampleHistoryPrimed = primed;
            _sincPrimeCount = primeCount;
            _sincHistPos = histPos;
            UpdateRenderedSamplesUnderLock(2);
            return outFrame;
        }

        ref float genHistRef = ref MemoryMarshal.GetArrayDataReference(_resampleHistory);
        ref float genTableRef = ref MemoryMarshal.GetArrayDataReference(_sincScalarTable!);
        int ringStride = SincTaps * ch;

        while (outFrame < requestedOutFrames)
        {
            while (!_resampleHistoryPrimed || _resampleFracPhase >= 1.0)
            {
                if (_resampleSourceCursor >= _resampleSourceValidFrames)
                {
                    int neededInFrames = Math.Clamp(
                        (int)Math.Ceiling((requestedOutFrames - outFrame) * step) + SincHalfTaps + 4,
                        64,
                        maxPullFrames);

                    int readIn = _callback(srcBuf[..(neededInFrames * ch)]);
                    if (readIn <= 0)
                    {
                        UpdateRenderedSamplesUnderLock(ch);
                        return outFrame;
                    }

                    _clockPulledSamples += (long)readIn * ch;
                    _resampleSourceValidFrames = readIn;
                    _resampleSourceCursor = 0;
                }

                int srcIdx = _resampleSourceCursor * ch;
                _resampleSourceCursor++;

                if (!_resampleHistoryPrimed)
                {
                    if (_sincPrimeCount == 0)
                    {
                        for (int k = 0; k < SincHalfTaps; k++)
                        {
                            int off = k * ch;
                            for (int c = 0; c < ch; c++)
                            {
                                float v = srcBuf[srcIdx + c];
                                Unsafe.Add(ref genHistRef, off + c) = v;
                                Unsafe.Add(ref genHistRef, ringStride + off + c) = v;
                            }
                        }
                        _sincPrimeCount = SincHalfTaps;
                    }
                    else
                    {
                        int off = _sincPrimeCount * ch;
                        for (int c = 0; c < ch; c++)
                        {
                            float v = srcBuf[srcIdx + c];
                            Unsafe.Add(ref genHistRef, off + c) = v;
                            Unsafe.Add(ref genHistRef, ringStride + off + c) = v;
                        }
                        _sincPrimeCount++;
                    }

                    if (_sincPrimeCount >= SincTaps)
                    {
                        _resampleHistoryPrimed = true;
                        _sincHistPos = 0;
                        _resampleFracPhase = 0.0;
                    }
                }
                else
                {
                    int off = _sincHistPos * ch;
                    for (int c = 0; c < ch; c++)
                    {
                        float v = srcBuf[srcIdx + c];
                        Unsafe.Add(ref genHistRef, off + c) = v;
                        Unsafe.Add(ref genHistRef, ringStride + off + c) = v;
                    }
                    _sincHistPos = (_sincHistPos + 1) & (SincTaps - 1);
                    _resampleFracPhase -= 1.0;
                }
            }

            double scaledPhase = _resampleFracPhase * SincPhases;
            int phaseIdx = (int)scaledPhase;
            if ((uint)phaseIdx >= SincPhases) phaseIdx = SincPhases - 1;
            float phaseFrac = (float)(scaledPhase - phaseIdx);

            int w0Base = phaseIdx * SincTaps;
            int w1Base = w0Base + SincTaps;
            int histBase = _sincHistPos * ch;
            int outBase = outFrame * ch;
            float framePeak = 0f;

            for (int c = 0; c < ch; c++)
            {
                float s0 = 0f, s1 = 0f;
                for (int t = 0; t < SincTaps; t++)
                {
                    float sample = Unsafe.Add(ref genHistRef, histBase + t * ch + c);
                    s0 += sample * Unsafe.Add(ref genTableRef, w0Base + t);
                    s1 += sample * Unsafe.Add(ref genTableRef, w1Base + t);
                }

                float y = s0 + (s1 - s0) * phaseFrac;
                targetSpan[outBase + c] = y;
                framePeak = MathF.Max(framePeak, MathF.Abs(y));
            }

            float guardScale = TruePeakLimiter.SoftCeilingScale(framePeak);
            if (guardScale < 1.0f)
            {
                for (int c = 0; c < ch; c++)
                    targetSpan[outBase + c] *= guardScale;
            }

            outFrame++;
            _resampleFracPhase += step;
        }

        UpdateRenderedSamplesUnderLock(ch);
        return outFrame;
    }

    private void CaptureCrossfadeTailUnderLock()
    {
        int ch = Math.Clamp(_channels, 1, 8);
        int totalSamples = CrossfadeFrames * ch;
        Span<float> tailSpan = _crossfadeTail.AsSpan(0, totalSamples);
        tailSpan.Clear();

        if (MathF.Abs(_lastWasapiL) <= 0.0005f && MathF.Abs(_lastWasapiR) <= 0.0005f)
        {
            _crossfadeTailFrames = 0;
            return;
        }

        int framesRead = 0;
        if (_callback != null)
        {
            try
            {
                framesRead = Math.Clamp(ReadCallbackWithResamplingUnderLock(tailSpan, CrossfadeFrames), 0, CrossfadeFrames);
            }
            catch
            {
                framesRead = 0;
            }
        }

        float rawTail0L = framesRead > 0 ? tailSpan[0] : 0f;
        float rawTail0R = (framesRead > 0 && ch >= 2) ? tailSpan[1] : rawTail0L;

        if (framesRead > 0)
        {
            Span<float> validTail = tailSpan[..(framesRead * ch)];
            _gainProcessor.Process(validTail);
            if (_fadeState != FadeState.None)
            {
                _ = ApplyFadeEnvelope(validTail, framesRead, ch, _fadeState, ref _fadeGain);
            }

            rawTail0L = validTail[0];
            rawTail0R = ch >= 2 ? validTail[1] : validTail[0];
        }

        float lastL = _lastWasapiL;
        float lastR = _lastWasapiR;
        float slopeL = _lastWasapiL - _prevWasapiL;
        float slopeR = _lastWasapiR - _prevWasapiR;

        if (framesRead >= 2)
        {
            int lastIdx = (framesRead - 1) * ch;
            int prevIdx = (framesRead - 2) * ch;
            lastL = tailSpan[lastIdx];
            lastR = ch >= 2 ? tailSpan[lastIdx + 1] : lastL;
            slopeL = lastL - tailSpan[prevIdx];
            slopeR = (ch >= 2 ? tailSpan[lastIdx + 1] : lastL) - (ch >= 2 ? tailSpan[prevIdx + 1] : tailSpan[prevIdx]);
        }
        else if (framesRead == 1)
        {
            lastL = tailSpan[0];
            lastR = ch >= 2 ? tailSpan[1] : lastL;
            slopeL = lastL - _lastWasapiL;
            slopeR = lastR - _lastWasapiR;
        }

        slopeL = Math.Clamp(slopeL, -0.06f, 0.06f);
        slopeR = Math.Clamp(slopeR, -0.06f, 0.06f);

        int remFrames = CrossfadeFrames - framesRead;
        if (remFrames > 0)
        {
            float invRem = 1.0f / remFrames;
            float m0L = slopeL * remFrames;
            float m0R = slopeR * remFrames;

            for (int f = 0; f < remFrames; f++)
            {
                float t = (f + 1) * invRem;
                float t2 = t * t;
                float t3 = t2 * t;
                float h00 = 2.0f * t3 - 3.0f * t2 + 1.0f;
                float h10 = t3 - 2.0f * t2 + t;

                int idx = (framesRead + f) * ch;
                tailSpan[idx] = Math.Clamp(h00 * lastL + h10 * m0L, -0.985f, 0.985f);
                if (ch >= 2)
                    tailSpan[idx + 1] = Math.Clamp(h00 * lastR + h10 * m0R, -0.985f, 0.985f);
            }
        }

        _crossfadeTailFrames = CrossfadeFrames;

#if AUDIO_SPLICE_AUDIT
        Log.Debug(
            $"[WASAPI-TailCapture] readFromRing={framesRead}f/{CrossfadeFrames}f | " +
            $"lastWasapi=({_lastWasapiL:F4}, {_lastWasapiR:F4}) | rawTail0=({rawTail0L:F4}, {rawTail0R:F4}) | " +
            $"alignedTail0=({tailSpan[0]:F4}, {(ch >= 2 ? tailSpan[1] : tailSpan[0]):F4}) | " +
            $"tailEnd=({tailSpan[(CrossfadeFrames - 1) * ch]:F4}, {(ch >= 2 ? tailSpan[(CrossfadeFrames - 1) * ch + 1] : 0f):F4})");
#endif
    }

    private void WasapiPlaybackLoop(TaskCompletionSource<Exception?> startup)
    {
        int initializationHr = CoInitializeEx(0, COINIT_MULTITHREADED);
        nint mmcssHandle = 0;
        bool wasapiStarted = false;

        try
        {
            if (initializationHr < 0)
                Marshal.ThrowExceptionForHR(initializationHr);
            if (!_playbackRunning || IsDisposed)
                throw new OperationCanceledException("WASAPI initialization was stopped.");

            mmcssHandle = AvSetMmThreadCharacteristicsW("Pro Audio", out _);
            InitializeEventsAndEndpointOnRenderThread();
            startup.TrySetResult(null);
        }
        catch (Exception ex)
        {
            startup.TrySetResult(ex);
            FinishRenderThread(wasapiStarted: false, mmcssHandle, initializationHr);
            return;
        }

        int idleGateClosedTicks = 0;
        uint steadyTargetFrames = Math.Min(_bufferFrameCount, (uint)(_sampleRate * SteadyTargetBufferMs / 1000));
        uint interactiveTargetFrames = Math.Min(_bufferFrameCount, (uint)(_sampleRate * InteractiveTargetBufferMs / 1000));
        uint safeSteadySleepPaddingFrames = (uint)(_sampleRate * 55 / 1000);
        uint lowIdlePaddingThreshold = (uint)(_sampleRate * 22 / 1000);

#if AUDIO_SPLICE_AUDIT
        int postSpliceAuditTicksRemaining = 0;
        long lastSleepStartTick64 = Environment.TickCount64;
        uint lastRequestedSleepMs = 0;
#endif

        try
        {
            while (_playbackRunning && !IsDisposed)
            {
                if (_audioClient == null || _renderClient == null)
                    break;

#if AUDIO_SPLICE_AUDIT
                long wokeUpTick64 = Environment.TickCount64;
                long actualSleepMs = wokeUpTick64 - lastSleepStartTick64;
#endif

                bool isActive;
                FadeState snapshotFadeState;

                lock (_stateLock)
                {
                    snapshotFadeState = _fadeState;
                    isActive = _gateOpen || snapshotFadeState == FadeState.FadingOut;
                }

                if (!isActive)
                {
                    if (wasapiStarted)
                    {
                        if (AudioClientGetCurrentPadding(_audioClient, out uint idlePadding) >= 0)
                        {
                            bool needsIdleRampDown = idlePadding > 0
                                && idlePadding <= lowIdlePaddingThreshold
                                && (MathF.Abs(_lastWasapiL) > 0.0001f || MathF.Abs(_lastWasapiR) > 0.0001f);

                            if (needsIdleRampDown)
                            {
                                uint canWrite = _bufferFrameCount > idlePadding ? _bufferFrameCount - idlePadding : 0;
                                int rampLen = Math.Min((int)canWrite, CrossfadeFrames);
                                if (rampLen > 0 && RenderClientGetBuffer(_renderClient, (uint)rampLen, out byte* pIdleData) >= 0)
                                {
                                    uint flags = AUDCLNT_BUFFERFLAGS_SILENT;
                                    if (pIdleData != null)
                                    {
                                        flags = 0;
                                        Span<float> idleSpan = new((float*)pIdleData, rampLen * _channels);

                                        lock (_stateLock)
                                        {
                                            int tailAvailable = _crossfadeTailFrames;
                                            _crossfadeTailFrames = 0;
                                            int ch = Math.Clamp(_channels, 1, 8);

                                            if (tailAvailable > 0)
                                            {
                                                idleSpan.Clear();
                                                float invRamp = 1.0f / rampLen;
                                                ReadOnlySpan<float> tail = _crossfadeTail.AsSpan(0, tailAvailable * ch);
                                                int useTail = Math.Min(rampLen, tailAvailable);
                                                for (int f = 0; f < useTail; f++)
                                                {
                                                    float t = (f + 1) * invRamp;
                                                    float w = 1.0f - (t * t * (3.0f - 2.0f * t));
                                                    int bIdx = f * _channels;
                                                    int tIdx = f * ch;
                                                    idleSpan[bIdx] = tail[tIdx] * w;
                                                    if (_channels >= 2)
                                                        idleSpan[bIdx + 1] = (ch >= 2 ? tail[tIdx + 1] : tail[tIdx]) * w;
                                                }
                                            }
                                            else
                                            {
                                                WriteHermiteRampToZero(idleSpan, rampLen, _channels, _lastWasapiL, _lastWasapiR);
                                            }
#if AUDIO_SPLICE_AUDIT
                                            Log.Debug($"[WASAPI-Splice] PreventiveIdleRampToZero! idleTicks={idleGateClosedTicks}, idlePadding={idlePadding}f ({idlePadding * 1000 / Math.Max(1, _sampleRate)}ms), from=({_lastWasapiL:F4}, {_lastWasapiR:F4}), usedTail={tailAvailable}f, rampFrames={rampLen}");
#endif
                                            ResetLastWasapiSamples();
                                        }
                                    }
                                    _ = RenderClientReleaseBuffer(_renderClient, (uint)rampLen, flags);
                                    TrackDeviceCommit((uint)rampLen, fromSource: false);
                                }
                            }
                            else if (idlePadding == 0)
                            {
                                lock (_stateLock)
                                {
                                    _crossfadeTailFrames = 0;
                                    ResetLastWasapiSamples();
                                }
                            }
                        }

                        if (++idleGateClosedTicks < IdleTicksBeforeHardwareStop)
                        {
                            _bufferedSamples = 0;
#if AUDIO_SPLICE_AUDIT
                            lastSleepStartTick64 = Environment.TickCount64;
                            lastRequestedSleepMs = InteractiveSleepMs;
#endif
                            SleepOrWakeOnRenderThread(InteractiveSleepMs);
                            continue;
                        }

                        _ = AudioClientStop(_audioClient);
                        _ = AudioClientReset(_audioClient);
                        wasapiStarted = false;
                        _bufferedSamples = 0;

                        lock (_stateLock)
                        {
                            ResetLastWasapiSamples();
                            _crossfadeTailFrames = 0;
                            _crossfadeTailOffset = 0;
                            _crossfadeTotalFrames = 0;
                            _isFlushSeamless = false;
                        }
#if AUDIO_SPLICE_AUDIT
                        Log.Debug("[WASAPI-Splice] Hardware AudioClientStopped after idle timeout");
#endif
                    }

                    idleGateClosedTicks = 0;
#if AUDIO_SPLICE_AUDIT
                    lastSleepStartTick64 = Environment.TickCount64;
                    lastRequestedSleepMs = INFINITE;
#endif
                    _ = WaitForSingleObject(_wakeControlEvent, INFINITE);
                    continue;
                }

#if AUDIO_SPLICE_AUDIT
                int closedTicksBeforeWake = idleGateClosedTicks;
#endif
                idleGateClosedTicks = 0;

                int hrPadding = AudioClientGetCurrentPadding(_audioClient, out uint paddingFrames);
                if (hrPadding < 0)
                {
                    if (IsDeviceInvalidatedHr(hrPadding) && TryHotSwapEndpointOnRenderThread(ref wasapiStarted))
                        continue;

                    HandleFatalDeviceLossOnRenderThread(hrPadding);
                    break;
                }

                _bufferedSamples = (int)(paddingFrames * (uint)_channels);

                bool isInteractive = snapshotFadeState != FadeState.None
                                  || Environment.TickCount64 < Volatile.Read(ref _interactiveUntilTick64);

                bool hasSeamlessPending;
                lock (_stateLock)
                {
                    if (paddingFrames == 0 && _crossfadeTailFrames > 0)
                    {
                        _crossfadeTailFrames = 0;
                        _crossfadeTailOffset = 0;
                        _crossfadeTotalFrames = 0;
                        ResetLastWasapiSamples();
                    }
                    hasSeamlessPending = _isFlushSeamless;
                }

                uint targetFillFrames = isInteractive ? interactiveTargetFrames : steadyTargetFrames;
                if (hasSeamlessPending && targetFillFrames < paddingFrames + CrossfadeFrames)
                {
                    targetFillFrames = Math.Min(_bufferFrameCount, paddingFrames + CrossfadeFrames);
                }

                uint availableFrames = targetFillFrames > paddingFrames
                    ? targetFillFrames - paddingFrames
                    : 0;

                if (!wasapiStarted && paddingFrames == 0 && availableFrames > 0)
                {
                    // Commit a 10 ms silent lead-in before AudioClientStart so hardware/APO wake-up after Reset() never clicks on FadeIn.
                    uint leadInFrames = Math.Min((uint)Math.Max(1, _sampleRate / 100), availableFrames);
                    int hrGetLead = RenderClientGetBuffer(_renderClient, leadInFrames, out _);
                    if (hrGetLead < 0)
                    {
                        if (IsDeviceInvalidatedHr(hrGetLead) && TryHotSwapEndpointOnRenderThread(ref wasapiStarted))
                            continue;

                        HandleFatalDeviceLossOnRenderThread(hrGetLead);
                        break;
                    }

                    int hrRelLead = RenderClientReleaseBuffer(_renderClient, leadInFrames, AUDCLNT_BUFFERFLAGS_SILENT);
                    if (hrRelLead < 0)
                    {
                        if (IsDeviceInvalidatedHr(hrRelLead) && TryHotSwapEndpointOnRenderThread(ref wasapiStarted))
                            continue;

                        HandleFatalDeviceLossOnRenderThread(hrRelLead);
                        break;
                    }

                    TrackDeviceCommit(leadInFrames, fromSource: false);

                    int hrStartLead = AudioClientStart(_audioClient);
                    if (hrStartLead < 0)
                    {
                        if (IsDeviceInvalidatedHr(hrStartLead) && TryHotSwapEndpointOnRenderThread(ref wasapiStarted))
                            continue;

                        HandleFatalDeviceLossOnRenderThread(hrStartLead);
                        break;
                    }

                    wasapiStarted = true;
                    continue;
                }

                if (availableFrames > 0)
                {
                    int hrGet = RenderClientGetBuffer(_renderClient, availableFrames, out byte* pData);
                    if (hrGet < 0)
                    {
                        if (IsDeviceInvalidatedHr(hrGet) && TryHotSwapEndpointOnRenderThread(ref wasapiStarted))
                            continue;

                        HandleFatalDeviceLossOnRenderThread(hrGet);
                        break;
                    }

                    uint releaseFlags = 0;
                    uint framesToCommit = availableFrames;
                    bool committedSource = false;

                    if (pData != null)
                    {
                        int totalFloats = (int)(availableFrames * (uint)_channels);
                        Span<float> targetSpan = new((float*)pData, totalFloats);

                        int pcmFramesRead = 0;
                        int validPcmFrames = 0;
                        FadeState currentFadeState;
                        float currentFadeGain;
                        bool gateActiveDuringPull = false;
                        bool doSeamlessBridge = false;
                        int tailFramesAvailable = 0;
                        float prevLBeforeChunk;
                        float prevRBeforeChunk;
                        float prevSlopeL;
                        float prevSlopeR;
                        float rawFirstNewL = 0f;
                        float rawFirstNewR = 0f;

                        lock (_stateLock)
                        {
                            currentFadeState = _fadeState;
                            currentFadeGain = _fadeGain;
                            prevLBeforeChunk = _lastWasapiL;
                            prevRBeforeChunk = _lastWasapiR;
                            prevSlopeL = _lastWasapiL - _prevWasapiL;
                            prevSlopeR = _lastWasapiR - _prevWasapiR;

                            gateActiveDuringPull = _gateOpen || currentFadeState == FadeState.FadingOut;
                            if (gateActiveDuringPull && _callback != null)
                            {
                                int framesToPull = (int)availableFrames;
                                if (currentFadeState == FadeState.FadingOut)
                                {
                                    int fadeRemainingFrames = Math.Max(1, (int)MathF.Ceiling(currentFadeGain * FadeFrames));
                                    if (framesToPull > fadeRemainingFrames)
                                        framesToPull = fadeRemainingFrames;
                                }

                                pcmFramesRead = ReadCallbackWithResamplingUnderLock(targetSpan, framesToPull);
                            }

                            if (pcmFramesRead > 0)
                            {
                                Volatile.Write(ref _consecutiveUnderrunCount, 0);

                                validPcmFrames = Math.Min(pcmFramesRead, (int)availableFrames);
                                int validPcmFloats = validPcmFrames * _channels;
                                Span<float> validPcmSpan = targetSpan[..validPcmFloats];

                                framesToCommit = (uint)validPcmFrames;
                                committedSource = true;

                                _gainProcessor.Process(validPcmSpan);

                                if (currentFadeState != FadeState.None)
                                {
                                    bool fadeCompleted = ApplyFadeEnvelope(
                                        validPcmSpan,
                                        validPcmFrames,
                                        _channels,
                                        currentFadeState,
                                        ref currentFadeGain);

                                    if (_fadeState == currentFadeState)
                                    {
                                        _fadeGain = currentFadeGain;
                                        if (fadeCompleted)
                                        {
                                            if (currentFadeState == FadeState.FadingOut)
                                            {
                                                _gateOpen = false;
                                            }

                                            _fadeState = FadeState.None;
                                        }
                                    }
                                }

                                int bridgeStartOffset = 0;
                                int bridgeTotalFrames = 0;
                                bool useCapturedTail = false;

                                if (_isFlushSeamless)
                                {
                                    doSeamlessBridge = true;
                                    if (_crossfadeTotalFrames == 0)
                                    {
                                        _crossfadeTailOffset = 0;
                                        if (_crossfadeTailFrames > 0 && (MathF.Abs(prevLBeforeChunk) > 0.0005f || MathF.Abs(prevRBeforeChunk) > 0.0005f))
                                        {
                                            _crossfadeTotalFrames = _crossfadeTailFrames;
                                        }
                                        else
                                        {
                                            _crossfadeTailFrames = 0;
                                            _crossfadeTotalFrames = FadeFrames;
                                        }
                                    }

                                    bridgeStartOffset = _crossfadeTailOffset;
                                    bridgeTotalFrames = _crossfadeTotalFrames;
                                    tailFramesAvailable = _crossfadeTailFrames;
                                    useCapturedTail = _crossfadeTailFrames > 0;

                                    int consumedBridge = Math.Min(validPcmFrames, bridgeTotalFrames - bridgeStartOffset);
                                    _crossfadeTailOffset = bridgeStartOffset + consumedBridge;
                                    if (_crossfadeTailOffset >= bridgeTotalFrames)
                                    {
                                        _isFlushSeamless = false;
                                        _crossfadeTailFrames = 0;
                                        _crossfadeTailOffset = 0;
                                        _crossfadeTotalFrames = 0;
                                    }
                                }

                                rawFirstNewL = validPcmSpan[0];
                                rawFirstNewR = _channels >= 2 ? validPcmSpan[1] : rawFirstNewL;

                                if (doSeamlessBridge && bridgeTotalFrames > 0)
                                {
#if AUDIO_SPLICE_AUDIT
                                    postSpliceAuditTicksRemaining = 5;
#endif
                                    int ch = Math.Clamp(_channels, 1, 8);
                                    int mixFrames = Math.Min(validPcmFrames, bridgeTotalFrames - bridgeStartOffset);
                                    float invTotal = 1.0f / bridgeTotalFrames;

                                    if (useCapturedTail)
                                    {
                                        ReadOnlySpan<float> tail = _crossfadeTail.AsSpan(0, tailFramesAvailable * ch);

                                        for (int f = 0; f < mixFrames; f++)
                                        {
                                            int globalFrame = bridgeStartOffset + f;
                                            float t = globalFrame * invTotal;
                                            float wNew = t * t * (3.0f - 2.0f * t);
                                            float wOld = 1.0f - wNew;
                                            int bIdx = f * _channels;
                                            int tIdx = globalFrame * ch;

                                            validPcmSpan[bIdx] = Math.Clamp(tail[tIdx] * wOld + validPcmSpan[bIdx] * wNew, -0.985f, 0.985f);
                                            if (_channels >= 2)
                                            {
                                                float tR = ch >= 2 ? tail[tIdx + 1] : tail[tIdx];
                                                validPcmSpan[bIdx + 1] = Math.Clamp(tR * wOld + validPcmSpan[bIdx + 1] * wNew, -0.985f, 0.985f);
                                            }
                                        }
                                    }
                                    else
                                    {
                                        for (int f = 0; f < mixFrames; f++)
                                        {
                                            float t = (bridgeStartOffset + f + 1) * invTotal;
                                            float wNew = t * t * (3.0f - 2.0f * t);
                                            int bIdx = f * _channels;
                                            for (int c = 0; c < _channels; c++)
                                                validPcmSpan[bIdx + c] *= wNew;
                                        }
                                    }
                                }

                                if (validPcmFrames >= 2)
                                {
                                    int lastBase = (validPcmFrames - 1) * _channels;
                                    int prevBase = (validPcmFrames - 2) * _channels;
                                    _prevWasapiL = validPcmSpan[prevBase];
                                    _prevWasapiR = _channels >= 2 ? validPcmSpan[prevBase + 1] : _prevWasapiL;
                                    _lastWasapiL = validPcmSpan[lastBase];
                                    _lastWasapiR = _channels >= 2 ? validPcmSpan[lastBase + 1] : _lastWasapiL;
                                }
                                else if (validPcmFrames == 1)
                                {
                                    _prevWasapiL = _lastWasapiL;
                                    _prevWasapiR = _lastWasapiR;
                                    _lastWasapiL = validPcmSpan[0];
                                    _lastWasapiR = _channels >= 2 ? validPcmSpan[1] : _lastWasapiL;
                                }
                            }
                        }

                        if (pcmFramesRead <= 0)
                        {
                            if (!gateActiveDuringPull)
                            {
                                // Gate was closed concurrently by Flush()/Stop(): avoid mistaking a seamless flush for underrun.
                                framesToCommit = 0;
                            }
                            else if (paddingFrames > (uint)(_sampleRate / 80))
                            {
                                framesToCommit = 0;
                            }
                            else if (MathF.Abs(_lastWasapiL) > 0.0001f || MathF.Abs(_lastWasapiR) > 0.0001f)
                            {
                                int rampLen = Math.Min((int)availableFrames, CrossfadeFrames);
                                WriteHermiteRampToZero(targetSpan, rampLen, _channels, _lastWasapiL, _lastWasapiR);
#if AUDIO_SPLICE_AUDIT
                                Log.Warn($"[WASAPI-Splice] UnderrunRampToZero! paddingFrames={paddingFrames}f ({paddingFrames * 1000 / Math.Max(1, _sampleRate)}ms), from=({_lastWasapiL:F4}, {_lastWasapiR:F4}), rampLen={rampLen}");
#endif
                                framesToCommit = (uint)rampLen;
                                releaseFlags = 0;

                                lock (_stateLock)
                                {
                                    ResetLastWasapiSamples();
                                    _isFlushSeamless = true;
                                    _crossfadeTailFrames = 0;
                                    _crossfadeTailOffset = 0;
                                    _crossfadeTotalFrames = 0;
                                    if (_fadeState == FadeState.FadingOut)
                                    {
                                        _gateOpen = false;
                                        _fadeState = FadeState.None;
                                        _fadeGain = 0f;
                                    }
                                }
                            }
                            else
                            {
                                // Never commit 75ms of silence on a transient decoder hiccup: cap silence to <= 8ms (or 0 if padded)
                                // so decoded audio is picked up on the very next interactive tick without time-stretching!
                                uint minSilenceFrames = (uint)Math.Max(1, _sampleRate / 125); // 8 ms
                                framesToCommit = paddingFrames >= minSilenceFrames
                                    ? 0u
                                    : Math.Min(availableFrames, minSilenceFrames - paddingFrames);
                                releaseFlags = framesToCommit > 0 ? AUDCLNT_BUFFERFLAGS_SILENT : 0u;

                                lock (_stateLock)
                                {
                                    if (_fadeState == FadeState.FadingOut)
                                    {
                                        _gateOpen = false;
                                        _fadeState = FadeState.None;
                                        _fadeGain = 0f;
                                    }
                                }
                            }

                            if (gateActiveDuringPull && _gateOpen)
                            {
                                int underruns = Interlocked.Increment(ref _consecutiveUnderrunCount);
                                if (underruns == UnderrunLogThreshold)
                                    Log.Warn($"[WinAudioBackend] ⚠ {underruns} WASAPI underruns");

                                if (underruns == StarvationThreshold)
                                {
                                    Log.Error($"[WinAudioBackend] Starvation detected: {underruns} consecutive underruns");
                                    var starvationCb = _onStarvation;
                                    if (starvationCb != null)
                                        ThreadPool.UnsafeQueueUserWorkItem(static s => ((Action)s!).Invoke(), starvationCb);
                                }
                            }
                        }
                        else
                        {
#if AUDIO_SPLICE_AUDIT
                            Span<float> validPcmSpan = targetSpan[..(validPcmFrames * _channels)];
                            float new0L = validPcmSpan[0];
                            float new0R = _channels >= 2 ? validPcmSpan[1] : new0L;
                            float boundaryStepL = MathF.Abs(new0L - prevLBeforeChunk);
                            float boundaryStepR = MathF.Abs(new0R - prevRBeforeChunk);
                            float boundaryStepMax = MathF.Max(boundaryStepL, boundaryStepR);

                            float boundaryD2L = MathF.Abs((new0L - prevLBeforeChunk) - prevSlopeL);
                            float boundaryD2R = MathF.Abs((new0R - prevRBeforeChunk) - prevSlopeR);
                            float boundaryD2Max = MathF.Max(boundaryD2L, boundaryD2R);

                            float maxStepBoth = boundaryStepMax;
                            float maxD2Both = boundaryD2Max;
                            int maxStepFrame = 0;
                            int maxD2Frame = 0;

                            float pL = new0L, pR = new0R;
                            float ppL = prevLBeforeChunk, ppR = prevRBeforeChunk;

                            for (int f = 1; f < validPcmFrames; f++)
                            {
                                float cL = validPcmSpan[f * _channels];
                                float cR = _channels >= 2 ? validPcmSpan[f * _channels + 1] : cL;

                                float st = MathF.Max(MathF.Abs(cL - pL), MathF.Abs(cR - pR));
                                if (st > maxStepBoth)
                                {
                                    maxStepBoth = st;
                                    maxStepFrame = f;
                                }

                                float d2 = MathF.Max(MathF.Abs(cL - 2f * pL + ppL), MathF.Abs(cR - 2f * pR + ppR));
                                if (d2 > maxD2Both)
                                {
                                    maxD2Both = d2;
                                    maxD2Frame = f;
                                }

                                ppL = pL; ppR = pR;
                                pL = cL; pR = cR;
                            }

                            if (doSeamlessBridge || postSpliceAuditTicksRemaining > 0 || closedTicksBeforeWake > 0 || paddingFrames == 0)
                            {
                                if (postSpliceAuditTicksRemaining > 0)
                                    postSpliceAuditTicksRemaining--;

                                Log.Debug(
                                    $"[WASAPI-Audit] bridge={doSeamlessBridge}, fade={currentFadeState}(g={currentFadeGain:F2}), tail={tailFramesAvailable}f, " +
                                    $"padBefore={paddingFrames}f ({paddingFrames * 1000 / Math.Max(1, _sampleRate)}ms), req={availableFrames}f, written={validPcmFrames}f, " +
                                    $"sleep={actualSleepMs}ms(req={lastRequestedSleepMs}ms) | " +
                                    $"L:{prevLBeforeChunk:F4}->{new0L:F4}(raw:{rawFirstNewL:F4}) R:{prevRBeforeChunk:F4}->{new0R:F4}(raw:{rawFirstNewR:F4}) | " +
                                    $"bStep={boundaryStepMax:F4}, bD2={boundaryD2Max:F4}, maxStep={maxStepBoth:F4}@{maxStepFrame}, maxD2={maxD2Both:F4}@{maxD2Frame}");
                            }
#endif
                        }
                    }
                    else
                    {
                        releaseFlags = AUDCLNT_BUFFERFLAGS_SILENT;
                    }

                    int hrRel = RenderClientReleaseBuffer(_renderClient, framesToCommit, releaseFlags);
                    if (hrRel < 0)
                    {
                        if (IsDeviceInvalidatedHr(hrRel) && TryHotSwapEndpointOnRenderThread(ref wasapiStarted))
                            continue;

                        HandleFatalDeviceLossOnRenderThread(hrRel);
                        break;
                    }

                    uint totalBufferedFrames = paddingFrames + framesToCommit;
                    _bufferedSamples = (int)(totalBufferedFrames * (uint)_channels);
                    paddingFrames = totalBufferedFrames;
                    TrackDeviceCommit(framesToCommit, committedSource);
                }

                PublishRenderClock(paddingFrames);

                if (!wasapiStarted)
                {
                    int hrStart = AudioClientStart(_audioClient);
                    if (hrStart < 0)
                    {
                        if (IsDeviceInvalidatedHr(hrStart) && TryHotSwapEndpointOnRenderThread(ref wasapiStarted))
                            continue;

                        HandleFatalDeviceLossOnRenderThread(hrStart);
                        break;
                    }
                    wasapiStarted = true;
                }

                uint sleepMs = (isInteractive || paddingFrames < safeSteadySleepPaddingFrames)
                    ? InteractiveSleepMs
                    : SteadySleepMs;
#if AUDIO_SPLICE_AUDIT
                lastSleepStartTick64 = Environment.TickCount64;
                lastRequestedSleepMs = sleepMs;
#endif
                SleepOrWakeOnRenderThread(sleepMs);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[WinAudioBackend] WASAPI playback thread exception: {ex.Message}");
        }
        finally
        {
            FinishRenderThread(wasapiStarted, mmcssHandle, initializationHr);
        }
    }

    private void FinishRenderThread(bool wasapiStarted, nint mmcssHandle, int initializationHr)
    {
        try { CleanupAllResourcesOnRenderThread(wasapiStarted); }
        catch (Exception ex) { Log.Warn($"[WinAudioBackend] WASAPI cleanup error: {ex.Message}"); }
        finally
        {
            _playbackRunning = false;
            if (mmcssHandle != 0)
                _ = AvRevertMmThreadCharacteristics(mmcssHandle);
            if (initializationHr >= 0)
                CoUninitialize();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDeviceInvalidatedHr(int hr) =>
        hr is AUDCLNT_E_DEVICE_INVALIDATED
           or AUDCLNT_E_ENDPOINT_CREATE_FAILED
           or AUDCLNT_E_SERVICE_NOT_RUNNING
           or AUDCLNT_E_NOT_INITIALIZED;

    private void HandleFatalDeviceLossOnRenderThread(int hr)
    {
        Log.Error($"[WinAudioBackend] WASAPI endpoint lost (HRESULT: 0x{hr:X8}) — closing gate and preserving ring buffer");

        _playbackRunning = false;
        _bufferedSamples = 0;

        lock (_stateLock)
        {
            _gateOpen = false;
            _fadeState = FadeState.None;
            _fadeGain = 0f;
            _crossfadeTailFrames = 0;
        }

        _deviceLost = true;
        StartDeviceWatcher();

        var lostCb = _onDeviceLost;
        if (lostCb != null)
            ThreadPool.UnsafeQueueUserWorkItem(static s => ((Action)s!).Invoke(), lostCb);
    }

    /// <summary>
    /// Applies a C1-smooth micro-fade envelope (fade-in / fade-out) directly to a <see cref="Span{T}"/> without allocations or data races.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ApplyFadeEnvelope(
        Span<float> buffer,
        int frames,
        int channels,
        FadeState fadeState,
        ref float fadeGain)
    {
        if (fadeState == FadeState.None || buffer.IsEmpty || frames <= 0 || channels <= 0)
            return false;

        float gain = fadeGain;
        const float step = 1.0f / FadeFrames;
        ref float bufRef = ref MemoryMarshal.GetReference(buffer);

        int maxFrames = Math.Min(frames, buffer.Length / channels);

        for (int frame = 0; frame < maxFrames; frame++)
        {
            if (fadeState == FadeState.FadingIn)
            {
                gain = MathF.Min(1f, gain + step);
                if (gain >= 1f)
                {
                    fadeGain = 1f;
                    return true;
                }
            }
            else
            {
                gain = MathF.Max(0f, gain - step);
                if (gain <= 0f)
                {
                    int clearStart = frame * channels;
                    if (clearStart < buffer.Length)
                        buffer[clearStart..].Clear();

                    fadeGain = 0f;
                    return true;
                }
            }

            float smoothGain = gain * gain * (3.0f - 2.0f * gain);
            int baseIdx = frame * channels;
            for (int ch = 0; ch < channels; ch++)
            {
                Unsafe.Add(ref bufRef, baseIdx + ch) *= smoothGain;
            }
        }

        fadeGain = gain;
        return false;
    }

    #endregion

    #region Playback Flow Control

    /// <inheritdoc/>
    public void ActivateFillLoop()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }

    /// <inheritdoc/>
    public bool WaitForWarmup(int timeoutMs = 100) => !IsDisposed && _sessionInitialized;

    /// <inheritdoc/>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!_sessionInitialized) return;

        if (_deviceLost)
            throw new AudioDeviceException("Error_NoAudioDevice");

        lock (_stateLock)
        {
            if (_gateOpen && _fadeState != FadeState.FadingOut) return;

            bool wasFadingOut = _fadeState == FadeState.FadingOut && _fadeGain > 0.001f;
            _gateOpen = true;

            if (wasFadingOut)
            {
                _fadeState = FadeState.FadingIn;
                _isFlushSeamless = false;
                _crossfadeTailFrames = 0;
                _crossfadeTailOffset = 0;
                _crossfadeTotalFrames = 0;
            }
            else if (_isFlushSeamless)
            {
                _fadeState = FadeState.None;
                _fadeGain = 1f;
            }
            else
            {
                _fadeState = FadeState.FadingIn;
                if (_fadeGain is <= 0f or >= 1f)
                    _fadeGain = 0f;
            }
        }

        Volatile.Write(ref _interactiveUntilTick64, Environment.TickCount64 + InteractiveHoldDurationMs);
        SignalWakeEvent();
    }

    /// <inheritdoc/>
    public void Stop()
    {
        if (!_sessionInitialized) return;

        lock (_stateLock)
        {
            if (!_gateOpen && _fadeState != FadeState.FadingIn) return;

            if (_fadeState == FadeState.None)
                _fadeGain = 1.0f;

            _fadeState = FadeState.FadingOut;
            _isFlushSeamless = false;
            _crossfadeTailFrames = 0;
            _crossfadeTailOffset = 0;
            _crossfadeTotalFrames = 0;
        }

        Volatile.Write(ref _interactiveUntilTick64, Environment.TickCount64 + InteractiveHoldDurationMs);
        SignalWakeEvent();
    }

    /// <inheritdoc/>
    public void Flush()
    {
        if (IsDisposed) return;

        lock (_stateLock)
        {
            if (_gateOpen || _bufferedSamples > 0 || MathF.Abs(_lastWasapiL) > 0.0001f || MathF.Abs(_lastWasapiR) > 0.0001f)
            {
                if (_crossfadeTailFrames == 0)
                    CaptureCrossfadeTailUnderLock();

                _isFlushSeamless = _crossfadeTailFrames > 0;
            }
            else
            {
                _isFlushSeamless = false;
            }

            ResetResamplerStateUnderLock();
            _crossfadeTailOffset = 0;
            _crossfadeTotalFrames = 0;
            _gateOpen = false;
            _fadeState = FadeState.None;
            _fadeGain = 0f;
            _bufferedSamples = 0;
        }

        Volatile.Write(ref _consecutiveUnderrunCount, 0);
        Volatile.Write(ref _interactiveUntilTick64, Environment.TickCount64 + InteractiveHoldDurationMs);
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetVolumeGain(float gain)
    {
        _gainProcessor.SetVolumeGain(gain);
        Volatile.Write(ref _interactiveUntilTick64, Environment.TickCount64 + InteractiveHoldDurationMs);
        SignalWakeEvent();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SleepOrWakeOnRenderThread(uint sleepMs)
    {
        if (sleepMs == 0) return;

        nint timer = _highResWaitableTimer;
        nint wake = _wakeControlEvent;
        if (timer != 0 && wake != 0 && sleepMs != INFINITE)
        {
            long dueTime100ns = -sleepMs * HnsPerMillisecond;
            if (SetWaitableTimer(timer, in dueTime100ns, 0, 0, 0, 0) != 0)
            {
                nint* handles = stackalloc nint[2];
                handles[0] = wake;
                handles[1] = timer;
                _ = WaitForMultipleObjects(2, handles, bWaitAll: 0, sleepMs + 15);
                return;
            }
        }

        _ = WaitForSingleObject(wake, sleepMs);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SignalWakeEvent()
    {
        nint ev = _wakeControlEvent;
        if (ev != 0)
            _ = SetEvent(ev);
    }

    #endregion

    #region Device Watcher & Thread Stop

    private void StartDeviceWatcher()
    {
        if (IsDisposed) return;
        StopDeviceWatcher();

        var timer = new Timer(OnDeviceWatchTick, null, DeviceWatchIntervalMs, DeviceWatchIntervalMs);
        var existing = Interlocked.Exchange(ref _deviceWatchTimer, timer);
        existing?.Dispose();

        if (IsDisposed)
            Interlocked.Exchange(ref _deviceWatchTimer, null)?.Dispose();
    }

    private void StopDeviceWatcher() =>
        Interlocked.Exchange(ref _deviceWatchTimer, null)?.Dispose();

    private void OnDeviceWatchTick(object? state)
    {
        if (IsDisposed || !_deviceLost)
        {
            StopDeviceWatcher();
            return;
        }

        int hrInit = CoInitializeEx(0, COINIT_MULTITHREADED);
        void* pEnum = null;
        void* pDev = null;

        try
        {
            int hr = CoCreateInstance(
                in CLSID_MMDeviceEnumerator,
                0,
                CLSCTX_ALL,
                in IID_IMMDeviceEnumerator,
                out pEnum);

            if (hr >= 0 && pEnum != null)
            {
                hr = EnumeratorGetDefaultEndpoint(pEnum, EDataFlow_eRender, ERole_eMultimedia, out pDev);
                if (hr >= 0 && pDev != null)
                {
                    StopDeviceWatcher();
                    Log.Info("[WinAudioBackend] Default WASAPI endpoint verified available — triggering auto-recovery");

                    var cb = _onDeviceAvailable;
                    if (cb != null)
                        ThreadPool.UnsafeQueueUserWorkItem(static s => ((Action)s!).Invoke(), cb);
                }
            }
        }
        catch
        {
        }
        finally
        {
            SafeRelease(ref pDev);
            SafeRelease(ref pEnum);
            if (hrInit >= 0)
                CoUninitialize();
        }
    }

    private void StopPlaybackThread()
    {
        _playbackRunning = false;
        SignalWakeEvent();

        if (_playbackThread is { IsAlive: true } owner
            && !owner.Join(PlaybackThreadJoinTimeoutMs))
            throw new TimeoutException("The WASAPI render thread did not stop; its resources remain owned by it.");

        _playbackThread = null;
    }

    #endregion

    #region Dispose

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        // Interrupt an in-progress initialization before waiting for its lifecycle lock.
        _disposeCts.Cancel();
        lock (_threadLifecycleLock)
        {
            _gateOpen = false;
            StopDeviceWatcher();
            try { StopPlaybackThread(); }
            catch (TimeoutException ex)
            {
                // The old render thread retains its own COM resources until it exits. No restart
                // is possible after Dispose and no native handle is freed from this thread.
                Log.Warn($"[WinAudioBackend] {ex.Message}");
            }
            finally
            {
                _disposeCts.Dispose();
                _onDeviceAvailable = null;
                _onDeviceLost = null;
                _onStarvation = null;
            }
        }
        Log.Debug("[WinAudioBackend] Disposed");
    }

    #endregion
}