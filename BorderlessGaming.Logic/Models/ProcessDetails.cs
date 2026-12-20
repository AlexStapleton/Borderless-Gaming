using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Threading.Tasks;
using BorderlessGaming.Logic.System.Utilities;
using BorderlessGaming.Logic.Windows;

namespace BorderlessGaming.Logic.Models
{
    public class ProcessDetails
    {
        //public string WindowClass = ""; // note: this isn't used, currently
        private IntPtr _windowHandle = IntPtr.Zero;

        public string DescriptionOverride = "";
        public bool MadeBorderless = false;
        public int MadeBorderlessAttempts = 0;
        public bool Manageable = false;
        public bool NoAccess;
        public Rectangle OriginalLocation = new Rectangle();
        public WindowStyleFlags OriginalStyleFlagsExtended = 0;
        public WindowStyleFlags OriginalStyleFlagsStandard = 0;
        public Process Proc;
        public string WindowTitle = "<unknown>";

        // Set once Proc.HasExited has returned true: a process can't come back, so later checks can skip the
        // OpenProcess round trip that Process.HasExited makes on every call.
        private bool _hasExited;

        /// <summary>
        ///     The window this entry was created for. WindowHandle can later switch to another window of the same
        ///     process if this one is destroyed; comparing the two tells the watcher whether a title change is the
        ///     same window being renamed or a different window.
        /// </summary>
        public readonly IntPtr DiscoveredWindowHandle;

        /// <summary>
        ///     When this entry was created (used by "Delay borderless").
        /// </summary>
        public readonly DateTime DiscoveredAtUtc = DateTime.UtcNow;

        /// <summary>
        ///     The favorite the watcher applied to this window, if any, so it can be undone (taskbar, cursor) when the
        ///     window closes even if its title no longer matches that favorite.
        /// </summary>
        public Favorite AppliedFavorite;

        /// <summary>
        ///     The process name, if the creator already knows it (the watcher gets it from its ProcessNameCache).
        ///     BinaryName returns it instead of reading Proc.ProcessName, which costs a full process snapshot on a
        ///     Process object from GetProcessById. Both come from the same source, so the value is identical.
        /// </summary>
        public string KnownBinaryName;

        public ProcessDetails(Process p, IntPtr hWnd)
            : this(p, hWnd, null)
        {
        }

        /// <param name="windowTitle">
        ///     The window title, if the caller already read it (avoids sending WM_GETTEXT twice). Null to read it here.
        /// </param>
        public ProcessDetails(Process p, IntPtr hWnd, string windowTitle)
        {
            Proc = p;

            DiscoveredWindowHandle = hWnd;
            WindowHandle = hWnd;
            WindowTitle = windowTitle ?? Native.GetWindowTitle(WindowHandle);

            //this.WindowClass = WindowsAPI.Native.GetWindowClassName(this.WindowHandle); // note: this isn't used, currently
        }

        // Automatically detects changes to the window handle
        public IntPtr WindowHandle
        {
            get
            {
                try
                {
                    if (ProcessHasExited)
                    {
                        return IntPtr.Zero;
                    }

                    if (!Native.IsWindow(_windowHandle))
                    {
                        _windowHandle = Native.GetMainWindowForProcess(Proc);
                    }
                }
                catch
                {
                }

                return _windowHandle;
            }
            set => _windowHandle = value;
        }

        public bool ProcessHasExited
        {
            get
            {
                try
                {
                    if (NoAccess)
                    {
                        return false;
                    }

                    if (_hasExited)
                    {
                        return true;
                    }

                    if (Proc != null)
                    {
                        _hasExited = Proc.HasExited;
                        return _hasExited;
                    }
                }
                catch (Win32Exception)
                {
                    NoAccess = true;

                    return false; // Access is denied
                }
                catch
                {
                }

                return true;
            }
        }

        public string BinaryName
        {
            get
            {
                try
                {
                    return NoAccess ? "<error>" : KnownBinaryName ?? Proc.ProcessName;
                }
                catch
                {
                    NoAccess = true;
                }

                return "<error>";
            }
        }

        private string WindowTitleForComparison => WindowTitle.Trim().ToLower().Replace(" ", "").Replace("_", "");

        private string BinaryNameForComparison => BinaryName.Trim().ToLower().Replace(" ", "").Replace("_", "");

        // Detect whether or not the window needs border changes
        // Performance phase 1: was async and wrapped in TaskUtilities.StartTaskAndWait (2 tasks + a 15 ms polling
        // loop). GetWindowLong reads the window's stored style and never blocks, so it runs inline.
        public bool WindowHasTargetableStyles()
        {
            var handle = WindowHandle;
            var styleCurrentWindowStandard = Native.GetWindowLong(handle, WindowLongIndex.Style);
            var styleCurrentWindowExtended = Native.GetWindowLong(handle, WindowLongIndex.ExtendedStyle);
            return styleCurrentWindowStandard.HasTargetStyles() || styleCurrentWindowExtended.HasExtendedStyles();
        }

        public override string ToString() // so that the ListView control knows how to display this object to the user
        {
            try
            {
                if (!string.IsNullOrEmpty(DescriptionOverride))
                {
                    return DescriptionOverride;
                }

                if (Config.Instance.AppSettings.ViewAllProcessDetails)
                {
                    var styleCurrentWindowStandard = Native.GetWindowLong(WindowHandle, WindowLongIndex.Style);
                    var styleCurrentWindowExtended = Native.GetWindowLong(WindowHandle, WindowLongIndex.ExtendedStyle);

                    var extraDetails =
                        $" [{(uint) styleCurrentWindowStandard:X8}.{(uint) styleCurrentWindowExtended:X8}]";
                    return string.IsNullOrWhiteSpace(WindowTitle.Trim())
                        ? $"{BinaryName} [#{Proc.Id}]{extraDetails}"
                        : $"{WindowTitle.Trim()} [{BinaryName}, #{Proc.Id}]{extraDetails}";
                }

                if (string.IsNullOrWhiteSpace(WindowTitle.Trim()))
                {
                    return BinaryName;
                }

                var processNameIsDissimilarToWindowTitle = true;
                if (WindowTitleForComparison.Length >= 5)
                {
                    if (BinaryNameForComparison.Length >= 5)
                    {
                        if (BinaryNameForComparison.Substring(0, 5) == WindowTitleForComparison.Substring(0, 5))
                        {
                            processNameIsDissimilarToWindowTitle = false;
                        }
                    }
                }

                return processNameIsDissimilarToWindowTitle
                    ? $"{WindowTitle.Trim()} [{BinaryName}]"
                    : WindowTitle.Trim();
            }
            catch
            {
                // ignored
            }

            return "<error>";
        }


        public static implicit operator Process(ProcessDetails pd)
        {
            return pd?.Proc;
        }

        public static implicit operator IntPtr(ProcessDetails pd)
        {
            return pd?.WindowHandle ?? IntPtr.Zero;
        }
    }
}