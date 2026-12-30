using System.Globalization;
using System.Text;
using Cove.Server;
using Cove.Server.Actor;
using Cove.Server.Plugins;

/// <summary>
/// Saved firework configurations and the readable form of a launcher's settings.
///
/// fireworkpresets.txt keeps every saved configuration as its own [name] section with named lines (height = 32, shape = heart ...).
/// The Wolfpark HUD's launcher menu works with them through the hidden !fwpreset command:
///     !fwpreset list | save &lt;name&gt; &lt;settings&gt; | delete &lt;name&gt;
/// and gets the list back as chat lines to that player only:   wpq:&lt;part&gt;:&lt;parts&gt;:&lt;name&gt;=&lt;settings&gt;;&lt;name&gt;=&lt;settings&gt;...
/// (a name is letters, digits, _ and -, at most 24 characters; spaces become _).
/// The same named lines are used for each launcher in mapthemes.txt.
/// </summary>
public partial class MapThemes
{
    private const string PresetFileName = "fireworkpresets.txt";
    private const int MaxPresets = 30;
    private const int MaxPresetName = 24;

    private static readonly string[] ShapeNames =
    {
        "peony", "ring", "willow", "palm", "heart", "star", "crossette",
        "a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l", "m", "n", "o", "p", "q", "r", "s", "t", "u", "v", "w", "x", "y", "z",
        "wolf", "raccoon", "panda",
    };
    private static readonly string[] ColorModeNames = { "one", "two", "rainbow", "random" };
    private static readonly string[] ShapeModeNames = { "one", "in_turn", "random" };
    private static readonly (string Name, long Bit)[] EffectNames =
    {
        ("crackle", 1), ("glitter_trail", 2), ("strobe", 4), ("flash", 8), ("whistle", 16), ("falling_glitter", 32),
    };

    private readonly Dictionary<string, string> presets = new(StringComparer.OrdinalIgnoreCase); // name -> settings
    private string presetPath = "";
    private DateTime presetWriteTime;
    private long nextPresetCheck;

    private void InitPresets()
    {
        presetPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, PresetFileName);
        lock (gate)
        {
            if (!File.Exists(presetPath))
                SavePresets();
            LoadPresets();
        }
        RegisterCommand("fwpreset", (player, args) => Safe(player, () => OnPreset(player, args)));
        SetCommandDescription("fwpreset", "Used by the Wolfpark HUD's launcher menu: saved firework configurations (list, save, delete)");
        SetCommandAccess("fwpreset", CommandAccess.Admin);
        try
        {
            CoveServer.AddQuietCommand("fwpreset");
        }
        catch (Exception) { }
    }

    // called every tick from onUpdate while holding gate
    private void CheckPresetFile(long now)
    {
        if (now < nextPresetCheck)
            return;
        nextPresetCheck = now + 10_000;
        if (File.Exists(presetPath) && File.GetLastWriteTimeUtc(presetPath) != presetWriteTime)
        {
            LoadPresets();
            Log($"Map Themes: reloaded {PresetFileName}.");
        }
    }

    private static string CleanPresetName(string text)
    {
        var sb = new StringBuilder();
        foreach (char c in (text ?? "").Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')
                sb.Append(c);
            else if (c == ' ')
                sb.Append('_');
        }
        string name = sb.ToString();
        return name.Length > MaxPresetName ? name.Substring(0, MaxPresetName) : name;
    }

    // ---- the file ----

    private void LoadPresets()
    {
        var loaded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string? name = null;
            var keys = new Dictionary<string, string>();
            void flush()
            {
                if (name != null && name != "" && loaded.Count < MaxPresets)
                    loaded[name] = SettingsFromReadable(keys, DefaultFireworkSettings);
                keys = new Dictionary<string, string>();
            }
            foreach (string raw in File.ReadAllLines(presetPath))
            {
                string line = raw.Trim();
                if (line == "" || line.StartsWith("#"))
                    continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    flush();
                    name = CleanPresetName(line.Substring(1, line.Length - 2));
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq > 0 && name != null)
                    keys[line.Substring(0, eq).Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_")] = line.Substring(eq + 1).Trim();
            }
            flush();
        }
        catch (Exception e)
        {
            Log($"Map Themes: could not read {PresetFileName}: {e.Message}");
            return;
        }
        presets.Clear();
        foreach (var pair in loaded)
            presets[pair.Key] = pair.Value;
        presetWriteTime = File.GetLastWriteTimeUtc(presetPath);
    }

    private void SavePresets()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Saved firework configurations. Each [name] is one configuration; save them in the launcher menu in game");
        sb.AppendLine("# (Wolfpark HUD: stand at a launcher, press L) or edit them here. The file is read again about 10 s after you save it.");
        sb.AppendLine("# Any line you leave out uses its default. Names: letters, digits, _ and -.");
        sb.AppendLine("#");
        foreach (string line in ReadableHelp())
            sb.AppendLine("#   " + line);
        foreach (var pair in presets.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("# ----------------------------------------");
            sb.AppendLine($"[{pair.Key}]");
            foreach (string line in ReadableLines(pair.Value))
                sb.AppendLine(line);
        }
        string tmp = presetPath + ".tmp";
        File.WriteAllText(tmp, sb.ToString());
        File.Move(tmp, presetPath, true);
        presetWriteTime = File.GetLastWriteTimeUtc(presetPath);
    }

    // ---- the command and the list the HUD gets ----

    private void OnPreset(WFPlayer player, string[] args)
    {
        string action = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        string reply = "";
        lock (gate)
        {
            if (action == "save" && args.Length >= 3)
            {
                string name = CleanPresetName(args[1]);
                if (name == "")
                    reply = "That name has no usable letters or digits.";
                else if (!presets.ContainsKey(name) && presets.Count >= MaxPresets)
                    reply = $"There are already {MaxPresets} saved configurations: delete one first.";
                else
                {
                    presets[name] = CleanFireworkSettings(args[2].Trim());
                    SavePresets();
                    Log($"Map Themes: {player.Username} saved the firework configuration '{name}'.");
                }
            }
            else if (action == "delete" && args.Length >= 2)
            {
                string name = CleanPresetName(args[1]);
                if (presets.Remove(name))
                {
                    SavePresets();
                    Log($"Map Themes: {player.Username} deleted the firework configuration '{name}'.");
                }
                else
                    reply = $"There is no saved configuration '{name}'.";
            }
        }
        if (reply != "")
            SendPlayerChatMessage(player, reply);
        SendPresetList(player);
    }

    // at most about 8 lines for 30 saved configurations: well under the game's chat cap
    private void SendPresetList(WFPlayer player)
    {
        var entries = new List<string>();
        lock (gate)
        {
            foreach (var pair in presets.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                entries.Add(pair.Key + "=" + pair.Value);
        }
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (string e in entries)
        {
            if (current.Length > 0 && current.Length + e.Length + 1 > 360)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            if (current.Length > 0)
                current.Append(';');
            current.Append(e);
        }
        if (current.Length > 0 || parts.Count == 0)
            parts.Add(current.ToString());
        for (int i = 0; i < parts.Count; i++)
            SendPlayerChatMessage(player, $"wpq:{i + 1}:{parts.Count}:{parts[i]}");
    }

    // ---- readable settings ----

    private static IEnumerable<string> ReadableHelp()
    {
        yield return "height        meters the rocket climbs, 8-90";
        yield return "radius        burst radius in meters, 2-30";
        yield return "shape         " + string.Join(", ", ShapeNames.Take(7)) + ", a-z, " + string.Join(", ", ShapeNames.Skip(33));
        yield return "color         0-1000 on the color slider (under 60 is white, then the hues)";
        yield return "color_mode    " + string.Join(", ", ColorModeNames) + " (two uses color and color2)";
        yield return "color2        0-1000";
        yield return "effects       " + string.Join(", ", EffectNames.Select(e => e.Name)) + ", or none (several with commas)";
        yield return "rockets       rockets per volley, 1-8";
        yield return "spread        degrees the rockets of a volley lean apart, 0-45";
        yield return "repeats       number of volleys, 1-60";
        yield return "interval      seconds between volleys, 0.2-10";
        yield return "delay         seconds before the launcher starts in a show, 0-3600";
        yield return "sparks        sparks per burst, 20-400";
        yield return "burst         seconds a burst lasts, 0.8-6";
        yield return "joins_shows   on or off: takes part in !fireworks and bought shows";
        yield return "shape_mode    " + string.Join(", ", ShapeModeNames) + " (in_turn and random pick from the shapes list)";
        yield return "shapes        the shapes to pick from, with commas (empty = any)";
    }

    private static string Seconds(long tenths) => (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>The named lines for a settings text.</summary>
    private static List<string> ReadableLines(string settings)
    {
        long v(string n) => SettingValue(settings, n);
        long effects = v("effects");
        var fx = new List<string>();
        foreach (var e in EffectNames)
            if ((effects & e.Bit) != 0)
                fx.Add(e.Name);
        for (int bit = 0; bit < 16; bit++)
        {
            long b = 1L << bit;
            if ((effects & b) != 0 && !EffectNames.Any(e => e.Bit == b))
                fx.Add("bit" + b.ToString(CultureInfo.InvariantCulture));
        }
        long set = v("shapeset");
        var shapes = new List<string>();
        for (int i = 0; i < ShapeNames.Length; i++)
            if ((set & (1L << i)) != 0)
                shapes.Add(ShapeNames[i]);
        string pick(string[] names, long i) => i >= 0 && i < names.Length ? names[i] : names[0];
        return new List<string>
        {
            "height = " + v("height"),
            "radius = " + v("size"),
            "shape = " + pick(ShapeNames, v("shape")),
            "color = " + v("color"),
            "color_mode = " + pick(ColorModeNames, v("colormode")),
            "color2 = " + v("color2"),
            "effects = " + (fx.Count == 0 ? "none" : string.Join(", ", fx)),
            "rockets = " + v("rockets"),
            "spread = " + v("spread"),
            "repeats = " + v("repeats"),
            "interval = " + Seconds(v("interval")),
            "delay = " + Seconds(v("delay")),
            "sparks = " + v("sparks"),
            "burst = " + Seconds(v("burst")),
            "joins_shows = " + (v("inshows") == 1 ? "on" : "off"),
            "shape_mode = " + pick(ShapeModeNames, v("shapemode")),
            "shapes = " + string.Join(", ", shapes),
        };
    }

    private static readonly HashSet<string> ReadableKeys = new()
    {
        "height", "radius", "shape", "color", "color_mode", "color2", "effects", "rockets", "spread", "repeats", "interval",
        "delay", "sparks", "burst", "joins_shows", "shape_mode", "shapes",
    };

    /// <summary>A settings text from named lines (lowercase keys); lines that are missing or unreadable keep the value in 'start'.</summary>
    private static string SettingsFromReadable(Dictionary<string, string> kv, string start)
    {
        string[] parts = CleanFireworkSettings(start).Split('.');
        long[] values = parts.Select(p => long.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        void put(string field, long value)
        {
            int i = Array.FindIndex(FireworkFields, f => f.Name == field);
            if (i >= 0)
                values[i] = value;
        }
        bool number(string key, out double x)
        {
            x = 0;
            return kv.TryGetValue(key, out string? t) && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out x) && double.IsFinite(x);
        }
        bool whole(string key, string field)
        {
            if (!number(key, out double x))
                return false;
            put(field, (long)Math.Round(x));
            return true;
        }
        bool tenths(string key, string field)
        {
            if (!number(key, out double x))
                return false;
            put(field, (long)Math.Round(x * 10.0));
            return true;
        }
        int named(string[] names, string text)
        {
            text = text.Trim().ToLowerInvariant().Replace(" ", "_").Replace("-", "_");
            int i = Array.IndexOf(names, text);
            return i >= 0 ? i : (int.TryParse(text, out int n) && n >= 0 && n < names.Length ? n : -1);
        }
        whole("height", "height");
        whole("radius", "size");
        whole("color", "color");
        whole("color2", "color2");
        whole("rockets", "rockets");
        whole("spread", "spread");
        whole("repeats", "repeats");
        whole("sparks", "sparks");
        tenths("interval", "interval");
        tenths("delay", "delay");
        tenths("burst", "burst");
        if (kv.TryGetValue("shape", out string? sh) && named(ShapeNames, sh) is int si && si >= 0)
            put("shape", si);
        if (kv.TryGetValue("color_mode", out string? cm) && named(ColorModeNames, cm) is int ci && ci >= 0)
            put("colormode", ci);
        if (kv.TryGetValue("shape_mode", out string? sm) && named(ShapeModeNames, sm) is int mi && mi >= 0)
            put("shapemode", mi);
        if (kv.TryGetValue("joins_shows", out string? js))
            put("inshows", js.Trim().ToLowerInvariant() is "off" or "no" or "false" or "0" ? 0 : 1);
        if (kv.TryGetValue("effects", out string? ef))
        {
            long bits = 0;
            foreach (string tokenRaw in ef.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string token = tokenRaw.ToLowerInvariant().Replace(" ", "_").Replace("-", "_");
                var known = EffectNames.FirstOrDefault(e => e.Name == token || e.Name.Replace("_", "") == token.Replace("_", ""));
                if (known.Name != null)
                    bits |= known.Bit;
                else if (token.StartsWith("bit") && long.TryParse(token.Substring(3), out long b) && b > 0 && (b & (b - 1)) == 0)
                    bits |= b;
            }
            put("effects", bits);
        }
        if (kv.TryGetValue("shapes", out string? sl))
        {
            long set = 0;
            foreach (string token in sl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int i = named(ShapeNames, token);
                if (i >= 0)
                    set |= 1L << i;
            }
            put("shapeset", set);
        }
        return CleanFireworkSettings(string.Join(".", values.Select(x => x.ToString(CultureInfo.InvariantCulture))));
    }
}
