using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Threading.Tasks;
using BorderlessGaming.Logic.Models;
using BorderlessGaming.Logic.System.Utilities;
using BorderlessGaming.Logic.Windows.Audio;

namespace BorderlessGaming.Logic.Windows
{
    public static class Native
    {
        #region Delegates

        public delegate bool EnumWindows_CallBackProc(IntPtr hwnd, uint lParam);

        #endregion

        public const int INVALID_HANDLE_VALUE = -1;
        private const uint WM_GETTEXT = 0x0000000D;
        private const uint WM_GETTEXTLENGTH = 0x0000000E;
        public const uint WM_MOUSEMOVE = 0x00000200;
        public const uint WM_HOTKEY = 0x00000312;

        public static List<WindowStyleFlags> TargetStyles = new List<WindowStyleFlags>
        {
            WindowStyleFlags.Border,
            WindowStyleFlags.DialogFrame,
            WindowStyleFlags.ThickFrame,
            WindowStyleFlags.SystemMenu,
            WindowStyleFlags.MaximizeBox,
            WindowStyleFlags.MinimizeBox
        };

        public static List<WindowStyleFlags> ExtendedStyles = new List<WindowStyleFlags>
        {
            WindowStyleFlags.ExtendedDlgModalFrame,
            WindowStyleFlags.ExtendedComposited,
            WindowStyleFlags.ExtendedWindowEdge,
            WindowStyleFlags.ExtendedClientEdge,
            WindowStyleFlags.ExtendedLayered,
            WindowStyleFlags.ExtendedStaticEdge,
            WindowStyleFlags.ExtendedToolWindow,
            WindowStyleFlags.ExtendedAppWindow
        };

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTTOPMOST = new IntPtr(-2);

        // Every entry in TargetStyles / ExtendedStyles is a single bit, so "any of these flags is set" is the same
        // as "flags & mask != 0". Precomputing the masks avoids the boxing Enum.HasFlag calls on every check.
        // (Static initializers run in textual order, so the lists above are populated before these run.)
        private static readonly WindowStyleFlags TargetStylesMask =
            TargetStyles.Aggregate((WindowStyleFlags) 0, (mask, style) => mask | style);

        private static readonly WindowStyleFlags ExtendedStylesMask =
            ExtendedStyles.Aggregate((WindowStyleFlags) 0, (mask, style) => mask | style);

        public static bool HasTargetStyles(this WindowStyleFlags flags)
        {
            return (flags & TargetStylesMask) != 0;
        }

        public static bool HasExtendedStyles(this WindowStyleFlags flags)
        {
            return (flags & ExtendedStylesMask) != 0;
        }

        /// <summary>
        ///     This is the raw WinAPI.  You may want to use GetWindowTitle instead, since it will automatically
        ///     calculate the correct buffer length.
        /// </summary>
        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder title, int size);

        /// <summary>
        ///     This is the raw WinAPI.  You may want to use GetWindowTitle instead, since it will automatically
        ///     calculate the correct buffer length.
        /// </summary>
        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowText(int hWnd, StringBuilder title, int size);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowText(IntPtr hwnd, string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowModuleFileName(IntPtr hWnd, StringBuilder title, int size);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy,
            SetWindowPosFlags uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowModuleFileName(int hWnd, StringBuilder title, int size);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int EnumWindows(EnumWindows_CallBackProc callPtr, int lPar);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetSystemMetrics(SystemMetric smIndex);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass,
            string lpszWindow);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetMenu(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetMenuItemCount(IntPtr hMenu);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DrawMenuBar(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RemoveMenu(IntPtr hMenu, uint uPosition, MenuFlags uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowPos(IntPtr hWnd, int hWndInsertAfter, int x, int y, int cx, int cy,
            SetWindowPosFlags wFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int keycode);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetClientRect(IntPtr hWnd, ref Rect lpRect);

        [DllImport("user32.dll")]
        public static extern int ClientToScreen(IntPtr hwnd, [MarshalAs(UnmanagedType.Struct)] ref POINTAPI lpPoint);

        [DllImport("User32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern long GetClassName(IntPtr hwnd, StringBuilder lpClassName, long nMaxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindow(IntPtr hWnd, WindowShowStyle nCmdShow);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto, EntryPoint = "GetClassName")]
        private static extern int GetWindowClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);


        public static string GetClassNameOfWindow(IntPtr hwnd)
        {
            var className = "";
            StringBuilder classText = null;
            try
            {
                var cls_max_length = 1000;
                classText = new StringBuilder("", cls_max_length + 5);
                GetClassName(hwnd, classText, cls_max_length + 2);

                if (!string.IsNullOrEmpty(classText.ToString()) && !string.IsNullOrWhiteSpace(classText.ToString()))
                {
                    className = classText.ToString();
                }
            }
            catch (Exception ex)
            {
                className = ex.Message;
            }
            finally
            {
                classText = null;
            }
            return className;
        }

        public static string GetWindowClassName(IntPtr hWnd)
        {
            int nRet;

            // Pre-allocate 256 characters, since this is the maximum class name length.
            var sbWindowClassName = new StringBuilder(256);

            //Get the window class name
            nRet = GetWindowClassName(hWnd, sbWindowClassName, sbWindowClassName.Capacity);

            if (nRet != 0)
            {
                return sbWindowClassName.ToString();
            }

            return string.Empty;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto, EntryPoint = "SendMessage")]
        public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, EntryPoint = "SendMessage")]
        public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, uint wParam, uint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, EntryPoint = "SendMessage")]
        public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, [Out] StringBuilder lParam);

        /// <summary>
        ///     Return immediately (without waiting for the timeout) if the receiving thread appears to be hung.
        /// </summary>
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true, EntryPoint = "SendMessageTimeout")]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true, EntryPoint = "SendMessageTimeout")]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam,
            [Out] StringBuilder lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        /// <summary>
        ///     How long to wait for a window to answer WM_GETTEXT. A window that Windows already considers hung
        ///     returns immediately (SMTO_ABORTIFHUNG); this only bounds windows that are slow but still responding.
        ///     The values match the old StartTaskAndWait timeouts (2s, or 10s with slow window detection).
        /// </summary>
        private static uint WindowTitleTimeoutMs =>
            Config.Instance?.AppSettings?.SlowWindowDetection == true ? 10000u : 2000u;

        /// <summary>
        ///     Reads a window's title the same way as before (WM_GETTEXTLENGTH + WM_GETTEXT, so the text is identical
        ///     and saved Title/Regex favorites keep matching), but with a timeout instead of blocking forever on a
        ///     hung window.
        /// </summary>
        /// <returns>false if the window didn't answer (hung, timed out, or invalid handle); title is then null.</returns>
        public static bool TryGetWindowTitle(IntPtr hWnd, out string title)
        {
            title = null;
            try
            {
                var timeout = WindowTitleTimeoutMs;
                if (SendMessageTimeout(hWnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, timeout,
                        out var lengthResult) == IntPtr.Zero)
                {
                    return false;
                }

                var length = (int) lengthResult.ToInt64();
                if (length < 0)
                {
                    length = 0;
                }

                var sbWindowTitle = new StringBuilder(length + 1);
                if (SendMessageTimeout(hWnd, WM_GETTEXT, (IntPtr) sbWindowTitle.Capacity, sbWindowTitle,
                        SMTO_ABORTIFHUNG, timeout, out _) == IntPtr.Zero)
                {
                    return false;
                }

                title = sbWindowTitle.ToString();
                return true;
            }
            catch (Exception)
            {
                title = "<error>";
                return true;
            }
        }

        /// <summary>
        ///     Use this instead of GetWindowText. Returns an empty string if the window doesn't answer in time.
        /// </summary>
        public static string GetWindowTitle(IntPtr hWnd)
        {
            return TryGetWindowTitle(hWnd, out var title) ? title : string.Empty;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowRect(IntPtr hwnd, out Rect lpRect);

        public static IntPtr FW(IntPtr hwndParent, string lpszClass)
        {
            return FindWindowEx(hwndParent, IntPtr.Zero, lpszClass, string.Empty);
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SystemParametersInfo(SPI uiAction, uint uiParam, IntPtr pvParam, SPIF fWinIni);

        // For setting a string parameter
        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SystemParametersInfo(SPI uiAction, uint uiParam, string pvParam, SPIF fWinIni);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SystemParametersInfo(SPI uiAction, uint uiParam, ref Rect pvParam, SPIF fWinIni);

        [DllImport("user32.dll")]
        public static extern bool SetSystemCursor(IntPtr hcur, OCR_SYSTEM_CURSORS id);

        [DllImport("user32.dll")]
        public static extern IntPtr CopyIcon(IntPtr hIcon);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("User32.dll", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        public static extern IntPtr LoadCursorFromFile(string str);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        private static extern WindowStyleFlags GetWindowLong32(IntPtr hWnd, WindowLongIndex nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
        private static extern WindowStyleFlags GetWindowLong64(IntPtr hWnd, WindowLongIndex nIndex);

        /// <summary>
        // This static method is required because legacy OSes do not support SetWindowLongPtr 
        /// </summary>
        public static WindowStyleFlags GetWindowLong(IntPtr hWnd, WindowLongIndex nIndex)
        {
            if (IntPtr.Size == 8)
            {
                return GetWindowLong64(hWnd, nIndex);
            }

            return GetWindowLong32(hWnd, nIndex);
        }

        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        private static extern WindowStyleFlags SetWindowLong32(IntPtr hWnd, WindowLongIndex nIndex,
            WindowStyleFlags dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
        private static extern WindowStyleFlags SetWindowLong64(IntPtr hWnd, WindowLongIndex nIndex,
            WindowStyleFlags dwNewLong);

        /// <summary>
        // This static method is required because legacy OSes do not support SetWindowLongPtr 
        /// </summary>
        public static WindowStyleFlags SetWindowLong(IntPtr hWnd, WindowLongIndex nIndex, WindowStyleFlags dwNewLong)
        {
            return IntPtr.Size == 8
                ? SetWindowLong64(hWnd, nIndex, dwNewLong)
                : SetWindowLong32(hWnd, nIndex, dwNewLong);
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumThreadWindows(int dwThreadId, EnumWindows_CallBackProc lpfn, uint lParam);

        /// <summary>
        ///     "Strict" candidate: has a caption and a border or thick frame (i.e. a normal decorated window).
        ///     The "loose" filter is simply: any style bits set. Every strict window is also a loose window.
        ///     Both filters also require the window to be visible.
        /// </summary>
        private static bool IsStrictCandidate(WindowStyleFlags style)
        {
            return (style & WindowStyleFlags.Caption) > 0
                   && ((style & WindowStyleFlags.Border) > 0 || (style & WindowStyleFlags.ThickFrame) > 0);
        }

        /// <summary>
        ///     Finds the main window of a process: the first strict candidate among its threads' windows, otherwise
        ///     the first loose one. Only searched with slow window detection; otherwise (or if nothing is found) this
        ///     returns Process.MainWindowHandle, as before.
        ///     Performance phase 1: this used to be async (wrapped in TaskUtilities.StartTaskAndWait) and kept its
        ///     result in a static field shared by all threads. EnumThreadWindows with GetWindowLong/IsWindowVisible
        ///     never blocks, so it now runs inline with local state. Being synchronous also removes the
        ///     .GetAwaiter().GetResult() deadlock risk in ProcessDetails.WindowHandle when called on the UI thread.
        /// </summary>
        public static IntPtr GetMainWindowForProcess(Process process)
        {
            if (Config.Instance.AppSettings.SlowWindowDetection)
            {
                try
                {
                    var found = IntPtr.Zero;
                    for (uint pass = 0; pass <= 1 && found == IntPtr.Zero; pass++)
                    {
                        var strict = pass == 0;
                        foreach (ProcessThread thread in process.Threads)
                        {
                            if (found != IntPtr.Zero)
                            {
                                break;
                            }

                            EnumThreadWindows(thread.Id, (hWnd, lParam) =>
                            {
                                if (!IsWindowVisible(hWnd))
                                {
                                    return true;
                                }

                                var style = GetWindowLong(hWnd, WindowLongIndex.Style);
                                if (strict ? IsStrictCandidate(style) : (uint) style != 0)
                                {
                                    found = hWnd;
                                    return false; // stop enumerating this thread's windows
                                }

                                return true;
                            }, pass);
                        }
                    }

                    if (found != IntPtr.Zero)
                    {
                        return found;
                    }
                }
                catch
                {
                }
            }

            try
            {
                // Failsafe
                return process.MainWindowHandle;
            }
            catch
            {
            }

            return IntPtr.Zero;
        }

        /// <summary>
        ///     Lists the top-level windows Borderless Gaming may offer: strict candidates first (in z-order), then the
        ///     remaining loose candidates (in z-order).
        ///     Performance phase 1: this replaces QueryProcessesWithWindows, which ran EnumWindows twice. The second
        ///     pass listed every strict window a second time, so every normal window was processed twice per tick.
        ///     One pass now produces the same windows in the same order, without the duplicates. Filtering (empty
        ///     rectangle, already tracked, hidden process, duplicate) happens in ProcessWatcher.
        /// </summary>
        public static List<IntPtr> GetCandidateWindows()
        {
            var strict = new List<IntPtr>();
            var looseOnly = new List<IntPtr>();
            EnumWindows((hWnd, lParam) =>
            {
                if (IsWindowVisible(hWnd))
                {
                    var style = GetWindowLong(hWnd, WindowLongIndex.Style);
                    if (IsStrictCandidate(style))
                    {
                        strict.Add(hWnd);
                    }
                    else if ((uint) style != 0)
                    {
                        looseOnly.Add(hWnd);
                    }
                }

                return true;
            }, 0);
            strict.AddRange(looseOnly);
            return strict;
        }

        public const uint SYNCHRONIZE = 0x00100000;
        public const uint WAIT_OBJECT_0 = 0x00000000;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        /// <summary>
        ///     OpenProcess, returning the handle as a SafeWaitHandle so it can be waited on (ProcessExitNotifier).
        /// </summary>
        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "OpenProcess")]
        public static extern SafeWaitHandle OpenProcessWaitHandle(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

        // Performance phase 3: MuteProcess / UnMuteProcess used to call IsMuted and then SetApplicationMute, which
        // built the whole Core Audio chain (device enumerator, endpoint, session manager, session walk) twice.
        // ApplyMuteStates does it once and still only calls SetMute when the state differs.
        public static void UnMuteProcess(int pId)
        {
            VolumeMixer.ApplyMuteStates(new Dictionary<int, bool> {{pId, false}});
        }

        public static bool IsMuted(int pId)
        {
            var applicationMute = VolumeMixer.GetApplicationMute(pId);
            var isMuted = applicationMute != null && (bool)applicationMute;
            return isMuted;
        }

        public static void MuteProcess(int pId)
        {
            VolumeMixer.ApplyMuteStates(new Dictionary<int, bool> {{pId, true}});
        }

        /// <summary>
        ///     Retrieves the handle to the ancestor of the specified window.
        /// </summary>
        /// <param name="hwnd">
        ///     A handle to the window whose ancestor is to be retrieved.
        ///     If this parameter is the desktop window, the function returns NULL.
        /// </param>
        /// <param name="flags">The ancestor to be retrieved.</param>
        /// <returns>The return value is the handle to the ancestor window.</returns>
        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern IntPtr GetAncestor(IntPtr hwnd, GetAncestorFlags flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(int xPoint, int yPoint);

        #region Nested type: POINTAPI

        [StructLayout(LayoutKind.Sequential)]
        public struct POINTAPI
        {
            public int X;
            public int Y;
        }

        #endregion

        #region Nested type: RECT

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left, Top, Right, Bottom;

            public Rect(int left, int top, int right, int bottom)
            {
                Left = left;
                Top = top;
                Right = right;
                Bottom = bottom;
            }

            public Rect(Rectangle r) : this(r.Left, r.Top, r.Right, r.Bottom)
            {
            }

            public int X
            {
                get => Left;
                set
                {
                    Right -= Left - value;
                    Left = value;
                }
            }

            public int Y
            {
                get => Top;
                set
                {
                    Bottom -= Top - value;
                    Top = value;
                }
            }

            public int Height
            {
                get => Bottom - Top;
                set => Bottom = value + Top;
            }

            public int Width
            {
                get => Right - Left;
                set => Right = value + Left;
            }

            public Point Location
            {
                get => new Point(Left, Top);
                set
                {
                    X = value.X;
                    Y = value.Y;
                }
            }

            public Size Size
            {
                get => new Size(Width, Height);
                set
                {
                    Width = value.Width;
                    Height = value.Height;
                }
            }

            public static implicit operator Rectangle(Rect r)
            {
                return new Rectangle(r.Left, r.Top, r.Width, r.Height);
            }

            public static implicit operator Rect(Rectangle r)
            {
                return new Rect(r);
            }

            public static bool operator ==(Rect r1, Rect r2)
            {
                return r1.Equals(r2);
            }

            public static bool operator !=(Rect r1, Rect r2)
            {
                return !r1.Equals(r2);
            }

            public bool Equals(Rect r)
            {
                return r.Left == Left && r.Top == Top && r.Right == Right && r.Bottom == Bottom;
            }

            public override bool Equals(object obj)
            {
                if (obj is Rect)
                {
                    return Equals((Rect) obj);
                }
                if (obj is Rectangle)
                {
                    return Equals(new Rect((Rectangle) obj));
                }
                return false;
            }

            public override int GetHashCode()
            {
                return ((Rectangle) this).GetHashCode();
            }

            public override string ToString()
            {
                return string.Format(CultureInfo.CurrentCulture, "{{Left={0},Top={1},Right={2},Bottom={3}}}", Left, Top,
                    Right, Bottom);
            }
        }

        #endregion

        public delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType,
            IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint GetProcessIdOfThread(IntPtr handle);

        [DllImport("user32.dll")]
       public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);
    }
}