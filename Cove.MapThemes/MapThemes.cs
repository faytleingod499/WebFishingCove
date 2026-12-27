using System.Globalization;
using System.Text;
using Cove.GodotFormat;
using Cove.Server;
using Cove.Server.Actor;
using Cove.Server.Plugins;
using Steamworks;

/// <summary>
/// Seasonal map decorations (Christmas trees, snowmen, presents, candy canes) and snowfall, shown by the Wolfpark HUD.
///
/// Admin commands:
///   !maptheme                        says which theme is on
///   !maptheme off|winter|christmas|auto
///   !mapadd <kind> [size %]          puts a decoration in front of you (tree, smalltree, snowman, present, candycane)
///   !mapremove                       removes the decoration nearest to you (within 6 m)
///   !mapundo                         removes the last decoration that was added
///   !maplist                         counts what the shown theme has
///   !mapclear all                    removes every decoration of the shown theme
///   !mapsnow on|off                  the snow blanket on every surface that faces up (winter and christmas)
/// Each theme keeps its own decorations, so switching from christmas to off and back brings the trees back.
/// "auto" picks the theme by the server's date (see christmas_dates and winter_dates in mapthemes.txt).
///
/// How the HUD gets it (no per-player Steam lobby data, which is only about 8 KB for everything):
///   lobby data  wp_map = 1          only says "this server has map themes"
///   HUD -> us   !wpmap <revision>   hidden hello, after arriving and every 5 minutes
///   us -> HUD   chat lines sent only to that player:  wpm:<rev>:<part>:<parts>:<theme>:<snow>:<items>
///               snow = 0 none, 1 snowfall, 2 snowfall and the snow blanket (HUD 1.22.0+; 1.21.0 shows no snowfall for 2)
///               items = kind,x,y,z,rotation,size;...  (x y z in tenths of a meter, rotation in degrees, size in %)
///               Digits, commas and colons only: the game's swear filter works on words and removes [ and ].
/// The game takes at most about 11 chat lines at once from one sender and then one every 1.5 s, so the lines are paced.
/// </summary>
public partial class MapThemes : CovePlugin
{
    private const string FileName = "mapthemes.txt";
    private const string LineHeader = "wpm";
    private const int MaxLineChars = 440;          // the game cuts chat lines at 512 and Cove splits at its own size
    private const int MaxPerTheme = 150;
    private const int BurstLines = 3;              // sent at once, then one every PaceMs
    private const long PaceMs = 2000;
    private const long BurstEveryMs = 15_000;
    private const float RemoveRadius = 6f;

    private static readonly string[] ThemeNames = { "off", "winter", "christmas" };
    private static readonly bool[] ThemeSnow = { false, true, true };

    // kind code -> name, and how far in front of the admin it goes at 100 % (meters)
    private static readonly Dictionary<string, (int Code, int Size)> KindByName = new()
    {
        ["tree"] = (1, 100),
        ["smalltree"] = (1, 55),
        ["snowman"] = (2, 100),
        ["present"] = (3, 100),
        ["candycane"] = (4, 100),
        ["launcher"] = (5, 100),
    };
    private static readonly Dictionary<int, string> KindNames = new()
    {
        [1] = "tree", [2] = "snowman", [3] = "present", [4] = "candycane", [5] = "launcher",
    };
    private static readonly Dictionary<int, float> KindReach = new()
    {
        [1] = 2.6f, [2] = 1.6f, [3] = 1.2f, [4] = 1.2f, [5] = 1.6f,
    };

    private class Decoration
    {
        public string Theme = "";
        public int Kind;
        public float X, Y, Z;
        public int Rot;
        public int Size = 100;
        public int Id;               // stable number, so the HUD's launcher menu can name the one it edits
        public string Settings = ""; // launchers only: the fireworks settings (MapThemes.Fireworks.cs)
        public bool IsLauncher => Kind == LauncherKind;
    }

    private readonly object gate = new();
    private readonly List<Decoration> decorations = new();
    private string themeSetting = "auto";          // what the file says: off, winter, christmas or auto
    private string christmasDates = "12-01 to 01-06";
    private string winterDates = "";
    private bool snowCover = true;                 // the snow blanket in themes that have snow
    private string shownTheme = "off";
    private long revision;

    private string path = "";
    private DateTime loadedWriteTime;
    private long nextFileCheck;
    private long nextThemeCheck;

    // players whose HUD said hello: Steam ID -> the revision they have
    private readonly Dictionary<ulong, long> listeners = new();
    private readonly HashSet<ulong> fireworkListeners = new(); // HUDs new enough to take the wpk show lines (hello "!wpmap <rev> 2")
    // lines waiting to go to a player, and when the next one may go
    private readonly Dictionary<ulong, Queue<string>> outbox = new();
    private readonly Dictionary<ulong, long> nextSend = new();
    private readonly Dictionary<ulong, long> lastBurst = new();
    // what each player's actor faces (radians), from their actor_update packets
    private readonly Dictionary<ulong, float> facing = new();

    private bool lobbyMarked;
    private long nextLobbyCheck;

    public MapThemes(CoveServer server) : base(server) { }

    public override void onInit()
    {
        base.onInit();
        path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName);
        // a revision nobody can still have from before a restart
        revision = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (gate)
        {
            if (!File.Exists(path))
                SaveFile();
            LoadFile();
            shownTheme = PickTheme(DateTime.Now);
        }
        Log($"Map Themes: theme setting '{themeSetting}', showing '{shownTheme}', {decorations.Count} decoration(s).");

        RegisterCommand("wpmap", (player, args) => Safe(player, () => OnHello(player, args)));
        SetCommandDescription("wpmap", "Used by the Wolfpark HUD to get the map decorations");

        RegisterCommand("maptheme", (player, args) => Safe(player, () => OnTheme(player, args)));
        SetCommandDescription("maptheme", "Shows or sets the map theme: off, winter, christmas or auto");
        SetCommandAccess("maptheme", CommandAccess.Admin);

        RegisterCommand("mapadd", (player, args) => Safe(player, () => OnAdd(player, args)));
        SetCommandDescription("mapadd", "Puts a decoration in front of you: tree, smalltree, snowman, present, candycane or launcher, then size % (optional)");
        SetCommandAccess("mapadd", CommandAccess.Admin);

        RegisterCommand("mapremove", (player, args) => Safe(player, () => OnRemove(player)));
        SetCommandDescription("mapremove", "Removes the decoration nearest to you");
        SetCommandAccess("mapremove", CommandAccess.Admin);

        RegisterCommand("mapundo", (player, args) => Safe(player, () => OnUndo(player)));
        SetCommandDescription("mapundo", "Removes the last decoration that was added");
        SetCommandAccess("mapundo", CommandAccess.Admin);

        RegisterCommand("maplist", (player, args) => Safe(player, () => OnList(player)));
        SetCommandDescription("maplist", "Counts the decorations of the shown theme");
        SetCommandAccess("maplist", CommandAccess.Admin);

        RegisterCommand("mapsnow", (player, args) => Safe(player, () => OnSnow(player, args)));
        SetCommandDescription("mapsnow", "Turns the snow blanket on or off (winter and christmas themes)");
        SetCommandAccess("mapsnow", CommandAccess.Admin);

        RegisterCommand("mapclear", (player, args) => Safe(player, () => OnClear(player, args)));
        SetCommandDescription("mapclear", "Removes every decoration of the shown theme (!mapclear all) or every fireworks launcher (!mapclear launchers)");
        SetCommandAccess("mapclear", CommandAccess.Admin);

        InitFireworks();
    }

    public override void onEnd()
    {
        EndFireworks();
        try
        {
            CSteamID lobby = ParentServer.SteamLobby;
            if (lobby.m_SteamID != 0)
                SteamMatchmaking.DeleteLobbyData(lobby, "wp_map");
        }
        catch (Exception) { }
        base.onEnd();
    }

    private void Safe(WFPlayer player, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Log($"Map Themes command failed: {e.Message}");
            SendPlayerChatMessage(player, "Something went wrong with the map themes, see the server log.");
        }
    }

    // ---- every tick (12 a second) ----

    public override void onUpdate()
    {
        long now = Environment.TickCount64;
        List<(WFPlayer, string)> due = new();
        try
        {
            MarkLobby(now);
            lock (gate)
            {
                if (now >= nextFileCheck)
                {
                    nextFileCheck = now + 10_000;
                    if (File.Exists(path) && File.GetLastWriteTimeUtc(path) != loadedWriteTime)
                    {
                        LoadFile();
                        Log($"Map Themes: reloaded {FileName}.");
                        Changed();
                    }
                }
                if (now >= nextThemeCheck)
                {
                    nextThemeCheck = now + 60_000;
                    string theme = PickTheme(DateTime.Now);
                    if (theme != shownTheme)
                    {
                        Log($"Map Themes: the theme is now '{theme}'.");
                        shownTheme = theme;
                        Changed();
                    }
                }
                due = SendQueued(now);
            }
            // Sent OUTSIDE our lock. Sending takes the server's state lock, and the network thread holds that lock while it
            // hands us actor_update packets (onNetworkPacket, which takes our lock). Sending inside our lock deadlocked the
            // server on 2026-12-11 23:54 (tick waiting for the state lock, network waiting for our lock).
            foreach (var (player, line) in due)
                SendPlayerChatMessage(player, line);
        }
        catch (Exception e)
        {
            Log($"Map Themes update failed: {e.Message}");
        }
    }

    // wp_map = 1 tells the HUD to say hello. One short key that never changes, so it can't fill the lobby data.
    private void MarkLobby(long now)
    {
        if (now < nextLobbyCheck)
            return;
        nextLobbyCheck = now + (lobbyMarked ? 30_000 : 5_000);
        CSteamID lobby = ParentServer.SteamLobby;
        if (lobby.m_SteamID == 0)
            return;
        if (SteamMatchmaking.GetLobbyData(lobby, "wp_map") == "1")
        {
            lobbyMarked = true;
            return;
        }
        bool ok = SteamMatchmaking.SetLobbyData(lobby, "wp_map", "1") && SteamMatchmaking.GetLobbyData(lobby, "wp_map") == "1";
        if (!ok && lobbyMarked)
            Log("Map Themes: Steam did not keep the lobby data 'wp_map' (the lobby data may be full); trying again.");
        lobbyMarked = ok;
    }

    public override void onPlayerLeave(WFPlayer player)
    {
        lock (gate)
        {
            ulong id = player.SteamId.m_SteamID;
            listeners.Remove(id);
            fireworkListeners.Remove(id);
            foreach (var show in activeShows)
                show.Got.Remove(id);
            outbox.Remove(id);
            nextSend.Remove(id);
            lastBurst.Remove(id);
            facing.Remove(id);
        }
        base.onPlayerLeave(player);
    }

    public override void onNetworkPacket(WFPlayer sender, Dictionary<string, object> packet)
    {
        // only the facing of the player's own character is kept, for !mapadd
        if (sender == null || !packet.TryGetValue("type", out object? type) || type as string != "actor_update")
            return;
        if (!packet.TryGetValue("actor_id", out object? actor) || !packet.TryGetValue("rot", out object? rot))
            return;
        if (rot is not Vector3 r || Convert.ToInt64(actor) != sender.InstanceID)
            return;
        lock (gate)
            facing[sender.SteamId.m_SteamID] = r.y;
    }

    // ---- what the HUD gets ----

    private void OnHello(WFPlayer player, string[] args)
    {
        long theirs = args.Length > 0 && long.TryParse(args[0], out long r) ? r : -1;
        // the HUD's map protocol: 2 and up knows fireworks; an older HUD would show the show lines in its chat
        int protocol = args.Length > 1 && int.TryParse(args[1], out int p) ? p : 1;
        var catchUp = new List<string>();
        lock (gate)
        {
            ulong id = player.SteamId.m_SteamID;
            listeners[id] = theirs;
            if (protocol >= 2)
                fireworkListeners.Add(id);
            else
                fireworkListeners.Remove(id);
            if (theirs != revision)
                Queue(id);
            if (protocol >= 3)
                catchUp = CatchUpLines(id, theirs <= 0);
        }
        // a show is going: this HUD joined in the middle of it
        foreach (string line in catchUp)
            SendPlayerChatMessage(player, line);
    }

    // something changed: everyone with the HUD gets the new list
    private void Changed()
    {
        revision++;
        foreach (ulong id in listeners.Keys.ToList())
            Queue(id);
    }

    private void Queue(ulong id)
    {
        var lines = new Queue<string>(BuildLines());
        outbox[id] = lines; // an older list still waiting is replaced: only the newest matters
        listeners[id] = revision;
    }

    private List<string> BuildLines()
    {
        int theme = Array.IndexOf(ThemeNames, shownTheme);
        if (theme < 0)
            theme = 0;
        int snow = ThemeSnow[theme] ? (snowCover ? 2 : 1) : 0;
        var items = new List<string>();
        foreach (Decoration d in decorations)
        {
            // fireworks launchers are shown whatever the theme
            if (d.Theme != shownTheme && !d.IsLauncher)
                continue;
            string item = string.Join(",",
                d.Kind.ToString(CultureInfo.InvariantCulture),
                Tenths(d.X), Tenths(d.Y), Tenths(d.Z),
                d.Rot.ToString(CultureInfo.InvariantCulture),
                d.Size.ToString(CultureInfo.InvariantCulture));
            // launchers: ,id,settings (settings are numbers joined by '.'; HUDs before 1.25.0 skip these items)
            if (d.IsLauncher)
                item += "," + d.Id.ToString(CultureInfo.InvariantCulture) + "," + d.Settings;
            items.Add(item);
        }

        // pack items into lines that stay short enough
        var bodies = new List<string>();
        var current = new StringBuilder();
        foreach (string item in items)
        {
            if (current.Length > 0 && current.Length + 1 + item.Length > MaxLineChars - 48)
            {
                bodies.Add(current.ToString());
                current.Clear();
            }
            if (current.Length > 0)
                current.Append(';');
            current.Append(item);
        }
        bodies.Add(current.ToString()); // an empty list is still one line

        var lines = new List<string>();
        for (int i = 0; i < bodies.Count; i++)
            lines.Add($"{LineHeader}:{revision}:{i + 1}:{bodies.Count}:{theme}:{snow}:{bodies[i]}");
        return lines;
    }

    private static string Tenths(float v) => ((int)Math.Round(v * 10f)).ToString(CultureInfo.InvariantCulture);

    // Takes the lines that are due off the queues; the caller sends them after letting go of our lock.
    private List<(WFPlayer, string)> SendQueued(long now)
    {
        var due = new List<(WFPlayer, string)>();
        foreach (var pair in outbox.ToList())
        {
            ulong id = pair.Key;
            Queue<string> lines = pair.Value;
            if (lines.Count == 0)
            {
                outbox.Remove(id);
                continue;
            }
            if (nextSend.TryGetValue(id, out long at) && now < at)
                continue;
            WFPlayer? player = GetAllPlayers().FirstOrDefault(p => p.SteamId.m_SteamID == id);
            if (player == null)
            {
                outbox.Remove(id);
                continue;
            }
            // a few lines at once at most every BurstEveryMs; otherwise one line per PaceMs. The game drops chat from a
            // sender past about 11 lines (it forgets one every 1.5 s), so quick edits by an admin can't flood anyone.
            int burst = 1;
            if (!lastBurst.TryGetValue(id, out long lb) || now - lb >= BurstEveryMs)
            {
                burst = BurstLines;
                lastBurst[id] = now;
            }
            for (int i = 0; i < burst && lines.Count > 0; i++)
                due.Add((player, lines.Dequeue()));
            nextSend[id] = now + PaceMs;
            if (lines.Count == 0)
                outbox.Remove(id);
        }
        return due;
    }

    // ---- admin commands ----

    private void OnTheme(WFPlayer player, string[] args)
    {
        lock (gate)
        {
            if (args.Length == 0)
            {
                string how = themeSetting == "auto" ? $" (auto, by date; christmas {christmasDates})" : "";
                SendPlayerChatMessage(player, $"Map theme: {shownTheme}{how}. Use !maptheme off, winter, christmas or auto.");
                return;
            }
            string wanted = args[0].Trim().ToLowerInvariant();
            if (wanted != "auto" && Array.IndexOf(ThemeNames, wanted) < 0)
            {
                SendPlayerChatMessage(player, "Usage: !maptheme off, winter, christmas or auto");
                return;
            }
            themeSetting = wanted;
            SaveFile();
            string before = shownTheme;
            shownTheme = PickTheme(DateTime.Now);
            if (shownTheme != before)
                Changed();
            SendPlayerChatMessage(player, wanted == "auto"
                ? $"Map theme set to auto; showing {shownTheme} now."
                : $"Map theme set to {shownTheme}.");
            Log($"Map Themes: {player.Username} set the theme to '{wanted}'.");
        }
    }

    private void OnAdd(WFPlayer player, string[] args)
    {
        if (args.Length == 0 || !KindByName.TryGetValue(args[0].Trim().ToLowerInvariant(), out var kind))
        {
            SendPlayerChatMessage(player, "Usage: !mapadd tree, smalltree, snowman, present, candycane or launcher, then size % (optional, 25-300)");
            return;
        }
        int size = kind.Size;
        if (args.Length > 1)
        {
            if (!int.TryParse(args[1].Trim().TrimEnd('%'), out size) || size < 25 || size > 300)
            {
                SendPlayerChatMessage(player, "The size is a percent from 25 to 300, like !mapadd tree 150");
                return;
            }
        }
        lock (gate)
        {
            bool launcher = kind.Code == LauncherKind;
            if (launcher && decorations.Count(d => d.IsLauncher) >= MaxLaunchers)
            {
                SendPlayerChatMessage(player, $"There are already {MaxLaunchers} fireworks launchers, the most there can be.");
                return;
            }
            if (!launcher && shownTheme == "off")
            {
                SendPlayerChatMessage(player, "No theme is on. Turn one on first, like !maptheme christmas.");
                return;
            }
            if (!launcher && decorations.Count(d => d.Theme == shownTheme) >= MaxPerTheme)
            {
                SendPlayerChatMessage(player, $"The {shownTheme} theme already has {MaxPerTheme} decorations, the most it can have.");
                return;
            }
            Vector3 pos = player.pos;
            if (pos == null || (pos.x == 0 && pos.y == 0 && pos.z == 0))
            {
                SendPlayerChatMessage(player, "The server doesn't know where you are yet, move a little and try again.");
                return;
            }
            float yaw = facing.TryGetValue(player.SteamId.m_SteamID, out float f) ? f : 0f;
            // the game's characters look along -Z: put it a step in front, turned to face the admin
            float reach = KindReach[kind.Code] * size / 100f;
            var d = new Decoration
            {
                Theme = launcher ? LauncherTheme : shownTheme,
                Id = NextId(),
                Settings = launcher ? DefaultFireworkSettings : "",
                Kind = kind.Code,
                X = pos.x - (float)Math.Sin(yaw) * reach,
                Y = pos.y,
                Z = pos.z - (float)Math.Cos(yaw) * reach,
                Rot = ((int)Math.Round(yaw * 180.0 / Math.PI) % 360 + 360) % 360,
                Size = size,
            };
            decorations.Add(d);
            SaveFile();
            Changed();
            if (launcher)
            {
                SendPlayerChatMessage(player, $"Added fireworks launcher {d.Id} ({decorations.Count(x => x.IsLauncher)} of {MaxLaunchers}). Stand next to it and press L to set it up, !fwfire {d.Id} to try it, !mapundo takes it back.");
                return;
            }
            int count = decorations.Count(x => x.Theme == shownTheme);
            SendPlayerChatMessage(player, $"Added a {args[0].Trim().ToLowerInvariant()} to {shownTheme} ({count} of {MaxPerTheme}). !mapundo takes it back.");
        }
    }

    private void OnRemove(WFPlayer player)
    {
        lock (gate)
        {
            Vector3 pos = player.pos;
            Decoration? best = null;
            float bestDist = RemoveRadius;
            foreach (Decoration d in decorations)
            {
                if ((d.Theme != shownTheme && !d.IsLauncher) || pos == null)
                    continue;
                float dx = d.X - pos.x, dy = d.Y - pos.y, dz = d.Z - pos.z;
                float dist = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = d;
                }
            }
            if (best == null)
            {
                SendPlayerChatMessage(player, $"No {shownTheme} decoration within {RemoveRadius:0} m of you.");
                return;
            }
            decorations.Remove(best);
            SaveFile();
            Changed();
            SendPlayerChatMessage(player, $"Removed a {KindNames[best.Kind]} ({bestDist:0.0} m away).");
        }
    }

    private void OnUndo(WFPlayer player)
    {
        lock (gate)
        {
            Decoration? last = decorations.LastOrDefault(d => d.Theme == shownTheme || d.IsLauncher);
            if (last == null)
            {
                SendPlayerChatMessage(player, $"The {shownTheme} theme has no decorations.");
                return;
            }
            decorations.Remove(last);
            SaveFile();
            Changed();
            SendPlayerChatMessage(player, $"Removed the last {KindNames[last.Kind]}.");
        }
    }

    private void OnList(WFPlayer player)
    {
        lock (gate)
        {
            var mine = decorations.Where(d => d.Theme == shownTheme).ToList();
            string counts = mine.Count == 0
                ? "no decorations"
                : string.Join(", ", mine.GroupBy(d => d.Kind).Select(g => $"{g.Count()} {KindNames[g.Key]}"));
            int launchers = decorations.Count(d => d.IsLauncher);
            SendPlayerChatMessage(player, $"Map theme {shownTheme} (setting: {themeSetting}, snow blanket {(snowCover ? "on" : "off")}): {counts}. Fireworks launchers: {launchers}. HUD players: {listeners.Count}.");
        }
    }

    private void OnSnow(WFPlayer player, string[] args)
    {
        lock (gate)
        {
            string wanted = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "";
            if (wanted != "on" && wanted != "off")
            {
                SendPlayerChatMessage(player, $"The snow blanket is {(snowCover ? "on" : "off")}. Use !mapsnow on or !mapsnow off.");
                return;
            }
            snowCover = wanted == "on";
            SaveFile();
            Changed();
            SendPlayerChatMessage(player, snowCover
                ? "Snow blanket on: every surface that faces up gets snow in the winter and christmas themes."
                : "Snow blanket off: only the falling snow stays.");
            Log($"Map Themes: {player.Username} turned the snow blanket {wanted}.");
        }
    }

    private void OnClear(WFPlayer player, string[] args)
    {
        if (args.Length > 0 && args[0].Trim().ToLowerInvariant() == "launchers")
        {
            lock (gate)
            {
                int gone = decorations.RemoveAll(d => d.IsLauncher);
                SaveFile();
                Changed();
                SendPlayerChatMessage(player, $"Removed {gone} fireworks launcher(s).");
                Log($"Map Themes: {player.Username} removed {gone} fireworks launcher(s).");
            }
            return;
        }
        if (args.Length == 0 || args[0].Trim().ToLowerInvariant() != "all")
        {
            SendPlayerChatMessage(player, "This removes every decoration of the shown theme. Type !mapclear all to do it (or !mapclear launchers for the fireworks launchers).");
            return;
        }
        lock (gate)
        {
            int removed = decorations.RemoveAll(d => d.Theme == shownTheme);
            SaveFile();
            Changed();
            SendPlayerChatMessage(player, $"Removed {removed} {shownTheme} decoration(s).");
            Log($"Map Themes: {player.Username} cleared {removed} {shownTheme} decoration(s).");
        }
    }

    // ---- the theme by date ----

    private string PickTheme(DateTime today)
    {
        if (themeSetting != "auto")
            return themeSetting;
        if (InDates(christmasDates, today))
            return "christmas";
        if (InDates(winterDates, today))
            return "winter";
        return "off";
    }

    // "12-01 to 01-06" (month-day, both days count; may wrap over the new year). Empty or unreadable = never.
    private static bool InDates(string range, DateTime today)
    {
        if (string.IsNullOrWhiteSpace(range))
            return false;
        string[] parts = range.ToLowerInvariant().Split(new[] { "to" }, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !TryMonthDay(parts[0], out int from) || !TryMonthDay(parts[1], out int to))
            return false;
        int now = today.Month * 100 + today.Day;
        return from <= to ? now >= from && now <= to : now >= from || now <= to;
    }

    private static bool TryMonthDay(string text, out int value)
    {
        value = 0;
        string[] bits = text.Trim().Split('-');
        if (bits.Length != 2 || !int.TryParse(bits[0], out int m) || !int.TryParse(bits[1], out int d))
            return false;
        if (m < 1 || m > 12 || d < 1 || d > 31)
            return false;
        value = m * 100 + d;
        return true;
    }

    // ---- mapthemes.txt ----

    private void LoadFile()
    {
        var list = new List<Decoration>();
        string setting = "auto", xmas = "12-01 to 01-06", winter = "";
        bool cover = true;
        try
        {
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line == "" || line.StartsWith("#"))
                    continue;
                int eq = line.IndexOf('=');
                if (eq > 0)
                {
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string value = line.Substring(eq + 1).Trim();
                    if (key == "theme")
                    {
                        string t = value.ToLowerInvariant();
                        setting = t == "auto" || Array.IndexOf(ThemeNames, t) >= 0 ? t : "auto";
                    }
                    else if (key == "christmas_dates")
                        xmas = value;
                    else if (key == "winter_dates")
                        winter = value;
                    else if (key == "snow_cover")
                        cover = value.ToLowerInvariant() is not ("off" or "no" or "false" or "0");
                    continue;
                }
                // a decoration: theme kind x y z rotation size
                // (launchers: fireworks launcher x y z rotation size id settings)
                string[] f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 5)
                    continue;
                if (!KindByName.TryGetValue(f[1].ToLowerInvariant(), out var kind))
                    continue;
                bool isLauncher = kind.Code == LauncherKind;
                if (isLauncher ? f[0].ToLowerInvariant() != LauncherTheme : Array.IndexOf(ThemeNames, f[0].ToLowerInvariant()) <= 0)
                    continue;
                if (!TryFloat(f[2], out float x) || !TryFloat(f[3], out float y) || !TryFloat(f[4], out float z))
                    continue;
                int rot = f.Length > 5 && int.TryParse(f[5], out int r) ? ((r % 360) + 360) % 360 : 0;
                int size = f.Length > 6 && int.TryParse(f[6], out int s) ? Math.Clamp(s, 25, 300) : kind.Size;
                string theme = f[0].ToLowerInvariant();
                if (list.Count(d => d.Theme == theme) >= (isLauncher ? MaxLaunchers : MaxPerTheme))
                    continue;
                int id = f.Length > 7 && int.TryParse(f[7], out int parsedId) && parsedId > 0 ? parsedId : 0;
                string settings = isLauncher ? CleanFireworkSettings(f.Length > 8 ? f[8] : "") : "";
                list.Add(new Decoration { Theme = theme, Kind = kind.Code, X = x, Y = y, Z = z, Rot = rot, Size = size, Id = id, Settings = settings });
            }
        }
        catch (Exception e)
        {
            Log($"Map Themes: could not read {FileName}: {e.Message}");
            return; // keep what we had
        }
        // every decoration gets a stable id (missing or repeated ones get new numbers)
        var seen = new HashSet<int>();
        int top = list.Count == 0 ? 0 : list.Max(d => d.Id);
        foreach (Decoration d in list)
        {
            if (d.Id <= 0 || !seen.Add(d.Id))
            {
                d.Id = ++top;
                seen.Add(d.Id);
            }
        }
        decorations.Clear();
        decorations.AddRange(list);
        themeSetting = setting;
        christmasDates = xmas;
        winterDates = winter;
        snowCover = cover;
        shownTheme = PickTheme(DateTime.Now);
        loadedWriteTime = File.GetLastWriteTimeUtc(path);
    }

    private static bool TryFloat(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private void SaveFile()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Map Themes: seasonal decorations shown by the Wolfpark HUD.");
        sb.AppendLine("# theme = off, winter, christmas or auto (auto picks by the server's date)");
        sb.AppendLine("# Dates are month-day, both days included: 12-01 to 01-06. Leave winter_dates empty for no winter.");
        sb.AppendLine("# Decorations are added in game with !mapadd; each line is: theme kind x y z rotation size% id");
        sb.AppendLine("# Kinds: tree, snowman, present, candycane, launcher. The file is read again about 10 s after you save it.");
        sb.AppendLine("# Fireworks launchers (theme 'fireworks', shown in every theme) end with their settings, set in game with L.");
        sb.AppendLine($"theme = {themeSetting}");
        sb.AppendLine($"christmas_dates = {christmasDates}");
        sb.AppendLine($"winter_dates = {winterDates}");
        sb.AppendLine("# snow_cover = on puts snow on every surface that faces up in the winter and christmas themes");
        sb.AppendLine($"snow_cover = {(snowCover ? "on" : "off")}");
        sb.AppendLine();
        foreach (Decoration d in decorations)
        {
            sb.AppendLine(string.Join(" ",
                d.Theme, KindNames[d.Kind],
                d.X.ToString("0.00", CultureInfo.InvariantCulture),
                d.Y.ToString("0.00", CultureInfo.InvariantCulture),
                d.Z.ToString("0.00", CultureInfo.InvariantCulture),
                d.Rot.ToString(CultureInfo.InvariantCulture),
                d.Size.ToString(CultureInfo.InvariantCulture),
                d.Id.ToString(CultureInfo.InvariantCulture))
                + (d.IsLauncher ? " " + d.Settings : ""));
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, sb.ToString());
        File.Move(tmp, path, true);
        loadedWriteTime = File.GetLastWriteTimeUtc(path); // our own write needs no reload
    }
}
