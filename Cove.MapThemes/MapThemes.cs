using System.Globalization;
using System.Text;
using Cove.GodotFormat;
using Cove.Server;
using Cove.Server.Actor;
using Cove.Server.Plugins;
using Steamworks;

/// <summary>
/// Seasonal map themes: decorations, falling snow or other particles, a snow blanket and a sky tint, shown by the Wolfpark HUD.
/// Themes: winter, christmas, halloween, valentines, newyears, fourthofjuly, spring, summer, fall, easter. One is on at a time
/// (by its dates when the setting is "auto"; when dates overlap the shortest range wins). Every theme has the same options,
/// so a summer theme can have snow if you want:  dates, snowfall, snow_cover, particles, sky.
///
/// Admin commands:
///   !maptheme                        says which theme is on and lists the themes
///   !maptheme <name>|off|auto
///   !mapset                          lists the themes and options
///   !mapset <theme>                  shows that theme's options
///   !mapset <theme> <option> <value> changes one: dates (12-01 to 01-06, several separated by commas, easter-14 to easter+1,
///                                    or none), snowfall on|off, snow_cover on|off, particles none|leaves|petals|confetti|
///                                    fireflies|hearts|embers, sky (a color like e9eef2, or off)
///   !mapadd <kind> [size %]          puts a decoration in front of you (kinds: see KindByName; any kind works in any theme)
///   !mapremove                       removes the decoration nearest to you (within 6 m)
///   !mapundo                         removes the last decoration that was added
///   !maplist                         counts what the shown theme has and shows its options
///   !mapclear all                    removes every decoration of the shown theme
///   !mapsnow on|off                  the snow blanket of the shown theme (same as !mapset <shown theme> snow_cover)
/// Each theme keeps its own decorations and options in mapthemes.txt, so switching themes and back brings everything back.
///
/// How the HUD gets it (no per-player Steam lobby data, which is only about 8 KB for everything):
///   lobby data  wp_map = 1          only says "this server has map themes"
///   HUD -> us   !wpmap <revision> <protocol>   hidden hello, after arriving and every 5 minutes
///   us -> HUD   chat lines sent only to that player. HUDs with protocol 4 get
///                 wpn:<rev>:<part>:<parts>:<theme>:<flags>:<sky>:<items>
///                 flags = 1 snowfall + 2 snow blanket + 4 * particles number (0 none, 1 leaves, 2 petals, 3 confetti,
///                 4 fireflies, 5 hearts, 6 embers); sky = 6 hex digits or 0 for none
///               older HUDs get the old line  wpm:<rev>:<part>:<parts>:<theme>:<snow>:<items>  with only winter and christmas
///               (theme 1 and 2, snow 0 none, 1 snowfall, 2 snowfall and blanket) and the first five decoration kinds
///               items = kind,x,y,z,rotation,size;...  (x y z in tenths of a meter, rotation in degrees, size in %)
///               Digits, commas and colons only: the game's swear filter works on words and removes [ and ].
/// The game takes at most about 11 chat lines at once from one sender and then one every 1.5 s, so the lines are paced.
/// </summary>
public partial class MapThemes : CovePlugin
{
    private const string FileName = "mapthemes.txt";
    private const string LineHeader = "wpm";
    private const string ModernHeader = "wpn";
    private const int MaxLineChars = 440;          // the game cuts chat lines at 512 and Cove splits at its own size
    private const int MaxPerTheme = 150;
    private const int BurstLines = 3;              // sent at once, then one every PaceMs
    private const long PaceMs = 2000;
    private const long BurstEveryMs = 15_000;
    private const float RemoveRadius = 6f;

    private static readonly string[] ThemeNames =
        { "off", "winter", "christmas", "halloween", "valentines", "newyears", "fourthofjuly", "spring", "summer", "fall", "easter" };
    private static readonly string[] ParticleNames = { "none", "leaves", "petals", "confetti", "fireflies", "hearts", "embers" };
    private static readonly string[] OptionNames = { "dates", "snowfall", "snow_cover", "particles", "sky" };

    // what every theme can be set to; a theme starts with these (set in mapthemes.txt or with !mapset)
    private class ThemeConfig
    {
        public string Dates = "";
        public bool Snowfall;
        public bool SnowCover;
        public string Particles = "none";
        public string Sky = "";                   // 6 hex digits, or empty for the game's own sky
    }

    private static ThemeConfig DefaultConfig(string name) => name switch
    {
        "winter" => new ThemeConfig { Dates = "", Snowfall = true, SnowCover = true, Sky = "e9eef2" },
        "christmas" => new ThemeConfig { Dates = "12-01 to 01-06", Snowfall = true, SnowCover = true, Sky = "e9eef2" },
        "halloween" => new ThemeConfig { Dates = "10-15 to 11-01", Particles = "embers", Sky = "8a6a9a" },
        "valentines" => new ThemeConfig { Dates = "02-07 to 02-15", Particles = "hearts", Sky = "f2c4d4" },
        "newyears" => new ThemeConfig { Dates = "12-30 to 01-02", Particles = "confetti" },
        "fourthofjuly" => new ThemeConfig { Dates = "07-01 to 07-05", Particles = "confetti" },
        "spring" => new ThemeConfig { Dates = "03-20 to 06-20", Particles = "petals" },
        "summer" => new ThemeConfig { Dates = "06-21 to 09-22" },
        "fall" => new ThemeConfig { Dates = "09-23 to 11-30", Particles = "leaves", Sky = "e3b27a" },
        "easter" => new ThemeConfig { Dates = "easter-14 to easter+1", Particles = "petals" },
        _ => new ThemeConfig(),
    };

    // other spellings people will type
    private static string NormalizeTheme(string name)
    {
        string n = name.Trim().ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");
        return n switch
        {
            "valentine" or "valentinesday" or "valentines" => "valentines",
            "newyear" or "newyears" or "newyearseve" => "newyears",
            "fourthofjuly" or "4thofjuly" or "july4" or "july4th" or "fourth" or "independenceday" => "fourthofjuly",
            "autumn" or "fall" => "fall",
            _ => n,
        };
    }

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
    private static string KindList => string.Join(", ", KindByName.Keys);

    private class Decoration
    {
        public string Theme = "";
        public int Kind;
        public float X, Y, Z;
        public int Rot;
        public int Size = 100;
        public int Id;               // stable number, so the HUD's launcher menu can name the one it edits
        public string Settings = ""; // launchers only: the fireworks settings (MapThemes.Fireworks.cs)
        public string Layout = "";   // launchers only: the show layout (grid) it belongs to, "" for none (MapThemes.Grid.cs)
        public GridShow? SavedGrid;  // in a saved layout only: the grid it stood on (MapThemes.Layouts.cs)
        public bool OnGround;        // grid launchers only: stands on the ground at its spot (pulled onto the grid), not at the height Y
        public bool IsLauncher => Kind == LauncherKind;
    }

    private readonly object gate = new();
    private readonly List<Decoration> decorations = new();
    private string themeSetting = "auto";          // what the file says: off, a theme name or auto
    private Dictionary<string, ThemeConfig> configs = NewConfigs();
    private static Dictionary<string, ThemeConfig> NewConfigs()
    {
        var all = new Dictionary<string, ThemeConfig>();
        foreach (string name in ThemeNames.Skip(1))
            all[name] = DefaultConfig(name);
        return all;
    }
    private ThemeConfig ShownConfig => configs.TryGetValue(shownTheme, out var c) ? c : new ThemeConfig();
    private string shownTheme = "off";
    private long revision;

    private string path = "";
    private DateTime loadedWriteTime;
    private long nextFileCheck;
    private long nextThemeCheck;

    // players whose HUD said hello: Steam ID -> the revision they have
    private readonly Dictionary<ulong, long> listeners = new();
    private readonly Dictionary<ulong, int> protocols = new(); // the HUD's map protocol, to pick the line format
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
        SetCommandDescription("maptheme", "Shows or sets the map theme: off, auto or a theme name (winter, christmas, halloween, valentines, newyears, fourthofjuly, spring, summer, fall, easter)");
        SetCommandAccess("maptheme", CommandAccess.Admin);

        RegisterCommand("mapset", (player, args) => Safe(player, () => OnSet(player, args)));
        SetCommandDescription("mapset", "Shows or changes a theme's options: !mapset <theme> <dates|snowfall|snow_cover|particles|sky> <value>");
        SetCommandAccess("mapset", CommandAccess.Admin);

        RegisterCommand("mapadd", (player, args) => Safe(player, () => OnAdd(player, args)));
        SetCommandDescription("mapadd", "Puts a decoration in front of you (!mapadd with no kind lists them), then size % (optional)");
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
        SetCommandDescription("mapsnow", "Turns the snow blanket of the shown theme on or off");
        SetCommandAccess("mapsnow", CommandAccess.Admin);

        RegisterCommand("mapclear", (player, args) => Safe(player, () => OnClear(player, args)));
        SetCommandDescription("mapclear", "Removes every decoration of the shown theme (!mapclear all) or every fireworks launcher (!mapclear launchers)");
        SetCommandAccess("mapclear", CommandAccess.Admin);

        InitFireworks();
        InitPresets();
        InitLayouts();
        InitGrid();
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
                CheckPresetFile(now);
                CheckLayoutFile(now);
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
            protocols.Remove(id);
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
            protocols[id] = protocol;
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
        var lines = new Queue<string>(BuildLines(protocols.TryGetValue(id, out int proto) ? proto : 1));
        outbox[id] = lines; // an older list still waiting is replaced: only the newest matters
        listeners[id] = revision;
    }

    private List<string> BuildLines(int protocol)
    {
        int theme = Array.IndexOf(ThemeNames, shownTheme);
        if (theme < 0)
            theme = 0;
        ThemeConfig cfg = ShownConfig;
        bool modern = protocol >= 4;
        int snow = 0;
        string flags = "0";
        string sky = "0";
        if (modern)
        {
            int particles = Math.Max(0, Array.IndexOf(ParticleNames, cfg.Particles));
            flags = ((cfg.Snowfall ? 1 : 0) | (cfg.SnowCover ? 2 : 0) | (particles << 2)).ToString(CultureInfo.InvariantCulture);
            sky = cfg.Sky == "" ? "0" : cfg.Sky;
        }
        else
        {
            // an older HUD only knows winter and christmas (themes 1 and 2) and snow
            if (theme > 2)
                theme = 0;
            snow = theme > 0 && cfg.Snowfall ? (cfg.SnowCover ? 2 : 1) : 0;
        }
        var items = new List<string>();
        foreach (Decoration d in decorations)
        {
            // fireworks launchers are shown whatever the theme
            if (d.Theme != shownTheme && !d.IsLauncher)
                continue;
            if (!modern && theme == 0 && !d.IsLauncher)
                continue;
            // protocol 5: a launcher on a show grid is sent in hundredths of a meter with ",1" at the end. The HUD then puts it
            // exactly there (neighbors touch, the height is the grid level) instead of onto the ground.
            // protocol 6: ",2" is the exact spot, but standing on the ground there. A protocol 5 HUD gets that one the old way.
            bool exact = protocol >= (d.OnGround ? 6 : 5) && d.IsLauncher && d.Layout != "";
            string item = string.Join(",",
                d.Kind.ToString(CultureInfo.InvariantCulture),
                exact ? Hundredths(d.X) : Tenths(d.X), exact ? Hundredths(d.Y) : Tenths(d.Y), exact ? Hundredths(d.Z) : Tenths(d.Z),
                d.Rot.ToString(CultureInfo.InvariantCulture),
                d.Size.ToString(CultureInfo.InvariantCulture));
            // launchers: ,id,settings (settings are numbers joined by '.'; HUDs before 1.25.0 skip these items)
            if (d.IsLauncher)
                item += "," + d.Id.ToString(CultureInfo.InvariantCulture) + "," + d.Settings + (exact ? (d.OnGround ? ",2" : ",1") : "");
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
            lines.Add(modern
                ? $"{ModernHeader}:{revision}:{i + 1}:{bodies.Count}:{theme}:{flags}:{sky}:{bodies[i]}"
                : $"{LineHeader}:{revision}:{i + 1}:{bodies.Count}:{theme}:{snow}:{bodies[i]}");
        return lines;
    }

    private static string Hundredths(float v) => ((int)Math.Round(v * 100f)).ToString(CultureInfo.InvariantCulture);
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
            string names = string.Join(", ", ThemeNames.Skip(1));
            if (args.Length == 0)
            {
                string how = themeSetting == "auto" ? " (auto, by date)" : "";
                SendPlayerChatMessage(player, $"Map theme: {shownTheme}{how}. Use !maptheme off, auto or one of: {names}.");
                return;
            }
            string wanted = args[0].Trim().ToLowerInvariant();
            if (wanted != "auto" && wanted != "off")
                wanted = NormalizeTheme(wanted);
            if (wanted != "auto" && Array.IndexOf(ThemeNames, wanted) < 0)
            {
                SendPlayerChatMessage(player, $"Usage: !maptheme off, auto or one of: {names}");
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

    private string DescribeConfig(string theme)
    {
        ThemeConfig c = configs[theme];
        int count = decorations.Count(d => d.Theme == theme);
        return $"{theme}: dates {(c.Dates == "" ? "none" : c.Dates)}, snowfall {(c.Snowfall ? "on" : "off")}, snow_cover {(c.SnowCover ? "on" : "off")}, particles {c.Particles}, sky {(c.Sky == "" ? "off" : c.Sky)}, {count} decoration(s)";
    }

    private void OnSet(WFPlayer player, string[] args)
    {
        lock (gate)
        {
            if (args.Length == 0)
            {
                SendPlayerChatMessage(player, $"Themes: {string.Join(", ", ThemeNames.Skip(1))}. Options: dates, snowfall (on/off), snow_cover (on/off), particles ({string.Join("/", ParticleNames)}), sky (a color like e9eef2, or off). Use !mapset <theme> to see one, !mapset <theme> <option> <value> to change it.");
                return;
            }
            string theme = NormalizeTheme(args[0]);
            if (!configs.ContainsKey(theme))
            {
                SendPlayerChatMessage(player, $"There is no theme '{args[0]}'. Themes: {string.Join(", ", ThemeNames.Skip(1))}.");
                return;
            }
            if (args.Length == 1)
            {
                SendPlayerChatMessage(player, DescribeConfig(theme));
                return;
            }
            string option = args[1].Trim().ToLowerInvariant().Replace("-", "_");
            if (option == "snow") option = "snowfall";
            if (option == "cover" || option == "snowcover") option = "snow_cover";
            if (Array.IndexOf(OptionNames, option) < 0)
            {
                SendPlayerChatMessage(player, $"Options: {string.Join(", ", OptionNames)}.");
                return;
            }
            string value = string.Join(" ", args.Skip(2)).Trim();
            if (value == "")
            {
                SendPlayerChatMessage(player, DescribeConfig(theme));
                return;
            }
            if (!TrySetOption(configs[theme], option, value, out string error))
            {
                SendPlayerChatMessage(player, error);
                return;
            }
            string before = shownTheme;
            SaveFile();
            shownTheme = PickTheme(DateTime.Now);
            Changed();
            SendPlayerChatMessage(player, DescribeConfig(theme) + (shownTheme != before ? $". Now showing {shownTheme}." : "."));
            Log($"Map Themes: {player.Username} set {theme} {option} = {value}.");
        }
    }

    // changes one option of a theme; error says what is wrong
    private static bool TrySetOption(ThemeConfig c, string option, string value, out string error)
    {
        error = "";
        string v = value.Trim().ToLowerInvariant();
        switch (option)
        {
            case "dates":
                if (v is "none" or "never" or "off" or "-")
                {
                    c.Dates = "";
                    return true;
                }
                if (!TryParseRanges(v, DateTime.Now.Year, out _))
                {
                    error = "Dates look like 12-01 to 01-06 (month-day, both days count). Several ranges go with commas, and easter-14 to easter+1 follows Easter. Use none for never.";
                    return false;
                }
                c.Dates = v;
                return true;
            case "snowfall":
            case "snow_cover":
                if (v is not ("on" or "off" or "yes" or "no" or "true" or "false"))
                {
                    error = $"{option} is on or off.";
                    return false;
                }
                bool on = v is "on" or "yes" or "true";
                if (option == "snowfall") c.Snowfall = on; else c.SnowCover = on;
                return true;
            case "particles":
                if (Array.IndexOf(ParticleNames, v) < 0)
                {
                    error = $"particles is one of: {string.Join(", ", ParticleNames)}.";
                    return false;
                }
                c.Particles = v;
                return true;
            case "sky":
                if (v is "off" or "none" or "default")
                {
                    c.Sky = "";
                    return true;
                }
                v = v.TrimStart('#');
                if (v.Length != 6 || !v.All(Uri.IsHexDigit))
                {
                    error = "sky is a color of 6 hex digits like e9eef2, or off for the game's own sky.";
                    return false;
                }
                c.Sky = v;
                return true;
        }
        error = "Unknown option.";
        return false;
    }

    private void OnAdd(WFPlayer player, string[] args)
    {
        if (args.Length == 0 || !KindByName.TryGetValue(args[0].Trim().ToLowerInvariant(), out var kind))
        {
            SendPlayerChatMessage(player, $"Usage: !mapadd <kind> [size %, 25-300]. Kinds: {KindList}");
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
                SendPlayerChatMessage(player, "No theme is on. Turn one on first, like !maptheme christmas (or !maptheme auto).");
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
            string cfg = shownTheme == "off" ? "" : " " + DescribeConfig(shownTheme) + ".";
            SendPlayerChatMessage(player, $"Map theme {shownTheme} (setting: {themeSetting}): {counts}. Fireworks launchers: {launchers}. HUD players: {listeners.Count}.{cfg}");
        }
    }

    private void OnSnow(WFPlayer player, string[] args)
    {
        lock (gate)
        {
            if (shownTheme == "off")
            {
                SendPlayerChatMessage(player, "No theme is on, so there is no snow blanket. Use !mapset <theme> snow_cover on|off to set one theme's.");
                return;
            }
            ThemeConfig cfg = ShownConfig;
            string wanted = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "";
            if (wanted != "on" && wanted != "off")
            {
                SendPlayerChatMessage(player, $"The snow blanket of {shownTheme} is {(cfg.SnowCover ? "on" : "off")}. Use !mapsnow on or !mapsnow off.");
                return;
            }
            cfg.SnowCover = wanted == "on";
            SaveFile();
            Changed();
            SendPlayerChatMessage(player, cfg.SnowCover
                ? $"Snow blanket on in {shownTheme}: every surface that faces up gets snow."
                : $"Snow blanket off in {shownTheme}.");
            Log($"Map Themes: {player.Username} turned the {shownTheme} snow blanket {wanted}.");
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
        // of the themes whose dates include today the one with the shortest range wins (so new years beats christmas
        // and halloween beats fall); the same length: the earlier in the theme list
        string best = "off";
        int bestSpan = int.MaxValue;
        foreach (string name in ThemeNames.Skip(1))
        {
            if (!configs.TryGetValue(name, out ThemeConfig? c) || !TryParseRanges(c.Dates, today.Year, out var ranges))
                continue;
            int now = today.Month * 100 + today.Day;
            foreach (var (lo, hi) in ranges)
            {
                bool inside = lo <= hi ? now >= lo && now <= hi : now >= lo || now <= hi;
                int span = SpanDays(lo, hi);
                if (inside && span < bestSpan)
                {
                    best = name;
                    bestSpan = span;
                }
            }
        }
        return best;
    }

    private static readonly int[] DaysBefore = { 0, 0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334 };

    private static int SpanDays(int lo, int hi)
    {
        int a = DaysBefore[lo / 100] + lo % 100;
        int b = DaysBefore[hi / 100] + hi % 100;
        return b >= a ? b - a + 1 : 365 - a + b + 1;
    }

    // "12-01 to 01-06" (month-day, both days count; may wrap over the new year), several ranges separated by commas,
    // and easter, easter-14, easter+1 for a day that follows Easter. Empty = never; unreadable = false.
    private static bool TryParseRanges(string text, int year, out List<(int From, int To)> ranges)
    {
        ranges = new List<(int, int)>();
        if (string.IsNullOrWhiteSpace(text))
            return true;
        foreach (string part in text.ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] ends = part.Split(" to ", StringSplitOptions.TrimEntries);
            if (ends.Length != 2 || !TryMonthDay(ends[0], year, out int lo) || !TryMonthDay(ends[1], year, out int hi))
                return false;
            ranges.Add((lo, hi));
        }
        return true;
    }

    private static bool TryMonthDay(string text, int year, out int value)
    {
        value = 0;
        text = text.Trim();
        if (text.StartsWith("easter"))
        {
            string rest = text.Substring(6).Trim();
            int offset = 0;
            if (rest != "" && (!int.TryParse(rest, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out offset) || Math.Abs(offset) > 120))
                return false;
            DateTime day = EasterSunday(year).AddDays(offset);
            value = day.Month * 100 + day.Day;
            return true;
        }
        string[] bits = text.Split('-');
        if (bits.Length != 2 || !int.TryParse(bits[0], out int m) || !int.TryParse(bits[1], out int d))
            return false;
        if (m < 1 || m > 12 || d < 1 || d > 31)
            return false;
        value = m * 100 + d;
        return true;
    }

    // the Western (Gregorian) Easter Sunday
    private static DateTime EasterSunday(int y)
    {
        int a = y % 19, b = y / 100, c = y % 100, d = b / 4, e = b % 4, f = (b + 8) / 25, g = (b - f + 1) / 3;
        int h = (19 * a + b - d - g + 15) % 30, i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7;
        int m = (a + 11 * h + 22 * l) / 451;
        int month = (h + l - 7 * m + 114) / 31, day = (h + l - 7 * m + 114) % 31 + 1;
        return new DateTime(y, month, day);
    }

    // ---- mapthemes.txt ----

    private void LoadFile()
    {
        var list = new List<Decoration>();
        var loadedAway = new List<Decoration>();
        var loadedGrids = new Dictionary<string, GridShow>(StringComparer.OrdinalIgnoreCase);
        string setting = "auto";
        var loaded = NewConfigs();
        string? legacyXmas = null, legacyWinter = null;
        var keysSeen = new HashSet<string>();
        bool fileHasKey(string k) => keysSeen.Contains(k);
        bool? legacyCover = null;
        string? section = null; // the [theme] heading we are under (null before the first one)
        string? gridName = null; // the [show NAME] section we are in, and its lines
        Dictionary<string, string>? gk = null;
        void flushGrid()
        {
            if (gridName != null && gk != null && gk.TryGetValue("center", out string? ct))
            {
                string[] c = ct.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (c.Length == 3 && TryFloat(c[0], out float cx) && TryFloat(c[1], out float cy) && TryFloat(c[2], out float cz) && loadedGrids.Count < MaxGrids)
                    loadedGrids[gridName] = new GridShow { Name = gridName, Cx = cx, Cy = cy, Cz = cz };
            }
            gridName = null;
            gk = null;
        }
        Dictionary<string, string>? lk = null; // the named lines of the [launcher N] section we are in
        int lid = 0;
        void flushLauncher()
        {
            if (lk == null)
                return;
            string[] pos = lk.TryGetValue("position", out string? pt) ? pt.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
            bool isAway = lk.TryGetValue("put_away", out string? pa) && IsYes(pa) && lk.ContainsKey("layout");
            if (pos.Length == 3 && TryFloat(pos[0], out float px) && TryFloat(pos[1], out float py) && TryFloat(pos[2], out float pz)
                && (isAway || list.Count(d => d.Theme == LauncherTheme) < MaxLaunchers))
            {
                int rot = lk.TryGetValue("rotation", out string? rt) && int.TryParse(rt, out int rr) ? ((rr % 360) + 360) % 360 : 0;
                int size = lk.TryGetValue("scale", out string? st) && int.TryParse(st, out int ss) ? Math.Clamp(ss, 25, 300) : 100;
                (isAway ? loadedAway : list).Add(new Decoration { Theme = LauncherTheme, Kind = LauncherKind, X = px, Y = py, Z = pz, Rot = rot, Size = size, Id = lid, Settings = SettingsFromReadable(lk, DefaultFireworkSettings),
                    Layout = lk.TryGetValue("layout", out string? ly) ? CleanPresetName(ly) : "", OnGround = lk.TryGetValue("on_ground", out string? og) && IsYes(og) });
            }
            lk = null;
        }
        try
        {
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line == "" || line.StartsWith("#"))
                    continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    string head = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                    flushLauncher();
                    flushGrid();
                    if (head.StartsWith("show ") || head.StartsWith("show:"))
                    {
                        gridName = CleanPresetName(line.Substring(1, line.Length - 2).Trim().Substring(5)); // with its capitals
                        gk = new Dictionary<string, string>();
                        section = "";
                        continue;
                    }
                    if (head.StartsWith("launcher") && head != LauncherTheme)
                    {
                        lk = new Dictionary<string, string>();
                        lid = int.TryParse(head.Substring(8).Trim(), out int hid) && hid > 0 ? hid : 0;
                        section = "";
                        continue;
                    }
                    section = head == LauncherTheme ? LauncherTheme : NormalizeTheme(head);
                    if (section != LauncherTheme && !loaded.ContainsKey(section))
                        section = ""; // an unknown heading: its lines are ignored
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq > 0)
                {
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string value = line.Substring(eq + 1).Trim();
                    if (lk != null)
                    {
                        lk[key.Replace("-", "_").Replace(" ", "_")] = value;
                        continue;
                    }
                    if (gk != null)
                    {
                        gk[key] = value;
                        continue;
                    }
                    if (section != null && !key.Contains('.'))
                    {
                        // inside a [theme] section the option names are short: dates = ...
                        if (section != "" && section != LauncherTheme)
                        {
                            string opt = key.Replace("-", "_");
                            TrySetOption(loaded[section], opt, value, out _);
                            keysSeen.Add(section + "." + opt);
                        }
                        continue;
                    }
                    if (key.Contains('.'))
                    {
                        string[] kk = key.Split('.', 2);
                        keysSeen.Add(NormalizeTheme(kk[0]) + "." + kk[1].Trim().Replace("-", "_"));
                    }
                    if (key == "theme")
                    {
                        string t = value.ToLowerInvariant();
                        if (t != "auto" && t != "off")
                            t = NormalizeTheme(t);
                        setting = t == "auto" || Array.IndexOf(ThemeNames, t) >= 0 ? t : "auto";
                    }
                    else if (key == "christmas_dates")
                        legacyXmas = value;
                    else if (key == "winter_dates")
                        legacyWinter = value;
                    else if (key == "snow_cover")
                        legacyCover = value.ToLowerInvariant() is not ("off" or "no" or "false" or "0");
                    else if (key.Contains('.'))
                    {
                        // <theme>.<option> = value
                        string[] kv = key.Split('.', 2);
                        string th = NormalizeTheme(kv[0]);
                        if (loaded.TryGetValue(th, out ThemeConfig? cfg))
                            TrySetOption(cfg, kv[1].Trim().Replace("-", "_"), value, out _);
                    }
                    continue;
                }
                // a decoration: theme kind x y z rotation size
                // (launchers: fireworks launcher x y z rotation size id settings)
                string[] f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (section != null && section != "" && f.Length > 0 && KindByName.ContainsKey(f[0].ToLowerInvariant()))
                    f = new[] { section }.Concat(f).ToArray(); // under a heading the theme is left out: kind x y z rot size id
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
            flushLauncher();
            flushGrid();
        }
        catch (Exception e)
        {
            Log($"Map Themes: could not read {FileName}: {e.Message}");
            return; // keep what we had
        }
        // every decoration gets a stable id (missing or repeated ones get new numbers)
        var seen = new HashSet<int>();
        int top = list.Concat(loadedAway).Select(d => d.Id).DefaultIfEmpty(0).Max();
        foreach (Decoration d in list.Concat(loadedAway))
        {
            if (d.Id <= 0 || !seen.Add(d.Id))
            {
                d.Id = ++top;
                seen.Add(d.Id);
            }
        }
        // files from before the themes had their own options
        if (legacyXmas != null && !fileHasKey("christmas.dates")) loaded["christmas"].Dates = legacyXmas;
        if (legacyWinter != null && !fileHasKey("winter.dates")) loaded["winter"].Dates = legacyWinter;
        if (legacyCover != null)
        {
            if (!fileHasKey("winter.snow_cover")) loaded["winter"].SnowCover = legacyCover.Value;
            if (!fileHasKey("christmas.snow_cover")) loaded["christmas"].SnowCover = legacyCover.Value;
        }
        decorations.Clear();
        decorations.AddRange(list);
        away.Clear();
        away.AddRange(loadedAway);
        grids.Clear();
        foreach (var pair in loadedGrids)
            grids[pair.Key] = pair.Value;
        themeSetting = setting;
        configs = loaded;
        shownTheme = PickTheme(DateTime.Now);
        loadedWriteTime = File.GetLastWriteTimeUtc(path);
    }

    private static bool IsYes(string text) => text.Trim().ToLowerInvariant() is "yes" or "on" or "true" or "1";

    private static bool TryFloat(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private void SaveFile()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Map Themes: seasonal decorations, snow and particles shown by the Wolfpark HUD.");
        sb.AppendLine("# You can edit this file; the server reads it again about 10 s after you save it. In game: !maptheme, !mapset, !mapadd.");
        sb.AppendLine("#");
        sb.AppendLine("# theme = off, auto (picks by the dates; if several match today the shortest range wins) or one of:");
        sb.AppendLine("#   " + string.Join(", ", ThemeNames.Skip(1)));
        sb.AppendLine("#");
        sb.AppendLine("# Each theme below is its own [section] with the same options:");
        sb.AppendLine("#   dates       month-day ranges, both days count: 12-01 to 01-06 (may wrap the new year). Several with commas.");
        sb.AppendLine("#               easter, easter-14, easter+1 follow Easter. Leave empty for never.");
        sb.AppendLine("#   snowfall    on or off, falling snow");
        sb.AppendLine("#   snow_cover  on or off, snow on every surface that faces up");
        sb.AppendLine("#   particles   " + string.Join(", ", ParticleNames));
        sb.AppendLine("#   sky         a color like e9eef2, or off for the game's own sky");
        sb.AppendLine("# and its decorations, one per line:  kind x y z rotation size% id");
        sb.AppendLine("#   kinds: " + KindList + " (any kind can go in any theme)");
        sb.AppendLine("# Each fireworks launcher is its own [launcher N] section at the end (shown in every theme): position, rotation, scale in %");
        sb.AppendLine("# and the firework settings, which are also set in game with L. What the named lines mean is listed in fireworkpresets.txt.");
        sb.AppendLine();
        sb.AppendLine($"theme = {themeSetting}");
        string deco(Decoration d) => string.Join(" ",
            KindNames[d.Kind],
            d.X.ToString("0.00", CultureInfo.InvariantCulture),
            d.Y.ToString("0.00", CultureInfo.InvariantCulture),
            d.Z.ToString("0.00", CultureInfo.InvariantCulture),
            d.Rot.ToString(CultureInfo.InvariantCulture),
            d.Size.ToString(CultureInfo.InvariantCulture),
            d.Id.ToString(CultureInfo.InvariantCulture))
            + (d.IsLauncher ? " " + d.Settings : "");
        foreach (string name in ThemeNames.Skip(1))
        {
            ThemeConfig c = configs[name];
            sb.AppendLine();
            sb.AppendLine("# ----------------------------------------");
            sb.AppendLine($"[{name}]");
            sb.AppendLine($"dates = {c.Dates}");
            sb.AppendLine($"snowfall = {(c.Snowfall ? "on" : "off")}");
            sb.AppendLine($"snow_cover = {(c.SnowCover ? "on" : "off")}");
            sb.AppendLine($"particles = {c.Particles}");
            sb.AppendLine($"sky = {(c.Sky == "" ? "off" : c.Sky)}");
            foreach (Decoration d in decorations.Where(x => x.Theme == name))
                sb.AppendLine(deco(d));
        }
        sb.AppendLine();
        foreach (GridShow g in grids.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("# ----------------------------------------");
            sb.AppendLine($"[show {g.Name}]");
            sb.AppendLine("# the middle of the grid; launchers of this show stand on its grid squares");
            sb.AppendLine($"center = {g.Cx.ToString("0.00", CultureInfo.InvariantCulture)} {g.Cy.ToString("0.00", CultureInfo.InvariantCulture)} {g.Cz.ToString("0.00", CultureInfo.InvariantCulture)}");
        }
        foreach (Decoration d in decorations.Where(x => x.Theme == LauncherTheme).Concat(away))
        {
            sb.AppendLine();
            sb.AppendLine("# ----------------------------------------");
            sb.AppendLine($"[launcher {d.Id}]");
            if (d.Layout != "")
            {
                sb.AppendLine($"layout = {d.Layout}");
                if (d.OnGround)
                    sb.AppendLine("on_ground = yes");
                if (away.Contains(d))
                    sb.AppendLine("put_away = yes");
            }
            sb.AppendLine($"position = {d.X.ToString("0.00", CultureInfo.InvariantCulture)} {d.Y.ToString("0.00", CultureInfo.InvariantCulture)} {d.Z.ToString("0.00", CultureInfo.InvariantCulture)}");
            sb.AppendLine($"rotation = {d.Rot.ToString(CultureInfo.InvariantCulture)}");
            sb.AppendLine($"scale = {d.Size.ToString(CultureInfo.InvariantCulture)}");
            foreach (string line in ReadableLines(d.Settings))
                sb.AppendLine(line);
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, sb.ToString());
        File.Move(tmp, path, true);
        loadedWriteTime = File.GetLastWriteTimeUtc(path); // our own write needs no reload
    }
}
