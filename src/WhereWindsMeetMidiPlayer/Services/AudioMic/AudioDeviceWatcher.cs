using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace WhereWindsMeetMidiPlayer.Services.AudioMic;

/// <summary>
/// Watches Windows CoreAudio endpoint changes (plugging/unplugging headphones or mics,
/// Bluetooth profile switches, or default device changes) and notifies debounced listeners.
/// </summary>
public sealed class AudioDeviceWatcher : IMMNotificationClient, IDisposable
{
    private readonly Action _onChanged;
    private readonly object _gate = new();
    private MMDeviceEnumerator? _enumerator;
    private Timer? _debounceTimer;
    private bool _disposed;

    public AudioDeviceWatcher(Action onChanged)
    {
        _onChanged = onChanged;
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }
        catch
        {
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => ScheduleNotify();

    public void OnDeviceAdded(string pwstrDeviceId) => ScheduleNotify();

    public void OnDeviceRemoved(string deviceId) => ScheduleNotify();

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) => ScheduleNotify();

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
        // Ignore high-frequency property churn.
    }

    private void ScheduleNotify()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _debounceTimer ??= new Timer(_ =>
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                }
                _onChanged();
            }, null, Timeout.Infinite, Timeout.Infinite);

            _debounceTimer.Change(250, Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        if (_enumerator is not null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
            try { _enumerator.Dispose(); } catch { }
            _enumerator = null;
        }
    }
}
