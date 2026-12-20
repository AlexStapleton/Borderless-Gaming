using System;
using System.Collections.Generic;
using System.Threading;
using BorderlessGaming.Logic.Windows;
using Microsoft.Win32.SafeHandles;

namespace BorderlessGaming.Logic.Core
{
    /// <summary>
    ///     Performance phase 4: wakes the watcher as soon as a tracked process exits, so a favorite's "Hide Windows
    ///     taskbar" / "Hide mouse cursor" is undone right away rather than at the next fallback sweep.
    ///
    ///     Window-destroy events usually cover this too; this is the belt to their braces. It costs no CPU while
    ///     waiting: each process handle is waited on by the thread pool's shared wait threads
    ///     (ThreadPool.RegisterWaitForSingleObject), not by a thread of its own.
    ///
    ///     A process that refuses even a SYNCHRONIZE handle (rare; some protected processes) isn't watched; the
    ///     window-destroy event and the fallback sweep still catch it.
    ///
    ///     Not thread-safe: Sync is only called inside a watcher pass, which is serialized.
    /// </summary>
    internal sealed class ProcessExitNotifier
    {
        private readonly Dictionary<int, Registration> _waits = new Dictionary<int, Registration>();
        private readonly Action _onExit;

        public ProcessExitNotifier(Action onExit)
        {
            _onExit = onExit;
        }

        /// <summary>
        ///     Watches exactly the given PIDs: stops watching the others and starts watching new ones.
        /// </summary>
        public void Sync(HashSet<int> pids)
        {
            var stale = new List<int>();
            foreach (var pid in _waits.Keys)
            {
                if (!pids.Contains(pid))
                {
                    stale.Add(pid);
                }
            }

            foreach (var pid in stale)
            {
                _waits[pid].Dispose();
                _waits.Remove(pid);
            }

            foreach (var pid in pids)
            {
                if (_waits.ContainsKey(pid))
                {
                    continue;
                }

                var handle = Native.OpenProcessWaitHandle(Native.SYNCHRONIZE, false, pid);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    continue;
                }

                var waitHandle = new NativeWaitHandle(handle);
                var registered = ThreadPool.RegisterWaitForSingleObject(waitHandle,
                    (state, timedOut) => _onExit(), null, Timeout.Infinite, true);
                _waits[pid] = new Registration {Wait = registered, Handle = waitHandle};
            }
        }

        private sealed class Registration : IDisposable
        {
            public RegisteredWaitHandle Wait;
            public WaitHandle Handle;

            public void Dispose()
            {
                // Unregister first: the wait must not be on a handle that is being closed.
                Wait.Unregister(null);
                Handle.Dispose();
            }
        }

        /// <summary>
        ///     Lets a process handle be used as a WaitHandle. Disposing it closes the handle.
        /// </summary>
        private sealed class NativeWaitHandle : WaitHandle
        {
            public NativeWaitHandle(SafeWaitHandle handle)
            {
                SafeWaitHandle = handle;
            }
        }
    }
}
