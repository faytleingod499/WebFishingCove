using System.Globalization;
using Cove.Server;
using Cove.Server.Actor;
using Cove.Server.Plugins;

/// <summary>
/// Fireworks: launchers are decorations of kind 5 ("launcher"), kept in the theme "fireworks" so they show in every theme.
/// Each has an id and settings (18 numbers joined by '.', see FireworkFields), set by admins in the Wolfpark HUD's launcher
/// menu (it sends the hidden !fwset). A show is one chat line to every HUD player:
///     wpk:&lt;seed&gt;:&lt;entry&gt;-&lt;entry&gt;...     entry = id, or id_settings (so a just-saved launcher plays its new settings)
///     wpk:&lt;seed&gt;:stop                     stops a show
///     wpk:&lt;seed&gt;:&lt;entries&gt;:&lt;tenths&gt;      the same show caught up for a HUD that joined late (protocol 3): tenths of a second since it started
///     wpk:&lt;seed&gt;:&lt;entries&gt;:&lt;tenths&gt;:1    the same, but it takes the place of every show that is going (protocol 7; !fireworks &lt;time&gt;)
/// Every HUD builds the same show from the seed and each launcher's settings, so everyone sees the same rockets.
///
/// Admin commands: !fireworks (all launchers that join shows), !fireworks &lt;time&gt; (from that moment on, like 1:30), !fireworks stop, !fwfire &lt;id&gt; (one launcher now),
/// !fwset &lt;id&gt; &lt;settings&gt; (from the HUD menu), !mapclear launchers. The Feed shop's "fireworks" action starts a show
/// through PluginSignals ("fireworks"); it is refused (and Feed gives the coins back) while a show is going.
/// </summary>
public partial class MapThemes
{
    private const int LauncherKind = 5;
    private const string LauncherTheme = "fireworks";
    private const int MaxLaunchers = 100;
    private const string ShowHeader = "wpk";
    private const long EffectBits = 0xFFFF;

    // (name, min, max, default) for each settings number, in order. The HUD has the same table.
    private static readonly (string Name, long Min, long Max, long Default)[] FireworkFields =
    {
        ("version", 1, 1, 1),
        ("height", 8, 90, 32),          // meters the rocket climbs
        ("size", 2, 30, 10),            // burst radius in meters
        ("shape", 0, 35, 0),            // 0-6 peony, ring, willow, palm, heart, star, crossette; 7-32 letters A-Z; 33 wolf, 34 raccoon, 35 panda
        ("color", 0, 1000, 560),        // the color slider: below 60 white, then the hues
        ("colormode", 0, 3, 0),         // single, two colors, rainbow, random
        ("color2", 0, 1000, 120),
        ("effects", 0, 65535, 8),       // checkboxes, one bit each: 1 crackle, 2 glitter trail, 4 strobe, 8 flash, 16 whistle, 32 falling glitter
        ("rockets", 1, 8, 1),           // rockets per volley
        ("spread", 0, 45, 10),          // degrees the rockets of a volley lean apart
        ("repeats", 1, 60, 5),          // volleys
        ("interval", 2, 100, 15),       // tenths of a second between volleys
        ("delay", 0, 36000, 0),         // tenths of a second after the show starts (up to an hour)
        ("sparks", 20, 400, 140),       // sparks per burst
        ("burst", 8, 60, 25),           // tenths of a second a burst lasts
        ("inshows", 0, 1, 1),           // joins !fireworks and bought shows
        ("shapemode", 0, 2, 0),         // 0 one shape, 1 the ticked shapes in turn, 2 a random one of the ticked shapes (none ticked: any)
        ("shapeset", 0, 68719476735, 0), // checkboxes, one bit per shape number 0-35
    };

    private static readonly string DefaultFireworkSettings = string.Join(".", FireworkFields.Select(f => f.Default.ToString(CultureInfo.InvariantCulture)));

    private int nextDecorationId;
    private long showEndsAt; // Environment.TickCount64 when the running show is over

    // Shows that are going, so a player who joins (or rejoins after a crash) in the middle gets the show caught up:
    // the same line with the tenths of a second since it started added, which a HUD with protocol 3 plays from there.
    private sealed class ActiveShow
    {
        public int Seed;
        public long Start;
        public long End;
        public List<string> Bodies = new();
        public HashSet<ulong> Got = new();
    }

    private readonly List<ActiveShow> activeShows = new();
    private readonly Random showRandom = new();

    private void InitFireworks()
    {
        RegisterCommand("fireworks", (player, args) => Safe(player, () => OnFireworks(player, args)));
        SetCommandDescription("fireworks", "Starts a fireworks show from every launcher (!fireworks 1:30 starts it from that moment, !fireworks stop ends it)");
        SetCommandAccess("fireworks", CommandAccess.Admin);

        RegisterCommand("fwfire", (player, args) => Safe(player, () => OnFireOne(player, args)));
        SetCommandDescription("fwfire", "Fires one fireworks launcher now. Usage: !fwfire <id>");
        SetCommandAccess("fwfire", CommandAccess.Admin);

        RegisterCommand("fwset", (player, args) => Safe(player, () => OnSetLauncher(player, args)));
        SetCommandDescription("fwset", "Used by the Wolfpark HUD's launcher menu to save a launcher's settings");
        SetCommandAccess("fwset", CommandAccess.Admin);

        // the HUD sends !fwset by itself: keep it out of the console and Discord like the other HUD commands
        try
        {
            CoveServer.AddQuietCommand("fwset");
        }
        catch (Exception) { } // an older Cove.dll without it: the command still works, it is only logged

        PluginSignals.Handle("fireworks", ShopShow);
    }

    private void EndFireworks()
    {
        try
        {
            PluginSignals.Remove("fireworks");
        }
        catch (Exception) { }
    }

    private int NextId()
    {
        int top = decorations.Count == 0 ? 0 : decorations.Max(d => d.Id);
        foreach (GridShow g in grids.Values)
            top = g.Saved.Count == 0 ? top : Math.Max(top, g.Saved.Max(d => d.Id)); // hidden layouts keep their numbers
        nextDecorationId = Math.Max(nextDecorationId, top) + 1;
        return nextDecorationId;
    }

    /// <summary>Settings text from the HUD or the file, every number clamped to its range; anything unreadable is the default.</summary>
    private static string CleanFireworkSettings(string text)
    {
        string[] parts = (text ?? "").Split('.');
        var values = new List<string>();
        for (int i = 0; i < FireworkFields.Length; i++)
        {
            var field = FireworkFields[i];
            long value = i < parts.Length && long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v)
                ? (field.Name == "effects"
                    // checkboxes: masked, never clamped (clamping a newer effect's bit would turn every effect on);
                    // bits this version doesn't know are kept for HUDs that do
                    ? (v >= 0 ? v & EffectBits : field.Default)
                    : Math.Clamp(v, field.Min, field.Max))
                : field.Default;
            values.Add(value.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join(".", values);
    }

    private static long SettingValue(string settings, string name)
    {
        int index = Array.FindIndex(FireworkFields, f => f.Name == name);
        string[] parts = settings.Split('.');
        return index >= 0 && index < parts.Length && long.TryParse(parts[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : FireworkFields[index].Default;
    }

    // seconds a launcher's part of a show lasts: start delay, its volleys, the climb and the burst
    private static double LauncherSeconds(string settings)
    {
        double delay = SettingValue(settings, "delay") / 10.0;
        double volleys = (SettingValue(settings, "repeats") - 1) * SettingValue(settings, "interval") / 10.0;
        double climb = SettingValue(settings, "height") / 22.0;
        double burst = SettingValue(settings, "burst") / 10.0;
        return delay + volleys + climb + burst + 1.0;
    }

    // ---- commands ----

    private void OnFireworks(WFPlayer player, string[] args)
    {
        if (args.Length > 0 && args[0].Trim().ToLowerInvariant() == "stop")
        {
            List<(WFPlayer, string)> stopLines;
            lock (gate)
            {
                showEndsAt = 0;
                activeShows.Clear();
                stopLines = ShowLines($"{ShowHeader}:{showRandom.Next(1, int.MaxValue)}:stop");
            }
            SendAll(stopLines);
            SendPlayerChatMessage(player, "Fireworks stopped.");
            return;
        }
        // from a moment in the show on, as if it had been going that long; it replaces a show that is going
        string when = string.Join("", args).Trim().ToLowerInvariant();
        if (when.StartsWith("from"))
            when = when.Substring(4);
        double from = 0;
        bool jump = when != "";
        if (jump && !TryTime(when, out from))
        {
            SendPlayerChatMessage(player, "Usage: !fireworks, !fireworks 1:30 (from that moment of the show), !fireworks stop");
            return;
        }
        List<(WFPlayer, string)> lines;
        int count;
        lock (gate)
        {
            var launchers = decorations.Where(d => d.IsLauncher && SettingValue(d.Settings, "inshows") == 1).ToList();
            count = launchers.Count;
            if (count == 0)
            {
                SendPlayerChatMessage(player, "No launcher joins shows. Place one with !mapadd launcher (or turn on \"Join shows\" in its menu).");
                return;
            }
            double length = launchers.Max(d => LauncherSeconds(d.Settings));
            if (jump && from >= length)
            {
                SendPlayerChatMessage(player, $"The show is only {TimeText(length)} long.");
                return;
            }
            lines = StartShow(launchers, false, jump ? from : -1);
        }
        SendAll(lines);
        SendPlayerChatMessage(player, from > 0 ? $"Fireworks from {TimeText(from)}! {count} launcher(s)." : $"Fireworks! {count} launcher(s).");
        Log($"Map Themes: {player.Username} started a fireworks show ({count} launchers).");
    }

    // "90", "1:30", "1:30.5" or "1:05:00" in seconds
    private static bool TryTime(string text, out double seconds)
    {
        seconds = 0;
        string[] parts = text.Split(':');
        if (parts.Length > 3)
            return false;
        foreach (string part in parts)
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double v) || v > 36000)
                return false;
            seconds = seconds * 60 + v;
        }
        return seconds <= 36000;
    }

    private static string TimeText(double seconds)
    {
        int s = (int)seconds;
        return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    private void OnFireOne(WFPlayer player, string[] args)
    {
        if (args.Length == 0 || !int.TryParse(args[0].Trim(), out int id))
        {
            SendPlayerChatMessage(player, "Usage: !fwfire <launcher id> (the id is shown in the launcher's menu)");
            return;
        }
        List<(WFPlayer, string)> lines;
        lock (gate)
        {
            Decoration? launcher = decorations.FirstOrDefault(d => d.IsLauncher && d.Id == id);
            if (launcher == null)
            {
                SendPlayerChatMessage(player, $"There is no launcher {id}.");
                return;
            }
            // with its settings in the line, so it plays what was just saved even if the list hasn't reached everyone
            lines = StartShow(new List<Decoration> { launcher }, true);
        }
        SendAll(lines);
    }

    private void OnSetLauncher(WFPlayer player, string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[0].Trim(), out int id))
        {
            SendPlayerChatMessage(player, "Usage: !fwset <launcher id> <settings> (the Wolfpark HUD's launcher menu sends this)");
            return;
        }
        bool inLayout;
        lock (gate)
        {
            Decoration? launcher = decorations.FirstOrDefault(d => d.IsLauncher && d.Id == id);
            if (launcher == null)
            {
                SendPlayerChatMessage(player, $"There is no launcher {id}.");
                return;
            }
            inLayout = launcher.Layout != "";
            string settings = CleanFireworkSettings(args[1].Trim());
            if (settings == launcher.Settings)
            {
                SendPlayerChatMessage(player, $"Launcher {id} saved.");
                return;
            }
            launcher.Settings = settings;
            SaveFile();
            Changed(); // everyone's HUD gets the new settings
            SendPlayerChatMessage(player, $"Launcher {id} saved.");
            Log($"Map Themes: {player.Username} set launcher {id} to {settings}.");
        }
        if (inLayout)
            TellLayouts(player);
    }

    // the Feed shop's "fireworks" item (on the network thread, like a command)
    private bool ShopShow(WFPlayer? player, string argument)
    {
        List<(WFPlayer, string)> lines;
        lock (gate)
        {
            var launchers = decorations.Where(d => d.IsLauncher && SettingValue(d.Settings, "inshows") == 1).ToList();
            if (launchers.Count == 0)
            {
                if (player != null)
                    SendPlayerChatMessage(player, "There are no fireworks launchers on the island yet.");
                return false;
            }
            if (Environment.TickCount64 < showEndsAt)
            {
                if (player != null)
                    SendPlayerChatMessage(player, "A fireworks show is already going, try again when it ends.");
                return false;
            }
            lines = StartShow(launchers, false);
        }
        SendAll(lines);
        Log($"Map Themes: {player?.Username ?? "someone"} bought a fireworks show.");
        return true;
    }

    // ---- the show line ----

    // from: the second of the show to start at, which also ends every show that is going; -1 for a normal start
    private List<(WFPlayer, string)> StartShow(List<Decoration> launchers, bool withSettings, double from = -1)
    {
        bool jump = from >= 0;
        if (jump)
        {
            showEndsAt = 0;
            activeShows.Clear();
        }
        long passed = jump ? (long)(from * 1000) : 0;
        int seed = showRandom.Next(1, int.MaxValue);
        var entries = launchers.Select(d => withSettings
            ? d.Id.ToString(CultureInfo.InvariantCulture) + "_" + d.Settings
            : d.Id.ToString(CultureInfo.InvariantCulture)).ToList();
        double seconds = launchers.Max(d => LauncherSeconds(d.Settings));
        showEndsAt = Math.Max(showEndsAt, Environment.TickCount64 + (long)(seconds * 1000) - passed);
        // one line if it fits (it always does for ids alone: 100 launchers); split by launchers otherwise
        var bodies = new List<string>();
        string current = "";
        foreach (string entry in entries)
        {
            if (current.Length > 0 && current.Length + 1 + entry.Length > MaxLineChars - 24)
            {
                bodies.Add(current);
                current = "";
            }
            current = current.Length == 0 ? entry : current + "-" + entry;
        }
        bodies.Add(current);
        var lines = new List<(WFPlayer, string)>();
        if (jump)
        {
            // HUDs that don't know the "takes the place of" mark get a stop first
            string stop = $"{ShowHeader}:{showRandom.Next(1, int.MaxValue)}:stop";
            lines.AddRange(ShowLines(stop).Where(l => !(protocols.TryGetValue(l.Item1.SteamId.m_SteamID, out int proto) && proto >= 7)));
        }
        for (int i = 0; i < bodies.Count; i++)
        {
            // the mark is only on the first line, or the second would end the first one's launchers
            string line = $"{ShowHeader}:{seed}:{bodies[i]}";
            lines.AddRange(ShowLines(jump ? $"{line}:{passed / 100}{(i == 0 ? ":1" : "")}" : line));
        }
        long now = Environment.TickCount64;
        activeShows.RemoveAll(a => a.End <= now);
        var active = new ActiveShow { Seed = seed, Start = now - passed, End = now + (long)(seconds * 1000) - passed, Bodies = bodies };
        foreach (var (p, _) in lines)
            active.Got.Add(p.SteamId.m_SteamID);
        activeShows.Add(active);
        return lines;
    }

    // the lines that catch a HUD up on the shows going now (called under the plugin lock; send them after it).
    // fresh: the HUD says it has no map list, i.e. it has just started (a rejoin after a crash), so it gets them
    // even if this server thinks it already did; the HUD ignores a show it already has.
    private List<string> CatchUpLines(ulong id, bool fresh)
    {
        var lines = new List<string>();
        long now = Environment.TickCount64;
        activeShows.RemoveAll(a => a.End <= now);
        foreach (var show in activeShows)
        {
            if (!fresh && show.Got.Contains(id))
                continue;
            show.Got.Add(id);
            long tenths = (now - show.Start) / 100;
            foreach (string body in show.Bodies)
                lines.Add($"{ShowHeader}:{show.Seed}:{body}:{tenths}");
        }
        return lines;
    }

    // one line for every HUD player
    private List<(WFPlayer, string)> ShowLines(string line)
    {
        var lines = new List<(WFPlayer, string)>();
        foreach (WFPlayer p in GetAllPlayers())
        {
            if (fireworkListeners.Contains(p.SteamId.m_SteamID))
                lines.Add((p, line));
        }
        return lines;
    }

    private void SendAll(List<(WFPlayer, string)> lines)
    {
        foreach (var (p, line) in lines)
            SendPlayerChatMessage(p, line);
    }
}
