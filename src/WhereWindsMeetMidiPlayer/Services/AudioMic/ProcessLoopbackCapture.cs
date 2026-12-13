using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace WhereWindsMeetMidiPlayer.Services.AudioMic;

/// <summary>
/// Captures audio exclusively from a target Windows process tree (e.g., Spotify or a browser)
/// using Windows 10 (Build 20348+) / Windows 11 WASAPI Process Loopback, excluding Discord/game audio.
/// </summary>
public sealed class ProcessLoopbackCapture : IWaveIn
{
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const ushort VtBlob = 65;

    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    private readonly int _targetProcessId;
    private readonly object _stateGate = new();
    private CancellationTokenSource? _cts;
    private Thread? _captureThread;
    private bool _disposed;

    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public event EventHandler<WaveInEventArgs>? DataAvailable;

    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public ProcessLoopbackCapture(int targetProcessId)
    {
        if (targetProcessId <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetProcessId), "Target process ID must be positive.");

        _targetProcessId = targetProcessId;
    }

    public void StartRecording()
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("Per-app WASAPI Process Loopback requires Windows 10 Build 20348 or Windows 11.");

        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_captureThread is not null)
                return;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _captureThread = new Thread(() => RunCaptureLoop(token))
            {
                Name = $"Debra-ProcLoopback-{_targetProcessId}",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _captureThread.SetApartmentState(ApartmentState.MTA);
            _captureThread.Start();
        }
    }

    public void StopRecording()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        lock (_stateGate)
        {
            cts = _cts;
            thread = _captureThread;
            _cts = null;
            _captureThread = null;
        }

        try
        {
            cts?.Cancel();
            if (thread is not null && Thread.CurrentThread != thread)
                thread.Join(1500);
        }
        catch
        {
            // Ignore shutdown join races cleanly.
        }
        finally
        {
            cts?.Dispose();
        }
    }

    private void RunCaptureLoop(CancellationToken token)
    {
        Exception? failure = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClientCom? captureClient = null;
        EventWaitHandle? sampleReadyEvent = null;

        try
        {
            audioClient = ActivateProcessLoopbackClient(_targetProcessId, token);

            var mixFormat = WaveFormat;
            var emptySessionGuid = Guid.Empty;
            var streamFlags = AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback;

            var hr = audioClient.Initialize(
                AudioClientShareMode.Shared,
                streamFlags,
                hnsBufferDuration: 200_000, // 20 ms
                hnsPeriodicity: 0,
                mixFormat,
                ref emptySessionGuid);
            Marshal.ThrowExceptionForHR(hr);

            sampleReadyEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            Marshal.ThrowExceptionForHR(audioClient.SetEventHandle(sampleReadyEvent.SafeWaitHandle.DangerousGetHandle()));

            Marshal.ThrowExceptionForHR(audioClient.GetService(IidIAudioCaptureClient, out var serviceObj));
            captureClient = (IAudioCaptureClientCom)serviceObj;

            Marshal.ThrowExceptionForHR(audioClient.Start());

            var blockAlign = mixFormat.BlockAlign;
            var packetBuffer = new byte[mixFormat.AverageBytesPerSecond / 5];
            var waitHandles = new WaitHandle[] { sampleReadyEvent, token.WaitHandle };

            while (!token.IsCancellationRequested)
            {
                var signaled = WaitHandle.WaitAny(waitHandles, 100);
                if (token.IsCancellationRequested || signaled == 1)
                    break;

                DrainPackets(captureClient, blockAlign, ref packetBuffer, token);
            }

            try
            {
                audioClient.Stop();
            }
            catch
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            if (captureClient is not null)
                Marshal.ReleaseComObject(captureClient);
            if (audioClient is not null)
                Marshal.ReleaseComObject(audioClient);
            sampleReadyEvent?.Dispose();

            lock (_stateGate)
            {
                _captureThread = null;
                _cts?.Dispose();
                _cts = null;
            }

            RecordingStopped?.Invoke(this, new StoppedEventArgs(failure));
        }
    }

    private void DrainPackets(
        IAudioCaptureClientCom captureClient,
        int blockAlign,
        ref byte[] packetBuffer,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Marshal.ThrowExceptionForHR(captureClient.GetNextPacketSize(out var nextFrames));
            if (nextFrames <= 0)
                break;

            var hr = captureClient.GetBuffer(
                out var dataPtr,
                out var numFrames,
                out var flags,
                out _,
                out _);
            Marshal.ThrowExceptionForHR(hr);

            try
            {
                if (numFrames > 0)
                {
                    var byteCount = numFrames * blockAlign;
                    if (byteCount > packetBuffer.Length)
                        packetBuffer = new byte[byteCount];

                    if ((flags & (int)AudioClientBufferFlags.Silent) != 0 || dataPtr == IntPtr.Zero)
                        Array.Clear(packetBuffer, 0, byteCount);
                    else
                        Marshal.Copy(dataPtr, packetBuffer, 0, byteCount);

                    DataAvailable?.Invoke(this, new WaveInEventArgs(packetBuffer, byteCount));
                }
            }
            finally
            {
                Marshal.ThrowExceptionForHR(captureClient.ReleaseBuffer(numFrames));
            }
        }
    }

    private static IAudioClient ActivateProcessLoopbackClient(int processId, CancellationToken token)
    {
        var handler = new ActivateCompletionHandler();

        var activationParams = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.PROCESS_LOOPBACK,
            ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
            {
                TargetProcessId = (uint)processId,
                ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.INCLUDE_TARGET_PROCESS_TREE
            }
        };

        var paramsSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        var paramsPtr = Marshal.AllocCoTaskMem(paramsSize);
        var propVariantSize = IntPtr.Size == 8 ? 24 : 16;
        var propVariantPtr = Marshal.AllocCoTaskMem(propVariantSize);

        try
        {
            Marshal.StructureToPtr(activationParams, paramsPtr, fDeleteOld: false);

            // Zero-initialize PROPVARIANT before writing VT_BLOB { cbSize, pBlobData }.
            for (var i = 0; i < propVariantSize; i++)
                Marshal.WriteByte(propVariantPtr, i, 0);

            Marshal.WriteInt16(propVariantPtr, 0, (short)VtBlob);
            Marshal.WriteInt32(propVariantPtr, 8, paramsSize);
            Marshal.WriteIntPtr(propVariantPtr, IntPtr.Size == 8 ? 16 : 12, paramsPtr);

            var iid = IidIAudioClient;
            var hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                ref iid,
                propVariantPtr,
                handler,
                out var asyncOp);
            Marshal.ThrowExceptionForHR(hr);

            try
            {
                return handler.WaitForResult(token);
            }
            finally
            {
                if (asyncOp is not null)
                    Marshal.ReleaseComObject(asyncOp);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(paramsPtr);
            Marshal.FreeCoTaskMem(propVariantPtr);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        StopRecording();
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [In] ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    private enum AUDIOCLIENT_ACTIVATION_TYPE
    {
        DEFAULT = 0,
        PROCESS_LOOPBACK = 1
    }

    private enum PROCESS_LOOPBACK_MODE
    {
        INCLUDE_TARGET_PROCESS_TREE = 0,
        EXCLUDE_TARGET_PROCESS_TREE = 1
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
    {
        public uint TargetProcessId;
        public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
        public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
    }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(
            out int activateResult,
            [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClientCom
    {
        [PreserveSig]
        int GetBuffer(
            out IntPtr dataBuffer,
            out int numFramesToRead,
            out int dwFlags,
            out ulong pu64DevicePosition,
            out ulong pu64QPCPosition);

        [PreserveSig]
        int ReleaseBuffer(int numFramesRead);

        [PreserveSig]
        int GetNextPacketSize(out int numFramesInNextPacket);
    }

    [ComVisible(true)]
    private sealed class ActivateCompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly TaskCompletionSource<IAudioClient> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                var hr = activateOperation.GetActivateResult(out var activateResult, out var activatedInterface);
                if (hr < 0)
                {
                    _tcs.TrySetException(Marshal.GetExceptionForHR(hr) ?? new COMException("GetActivateResult failed", hr));
                    return;
                }

                if (activateResult < 0)
                {
                    _tcs.TrySetException(Marshal.GetExceptionForHR(activateResult)
                                         ?? new COMException("Process loopback activation failed", activateResult));
                    return;
                }

                if (activatedInterface is IAudioClient client)
                    _tcs.TrySetResult(client);
                else
                    _tcs.TrySetException(new InvalidCastException("Activated interface is not IAudioClient."));
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }

        public IAudioClient WaitForResult(CancellationToken token)
        {
            using var reg = token.Register(() => _tcs.TrySetCanceled(token));
            return _tcs.Task.GetAwaiter().GetResult();
        }
    }
}
