using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace IpWidget
{
    /// <summary>
    /// Менеджер глобальных горячих клавиш для WPF.
    /// Требует вызова Initialize(Window) в OnSourceInitialized окна.
    /// </summary>
    public static class HotKeyManager
    {
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_NOREPEAT = 0x4000; // не спамить событием при удержании клавиш

        private static readonly Dictionary<int, HotKey> _hotKeys = new Dictionary<int, HotKey>();
        private static int _idCounter = 1;
        private static HwndSource? _hwndSource;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public static event EventHandler<HotKeyEventArgs>? HotKeyPressed;

        /// <summary>
        /// Подключает хук WM_HOTKEY к указанному окну.
        /// </summary>
        public static void Initialize(Window window)
        {
            if (window == null) throw new ArgumentNullException(nameof(window));

            // Повторная инициализация — снимаем старый хук и регистрации
            if (_hwndSource != null) Cleanup();

            var helper = new WindowInteropHelper(window);
            IntPtr handle = helper.Handle;

            if (handle == IntPtr.Zero)
                throw new InvalidOperationException("HWND окна ещё не создан. Вызывайте Initialize в OnSourceInitialized.");

            _hwndSource = HwndSource.FromHwnd(handle);
            _hwndSource?.AddHook(WndProc);
        }

        /// <summary>
        /// Регистрирует горячую клавишу. Возвращает ID или -1 при неудаче.
        /// </summary>
        public static int Register(Key key, ModifierKeys modifiers)
        {
            if (_hwndSource == null)
                throw new InvalidOperationException("HotKeyManager не инициализирован. Вызовите Initialize(window).");

            var virtualKey = KeyInterop.VirtualKeyFromKey(key);
            int id = _idCounter++;

            if (RegisterHotKey(_hwndSource.Handle, id, (uint)modifiers | MOD_NOREPEAT, (uint)virtualKey))
            {
                _hotKeys[id] = new HotKey { Key = key, Modifiers = modifiers };
                return id;
            }

            Debug.WriteLine($"RegisterHotKey не удался (Win32 error {Marshal.GetLastWin32Error()}). Комбинация может быть занята.");
            return -1;
        }

        /// <summary>
        /// Отменяет регистрацию горячей клавиши по ID.
        /// </summary>
        public static bool Unregister(int id)
        {
            if (_hwndSource == null) return false;

            bool result = UnregisterHotKey(_hwndSource.Handle, id);
            if (result) _hotKeys.Remove(id);
            return result;
        }

        /// <summary>
        /// Снимает все регистрации и отключает хук. Вызывать при закрытии окна.
        /// </summary>
        public static void Cleanup()
        {
            if (_hwndSource != null)
            {
                foreach (var id in _hotKeys.Keys)
                {
                    UnregisterHotKey(_hwndSource.Handle, id);
                }

                _hwndSource.RemoveHook(WndProc);
                _hwndSource = null;
            }

            _hotKeys.Clear();
            _idCounter = 1;
        }

        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY)
            {
                int id = wParam.ToInt32();
                if (_hotKeys.TryGetValue(id, out var hotKey))
                {
                    HotKeyPressed?.Invoke(null, new HotKeyEventArgs
                    {
                        Id = id,
                        Key = hotKey.Key,
                        Modifiers = hotKey.Modifiers
                    });
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }

        private struct HotKey
        {
            public Key Key;
            public ModifierKeys Modifiers;
        }
    }

    public class HotKeyEventArgs : EventArgs
    {
        public int Id { get; set; }
        public Key Key { get; set; }
        public ModifierKeys Modifiers { get; set; }
    }
}