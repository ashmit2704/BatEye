using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class WheelShortcuts : IDisposable
{
    private const int StopInput = 0x8001;
    private readonly object gate = new object();
    private readonly Thread inputThread;
    private readonly SynchronizationContext ui;
    private readonly HardwareFlyout flyout = new HardwareFlyout();
    private readonly AudioOutputPanel outputs = new AudioOutputPanel();
    private IntPtr inputWindow;
    private volatile bool disposed;
    private int brightnessDelta;
    private bool adjustingBrightness;

    internal WheelShortcuts(SynchronizationContext ui)
    {
        this.ui = ui;
        inputThread = new Thread(RunInput) { IsBackground = true, Name = "BatEye wheel shortcuts" };
        inputThread.Start();
    }

    private void RunInput()
    {
        using (var input = new InputWindow(
            (shortcut, delta) => ui.Post(_ => Apply(shortcut, delta), null),
            () => ui.Post(_ => { if (!disposed) outputs.Commit(); }, null)))
        {
            lock (gate)
            {
                if (disposed) return;
                inputWindow = input.Handle;
            }
            Application.Run();
            lock (gate) inputWindow = IntPtr.Zero;
        }
    }

    private void Apply(Shortcut shortcut, short delta)
    {
        if (disposed) return;
        switch (shortcut)
        {
            case Shortcut.Volume:
                if (SystemAudio.Adjust(delta)) flyout.ShowVolume();
                break;
            case Shortcut.Brightness:
                brightnessDelta += delta;
                if (!adjustingBrightness) AdjustBrightness();
                break;
            case Shortcut.Output:
                outputs.MoveSelection(delta);
                break;
        }
    }

    private async void AdjustBrightness()
    {
        adjustingBrightness = true;
        try
        {
            while (!disposed && brightnessDelta != 0)
            {
                int delta = brightnessDelta;
                brightnessDelta = 0;
                if (await Task.Run(() => SystemBrightness.Adjust(delta)) && !disposed)
                    flyout.ShowBrightness();
            }
        }
        finally { adjustingBrightness = false; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (inputWindow != IntPtr.Zero) PostMessage(inputWindow, StopInput, IntPtr.Zero, IntPtr.Zero);
        }
        inputThread.Join();
        outputs.Dispose();
        flyout.Dispose();
    }

    private enum Shortcut { None, Volume, Brightness, Output }

    private sealed class InputWindow : NativeWindow, IDisposable
    {
        private const int MouseWheel = 0x020A, KeyUp = 0x0101, SystemKeyUp = 0x0105;
        private const int LowLevelMouse = 14, LowLevelKeyboard = 13;
        private const int LeftShift = 0xA0, RightShift = 0xA1, LeftAlt = 0xA4, RightAlt = 0xA5;
        private const int Shift = 0x10, Control = 0x11, Alt = 0x12, LeftWindows = 0x5B, RightWindows = 0x5C;
        private readonly Action<Shortcut, short> adjust;
        private readonly Action commit;
        private readonly HookProcedure mouseProcedure, keyboardProcedure;
        private readonly IntPtr mouseHook, keyboardHook;
        private bool selectingOutput;

        internal InputWindow(Action<Shortcut, short> adjust, Action commit)
        {
            this.adjust = adjust;
            this.commit = commit;
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
            mouseProcedure = OnMouse;
            keyboardProcedure = OnKeyboard;
            IntPtr module = GetModuleHandle(null);
            keyboardHook = SetWindowsHookEx(LowLevelKeyboard, keyboardProcedure, module, 0);
            mouseHook = SetWindowsHookEx(LowLevelMouse, mouseProcedure, module, 0);
            if (mouseHook == IntPtr.Zero)
                Trace.WriteLine("BatEye could not install the shortcut mouse hook.");
            if (keyboardHook == IntPtr.Zero)
                Trace.WriteLine("BatEye could not install the audio switcher keyboard hook.");
        }

        private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
        {
            if (code == 0 && message.ToInt64() == MouseWheel)
            {
                Shortcut shortcut = CurrentShortcut();
                short delta = (short)(Marshal.ReadInt32(data, 8) >> 16);
                if (shortcut != Shortcut.None && delta != 0)
                {
                    if (shortcut == Shortcut.Output) selectingOutput = true;
                    adjust(shortcut, delta);
                    return new IntPtr(1);
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        private IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
        {
            long kind = message.ToInt64();
            if (code == 0 && selectingOutput && (kind == KeyUp || kind == SystemKeyUp))
            {
                int key = Marshal.ReadInt32(data);
                // The hook sees the release before the asynchronous state for that key changes.
                bool releasedModifier =
                    (key == LeftAlt && !Held(RightAlt)) || (key == RightAlt && !Held(LeftAlt)) ||
                    (key == LeftShift && !Held(RightShift)) || (key == RightShift && !Held(LeftShift));
                if (releasedModifier)
                {
                    selectingOutput = false;
                    commit();
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        private Shortcut CurrentShortcut()
        {
            if (Held(Control) || Held(LeftWindows) || Held(RightWindows)) return Shortcut.None;
            if (Held(Alt))
                return Held(Shift) ? (keyboardHook == IntPtr.Zero ? Shortcut.None : Shortcut.Output) : Shortcut.Brightness;
            return Held(LeftShift) ? Shortcut.Volume : Shortcut.None;
        }

        private static bool Held(int key) { return GetAsyncKeyState(key) < 0; }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == StopInput) Application.ExitThread();
            base.WndProc(ref message);
        }

        public void Dispose()
        {
            if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
            if (keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(keyboardHook);
            DestroyHandle();
        }
    }

    private delegate IntPtr HookProcedure(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookEx(int type, HookProcedure procedure, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string module);
}

internal static partial class SystemAudio
{
    private const float VolumePerNotch = 0.02F;
    private const int WheelDeltaPerNotch = 120;

    internal static bool Adjust(short delta)
    {
        IMMDeviceEnumerator enumerator = null;
        IMMDevice device = null;
        object endpoint = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            const int AllContexts = 23;
            enumerator.GetDefaultAudioEndpoint(Render, Console, out device);
            Guid endpointVolume = typeof(IAudioEndpointVolume).GUID;
            device.Activate(ref endpointVolume, AllContexts, IntPtr.Zero, out endpoint);
            var volume = (IAudioEndpointVolume)endpoint;
            float previous;
            volume.GetMasterVolumeLevelScalar(out previous);
            float next = Math.Max(0F, Math.Min(1F, previous + delta * (VolumePerNotch / WheelDeltaPerNotch)));
            if (next != previous) volume.SetMasterVolumeLevelScalar(next, IntPtr.Zero);
            return true;
        }
        catch (COMException error)
        {
            // An output can disappear between selecting it and adjusting it.
            Trace.WriteLine(error);
            return false;
        }
        finally
        {
            if (endpoint != null) Marshal.ReleaseComObject(endpoint);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr activationParameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        void OpenPropertyStore(uint access, out IPropertyStore properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr callback);
        void UnregisterControlChangeNotify(IntPtr callback);
        void GetChannelCount(out uint channels);
        void SetMasterVolumeLevel(float decibels, IntPtr eventContext);
        void SetMasterVolumeLevelScalar(float level, IntPtr eventContext);
        void GetMasterVolumeLevel(out float decibels);
        void GetMasterVolumeLevelScalar(out float level);
    }
}

internal sealed class HardwareFlyout : IDisposable
{
    private const int Volume = 0, Brightness = 3;
    private readonly bool windows11 = Environment.OSVersion.Version.Build >= 22000;
    private IFlyoutDisplay controller;
    private long retryAfter;

    internal void ShowVolume() { Show(Volume); }

    internal void ShowBrightness()
    {
        if (windows11) Show(Brightness);
        IntPtr host = FindWindow("NativeHWNDHost", null);
        if (!windows11 && host == IntPtr.Zero)
        {
            Show(Volume); // Windows 10 uses one flyout host for both indicators.
            host = FindWindow("NativeHWNDHost", null);
        }
        if (host != IntPtr.Zero)
        {
            uint shellHook = RegisterWindowMessage("SHELLHOOK");
            if (shellHook != 0)
                PostMessage(host, shellHook, new IntPtr(windows11 ? 0x38 : 0x37), IntPtr.Zero);
        }
    }

    private void Show(int indication)
    {
        if (Stopwatch.GetTimestamp() < retryAfter) return;
        try
        {
            if (controller == null) controller = GetController();
            controller.Show(indication, 0);
        }
        catch (COMException error) { RetryLater(error); }
        catch (InvalidCastException error) { RetryLater(error); }
    }

    private static IFlyoutDisplay GetController()
    {
        object shell = new ImmersiveShell();
        object serviceObject = null;
        try
        {
            var services = (IShellServiceProvider)shell;
            Guid service = typeof(IFlyoutDisplay).GUID;
            Guid contract = service;
            services.QueryService(ref service, ref contract, out serviceObject);
            var controller = (IFlyoutDisplay)serviceObject;
            serviceObject = null;
            return controller;
        }
        finally
        {
            if (serviceObject != null) Marshal.ReleaseComObject(serviceObject);
            Marshal.ReleaseComObject(shell);
        }
    }

    private void RetryLater(Exception error)
    {
        Trace.WriteLine(error);
        Dispose();
        retryAfter = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
    }

    public void Dispose()
    {
        if (controller == null) return;
        Marshal.ReleaseComObject(controller);
        controller = null;
    }

    [ComImport, Guid("C2F03A33-21F5-47FA-B4BB-156362A2F239")]
    private class ImmersiveShell { }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellServiceProvider
    {
        void QueryService(ref Guid service, ref Guid contract, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    // The shell indicator is best effort. The controls work independently of it.
    [ComImport, Guid("41F9D2FB-7834-4AB6-8B1B-73E74064B465"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFlyoutDisplay
    {
        void Show(int indication, uint options);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
