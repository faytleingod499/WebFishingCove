using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cove.Server.Actor;
using Cove.Server.Utils;
using Steamworks;

namespace Cove.Server
{
    public partial class CoveServer
    {
        // server.cfg is read at start and again whenever it changes (checked every few seconds), so most settings can be
        // changed while the server runs. The ones that only matter when the lobby is made (code, game version, max
        // players, ...) are noted in the log as needing a restart.

        private const string ConfigFileName = "server.cfg";
        private const int ConfigCheckSeconds = 5;

        // settings that can only take effect when the server starts
        private static readonly HashSet<string> RestartOnlyConfigKeys = new()
        {
            "maxPlayers", "chalkCanvasSize", "code", "gameVersion", "ageRestricted", "pluginsEnabled", "friendsOnly",
        };

        private readonly object configLock = new();
        private Dictionary<string, string> loadedConfig = new();
        private DateTime configWriteTime;
        private DateTime configSeenChange; // a change is applied once the file has stayed the same for one check
        private Timer? configTimer;

        /// <summary>Rain on or off (server.cfg "rain"). Off: no new rain clouds, and the ones in the sky are removed.</summary>
        public bool rainEnabled = true;

        private string ConfigPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigFileName);

        /// <summary>Reads server.cfg at start (creating it from the default if it is missing) and applies every setting.</summary>
        private void LoadConfigAtStart()
        {
            Dictionary<string, string> config = ConfigReader.ReadConfig(ConfigFileName);
            AddMissingConfigLines(config);
            ApplyConfig(config, false);
            lock (configLock)
            {
                loadedConfig = new Dictionary<string, string>(config);
                configWriteTime = File.Exists(ConfigPath) ? File.GetLastWriteTimeUtc(ConfigPath) : default;
                configSeenChange = configWriteTime;
            }
        }

        /// <summary>Starts watching server.cfg for changes.</summary>
        private void StartConfigWatch()
        {
            configTimer ??= new Timer(_ => CheckConfigFile(), null, TimeSpan.FromSeconds(ConfigCheckSeconds), TimeSpan.FromSeconds(ConfigCheckSeconds));
        }

        private void CheckConfigFile()
        {
            try
            {
                if (!File.Exists(ConfigPath))
                    return;
                DateTime written = File.GetLastWriteTimeUtc(ConfigPath);
                Dictionary<string, string> config;
                lock (configLock)
                {
                    if (written == configWriteTime)
                        return;
                    // the editor may still be writing: wait until the file has stayed the same for one check
                    if (written != configSeenChange)
                    {
                        configSeenChange = written;
                        return;
                    }
                    configWriteTime = written;
                }
                config = ConfigReader.ReadFile(File.ReadAllText(ConfigPath));

                Dictionary<string, string> changed = new();
                lock (configLock)
                {
                    foreach (var pair in config)
                    {
                        if (!loadedConfig.TryGetValue(pair.Key, out string? before) || before != pair.Value)
                            changed[pair.Key] = pair.Value;
                    }
                    loadedConfig = new Dictionary<string, string>(config);
                }
                if (changed.Count == 0)
                    return;
                Log($"server.cfg changed: {string.Join(", ", changed.Keys)}");
                ApplyConfig(changed, true);
            }
            catch (Exception e)
            {
                Log($"Could not read the changed server.cfg: {e.Message}");
            }
        }

        // Settings added after the owner's server.cfg was made: added to the end of their file once, with a comment,
        // so they can be changed without looking them up.
        private void AddMissingConfigLines(Dictionary<string, string> config)
        {
            try
            {
                if (!File.Exists(ConfigPath) || config.ContainsKey("rain"))
                    return;
                string text = File.ReadAllText(ConfigPath);
                if (text.Length > 0 && !text.EndsWith("\n"))
                    text += Environment.NewLine;
                text += Environment.NewLine
                    + "# rain on or off. false: no rain clouds spawn, and any in the sky are removed (works without a restart)" + Environment.NewLine
                    + "rain = true" + Environment.NewLine;
                File.WriteAllText(ConfigPath, text);
                config["rain"] = "true";
                Log("Added the \"rain\" setting to server.cfg.");
            }
            catch (Exception e)
            {
                Log($"Could not add the rain setting to server.cfg: {e.Message}");
            }
        }

        /// <summary>
        /// Applies server.cfg settings. At start (live = false) everything is set. Live, only the settings that can
        /// change on a running server are set; the others are noted as needing a restart.
        /// </summary>
        private void ApplyConfig(Dictionary<string, string> config, bool live)
        {
            bool lobbyNameChanged = false;
            bool tagsChanged = false;
            foreach (string key in config.Keys)
            {
                string value = config[key];
                if (live && RestartOnlyConfigKeys.Contains(key))
                {
                    Log($"\"{key}\" changed to \"{value}\", restart the server for it to take effect.");
                    continue;
                }
                switch (key)
                {
                    case "serverName":
                        ServerName = value;
                        lobbyNameChanged = true;
                        break;

                    case "maxPlayers":
                        if (int.TryParse(value, out int parsedMax) && parsedMax > 0)
                            MaxPlayers = parsedMax;
                        else
                            Log($"\"{value}\" is not a valid maxPlayers value, using {MaxPlayers}.");
                        break;

                    case "chalkCanvasSize":
                        if (int.TryParse(value, out int parsedChalkSize) && parsedChalkSize >= 0)
                            Chalk.ChalkCanvas.CanvasSize = parsedChalkSize;
                        else
                            Log($"\"{value}\" is not a valid chalkCanvasSize value, using {Chalk.ChalkCanvas.CanvasSize}.");
                        break;

                    case "code":
                        LobbyCode = value.ToUpper();
                        break;

                    case "rainSpawnMultiplyer":
                        // invariant culture so "1.5" works on machines that use a decimal comma
                        if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsedRain))
                            rainMultiplyer = parsedRain;
                        else
                            Log($"\"{value}\" is not a valid rainSpawnMultiplyer value, using {rainMultiplyer}.");
                        break;

                    case "rain":
                        bool wasOn = rainEnabled;
                        rainEnabled = getBoolFromString(value);
                        if (live && wasOn && !rainEnabled)
                            RemoveRainClouds();
                        break;

                    case "codeOnly":
                        codeOnly = getBoolFromString(value);
                        if (live && SteamLobby.m_SteamID != 0)
                            SteamMatchmaking.SetLobbyData(SteamLobby, "public", codeOnly ? "false" : "true");
                        break;

                    case "gameVersion":
                        WebFishingGameVersion = value;
                        break;

                    case "ageRestricted":
                        ageRestricted = getBoolFromString(value);
                        break;

                    case "pluginsEnabled":
                        arePluginsEnabled = getBoolFromString(value);
                        break;

                    case "joinMessage":
                        joinMessage = value.Replace("\\n", "\n");
                        break;

                    case "spawnMeteor":
                        shouldSpawnMeteor = getBoolFromString(value);
                        break;

                    case "spawnMetal":
                        shouldSpawnMetal = getBoolFromString(value);
                        break;

                    case "spawnPortal":
                        shouldSpawnPortal = getBoolFromString(value);
                        break;

                    case "showErrors":
                        showErrorMessages = getBoolFromString(value);
                        break;

                    case "friendsOnly":
                        friendsOnly = getBoolFromString(value);
                        break;

                    case "hideJoinMessage":
                        displayJoinMessage = !getBoolFromString(value);
                        break;

                    case "showBotRejoins":
                        showBotRejoins = getBoolFromString(value);
                        break;

                    case "tags":
                        WantedTags = value.Split(',').Select(t => t.Trim().ToLower()).ToList();
                        tagsChanged = true;
                        break;

                    case "skibidi":
                        Log("Dop dop dop, yes yes");
                        break;

                    case "maskMaxPlayers":
                        maskMaxPlayers = getBoolFromString(value);
                        lobbyNameChanged = true; // the shown cap changes with it
                        break;

                    case "playersCanSpawnCanvas":
                        playersCanSpawnCanvas = getBoolFromString(value);
                        break;

                    default:
                        Log($"\"{key}\" is not a supported config option!");
                        continue;
                }

                Log($"Set \"{key}\" to \"{value}\"");
            }

            if (live && SteamLobby.m_SteamID != 0)
            {
                if (lobbyNameChanged)
                    updatePlayercount();
                if (tagsChanged)
                    ApplyLobbyTags(false);
            }
        }

        private static readonly string[] LobbyTags = ["talkative", "quiet", "grinding", "chill", "silly", "hardcore", "mature", "modded"];

        /// <summary>Writes the lobby's tags (the game's tag_* lobby data) from WantedTags.</summary>
        private void ApplyLobbyTags(bool logAdded)
        {
            foreach (string tag in LobbyTags)
            {
                bool wanted = WantedTags.Contains(tag);
                SteamMatchmaking.SetLobbyData(SteamLobby, $"tag_{tag}", wanted ? "1" : "0");
                if (wanted && logAdded)
                    Log($"Added tag: {tag}");
            }
        }

        /// <summary>Removes every rain cloud the server has spawned (used when rain is turned off).</summary>
        private void RemoveRainClouds()
        {
            int removed = 0;
            lock (serverActorListLock)
            {
                foreach (WFActor actor in serverOwnedInstances.ToList())
                {
                    if (actor.Type != "raincloud")
                        continue;
                    removeServerActor(actor);
                    removed++;
                }
            }
            if (removed > 0)
                Log($"Rain turned off: removed {removed} rain cloud(s).");
        }
    }
}
