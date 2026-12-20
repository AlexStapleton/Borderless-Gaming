using System;
using System.Collections.Generic;
using BorderlessGaming.Logic.Windows;

namespace BorderlessGaming.Logic.Core
{
    /// <summary>
    ///     Performance phase 4: tells the watcher when windows appear, disappear or are renamed, so it no longer has
    ///     to poll every 3 seconds (finding #6).
    ///
    ///     Uses out-of-context WinEvent hooks (the same API ForegroundManager already uses for focus changes):
    ///     - EVENT_OBJECT_SHOW and EVENT_OBJECT_UNCLOAKED for a top-level window: a window may have appeared. Urgent.
    ///       These two are system-wide, because a new window can come from any process.
    ///     - EVENT_OBJECT_DESTROY for a tracked window: it closed. Urgent.
    ///     - EVENT_OBJECT_NAMECHANGE for a tracked window: its title changed. Lazy (handled no sooner than the old
    ///       tick), because some games rename their window every frame or every second (FPS counters).
    ///       These two are hooked per tracked process (SetWinEventHook's idProcess), not system-wide: system-wide,
    ///       every renamed or destroyed control in every program (clocks, progress bars, browsers, Task Manager)
    ///       would be delivered to Borderless Gaming just to be thrown away.
    ///
    ///     Threading: the hooks deliver their callbacks on the thread that registered them, which must run a message
    ///     loop: the UI thread (ProcessWatcher.Start is called from MainWindow's Load handler). The callback only
    ///     does cheap filtering and then calls a delegate that sets a flag; all real work happens on the watcher's
    ///     thread. Events from Borderless Gaming's own windows are skipped by the system (WINEVENT_SKIPOWNPROCESS).
    ///
    ///     Events are noisy system-wide (every child control, caret, tooltip, menu...), so the filter is ordered
    ///     cheapest first: event object id, then a hash-set lookup, then GetAncestor/GetClassName only for show
    ///     events of top-level windows.
    ///
    ///     Not hooked on purpose: EVENT_OBJECT_LOCATIONCHANGE, which fires on every mouse move.
    /// </summary>
    internal sealed class WindowEventSource
    {
        private const uint EventObjectDestroy = 0x8001;
        private const uint EventObjectShow = 0x8002;
        private const uint EventObjectNameChange = 0x800C;
        private const uint EventObjectUncloaked = 0x8018;
        private const uint WineventOutOfContext = 0x0000;
        private const uint WineventSkipOwnProcess = 0x0002;
        private const int ObjidWindow = 0;
        private const int ChildidSelf = 0;

        // Popups that are shown constantly and are never games. Skipping them avoids a pass per tooltip or menu.
        // They are still found by the fallback sweep, exactly as the old polling found them.
        private static readonly HashSet<string> NoiseClasses = new HashSet<string>(StringComparer.Ordinal)
        {
            "tooltips_class32", // tooltips
            "#32768", // menus
            "SysShadow", // menu and tooltip drop shadows
            "ComboLBox", // combo box drop-down lists
            "Xaml_WindowedPopupClass" // XAML tooltips and flyouts (Explorer, Settings)
        };

        private readonly Action _onUrgent;
        private readonly Action _onLazy;

        // Kept in a field: the hook only holds a native function pointer, so without this reference the garbage
        // collector would free the delegate and the next event would crash the app.
        private readonly Native.WinEventDelegate _callback;

        // Replaced (never modified) by the watcher after each pass, read here on the UI thread.
        private volatile HashSet<IntPtr> _tracked = new HashSet<IntPtr>();

        // Per-process destroy and rename hooks. Only touched on the UI thread.
        private readonly Dictionary<int, IntPtr[]> _processHooks = new Dictionary<int, IntPtr[]>();

        public WindowEventSource(Action onUrgent, Action onLazy)
        {
            _onUrgent = onUrgent;
            _onLazy = onLazy;
            _callback = OnEvent;
        }

        /// <summary>
        ///     True if every hook was registered. If not, the watcher keeps polling at the old interval.
        /// </summary>
        public bool IsActive { get; private set; }

        /// <summary>
        ///     Registers the hooks. Must be called on a thread that runs a message loop (the UI thread).
        /// </summary>
        public bool Start()
        {
            const uint flags = WineventOutOfContext | WineventSkipOwnProcess;
            var hooks = new[]
            {
                Native.SetWinEventHook(EventObjectShow, EventObjectShow, IntPtr.Zero, _callback, 0, 0, flags),
                Native.SetWinEventHook(EventObjectUncloaked, EventObjectUncloaked, IntPtr.Zero, _callback, 0, 0, flags)
            };

            IsActive = Array.TrueForAll(hooks, h => h != IntPtr.Zero);
            if (!IsActive)
            {
                foreach (var hook in hooks)
                {
                    if (hook != IntPtr.Zero)
                    {
                        Native.UnhookWinEvent(hook);
                    }
                }
            }

            return IsActive;
        }

        /// <summary>
        ///     The window handles the watcher currently tracks. Pass a new set each time; it must not be modified
        ///     afterwards.
        /// </summary>
        public void SetTrackedWindows(HashSet<IntPtr> tracked)
        {
            _tracked = tracked;
        }

        /// <summary>
        ///     Hooks destroy and rename events for exactly these processes. Must be called on the UI thread (the
        ///     thread that called Start). Does nothing if Start failed.
        /// </summary>
        public void SyncProcesses(HashSet<int> pids)
        {
            if (!IsActive)
            {
                return;
            }

            var stale = new List<int>();
            foreach (var pid in _processHooks.Keys)
            {
                if (!pids.Contains(pid))
                {
                    stale.Add(pid);
                }
            }

            foreach (var pid in stale)
            {
                foreach (var hook in _processHooks[pid])
                {
                    if (hook != IntPtr.Zero)
                    {
                        Native.UnhookWinEvent(hook);
                    }
                }

                _processHooks.Remove(pid);
            }

            const uint flags = WineventOutOfContext | WineventSkipOwnProcess;
            foreach (var pid in pids)
            {
                if (pid <= 0 || _processHooks.ContainsKey(pid))
                {
                    continue;
                }

                // If a hook can't be registered, that process's destroy/rename events are missed; the process exit
                // wait, the follow-up pass and the fallback sweep still catch the change, only later.
                _processHooks[pid] = new[]
                {
                    Native.SetWinEventHook(EventObjectDestroy, EventObjectDestroy, IntPtr.Zero, _callback, (uint) pid, 0, flags),
                    Native.SetWinEventHook(EventObjectNameChange, EventObjectNameChange, IntPtr.Zero, _callback, (uint) pid, 0, flags)
                };
            }
        }

        private void OnEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild,
            uint dwEventThread, uint dwmsEventTime)
        {
            try
            {
                if (idObject != ObjidWindow || idChild != ChildidSelf || hwnd == IntPtr.Zero)
                {
                    return; // a child object (caret, cursor, scroll bar, list item...), not a window
                }

                switch (eventType)
                {
                    case EventObjectDestroy:
                        if (_tracked.Contains(hwnd))
                        {
                            _onUrgent();
                        }
                        break;

                    case EventObjectNameChange:
                        if (_tracked.Contains(hwnd))
                        {
                            _onLazy();
                        }
                        break;

                    case EventObjectShow:
                    case EventObjectUncloaked:
                        if (Native.GetAncestor(hwnd, GetAncestorFlags.GetRoot) != hwnd)
                        {
                            return; // a child window; the watcher only lists top-level windows
                        }

                        if (NoiseClasses.Contains(Native.GetClassNameOfWindow(hwnd)))
                        {
                            return;
                        }

                        _onUrgent();
                        break;
                }
            }
            catch
            {
                // Never let an exception escape into the native hook.
            }
        }
    }
}
