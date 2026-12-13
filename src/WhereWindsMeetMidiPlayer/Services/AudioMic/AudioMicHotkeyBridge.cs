using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WhereWindsMeetMidiPlayer.Services.AudioMic;

/// <summary>
/// Registers a system-wide Win32 hotkey while Audio Mic Player is live so the user can
/// toggle between Music and Physical Voice mid-game without alt-tabbing.
/// </summary>
public sealed class AudioMicHotkeyBridge : IDisposable
{
    private const int HotkeyId = 0x44B1;
    private const int WmHotkey = 0x0312;
    private const uint ModNorepeat = 0x4000;

    private readonly Action _onTriggered;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _registered;
    private int _registeredVk;
    private bool _disposed;

    public AudioMicHotkeyBridge(Action onTriggered)
    {
        _onTriggered = onTriggered;
    }

    public void Attach(Window window)
    {
        if (_disposed || _hwnd != IntPtr.Zero)
            return;

        var helper = new WindowInteropHelper(window);
        var handle = helper.Handle;
        if (handle == IntPtr.Zero)
            return;

        _hwnd = handle;
        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WndProc);
    }

    public void UpdateRegistration(bool shouldBeRegistered, int virtualKey)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
            return;

        if (!shouldBeRegistered)
        {
            UnregisterCurrent();
            return;
        }

        if (_registered && _registeredVk == virtualKey)
            return;

        UnregisterCurrent();
        try
        {
            if (RegisterHotKey(_hwnd, HotkeyId, ModNorepeat, (uint)virtualKey))
            {
                _registered = true;
                _registeredVk = virtualKey;
            }
        }
        catch
        {
            _registered = false;
        }
    }

    private void UnregisterCurrent()
    {
        if (!_registered || _hwnd == IntPtr.Zero)
            return;

        try
        {
            UnregisterHotKey(_hwnd, HotkeyId);
        }
        catch
        {
        }
        finally
        {
            _registered = false;
            _registeredVk = 0;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _onTriggered();
            handled = true;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        UnregisterCurrent();
        _source?.RemoveHook(WndProc);
        _source = null;
        _hwnd = IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
