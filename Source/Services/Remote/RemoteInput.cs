using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AnikiHelper.Services.Remote
{
    /// <summary>Keyboard and mouse input from the phone remote, sent to whatever window has focus.</summary>
    internal static class RemoteInput
    {
        public const ushort VK_BACK = 0x08;
        public const ushort VK_TAB = 0x09;
        public const ushort VK_RETURN = 0x0D;
        public const ushort VK_ESCAPE = 0x1B;
        public const ushort VK_SPACE = 0x20;
        public const ushort VK_LEFT = 0x25;
        public const ushort VK_UP = 0x26;
        public const ushort VK_RIGHT = 0x27;
        public const ushort VK_DOWN = 0x28;
        public const ushort VK_DELETE = 0x2E;

        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_HWHEEL = 0x01000;

        public static void Key(ushort vk, bool down)
        {
            var flags = down ? 0u : KEYEVENTF_KEYUP;
            if (IsExtended(vk))
            {
                flags |= KEYEVENTF_EXTENDEDKEY;
            }

            Send(new[] { KeyInput(vk, 0, flags) });
        }

        public static void Tap(ushort vk)
        {
            Key(vk, true);
            Key(vk, false);
        }

        public static void Text(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var inputs = new List<INPUT>();
            foreach (var c in text.Replace("\r\n", "\n"))
            {
                if (c == '\n' || c == '\r')
                {
                    inputs.Add(KeyInput(VK_RETURN, 0, 0));
                    inputs.Add(KeyInput(VK_RETURN, 0, KEYEVENTF_KEYUP));
                    continue;
                }

                if (c == '\t')
                {
                    inputs.Add(KeyInput(VK_TAB, 0, 0));
                    inputs.Add(KeyInput(VK_TAB, 0, KEYEVENTF_KEYUP));
                    continue;
                }

                inputs.Add(KeyInput(0, (ushort)c, KEYEVENTF_UNICODE));
                inputs.Add(KeyInput(0, (ushort)c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
            }

            Send(inputs.ToArray());
        }

        public static void MouseMove(int dx, int dy)
        {
            if (dx == 0 && dy == 0)
            {
                return;
            }

            Send(new[] { MouseInput(dx, dy, 0, MOUSEEVENTF_MOVE) });
        }

        public static void MouseButton(bool right, bool down)
        {
            uint flags;
            if (right)
            {
                flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
            }
            else
            {
                flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
            }

            Send(new[] { MouseInput(0, 0, 0, flags) });
        }

        public static void Click(bool right)
        {
            MouseButton(right, true);
            MouseButton(right, false);
        }

        /// <summary>Wheel notches * 120; positive scrolls up / right.</summary>
        public static void Scroll(int vertical, int horizontal)
        {
            var inputs = new List<INPUT>();
            if (vertical != 0)
            {
                inputs.Add(MouseInput(0, 0, unchecked((uint)vertical), MOUSEEVENTF_WHEEL));
            }

            if (horizontal != 0)
            {
                inputs.Add(MouseInput(0, 0, unchecked((uint)horizontal), MOUSEEVENTF_HWHEEL));
            }

            if (inputs.Count > 0)
            {
                Send(inputs.ToArray());
            }
        }

        private static bool IsExtended(ushort vk)
        {
            return vk == VK_LEFT || vk == VK_UP || vk == VK_RIGHT || vk == VK_DOWN || vk == VK_DELETE;
        }

        private static INPUT KeyInput(ushort vk, ushort scan, uint flags)
        {
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags }
                }
            };
        }

        private static INPUT MouseInput(int dx, int dy, uint data, uint flags)
        {
            return new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags }
                }
            };
        }

        private static void Send(INPUT[] inputs)
        {
            if (inputs.Length > 0)
            {
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    }
}
