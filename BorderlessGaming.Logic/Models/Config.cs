using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using BorderlessGaming.Logic.Core;
using BorderlessGaming.Logic.System;
using BorderlessGaming.Logic.Windows;
using CommandLine;
using ProtoBuf;


namespace BorderlessGaming.Logic.Models
{
    [ProtoContract]
    public class Config
    {
        public static Config Instance { get; set; }

        public StartupOptions StartupOptions { get; set; } = new StartupOptions();

        [ProtoMember(1)]
        public List<Favorite> Favorites { get; set; } = new List<Favorite>();

        [ProtoMember(2)]
        public List<HiddenProcess> HiddenProcesses { get; set; } = new List<HiddenProcess>();

        [ProtoMember(3)]
        public AppSettings AppSettings { get; set; } = new AppSettings();

        public static void Load()
        {

            if (!File.Exists(AppEnvironment.ConfigPath))
            {
                Security.SaveConfig(new Config());
            }
            Instance = Security.LoadConfigFile();
            Parser.Default.ParseArguments(Environment.GetCommandLineArgs(), Instance.StartupOptions);
        }

        public static void Save()
        {
            Security.SaveConfig(Instance);
        }

        public bool CanAddFavorite(string item)
        {
            return !Favorites.Any(fav => fav.SearchText.Equals(item));
        }

        /// <summary>
        ///     Raised after a favorite is added. Every favorite edit in the UI also goes through AddFavorite (it removes
        ///     and re-adds the favorite), so this covers edits too. Performance phase 4: the watcher no longer polls
        ///     every 3 seconds, so it listens to this to apply a new or changed favorite right away.
        /// </summary>
        public static event Action FavoritesChanged;

        public void AddFavorite(Favorite favorite, Action callback)
        {
            if (!Favorites.Any(fav => fav.SearchText.Equals(favorite.SearchText)))
            {
                Favorites.Add(favorite);
                callback();
                Save();
                FavoritesChanged?.Invoke();
            }
        }
        

        public void RemoveFavorite(Favorite favorite, Action callback)
        {
            if (Favorites.Any(fav => fav.SearchText.Equals(favorite.SearchText)))
            {
                Favorites.Remove(Favorites.FirstOrDefault(fav => fav.SearchText.Equals(favorite.SearchText)));
                callback();
                Save();
            }
        }

        public void ExcludeProcess(string processName)
        {
            if (!IsHidden(processName) && !string.IsNullOrWhiteSpace(processName))
            {
                HiddenProcesses.Add(new HiddenProcess
                {
                    Name = processName
                });
                Save();
            }
        }

        public void ResetHiddenProcesses()
        {
            HiddenProcesses = new List<HiddenProcess>();
            Save();
        }
        public bool IsHidden(Process process)
        {
            return IsHidden(process.ProcessName);
        }

        public bool IsHidden(string processName)
        {
            // Same comparison as before (lower-cased name, exact match), but lower-cases once instead of once per
            // list entry, and checks the built-in list with a hash set instead of a linear scan.
            var lowerName = processName.ToLower();
            return HiddenProcess.AlwaysHiddenProcessesSet.Contains(lowerName) ||
                   HiddenProcesses.Any(process => process.Name.Equals(lowerName));
        }
      
    }
}