using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using BorderlessGaming.Logic.Models;
using BorderlessGaming.Logic.Windows;

namespace BorderlessGaming.Logic.Core
{
    /// <summary>
    ///     What happened to a tracked window, as reported to the UI.
    /// </summary>
    public enum ProcessChange
    {
        Added,
        Removed,

        /// <summary>
        ///     Still the same window, but its title changed (performance phase 2: was reported as Removed + Added).
        /// </summary>
        Updated
    }

    /// <summary>
    ///     Keeps the list of manageable windows up to date and applies favorites.
    ///
    ///     Threading (performance phase 1):
    ///     - A "pass" (prune + discover) runs on a thread-pool thread and is serialized by <see cref="_passGate" />,
    ///       so the watch loop and Refresh() can no longer modify the list at the same time.
    ///     - Only a pass modifies <see cref="_processes" />, and it does so under <see cref="_sync" />. The UI thread
    ///       only reads it (FromHandle), also under <see cref="_sync" />.
    ///     - <see cref="_sync" /> is held only briefly and never while calling back into the UI, so a UI thread
    ///       waiting on it can't deadlock with a pass that is waiting on the UI thread.
    ///     - The UI thread never waits on <see cref="_passGate" /> directly.
    /// </summary>
    public class ProcessWatcher
    {
        private readonly Form _form;
        private readonly ProcessNameCache _names = new ProcessNameCache();
        private readonly SemaphoreSlim _passGate = new SemaphoreSlim(1, 1);
        private readonly List<ProcessDetails> _processes = new List<ProcessDetails>();
        private readonly object _sync = new object();
        /// <summary>
        ///     How long "Delay borderless" waits after a window is first seen before applying its favorite.
        /// </summary>
        private static readonly TimeSpan DelayBorderlessPeriod = TimeSpan.FromSeconds(10);

        private Action<ProcessDetails, ProcessChange> _callback;
        private volatile bool _autoHandleFavorites;
        private CancellationTokenSource _watcherToken;

        public ProcessWatcher(Form form)
        {
            _form = form;
            AutoHandleFavorites = true;
        }

        /// <summary>
        ///     False while "Pause automatic processing" is checked. Read by the watcher thread, set by the UI.
        /// </summary>
        public bool AutoHandleFavorites
        {
            get => _autoHandleFavorites;
            set => _autoHandleFavorites = value;
        }

        public ProcessDetails FromHandle(IntPtr hCurrentActiveWindow)
        {
            lock (_sync)
            {
                return _processes.FirstOrDefault(pd => pd.WindowHandle == hCurrentActiveWindow);
            }
        }

        /// <summary>
        ///     Forgets every tracked window and enumerates them again. The returned task completes when the new
        ///     list is complete.
        /// </summary>
        public Task Refresh()
        {
            return Task.Run(() =>
            {
                _passGate.Wait();
                try
                {
                    List<ProcessDetails> old;
                    lock (_sync)
                    {
                        old = _processes.ToList();
                        _processes.Clear();
                    }

                    // Tell the UI about the removals. The UI usually cleared its list already, but a watch pass that
                    // was running when Refresh was requested may have added items after that; without this they
                    // would show up twice. Removing an item the list doesn't contain is harmless.
                    foreach (var pd in old)
                    {
                        _callback?.Invoke(pd, ProcessChange.Removed);
                    }

                    UpdateProcesses();
                }
                finally
                {
                    _passGate.Release();
                }
            });
        }

        public void Start(Action<ProcessDetails, ProcessChange> callback)
        {
            _callback = callback;
            _watcherToken = new CancellationTokenSource();
            var token = _watcherToken.Token;
            Task.Run(() => Watch(token));
        }

        /// <summary>
        ///     The background loop. Was "async void" started with LongRunning, so any exception ended the loop or
        ///     crashed the app; it's now an "async Task" that survives a failed pass and retries on the next tick.
        /// </summary>
        private async Task Watch(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                List<ProcessDetails> tracked = null;
                await _passGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    UpdateProcesses();
                    lock (_sync)
                    {
                        tracked = _processes.ToList();
                    }
                }
                catch (Exception)
                {
                    // ignored: try again on the next tick
                }
                finally
                {
                    _passGate.Release();
                }

                if (AutoHandleFavorites && tracked != null)
                {
                    // Runs outside the pass gate: applying a favorite can wait several seconds (Delay borderless,
                    // Unreal/GameMaker windows), and a manual refresh shouldn't wait for that.
                    await ApplyFavorites(tracked).ConfigureAwait(false);
                }

                try
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(Config.Instance.AppSettings.SlowWindowDetection ? 10 : 3), token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task ApplyFavorites(List<ProcessDetails> tracked)
        {
            foreach (var pd in tracked)
            {
                try
                {
                    foreach (var favProcess in Config.Instance.Favorites)
                    {
                        if (!favProcess.Matches(pd))
                        {
                            continue;
                        }

                        favProcess.IsRunning = true;
                        favProcess.RunningId = pd.Proc.Id;

                        // Performance phase 1: skip windows that are already done. This is the same check
                        // MakeWindowBorderless makes before doing anything, so the outcome is unchanged. Making it
                        // here first avoids the "Delay borderless" 10-second wait, two GetClassName calls and the
                        // rest of RemoveBorder on every tick for a window that is already borderless.
                        if (IsAlreadyBorderless(pd))
                        {
                            continue;
                        }

                        // Performance phase 2: "Delay borderless" used to block a thread for 10 seconds inside
                        // RemoveBorder (Wait on a task that was never started), stalling the whole loop. Now the
                        // window simply isn't handled until 10 seconds after it was first seen; until then it's
                        // retried on each tick. (Applies 10-13 s after the window appears, 10-20 s with slow
                        // window detection, instead of exactly 10 s.)
                        if (favProcess.DelayBorderless &&
                            DateTime.UtcNow - pd.DiscoveredAtUtc < DelayBorderlessPeriod)
                        {
                            continue;
                        }

                        await RemoveBorder(pd, favProcess, true).ConfigureAwait(false);

                        // Remember which favorite was applied, so it can be undone when the window closes even
                        // if the window's title no longer matches a Title/Regex favorite by then.
                        pd.AppliedFavorite = favProcess;
                    }
                }
                catch
                {
                    // ignored
                }
            }
        }

        /// <summary>
        ///     Mirrors the guard at the top of Manipulation.MakeWindowBorderless / MakeWindowBorderlessDelayed.
        ///     If this is true, calling RemoveBorder would change nothing.
        /// </summary>
        private static bool IsAlreadyBorderless(ProcessDetails pd)
        {
            return pd.MadeBorderless && (pd.MadeBorderlessAttempts > 3 || !pd.WindowHasTargetableStyles());
        }

        /// <summary>
        ///     remove the menu, resize the window, remove border, and maximize
        /// </summary>
        public async Task RemoveBorder(ProcessDetails pd, Favorite favDetails = null, bool overrideTimeout = false)
        {
            if (favDetails != null && favDetails.DelayBorderless && overrideTimeout == false)
            {
                // Wait 10 seconds before removing the border. (Was Wait() on a task that was never started,
                // which blocked the calling thread for 10 seconds; now it waits without blocking.)
                await Task.Delay(DelayBorderlessPeriod);
            }

            // If a Favorite screen exists, use the Rect from that, instead
            if (favDetails?.FavScreen != null)
            {
                await RemoveBorder_ToSpecificRect(pd, PRectangle.ToRectangle(favDetails.FavScreen), favDetails,
                    overrideTimeout);
                return;
            }
            await Manipulation.MakeWindowBorderless(pd, _form, pd.WindowHandle, new Rectangle(), favDetails ?? Favorite.FromWindow(pd));
        }

        /// <summary>
        ///     remove the menu, resize the window, remove border, and maximize
        /// </summary>
        public async Task RemoveBorder_ToSpecificScreen(IntPtr hWnd, Screen screen, Favorite favDetails = null,
            bool overrideTimeout = false)
        {
            if (favDetails != null && favDetails.DelayBorderless && overrideTimeout == false)
            {
                // Wait 10 seconds before removing the border. (Was Wait() on a task that was never started,
                // which blocked the calling thread for 10 seconds; now it waits without blocking.)
                await Task.Delay(DelayBorderlessPeriod);
            }

            var pd = FromHandle(hWnd);
            await Manipulation.MakeWindowBorderless(pd, _form, hWnd, screen.Bounds, favDetails ?? Favorite.FromWindow(pd));
        }

        /// <summary>
        ///     remove the menu, resize the window, remove border, and maximize
        /// </summary>
        public async Task RemoveBorder_ToSpecificRect(IntPtr hWnd, Rectangle targetFrame, Favorite favDetails = null,
            bool overrideTimeout = false)
        {
            if (favDetails != null && favDetails.DelayBorderless && overrideTimeout == false)
            {
                // Wait 10 seconds before removing the border. (Was Wait() on a task that was never started,
                // which blocked the calling thread for 10 seconds; now it waits without blocking.)
                await Task.Delay(DelayBorderlessPeriod);
            }
            var pd = FromHandle(hWnd);
            await Manipulation.MakeWindowBorderless(pd, _form, hWnd, targetFrame, favDetails ?? Favorite.FromWindow(pd));
        }

        /// <summary>
        ///     Handle a removed process
        /// </summary>
        /// <param name="pd"></param>
        private void HandlePrunedProcess(ProcessDetails pd)
        {
            // If we made this process borderless at some point, then check for a favorite that matches and undo
            // some stuff to Windows.
            foreach (var fav in Config.Instance.Favorites)
            {
                if (fav.Matches(pd) || ReferenceEquals(fav, pd.AppliedFavorite))
                {
                    fav.IsRunning = false;
                    if (fav.HideWindowsTaskbar)
                    {
                        Manipulation.ToggleWindowsTaskbarVisibility(Boolstate.True);
                    }
                    if (fav.HideMouseCursor)
                    {
                        Manipulation.ToggleMouseCursorVisibility(_form, Boolstate.True);
                    }
                }
            }
        }

        private enum TrackedWindowState
        {
            Unchanged,
            Gone,
            TitleChanged
        }

        /// <summary>
        ///     What happened to a tracked window since the last pass.
        ///     - Gone: the process exited, the window no longer exists, or the entry had switched to a different
        ///       window of the same process and that window has a different title (treated as a new window, as
        ///       before).
        ///     - TitleChanged (performance phase 2): same window, new title. Before, this was treated as Gone and
        ///       the window was rediscovered as a new entry, which re-ran the whole borderless routine for
        ///       favorites and, with "Hide Windows taskbar", showed and re-hid the taskbar (broadcasting a
        ///       settings change to every window) on every tick for games that show FPS or levels in their title.
        ///     - A window that doesn't answer the title request (hung or slow) is Unchanged (phase 1).
        /// </summary>
        private static TrackedWindowState CheckTrackedWindow(ProcessDetails process, out string newTitle)
        {
            newTitle = null;
            if (process.ProcessHasExited)
            {
                return TrackedWindowState.Gone;
            }

            if (process.NoAccess)
            {
                return TrackedWindowState.Unchanged;
            }

            var hWnd = process.WindowHandle;
            if (!Native.TryGetWindowTitle(hWnd, out var currentTitle))
            {
                return Native.IsWindow(hWnd) ? TrackedWindowState.Unchanged : TrackedWindowState.Gone;
            }

            if (process.WindowTitle == currentTitle)
            {
                return TrackedWindowState.Unchanged;
            }

            if (hWnd != process.DiscoveredWindowHandle)
            {
                return TrackedWindowState.Gone;
            }

            newTitle = currentTitle;
            return TrackedWindowState.TitleChanged;
        }

        /// <summary>
        ///     One pass: drop windows that went away, then add new ones. Must be called with <see cref="_passGate" />
        ///     held. Within a pass, reads of <see cref="_processes" /> need no lock (nobody else writes it); writes take
        ///     <see cref="_sync" /> so FromHandle on the UI thread always sees a consistent list.
        /// </summary>
        private void UpdateProcesses()
        {
            if (!AutoHandleFavorites)
            {
                if (_form != null)
                {
                    if (_form.WindowState == FormWindowState.Minimized || !_form.Visible)
                    {
                        return;
                    }
                }
            }

            // 1. Prune and update titles. (Was a FindIndex per window, with each comparison calling the WindowHandle
            //    getter, i.e. OpenProcess + IsWindow: O(n²) kernel calls. Removal is now by reference.)
            var removed = new List<ProcessDetails>();
            foreach (var process in _processes)
            {
                switch (CheckTrackedWindow(process, out var newTitle))
                {
                    case TrackedWindowState.Gone:
                        removed.Add(process);
                        break;
                    case TrackedWindowState.TitleChanged:
                        process.WindowTitle = newTitle;
                        _callback?.Invoke(process, ProcessChange.Updated);
                        break;
                }
            }

            if (removed.Count > 0)
            {
                lock (_sync)
                {
                    foreach (var process in removed)
                    {
                        _processes.Remove(process);
                    }
                }

                foreach (var process in removed)
                {
                    if (process.MadeBorderless)
                    {
                        HandlePrunedProcess(process);
                    }
                    _callback?.Invoke(process, ProcessChange.Removed);
                }
            }

            // 2. Discover. Lookups that were List.Contains / LINQ scans per candidate are now hash sets.
            var trackedHandles = new HashSet<IntPtr>();
            var trackedPids = new HashSet<int>();
            var trackedTitles = new HashSet<string>();
            foreach (var p in _processes)
            {
                var handle = p.WindowHandle;
                if (handle != IntPtr.Zero)
                {
                    trackedHandles.Add(handle);
                }
                trackedPids.Add(p.Proc.Id);
                trackedTitles.Add(p.WindowTitle);
            }

            var pending = new List<KeyValuePair<IntPtr, int>>();
            foreach (var hWnd in Native.GetCandidateWindows())
            {
                if (!Native.GetWindowRect(hWnd, out Native.Rect rect) || ((Rectangle) rect).IsEmpty)
                {
                    continue;
                }

                if (trackedHandles.Contains(hWnd))
                {
                    continue;
                }

                Native.GetWindowThreadProcessId(hWnd, out var processId);
                pending.Add(new KeyValuePair<IntPtr, int>(hWnd, (int) processId));
            }

            // Resolve all process names for this pass at once (cached between passes; see ProcessNameCache).
            _names.Update(new HashSet<int>(pending.Select(c => c.Value)));

            foreach (var candidate in pending)
            {
                var hWnd = candidate.Key;
                var pid = candidate.Value;
                try
                {
                    // Same filters, in the same order, as before. The difference: the process name now comes from
                    // the cache, so a hidden process's windows are rejected without building a Process /
                    // ProcessDetails or sending WM_GETTEXT.
                    var name = _names.GetName(pid);
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    if (Config.Instance.IsHidden(name))
                    {
                        continue;
                    }

                    // Duplicate check, unchanged: skip if some tracked window has this PID and some tracked window
                    // has this title. The title is only read when the PID matches.
                    string title = null;
                    if (trackedPids.Contains(pid))
                    {
                        title = Native.GetWindowTitle(hWnd);
                        if (trackedTitles.Contains(title))
                        {
                            continue;
                        }
                    }

                    var pd = new ProcessDetails(Process.GetProcessById(pid), hWnd, title)
                    {
                        Manageable = true,
                        // Phase 3: reuse the cached name, so Favorite.Matches doesn't take a snapshot per new window.
                        KnownBinaryName = name
                    };

                    lock (_sync)
                    {
                        _processes.Add(pd);
                    }
                    trackedHandles.Add(hWnd);
                    trackedPids.Add(pid);
                    trackedTitles.Add(pd.WindowTitle);
                    _callback?.Invoke(pd, ProcessChange.Added);
                }
                catch (Exception)
                {
                    // For example, the process exited between enumeration and GetProcessById. (That exception used
                    // to escape the pass.)
                    _callback?.Invoke(null, ProcessChange.Added);
                }
            }
        }
    }
}
