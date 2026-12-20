using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using BorderlessGaming.Logic.Core;
using BorderlessGaming.Logic.Models;
using BorderlessGaming.Logic.Windows.Audio;

namespace BorderlessGaming.Logic.Windows
{
    public static class ForegroundManager
    {
        static Native.WinEventDelegate _dele = null;
        private static IntPtr _mHhook;

        public static void Subscribe()
        {
            _dele = WinEventProc;
           _mHhook = Native.SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, _dele, 0, 0, WineventOutofcontext);
        }

        private const uint WineventOutofcontext = 0;
        private const uint EventSystemForeground = 3;

   
        // Process names for the foreground hook. Only touched on the UI thread (the hook is out-of-context, so its
        // callback runs on the thread that called Subscribe, which is the UI thread).
        private static readonly ProcessNameCache Names = new ProcessNameCache();

        /// <summary>
        ///     Runs on every foreground change, on the UI thread. Mutes every running "Mute in background" favorite
        ///     that isn't the foreground window and unmutes the foreground process if it matches one.
        ///
        ///     Performance phase 3 (finding #7). The old version, on every focus change:
        ///     - built a ProcessDetails even when no favorite used "Mute in background" (GetProcessById + WM_GETTEXT);
        ///     - read Process.ProcessName on that fresh Process object for Process favorites, which takes a full
        ///       snapshot of every process and thread on the machine;
        ///     - built the Core Audio chain (device, session manager, session walk) 2-3 times per favorite.
        ///     Now it returns before doing any work if no running favorite uses the feature, reads the name (cached,
        ///     one snapshot per new foreground process) and the title (with a timeout) only if some favorite's type
        ///     needs them, and walks the audio sessions once per event.
        ///
        ///     Outcome is unchanged: the favorites are evaluated in the same order with the same Matches rules, and
        ///     when two favorites ask for different states for the same process, the later one wins, as it did
        ///     when the calls ran one after another.
        /// </summary>
        public static void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            try
            {
                var favorites = Config.Instance.Favorites;
                if (favorites == null)
                {
                    return;
                }

                List<Favorite> muteFavorites = null;
                var needName = false;
                var needTitle = false;
                foreach (var fav in favorites)
                {
                    if (!fav.IsRunning || !fav.MuteInBackground)
                    {
                        continue;
                    }

                    if (muteFavorites == null)
                    {
                        muteFavorites = new List<Favorite>();
                    }

                    muteFavorites.Add(fav);
                    if (fav.Type == FavoriteType.Process)
                    {
                        needName = true;
                    }
                    else
                    {
                        needTitle = true;
                    }
                }

                if (muteFavorites == null)
                {
                    // Nothing to do. Release any handles the name cache holds while the feature is idle.
                    Names.Clear();
                    return;
                }

                var handle = Native.GetForegroundWindow();
                Native.GetWindowThreadProcessId(handle, out uint processId);
                var pid = (int) processId;

                string name = null;
                if (needName)
                {
                    name = Names.GetOrResolve(pid);
                    if (name == null)
                    {
                        // The old code gave up here too: GetProcessById threw for a process that had already exited.
                        return;
                    }
                }

                var title = needTitle ? Native.GetWindowTitle(handle) : null;

                var desired = new Dictionary<int, bool>();
                foreach (var fav in muteFavorites)
                {
                    if (fav.Matches(name, title))
                    {
                        desired[pid] = false;
                    }
                    else
                    {
                        desired[fav.RunningId] = true;
                    }
                }

                VolumeMixer.ApplyMuteStates(desired);
            }
            catch (Exception)
            {
                //
            }
        }
    }
}