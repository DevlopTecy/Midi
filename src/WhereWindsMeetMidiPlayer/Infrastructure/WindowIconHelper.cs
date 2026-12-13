using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WhereWindsMeetMidiPlayer.Infrastructure;

/// <summary>
/// Ensures WPF windows (including borderless transparent windows) consistently register both
/// high-resolution WPF Window.Icon frames and explicit Win32 HICON handles (WM_SETICON + class icons)
/// so Windows Taskbar and Alt+Tab never fall back to the generic application icon.
/// </summary>
public static class WindowIconHelper
{
    private const uint WmSetIcon = 0x0080;
    private const int IconSmall = 0;
    private const int IconBig = 1;
    private const int GclpHIcon = -14;
    private const int GclpHIconSm = -34;
    private const uint LrDefaultColor = 0x00000000;

    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var icoBytes = TryLoadIconBytes();
        ApplyWpfIcon(window, icoBytes);

        var applied = false;
        IntPtr bigHandle = IntPtr.Zero;
        IntPtr smallHandle = IntPtr.Zero;

        void ApplyNativeIcons()
        {
            if (applied)
                return;

            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            applied = true;
            CreateNativeHandles(icoBytes, out bigHandle, out smallHandle);

            if (bigHandle != IntPtr.Zero)
            {
                SendMessage(hwnd, WmSetIcon, new IntPtr(IconBig), bigHandle);
                SetClassLongPtrSafe(hwnd, GclpHIcon, bigHandle);
            }

            if (smallHandle != IntPtr.Zero)
            {
                SendMessage(hwnd, WmSetIcon, new IntPtr(IconSmall), smallHandle);
                SetClassLongPtrSafe(hwnd, GclpHIconSm, smallHandle);
            }
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            ApplyNativeIcons();
        }
        else
        {
            void OnSourceInitialized(object? sender, EventArgs e)
            {
                window.SourceInitialized -= OnSourceInitialized;
                ApplyNativeIcons();
            }

            window.SourceInitialized += OnSourceInitialized;
        }

        void OnClosed(object? sender, EventArgs e)
        {
            window.Closed -= OnClosed;
            if (bigHandle != IntPtr.Zero)
            {
                DestroyIcon(bigHandle);
                bigHandle = IntPtr.Zero;
            }

            if (smallHandle != IntPtr.Zero)
            {
                DestroyIcon(smallHandle);
                smallHandle = IntPtr.Zero;
            }
        }

        window.Closed += OnClosed;
    }

    private static void ApplyWpfIcon(Window window, byte[]? icoBytes)
    {
        try
        {
            if (icoBytes is { Length: > 22 })
            {
                using var ms = new MemoryStream(icoBytes, writable: false);
                var decoder = new IconBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var bestFrame = decoder.Frames
                    .OrderByDescending(f => f.PixelWidth == 48 ? 1000 : f.PixelWidth)
                    .FirstOrDefault();

                if (bestFrame is not null)
                {
                    if (bestFrame.CanFreeze && !bestFrame.IsFrozen)
                        bestFrame.Freeze();

                    window.Icon = bestFrame;
                    return;
                }
            }

            var uri = new Uri("pack://application:,,,/Debramidi_;component/toya-app-icon.ico", UriKind.Absolute);
            var fallbackFrame = BitmapFrame.Create(uri, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (fallbackFrame.CanFreeze && !fallbackFrame.IsFrozen)
                fallbackFrame.Freeze();
            window.Icon = fallbackFrame;
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("window-icon-wpf", ex);
        }
    }

    private static byte[]? TryLoadIconBytes()
    {
        try
        {
            var packUri = new Uri("pack://application:,,,/Debramidi_;component/toya-app-icon.ico", UriKind.Absolute);
            var info = Application.GetResourceStream(packUri);
            if (info?.Stream is not null)
            {
                using var s = info.Stream;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }
        catch
        {
            // Fall through to embedded assembly stream / disk file.
        }

        try
        {
            var relInfo = Application.GetResourceStream(new Uri("/Debramidi_;component/toya-app-icon.ico", UriKind.Relative));
            if (relInfo?.Stream is not null)
            {
                using var s = relInfo.Stream;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }
        catch
        {
            // Fall through to assembly resource manager / disk file.
        }

        try
        {
            var asm = typeof(WindowIconHelper).Assembly;
            var rm = new System.Resources.ResourceManager($"{asm.GetName().Name}.g", asm);
            using var resStream = rm.GetStream("toya-app-icon.ico");
            if (resStream is not null)
            {
                using var ms = new MemoryStream();
                resStream.CopyTo(ms);
                return ms.ToArray();
            }
        }
        catch
        {
            // Fall through to disk file beside executable.
        }

        try
        {
            var filePath = Path.Combine(AppContext.BaseDirectory, "toya-app-icon.ico");
            if (File.Exists(filePath))
                return File.ReadAllBytes(filePath);
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("window-icon-load-bytes", ex);
        }

        return null;
    }

    private static void CreateNativeHandles(byte[]? icoBytes, out IntPtr bigIcon, out IntPtr smallIcon)
    {
        bigIcon = IntPtr.Zero;
        smallIcon = IntPtr.Zero;

        if (icoBytes is { Length: > 22 })
        {
            bigIcon = CreateHIconFromIcoFrame(icoBytes, targetSize: 48);
            smallIcon = CreateHIconFromIcoFrame(icoBytes, targetSize: 32);
        }

        if ((bigIcon == IntPtr.Zero || smallIcon == IntPtr.Zero) && !string.IsNullOrEmpty(Environment.ProcessPath))
        {
            try
            {
                var largeArr = new IntPtr[1];
                var smallArr = new IntPtr[1];
                if (ExtractIconEx(Environment.ProcessPath, 0, largeArr, smallArr, 1) > 0)
                {
                    if (bigIcon == IntPtr.Zero)
                        bigIcon = largeArr[0];
                    else if (largeArr[0] != IntPtr.Zero)
                        DestroyIcon(largeArr[0]);

                    if (smallIcon == IntPtr.Zero)
                        smallIcon = smallArr[0];
                    else if (smallArr[0] != IntPtr.Zero)
                        DestroyIcon(smallArr[0]);
                }
            }
            catch (Exception ex)
            {
                AppPaths.WriteDiagnosticLog("window-icon-extract-exe", ex);
            }
        }

        if (smallIcon == IntPtr.Zero && bigIcon != IntPtr.Zero)
            smallIcon = CopyIcon(bigIcon);
        if (bigIcon == IntPtr.Zero && smallIcon != IntPtr.Zero)
            bigIcon = CopyIcon(smallIcon);
    }

    private static IntPtr CreateHIconFromIcoFrame(byte[] icoBytes, int targetSize)
    {
        try
        {
            if (icoBytes.Length < 6)
                return IntPtr.Zero;

            var count = BitConverter.ToUInt16(icoBytes, 4);
            if (count == 0 || icoBytes.Length < 6 + count * 16)
                return IntPtr.Zero;

            var bestSize = -1;
            var bestScore = int.MaxValue;
            var bestOffset = 0;
            var bestLen = 0;

            for (var i = 0; i < count; i++)
            {
                var entryOff = 6 + (i * 16);
                var w = icoBytes[entryOff] == 0 ? 256 : icoBytes[entryOff];
                var dataSize = BitConverter.ToInt32(icoBytes, entryOff + 8);
                var dataOffset = BitConverter.ToInt32(icoBytes, entryOff + 12);
                if (dataSize <= 0 || dataOffset < 0 || dataOffset + dataSize > icoBytes.Length)
                    continue;

                var diff = Math.Abs(w - targetSize);
                // Prefer >= targetSize slightly when exact size is missing.
                var score = (w >= targetSize ? diff : diff + 50);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestSize = w;
                    bestOffset = dataOffset;
                    bestLen = dataSize;
                }
            }

            if (bestSize <= 0 || bestLen <= 0)
                return IntPtr.Zero;

            var frameBytes = new byte[bestLen];
            Buffer.BlockCopy(icoBytes, bestOffset, frameBytes, 0, bestLen);

            return CreateIconFromResourceEx(
                frameBytes,
                (uint)frameBytes.Length,
                fIcon: true,
                dwVer: 0x00030000,
                cxDesired: targetSize,
                cyDesired: targetSize,
                flags: LrDefaultColor);
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("window-icon-native-frame", ex);
            return IntPtr.Zero;
        }
    }

    private static void SetClassLongPtrSafe(IntPtr hwnd, int index, IntPtr value)
    {
        if (IntPtr.Size == 8)
            SetClassLongPtr64(hwnd, index, value);
        else
            SetClassLong32(hwnd, index, value.ToInt32());
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] pbIconBits,
        uint cbIconBits,
        bool fIcon,
        uint dwVer,
        int cxDesired,
        int cyDesired,
        uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CopyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        string lpszFile,
        int nIconIndex,
        IntPtr[] phiconLarge,
        IntPtr[] phiconSmall,
        uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetClassLongW")]
    private static extern int SetClassLong32(IntPtr hWnd, int nIndex, int dwNewLong);
}
