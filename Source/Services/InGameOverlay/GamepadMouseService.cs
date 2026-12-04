using Playnite.SDK;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace AnikiHelper.Services.InGameOverlay
{
    internal struct GamepadMouseInputState
    {
        public short RightX;
        public short RightY;
        public short LeftY;
        public short LeftTrigger;
        public short RightTrigger;
        public bool LeftClick;
        public bool RightClick;
    }

    internal sealed class GamepadMouseService : IDisposable
    {
        private const int AxisDeadZone = 7500;
        private const double MaximumCursorPixelsPerFrame = 20.0;
        private const double PreciseWheelUnitsPerFrame = 24.0;
        private const double FastWheelUnitsPerFrame = 84.0;

        private readonly ILogger logger;
        private readonly object stateLock = new object();
        private readonly Input[] inputBuffer = new Input[1];

        private bool isActive;
        private bool leftButtonDown;
        private bool rightButtonDown;
        private bool ignoreClickButtonsUntilReleased;
        private double wheelAccumulator;
        private DateTime lastSendInputFailureLogUtc = DateTime.MinValue;
        private int toastGeneration;
        private GamepadMouseToastWindow toastWindow;

        public GamepadMouseService(ILogger logger)
        {
            this.logger = logger;
        }

        /// <summary>Y: open Aniki's virtual keyboard (UI thread).</summary>
        public Action OpenKeyboard;

        /// <summary>View pressed (UI thread). When unset, View just turns the mode off.</summary>
        public Action ExitRequested;

        /// <summary>Raised (UI thread) whenever the mode turns on or off.</summary>
        public Action<bool> ActiveChanged;

        /// <summary>Turns the mode on (if it isn't already). Used by the overlay's buttons.</summary>
        public void Activate(bool showToast)
        {
            if (IsActive)
            {
                return;
            }

            Toggle(showToast);
        }

        public bool IsActive
        {
            get
            {
                lock (stateLock)
                {
                    return isActive;
                }
            }
        }

        public void Toggle()
        {
            Toggle(true);
        }

        public void Toggle(bool showToast)
        {
            bool enabled;

            lock (stateLock)
            {
                if (isActive)
                {
                    DeactivateCore();
                    enabled = false;
                }
                else
                {
                    isActive = true;
                    leftButtonDown = false;
                    rightButtonDown = false;
                    ignoreClickButtonsUntilReleased = true;
                    wheelAccumulator = 0;
                    enabled = true;
                }
            }

            logger?.Info($"[AnikiHelper][GamepadMouse] Controller mouse {(enabled ? "on" : "off")}.");
            if (enabled)
            {
                StartPadThread();
            }

            RaiseActiveChanged(enabled);
            if (!showToast)
            {
                return;
            }

            if (enabled)
            {
                ShowToast("LOCControllerMouseOnToast", "Controller mouse on · View to turn off");
            }
            else
            {
                ShowToast("LOCControllerMouseOffToast", "Controller mouse off");
            }
        }

        private void RaiseActiveChanged(bool enabled)
        {
            var handler = ActiveChanged;
            if (handler == null)
            {
                return;
            }

            try { Application.Current?.Dispatcher?.BeginInvoke(new Action(() => handler(enabled))); } catch { }
        }

        public void ProcessInput(GamepadMouseInputState state)
        {
            if (xinputDriving)
            {
                return; // the XInput reader below has it (browser-style controls)
            }

            lock (stateLock)
            {
                if (!isActive)
                {
                    return;
                }

                var normalizedX = NormalizeAxis(state.RightX);
                var normalizedY = NormalizeAxis(state.RightY);

                var deltaX = CalculateCursorDelta(normalizedX);
                var deltaY = CalculateCursorDelta(normalizedY);

                if (deltaX != 0 || deltaY != 0)
                {
                    SendMouseInput(deltaX, deltaY, 0, MouseEventMove);
                }

                if (ignoreClickButtonsUntilReleased)
                {
                    if (!state.LeftClick && !state.RightClick)
                    {
                        ignoreClickButtonsUntilReleased = false;
                    }
                }
                else
                {
                    UpdateMouseButton(state.LeftClick, ref leftButtonDown, MouseEventLeftDown, MouseEventLeftUp);
                    UpdateMouseButton(state.RightClick, ref rightButtonDown, MouseEventRightDown, MouseEventRightUp);
                }

                var leftTrigger = NormalizeTrigger(state.LeftTrigger);
                var rightTrigger = NormalizeTrigger(state.RightTrigger);
                var preciseWheelDirection = leftTrigger - rightTrigger;

                // PlayStation-style fast scrolling: the left stick scrolls vertically while
                // the right stick remains dedicated to cursor movement. SDL reports a
                // negative Y value when the stick is pushed up, whereas a positive Windows
                // wheel delta scrolls up, so the axis is intentionally inverted here.
                var leftStickWheelDirection = -NormalizeAxis(state.LeftY);
                var fastWheelDirection = ApplyWheelCurve(leftStickWheelDirection);

                if (Math.Abs(preciseWheelDirection) < 0.08 &&
                    Math.Abs(fastWheelDirection) < 0.01)
                {
                    wheelAccumulator = 0;
                }
                else
                {
                    wheelAccumulator +=
                        (preciseWheelDirection * PreciseWheelUnitsPerFrame) +
                        (fastWheelDirection * FastWheelUnitsPerFrame);

                    if (Math.Abs(wheelAccumulator) >= WheelDelta)
                    {
                        var wheelSteps = (int)(wheelAccumulator / WheelDelta);
                        var wheelData = wheelSteps * WheelDelta;
                        wheelAccumulator -= wheelData;
                        SendMouseInput(0, 0, wheelData, MouseEventWheel);
                    }
                }
            }
        }

        public void SuspendInput()
        {
            lock (stateLock)
            {
                if (!isActive)
                {
                    return;
                }

                ReleaseMouseButtons();
                ignoreClickButtonsUntilReleased = true;
                wheelAccumulator = 0;
            }
        }

        public void Deactivate(bool showToast)
        {
            var wasActive = false;

            lock (stateLock)
            {
                if (isActive)
                {
                    DeactivateCore();
                    wasActive = true;
                }
            }

            if (wasActive)
            {
                logger?.Info("[AnikiHelper][GamepadMouse] Controller mouse off.");
                RaiseActiveChanged(false);

                if (showToast)
                {
                    ShowToast("LOCControllerMouseOffToast", "Controller mouse off");
                }
            }
        }

        private void DeactivateCore()
        {
            ReleaseMouseButtons();
            padRunning = false;
            isActive = false;
            ignoreClickButtonsUntilReleased = false;
            wheelAccumulator = 0;
        }

        private void ReleaseMouseButtons()
        {
            if (leftButtonDown)
            {
                SendMouseInput(0, 0, 0, MouseEventLeftUp);
                leftButtonDown = false;
            }

            if (rightButtonDown)
            {
                SendMouseInput(0, 0, 0, MouseEventRightUp);
                rightButtonDown = false;
            }
        }

        private void UpdateMouseButton(bool isPressed, ref bool isDown, uint downFlag, uint upFlag)
        {
            if (isPressed == isDown)
            {
                return;
            }

            SendMouseInput(0, 0, 0, isPressed ? downFlag : upFlag);
            isDown = isPressed;
        }

        private static double NormalizeAxis(short value)
        {
            var absolute = Math.Abs((int)value);
            if (absolute <= AxisDeadZone)
            {
                return 0;
            }

            var normalized = (absolute - AxisDeadZone) / (32767.0 - AxisDeadZone);
            normalized = Math.Max(0, Math.Min(1, normalized));
            return value < 0 ? -normalized : normalized;
        }

        private static double ApplyWheelCurve(double normalized)
        {
            if (Math.Abs(normalized) < double.Epsilon)
            {
                return 0;
            }

            var magnitude = Math.Pow(Math.Abs(normalized), 1.25);
            return normalized < 0 ? -magnitude : magnitude;
        }

        private static double NormalizeTrigger(short value)
        {
            if (value <= 0)
            {
                return 0;
            }

            return Math.Max(0, Math.Min(1, value / 32767.0));
        }

        private static int CalculateCursorDelta(double normalized)
        {
            if (Math.Abs(normalized) < double.Epsilon)
            {
                return 0;
            }

            var magnitude = Math.Abs(normalized);
            var accelerated = 1.0 + ((MaximumCursorPixelsPerFrame - 1.0) * Math.Pow(magnitude, 1.7));
            return (int)Math.Round(normalized < 0 ? -accelerated : accelerated);
        }

        private void SendMouseInput(int dx, int dy, int mouseData, uint flags)
        {
            inputBuffer[0] = new Input
            {
                Type = InputMouse,
                MouseInput = new MouseInput
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = mouseData,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = UIntPtr.Zero
                }
            };

            try
            {
                var sent = SendInput(1, inputBuffer, Marshal.SizeOf(typeof(Input)));
                if (sent == 0 &&
                    (DateTime.UtcNow - lastSendInputFailureLogUtc).TotalSeconds >= 5)
                {
                    lastSendInputFailureLogUtc = DateTime.UtcNow;
                    DebugLog($"[AnikiHelper][GamepadMouse] SendInput failed. Win32Error={Marshal.GetLastWin32Error()}");
                }
            }
            catch (Exception ex)
            {
                DebugLog(ex, "[AnikiHelper][GamepadMouse] SendInput threw an exception.");
            }
        }

        private void ShowToast(string resourceKey, string fallback)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            var generation = Interlocked.Increment(ref toastGeneration);

            dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    toastWindow?.Close();
                }
                catch
                {
                }

                try
                {
                    var message = Loc(resourceKey, fallback);
                    toastWindow = new GamepadMouseToastWindow(message);
                    toastWindow.Show();
                }
                catch (Exception ex)
                {
                    DebugLog(ex, "[AnikiHelper][GamepadMouse] Failed to show global toast.");
                    toastWindow = null;
                    return;
                }

                Task.Delay(1600).ContinueWith(_ =>
                {
                    try
                    {
                        dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (generation != Volatile.Read(ref toastGeneration))
                            {
                                return;
                            }

                            try
                            {
                                toastWindow?.Close();
                            }
                            catch
                            {
                            }

                            toastWindow = null;
                        }));
                    }
                    catch
                    {
                    }
                }, TaskScheduler.Default);
            }));
        }

        private static string Loc(string key, string fallback)
        {
            try
            {
                var value = Application.Current?.TryFindResource(key) as string;
                return string.IsNullOrWhiteSpace(value) ? fallback : value;
            }
            catch
            {
                return fallback;
            }
        }

        private void DebugLog(string message)
        {
            try
            {
                if (global::AnikiHelper.AnikiHelper.Instance?.Settings?.EnableDebugLogs == true)
                {
                    global::AnikiHelper.AnikiLog.Debug(logger, message);
                }
            }
            catch
            {
            }
        }

        private void DebugLog(Exception exception, string message)
        {
            try
            {
                if (global::AnikiHelper.AnikiHelper.Instance?.Settings?.EnableDebugLogs == true)
                {
                    global::AnikiHelper.AnikiLog.Debug(logger, exception, message);
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            Deactivate(showToast: false);
            Interlocked.Increment(ref toastGeneration);

            try
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            toastWindow?.Close();
                        }
                        catch
                        {
                        }

                        toastWindow = null;
                    }));
                }
            }
            catch
            {
            }
        }

        // ======================= XInput reader (browser-style controls) =======================
        //
        // Same controls as Aniki's web browser: left stick moves the pointer, right stick
        // scrolls (smoothly, up/down and sideways), A = left click (hold to drag),
        // X = right click, Y = keyboard, LB / RB = back / forward, Start = Enter,
        // B = Escape, D-pad = arrow keys, View = turn the controller mouse off.
        // Reads the Xbox controller straight from XInput so it works on the desktop with
        // Playnite minimized. Pauses whenever a Playnite / Aniki window (overlay, keyboard,
        // browser) is in front, so the controller drives those as usual.

        private const double CursorFramesPerSecond = 60.0;
        private const double BrowserMaximumCursorPixelsPerFrame = 22.0;
        private const int BrowserAxisDeadZone = 6500;
        private const double ScrollMaximumUnitsPerFrame = 80.0;
        private const ushort PadUp = 0x0001, PadDown = 0x0002, PadLeft = 0x0004, PadRight = 0x0008;
        private const ushort PadStart = 0x0010, PadBack = 0x0020, PadLb = 0x0100, PadRb = 0x0200;
        private const ushort PadA = 0x1000, PadB = 0x2000, PadX = 0x4000, PadY = 0x8000;
        private const ushort PadActionMask = PadUp | PadDown | PadLeft | PadRight | PadStart | PadBack | PadLb | PadRb | PadA | PadB | PadX | PadY;

        private volatile bool padRunning;
        private volatile bool xinputDriving;
        private Thread padThread;

        private void StartPadThread()
        {
            lock (stateLock)
            {
                if (padRunning && padThread != null && padThread.IsAlive)
                {
                    return;
                }

                padRunning = true;
                padThread = new Thread(PadLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "AnikiControllerMouse" };
                padThread.Start();
            }
        }

        private static double PadAxis(short value)
        {
            var absolute = Math.Abs((int)value);
            if (absolute <= BrowserAxisDeadZone)
            {
                return 0;
            }

            var normalized = Math.Min(1.0, (absolute - BrowserAxisDeadZone) / (32767.0 - BrowserAxisDeadZone));
            return value < 0 ? -normalized : normalized;
        }

        private static double PadCursorSpeed(double normalized)
        {
            if (normalized == 0)
            {
                return 0;
            }

            var perFrame = 1.0 + ((BrowserMaximumCursorPixelsPerFrame - 1.0) * Math.Pow(Math.Abs(normalized), 1.7));
            return (normalized < 0 ? -perFrame : perFrame) * CursorFramesPerSecond;
        }

        private static bool PlayniteInFront()
        {
            try
            {
                var window = GetForegroundWindow();
                if (window == IntPtr.Zero)
                {
                    return false;
                }

                uint processId;
                GetWindowThreadProcessId(window, out processId);
                return processId == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            }
            catch
            {
                return false;
            }
        }

        private void PadLoop()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var last = clock.Elapsed.TotalSeconds;
            double remX = 0, remY = 0, scrollV = 0, scrollH = 0, remV = 0, remH = 0;
            ushort previous = 0;
            var waitForRelease = true;
            var padIndex = -1;
            var nextScan = 0.0;
            var nextFrontCheck = 0.0;
            var paused = false;
            var heldKeys = new System.Collections.Generic.List<ushort>();
            var timerRaised = false;

            Action releaseAll = () =>
            {
                lock (stateLock)
                {
                    ReleaseMouseButtons();
                }

                foreach (var vk in heldKeys)
                {
                    global::AnikiHelper.Services.Remote.RemoteInput.Key(vk, false);
                }

                heldKeys.Clear();
                scrollV = scrollH = remV = remH = 0;
            };

            try
            {
                MoverTimeBeginPeriod(1);
                timerRaised = true;

                while (padRunning)
                {
                    var now = clock.Elapsed.TotalSeconds;
                    var dt = Math.Min(0.05, Math.Max(0, now - last));
                    last = now;

                    XINPUT_STATE state = default(XINPUT_STATE);
                    var ok = false;
                    try
                    {
                        if (padIndex >= 0)
                        {
                            ok = XInputGetStateEx((uint)padIndex, out state) == 0;
                        }

                        if (!ok && now >= nextScan)
                        {
                            nextScan = now + 1.0;
                            padIndex = -1;
                            for (uint i = 0; i < 4 && !ok; i++)
                            {
                                if (XInputGetStateEx(i, out state) == 0)
                                {
                                    padIndex = (int)i;
                                    ok = true;
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
                    {
                        logger?.Warn(ex, "[AnikiHelper][GamepadMouse] XInput isn't available; using the old controller-mouse input.");
                        xinputDriving = false;
                        return;
                    }

                    xinputDriving = ok;
                    if (!ok)
                    {
                        Thread.Sleep(50);
                        continue;
                    }

                    if (now >= nextFrontCheck)
                    {
                        nextFrontCheck = now + 0.1;
                        var shouldPause = PlayniteInFront();
                        if (shouldPause && !paused)
                        {
                            releaseAll();
                        }

                        if (paused && !shouldPause)
                        {
                            waitForRelease = true; // the press that closed the overlay mustn't click
                        }

                        paused = shouldPause;
                    }

                    var buttons = state.Gamepad.wButtons;
                    if (paused)
                    {
                        previous = buttons;
                        Thread.Sleep(16);
                        continue;
                    }

                    if (waitForRelease)
                    {
                        if ((buttons & PadActionMask) == 0)
                        {
                            waitForRelease = false;
                        }

                        previous = buttons;
                    }
                    else
                    {
                        HandleButtons(previous, buttons, heldKeys);
                        previous = buttons;
                        if (!padRunning)
                        {
                            break;
                        }
                    }

                    // Left stick: pointer (sub-pixel, time based, like the browser).
                    var sx = PadAxis(state.Gamepad.sThumbLX);
                    var sy = -PadAxis(state.Gamepad.sThumbLY); // XInput up is positive; screen up is negative
                    if (sx != 0 || sy != 0)
                    {
                        remX += PadCursorSpeed(sx) * dt;
                        remY += PadCursorSpeed(sy) * dt;
                        var moveX = (int)Math.Truncate(remX);
                        var moveY = (int)Math.Truncate(remY);
                        if (moveX != 0 || moveY != 0)
                        {
                            remX -= moveX;
                            remY -= moveY;
                            MovePointerBy(moveX, moveY);
                        }
                    }
                    else
                    {
                        remX = remY = 0;
                    }

                    // Right stick: smooth scrolling with easing and a short glide.
                    var frames = dt * CursorFramesPerSecond;
                    scrollV = Ease(scrollV, ScrollTarget(PadAxis(state.Gamepad.sThumbRY)), frames);
                    scrollH = Ease(scrollH, ScrollTarget(PadAxis(state.Gamepad.sThumbRX)), frames);
                    remV += scrollV * frames;
                    remH += scrollH * frames;
                    var wheelV = (int)Math.Truncate(remV);
                    var wheelH = (int)Math.Truncate(remH);
                    lock (stateLock)
                    {
                        if (wheelV != 0)
                        {
                            remV -= wheelV;
                            SendMouseInput(0, 0, wheelV, MouseEventWheel);
                        }

                        if (wheelH != 0)
                        {
                            remH -= wheelH;
                            SendMouseInput(0, 0, wheelH, MouseEventHorizontalWheel);
                        }
                    }

                    Thread.Sleep(4);
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][GamepadMouse] Controller mouse stopped.");
            }
            finally
            {
                releaseAll();
                xinputDriving = false;
                if (timerRaised)
                {
                    MoverTimeEndPeriod(1);
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PadPoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out PadPoint point);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        /// <summary>Absolute move (like the browser), so Windows' pointer acceleration doesn't change the feel.</summary>
        private void MovePointerBy(int dx, int dy)
        {
            PadPoint point;
            if (!GetCursorPos(out point))
            {
                return;
            }

            var vx = GetSystemMetrics(76);
            var vy = GetSystemMetrics(77);
            var vw = Math.Max(2, GetSystemMetrics(78));
            var vh = Math.Max(2, GetSystemMetrics(79));
            var x = Math.Max(vx, Math.Min(vx + vw - 1, point.X + dx));
            var y = Math.Max(vy, Math.Min(vy + vh - 1, point.Y + dy));
            lock (stateLock)
            {
                SendMouseInput(
                    (int)Math.Round((x - vx) * 65535.0 / (vw - 1)),
                    (int)Math.Round((y - vy) * 65535.0 / (vh - 1)),
                    0,
                    MouseEventMove | 0x8000u | 0x4000u); // ABSOLUTE | VIRTUALDESK
            }
        }

        private static double ScrollTarget(double axis)
        {
            return axis == 0 ? 0 : Math.Sign(axis) * Math.Pow(Math.Abs(axis), 1.6) * ScrollMaximumUnitsPerFrame;
        }

        private static double Ease(double current, double target, double frames)
        {
            var perFrame = target == 0 ? 0.12 : 0.2;
            var k = 1 - Math.Pow(1 - perFrame, Math.Max(0, frames));
            var next = current + ((target - current) * k);
            return target == 0 && Math.Abs(next) < 0.4 ? 0 : next;
        }

        private void HandleButtons(ushort previous, ushort buttons, System.Collections.Generic.List<ushort> heldKeys)
        {
            Func<ushort, bool> pressed = mask => (buttons & mask) != 0 && (previous & mask) == 0;
            Func<ushort, bool> released = mask => (buttons & mask) == 0 && (previous & mask) != 0;

            lock (stateLock)
            {
                if (pressed(PadA)) { SendMouseInput(0, 0, 0, MouseEventLeftDown); leftButtonDown = true; }
                if (released(PadA) && leftButtonDown) { SendMouseInput(0, 0, 0, MouseEventLeftUp); leftButtonDown = false; }
                if (pressed(PadX)) { SendMouseInput(0, 0, 0, MouseEventRightDown); rightButtonDown = true; }
                if (released(PadX) && rightButtonDown) { SendMouseInput(0, 0, 0, MouseEventRightUp); rightButtonDown = false; }
            }

            // Keys that are held as long as the button is (so Windows repeats them).
            KeyFollow(PadB, global::AnikiHelper.Services.Remote.RemoteInput.VK_ESCAPE, pressed, released, heldKeys);
            KeyFollow(PadStart, global::AnikiHelper.Services.Remote.RemoteInput.VK_RETURN, pressed, released, heldKeys);
            KeyFollow(PadUp, global::AnikiHelper.Services.Remote.RemoteInput.VK_UP, pressed, released, heldKeys);
            KeyFollow(PadDown, global::AnikiHelper.Services.Remote.RemoteInput.VK_DOWN, pressed, released, heldKeys);
            KeyFollow(PadLeft, global::AnikiHelper.Services.Remote.RemoteInput.VK_LEFT, pressed, released, heldKeys);
            KeyFollow(PadRight, global::AnikiHelper.Services.Remote.RemoteInput.VK_RIGHT, pressed, released, heldKeys);

            // LB / RB: back / forward (Alt+Left / Alt+Right), like the browser.
            if (pressed(PadLb) || pressed(PadRb))
            {
                const ushort alt = 0x12;
                global::AnikiHelper.Services.Remote.RemoteInput.Key(alt, true);
                global::AnikiHelper.Services.Remote.RemoteInput.Tap(pressed(PadLb)
                    ? global::AnikiHelper.Services.Remote.RemoteInput.VK_LEFT
                    : global::AnikiHelper.Services.Remote.RemoteInput.VK_RIGHT);
                global::AnikiHelper.Services.Remote.RemoteInput.Key(alt, false);
            }

            if (pressed(PadY))
            {
                var open = OpenKeyboard;
                if (open != null)
                {
                    try { Application.Current?.Dispatcher?.BeginInvoke(open); } catch { }
                }
            }

            if (pressed(PadBack))
            {
                padRunning = false;
                var exit = ExitRequested;
                try
                {
                    Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                    {
                        if (exit != null) exit();
                        else Deactivate(showToast: true);
                    }));
                }
                catch
                {
                }
            }
        }

        private static void KeyFollow(
            ushort mask,
            ushort vk,
            Func<ushort, bool> pressed,
            Func<ushort, bool> released,
            System.Collections.Generic.List<ushort> heldKeys)
        {
            if (pressed(mask))
            {
                global::AnikiHelper.Services.Remote.RemoteInput.Key(vk, true);
                heldKeys.Add(vk);
            }
            else if (released(mask) && heldKeys.Remove(vk))
            {
                global::AnikiHelper.Services.Remote.RemoteInput.Key(vk, false);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_GAMEPAD
        {
            public ushort wButtons;
            public byte bLeftTrigger;
            public byte bRightTrigger;
            public short sThumbLX;
            public short sThumbLY;
            public short sThumbRX;
            public short sThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_STATE
        {
            public uint dwPacketNumber;
            public XINPUT_GAMEPAD Gamepad;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "#100")]
        private static extern uint XInputGetStateEx(uint dwUserIndex, out XINPUT_STATE pState);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint MoverTimeBeginPeriod(uint period);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint MoverTimeEndPeriod(uint period);

        private const uint MouseEventHorizontalWheel = 0x01000;
        private const uint InputMouse = 0;
        private const uint MouseEventMove = 0x0001;
        private const uint MouseEventLeftDown = 0x0002;
        private const uint MouseEventLeftUp = 0x0004;
        private const uint MouseEventRightDown = 0x0008;
        private const uint MouseEventRightUp = 0x0010;
        private const uint MouseEventWheel = 0x0800;
        private const int WheelDelta = 120;

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public MouseInput MouseInput;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int Dx;
            public int Dy;
            public int MouseData;
            public uint Flags;
            public uint Time;
            public UIntPtr ExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint numberOfInputs, Input[] inputs, int sizeOfInputStructure);
    }

    internal sealed class GamepadMouseToastWindow : Window
    {
        private const int ExtendedStyleIndex = -20;
        private const int ExtendedStyleTransparent = 0x00000020;
        private const int ExtendedStyleToolWindow = 0x00000080;
        private const int ExtendedStyleNoActivate = 0x08000000;
        private const uint SetWindowPositionNoSize = 0x0001;
        private const uint SetWindowPositionNoMove = 0x0002;
        private const uint SetWindowPositionNoActivate = 0x0010;
        private const uint SetWindowPositionShowWindow = 0x0040;
        private static readonly IntPtr TopMostHandle = new IntPtr(-1);

        public GamepadMouseToastWindow(string message)
        {
            Width = 430;
            Height = 68;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            WindowStartupLocation = WindowStartupLocation.Manual;

            var text = new TextBlock
            {
                Text = message ?? string.Empty,
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                IsHitTestVisible = false
            };

            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(238, 20, 20, 23)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(22, 12, 22, 12),
                Child = text,
                IsHitTestVisible = false
            };

            SourceInitialized += OnSourceInitialized;
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            try
            {
                var helper = new WindowInteropHelper(this);
                var handle = helper.Handle;
                if (handle == IntPtr.Zero)
                {
                    return;
                }

                var extendedStyle = GetWindowLongPtr(handle, ExtendedStyleIndex).ToInt64();
                extendedStyle |= ExtendedStyleNoActivate | ExtendedStyleToolWindow | ExtendedStyleTransparent;
                SetWindowLongPtr(handle, ExtendedStyleIndex, new IntPtr(extendedStyle));

                PositionOnForegroundMonitor(handle);
                SetWindowPos(
                    handle,
                    TopMostHandle,
                    0,
                    0,
                    0,
                    0,
                    SetWindowPositionNoSize |
                    SetWindowPositionNoMove |
                    SetWindowPositionNoActivate |
                    SetWindowPositionShowWindow);
            }
            catch
            {
            }
        }

        private void PositionOnForegroundMonitor(IntPtr toastHandle)
        {
            try
            {
                var foreground = GetForegroundWindow();
                var monitor = MonitorFromWindow(
                    foreground != IntPtr.Zero ? foreground : toastHandle,
                    MonitorDefaultToNearest);

                var monitorInfo = new MonitorInfo
                {
                    Size = Marshal.SizeOf(typeof(MonitorInfo))
                };

                if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref monitorInfo))
                {
                    Left = (SystemParameters.PrimaryScreenWidth - Width) / 2.0;
                    Top = 48;
                    return;
                }

                var dpi = VisualTreeHelper.GetDpi(this);
                var scaleX = dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX;
                var scaleY = dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY;

                var workLeft = monitorInfo.WorkArea.Left / scaleX;
                var workTop = monitorInfo.WorkArea.Top / scaleY;
                var workWidth = (monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left) / scaleX;

                Left = workLeft + Math.Max(0, (workWidth - Width) / 2.0);
                Top = workTop + 52;
            }
            catch
            {
                Left = (SystemParameters.PrimaryScreenWidth - Width) / 2.0;
                Top = 48;
            }
        }

        private const uint MonitorDefaultToNearest = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Monitor;
            public NativeRect WorkArea;
            public uint Flags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitorHandle, ref MonitorInfo monitorInfo);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr windowHandle, int index);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern IntPtr GetWindowLongPtr32(IntPtr windowHandle, int index);

        private static IntPtr GetWindowLongPtr(IntPtr windowHandle, int index)
        {
            return IntPtr.Size == 8
                ? GetWindowLongPtr64(windowHandle, index)
                : GetWindowLongPtr32(windowHandle, index);
        }

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr windowHandle, int index, IntPtr newLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern IntPtr SetWindowLongPtr32(IntPtr windowHandle, int index, IntPtr newLong);

        private static IntPtr SetWindowLongPtr(IntPtr windowHandle, int index, IntPtr newLong)
        {
            return IntPtr.Size == 8
                ? SetWindowLongPtr64(windowHandle, index, newLong)
                : SetWindowLongPtr32(windowHandle, index, newLong);
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr windowHandle,
            IntPtr insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags);
    }
}
