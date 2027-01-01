using System.Globalization;
using System.Text;
using Cove.Server;
using Cove.Server.Actor;
using Cove.Server.Plugins;

/// <summary>
/// Firework layouts: a name, a center (its grid, see MapThemes.Grid.cs) and up to 100 launchers. There is one list of them, for
/// the Wolfpark HUD's Show Manager and its launcher menu alike.
///
/// A layout is shown or hidden. Shown: its launchers stand on the map (decorations with its name as their Layout, kept in
/// mapthemes.txt) and can be changed there. Those changes only become part of the layout when it is saved; until then it has
/// "unsaved changes" and can go back to the last save. Hidden: nothing of it is on the map, only the saved version exists.
///
/// fireworklayouts.txt keeps every layout: a [name] section (center, on_map) and a [name / launcher N] section per saved launcher.
/// Files from before the two kinds of layouts became one (no "version = 2") are converted once; the old file is kept as
/// fireworklayouts-old.txt.
///
/// Hidden command:  !fwlayout list | save NAME | saveas NEW [NAME] | show NAME | hide NAME [save|discard] | revert NAME | delete NAME
/// The answer to the HUD is the list (wpg: lines, see SendGridList).
/// </summary>
public partial class MapThemes
{
    private const string LayoutFileName = "fireworklayouts.txt";
    private const string OldLayoutFileName = "fireworklayouts-old.txt";

    private string layoutPath = "";
    private DateTime layoutWriteTime;
    private long nextLayoutCheck;
    private bool layoutsReady;

    // from a mapthemes.txt of before the conversion: the [show NAME] centers and the launchers that were put away
    private readonly Dictionary<string, GridShow> legacyGrids = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Decoration> legacyAway = new();

    private void InitLayouts()
    {
        layoutPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, LayoutFileName);
        lock (gate)
        {
            LoadLayouts();
            layoutsReady = true;
        }
        RegisterCommand("fwlayout", (player, args) => Safe(player, () => OnLayout(player, args)));
        SetCommandDescription("fwlayout", "Firework layouts: !fwlayout list, save, saveas, show, hide, revert or delete, then the name");
        SetCommandAccess("fwlayout", CommandAccess.Admin);
        try
        {
            CoveServer.AddQuietCommand("fwlayout");
        }
        catch (Exception) { }
    }

    private void CheckLayoutFile(long now)
    {
        if (now < nextLayoutCheck)
            return;
        nextLayoutCheck = now + 10_000;
        if (File.Exists(layoutPath) && File.GetLastWriteTimeUtc(layoutPath) != layoutWriteTime)
        {
            LoadLayouts();
            Log($"Map Themes: reloaded {LayoutFileName}.");
        }
    }

    // ---- small helpers ----

    private IEnumerable<Decoration> OnMap(string layout) => decorations.Where(d => In(d, layout));

    private List<Decoration> Loose() => decorations.Where(d => d.IsLauncher && d.Layout == "").ToList();

    private static Decoration Copy(Decoration d, string layout) => new()
    {
        Theme = LauncherTheme, Kind = LauncherKind, X = d.X, Y = d.Y, Z = d.Z, Rot = d.Rot, Size = d.Size, Id = d.Id, Settings = d.Settings,
        Layout = layout, OnGround = d.OnGround,
    };

    private static string Num(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    // everything that is saved of a launcher, as it is written to the files (its number doesn't count)
    private static string Fingerprint(Decoration d) => $"{Num(d.X)} {Num(d.Y)} {Num(d.Z)} {d.Rot} {d.Size} {d.OnGround} {d.Settings}";

    private static bool SameLaunchers(IEnumerable<Decoration> a, IEnumerable<Decoration> b) =>
        a.Select(Fingerprint).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(b.Select(Fingerprint).OrderBy(x => x, StringComparer.Ordinal));

    private bool Unsaved(GridShow g) => g.Shown && !SameLaunchers(OnMap(g.Name), g.Saved);

    // the launcher nearest to the middle of them: its place becomes the center of a layout that had none
    private static Decoration Middle(List<Decoration> list)
    {
        float x = list.Average(d => d.X), z = list.Average(d => d.Z);
        return list.OrderBy(d => (d.X - x) * (d.X - x) + (d.Z - z) * (d.Z - z)).First();
    }

    private static GridShow LayoutAround(string name, List<Decoration> list)
    {
        var made = new GridShow { Name = name };
        if (list.Count > 0)
        {
            Decoration mid = Middle(list);
            (made.Cx, made.Cy, made.Cz) = (mid.X, mid.Y, mid.Z);
        }
        return made;
    }

    // a launcher on the map always belongs to a layout that exists and is shown
    private void Reconcile()
    {
        foreach (var group in decorations.Where(d => d.IsLauncher && d.Layout != "").GroupBy(d => d.Layout, StringComparer.OrdinalIgnoreCase).ToList())
        {
            if (!grids.TryGetValue(group.Key, out GridShow? g))
            {
                g = LayoutAround(group.Key, group.ToList());
                if (legacyGrids.TryGetValue(group.Key, out GridShow? old))
                    (g.Cx, g.Cy, g.Cz) = (old.Cx, old.Cy, old.Cz);
                grids[g.Name] = g;
            }
            g.Shown = true;
        }
    }

    // ---- fireworklayouts.txt ----

    private void LoadLayouts()
    {
        var loaded = new Dictionary<string, GridShow>(StringComparer.OrdinalIgnoreCase);
        var centered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int version = 0;
        bool exists = File.Exists(layoutPath);
        try
        {
            string? name = null;
            bool isLauncher = false;
            int number = 0;
            Dictionary<string, string>? keys = null;
            void flush()
            {
                if (name == null || name == "" || keys == null)
                    return;
                if (!loaded.TryGetValue(name, out GridShow? g))
                    loaded[name] = g = new GridShow { Name = name, EverSaved = true };
                if (!isLauncher)
                {
                    if (keys.TryGetValue("center", out string? ct) && TryPoint(ct, out float cx, out float cy, out float cz))
                    {
                        (g.Cx, g.Cy, g.Cz) = (cx, cy, cz);
                        centered.Add(name);
                    }
                    g.Shown = keys.TryGetValue("on_map", out string? sh) && IsYes(sh);
                    g.EverSaved = !(keys.TryGetValue("saved", out string? es) && !IsYes(es));
                }
                else if (keys.TryGetValue("position", out string? pt) && TryPoint(pt, out float px, out float py, out float pz) && g.Saved.Count < MaxLaunchers)
                {
                    int rot = keys.TryGetValue("rotation", out string? rt) && int.TryParse(rt, out int rr) ? ((rr % 360) + 360) % 360 : 0;
                    int size = keys.TryGetValue("scale", out string? st) && int.TryParse(st, out int ss) ? Math.Clamp(ss, 25, 300) : 100;
                    var made = new Decoration
                    {
                        Theme = LauncherTheme, Kind = LauncherKind, X = px, Y = py, Z = pz, Rot = rot, Size = size, Id = number, Layout = name,
                        OnGround = keys.TryGetValue("on_ground", out string? og) && IsYes(og), Settings = SettingsFromReadable(keys, DefaultFireworkSettings),
                    };
                    // old files: the grid it stood on
                    if (keys.TryGetValue("show", out string? show) && keys.TryGetValue("show_center", out string? sc) && TryPoint(sc, out float gx, out float gy, out float gz))
                        made.SavedGrid = new GridShow { Name = CleanPresetName(show), Cx = gx, Cy = gy, Cz = gz };
                    g.Saved.Add(made);
                }
                keys = null;
            }
            foreach (string raw in exists ? File.ReadAllLines(layoutPath) : Array.Empty<string>())
            {
                string line = raw.Trim();
                if (line == "" || line.StartsWith("#"))
                    continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    flush();
                    string head = line.Substring(1, line.Length - 2);
                    int slash = head.IndexOf('/');
                    isLauncher = slash >= 0;
                    name = CleanPresetName(isLauncher ? head.Substring(0, slash) : head);
                    string digits = isLauncher ? new string(head.Substring(slash).Where(char.IsAsciiDigit).ToArray()) : "";
                    number = int.TryParse(digits, out int id) ? id : 0;
                    keys = new Dictionary<string, string>();
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
                string value = line.Substring(eq + 1).Trim();
                if (keys != null)
                    keys[key] = value;
                else if (key == "version")
                    int.TryParse(value, out version);
            }
            flush();
        }
        catch (Exception e)
        {
            Log($"Map Themes: could not read {LayoutFileName}: {e.Message}");
            KeepOldFile("fireworklayouts-unreadable.txt"); // the next save would write over it
            if (layoutsReady)
                return;
        }

        if (version >= 2)
        {
            grids.Clear();
            foreach (GridShow g in loaded.Values)
            {
                if (!centered.Contains(g.Name) && g.Saved.Count > 0)
                {
                    Decoration mid = Middle(g.Saved);
                    (g.Cx, g.Cy, g.Cz) = (mid.X, mid.Y, mid.Z);
                }
                grids[g.Name] = g;
            }
            Reconcile();
            layoutWriteTime = exists ? File.GetLastWriteTimeUtc(layoutPath) : default;
            return;
        }
        if (exists)
            KeepOldFile(OldLayoutFileName);
        ConvertOld(loaded.Values.ToList());
        SaveLayouts();
        SaveFile();
        if (grids.Count > 0)
            Log($"Map Themes: the firework layouts are now one list ({grids.Count}): {string.Join(", ", grids.Values.Select(g => g.Name + (g.Shown ? "" : " (hidden)")))}.");
    }

    private void KeepOldFile(string name)
    {
        try
        {
            File.Copy(layoutPath, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name), true);
        }
        catch (Exception e)
        {
            Log($"Map Themes: could not keep a copy of {LayoutFileName}: {e.Message}");
        }
    }

    private static bool TryPoint(string text, out float x, out float y, out float z)
    {
        x = y = z = 0;
        string[] p = text.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
        return p.Length == 3 && TryFloat(p[0], out x) && TryFloat(p[1], out y) && TryFloat(p[2], out z);
    }

    // Before, the Show Manager's layouts were always on the map and saved by themselves, and the launcher menu had copies of all
    // launchers ("saved layouts"). Both become layouts of the one list; nothing is thrown away.
    private void ConvertOld(List<GridShow> copies)
    {
        foreach (GridShow old in legacyGrids.Values)
        {
            if (!grids.ContainsKey(old.Name))
                grids[old.Name] = new GridShow { Name = old.Name, Cx = old.Cx, Cy = old.Cy, Cz = old.Cz };
        }
        Reconcile();
        foreach (GridShow g in grids.Values)
        {
            var stored = legacyAway.Where(d => In(d, g.Name)).ToList();
            var here = OnMap(g.Name).ToList();
            if (g.EverSaved)
                continue;
            g.Saved = here.Concat(stored).Select(d => Copy(d, g.Name)).ToList();
            g.EverSaved = true;
            g.Shown = here.Count > 0 || stored.Count == 0;
        }
        legacyAway.Clear();

        foreach (GridShow copy in copies)
        {
            if (copy.Saved.Count == 0)
                continue;
            string name = copy.Name;
            if (grids.TryGetValue(name, out GridShow? taken))
            {
                if (SameLaunchers(taken.Saved, copy.Saved))
                    continue;
                string root = name.Length > 18 ? name.Substring(0, 18) : name;
                name = root + "_old";
                for (int n = 2; grids.ContainsKey(name); n++)
                    name = root + "_old" + n;
            }
            GridShow made = LayoutAround(name, copy.Saved);
            GridShow? grid = copy.Saved[0].SavedGrid;
            if (grid != null && copy.Saved.All(d => d.SavedGrid != null && d.SavedGrid.Name == grid.Name && d.SavedGrid.Cx == grid.Cx && d.SavedGrid.Cz == grid.Cz))
                (made.Cx, made.Cy, made.Cz) = (grid.Cx, grid.Cy, grid.Cz);
            foreach (Decoration d in copy.Saved)
            {
                Decoration one = Copy(d, name);
                one.OnGround = d.SavedGrid == null || d.OnGround; // the ones without a grid stood on the ground
                made.Saved.Add(one);
            }
            made.EverSaved = true;
            grids[name] = made;
        }

        // a copy that was applied stands on the map as launchers without a layout: they are that layout
        while (true)
        {
            var loose = Loose();
            GridShow? best = null;
            var match = new List<(Decoration Here, Decoration Saved)>();
            foreach (GridShow g in grids.Values.Where(g => !g.Shown))
            {
                var left = loose.ToList();
                var pairs = new List<(Decoration, Decoration)>();
                foreach (Decoration s in g.Saved)
                {
                    Decoration? here = left.FirstOrDefault(d => Flat(d, s) < 0.15);
                    if (here == null)
                        continue;
                    left.Remove(here);
                    pairs.Add((here, s));
                }
                if (pairs.Count * 2 > g.Saved.Count && pairs.Count > match.Count)
                {
                    best = g;
                    match = pairs;
                }
            }
            if (best == null)
                break;
            foreach (var (here, saved) in match)
            {
                here.Layout = best.Name;
                here.OnGround = saved.OnGround;
            }
            best.Shown = true;
        }
    }

    private void SaveLayouts()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Firework layouts, made in game with the Wolfpark HUD (the Show Manager, or press L at a launcher).");
        sb.AppendLine("# Each layout has a [name] section: center = the middle of its grid, on_map = yes when it is shown on the map now.");
        sb.AppendLine("# Then a [name / launcher N] section for every launcher of its last save (up to 100): position = x y z, rotation, scale in %,");
        sb.AppendLine("# and the firework lines (height, radius, shape, color, effects ... listed in fireworkpresets.txt). Lines you leave out use the");
        sb.AppendLine("# defaults. Read again about 10 s after you save the file. For a layout that is on the map, use Undo changes in game to see it.");
        sb.AppendLine("version = 2");
        foreach (GridShow g in grids.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("# ========================================");
            sb.AppendLine($"# Layout {g.Name}: {g.Saved.Count} launcher(s)");
            sb.AppendLine($"[{g.Name}]");
            sb.AppendLine($"center = {Num(g.Cx)} {Num(g.Cy)} {Num(g.Cz)}");
            sb.AppendLine($"on_map = {(g.Shown ? "yes" : "no")}");
            if (!g.EverSaved)
                sb.AppendLine("saved = no");
            foreach (Decoration d in g.Saved)
            {
                sb.AppendLine();
                sb.AppendLine($"[{g.Name} / launcher {d.Id}]");
                sb.AppendLine($"position = {Num(d.X)} {Num(d.Y)} {Num(d.Z)}");
                if (d.OnGround)
                    sb.AppendLine("on_ground = yes");
                sb.AppendLine($"rotation = {d.Rot.ToString(CultureInfo.InvariantCulture)}");
                sb.AppendLine($"scale = {d.Size.ToString(CultureInfo.InvariantCulture)}");
                foreach (string l in ReadableLines(d.Settings))
                    sb.AppendLine(l);
            }
        }
        string tmp = layoutPath + ".tmp";
        File.WriteAllText(tmp, sb.ToString());
        File.Move(tmp, layoutPath, true);
        layoutWriteTime = File.GetLastWriteTimeUtc(layoutPath);
    }

    // ---- the command ----

    private void OnLayout(WFPlayer player, string[] args)
    {
        string action = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "list";
        string name = args.Length > 1 ? CleanPresetName(args[1]) : "";
        string more = args.Length > 2 ? args[2].Trim() : "";
        string reply = "";
        lock (gate)
        {
            if (action != "list")
            {
                reply = LayoutAction(player, action, name, more);
                SaveFile();
                SaveLayouts();
                Changed();
            }
        }
        if (reply != "")
            SendPlayerChatMessage(player, reply);
        SendGridList(player);
    }

    // one action on a layout (under the lock; the caller saves the files and sends the lists)
    private string LayoutAction(WFPlayer player, string action, string name, string more)
    {
        if (name == "")
            return "Usage: !fwlayout save, saveas, show, hide, revert or delete, then the name of the layout";
        grids.TryGetValue(name, out GridShow? g);
        if (action == "saveas")
            return SaveAs(player, name, CleanPresetName(more));
        if (g == null)
        {
            // typed by hand: a new name takes the launchers that are in no layout yet
            if (action == "save" && Loose().Count > 0)
                return SaveAs(player, name, "");
            return $"There is no layout '{name}'.";
        }
        switch (action)
        {
            case "save":
                if (!g.Shown)
                    return $"Layout '{g.Name}' is hidden, so there is nothing new to save.";
                KeepNow(g);
                Log($"Map Themes: {player.Username} saved the firework layout '{g.Name}' ({g.Saved.Count} launchers).");
                return $"Saved layout '{g.Name}' with {g.Saved.Count} launcher(s).";
            case "show":
            case "apply":
                return g.Shown ? $"Layout '{g.Name}' is on the map already." : Show(player, g);
            case "hide":
                return Hide(player, g, more.ToLowerInvariant());
            case "revert":
            {
                if (!g.Shown)
                    return $"Layout '{g.Name}' is hidden.";
                if (!g.EverSaved)
                    return $"Layout '{g.Name}' was never saved.";
                decorations.RemoveAll(d => In(d, g.Name));
                string result = Show(player, g);
                return g.Shown && result.StartsWith("Showing") ? $"Layout '{g.Name}' is back to its last save ({g.Saved.Count} launcher(s))." : result;
            }
            case "delete":
            {
                int gone = decorations.RemoveAll(d => In(d, g.Name));
                grids.Remove(g.Name);
                Log($"Map Themes: {player.Username} deleted the firework layout '{g.Name}' ({g.Saved.Count} saved, {gone} on the map).");
                return $"Deleted layout '{g.Name}'.";
            }
        }
        return "Usage: !fwlayout list, save, saveas, show, hide, revert or delete, then the name of the layout";
    }

    private void KeepNow(GridShow g)
    {
        g.Saved = OnMap(g.Name).Select(d => Copy(d, g.Name)).ToList();
        g.EverSaved = true;
    }

    private string Show(WFPlayer player, GridShow g)
    {
        int now = decorations.Count(d => d.IsLauncher);
        if (now + g.Saved.Count > MaxLaunchers)
            return $"'{g.Name}' has {g.Saved.Count} launchers and {now} are on the map. It holds {MaxLaunchers}: hide another layout first.";
        int doubled = g.Saved.Count(s => decorations.Any(d => d.IsLauncher && Flat(d, s) < 0.3 && Math.Abs(d.Y - s.Y) < 0.3));
        foreach (Decoration s in g.Saved)
        {
            Decoration d = Copy(s, g.Name);
            if (d.Id <= 0 || decorations.Any(x => x.Id == d.Id))
                d.Id = NextId();
            decorations.Add(d);
        }
        g.Shown = true;
        Log($"Map Themes: {player.Username} showed the firework layout '{g.Name}' ({g.Saved.Count} launchers).");
        return $"Showing layout '{g.Name}': {g.Saved.Count} launcher(s)." + (doubled > 0 ? $" {doubled} stand in the same place as launchers of another layout." : "");
    }

    // how: save (the changes first), discard (them), or "" which refuses when there are any
    private string Hide(WFPlayer player, GridShow g, string how)
    {
        if (!g.Shown)
            return $"Layout '{g.Name}' is hidden already.";
        if (how == "save")
            KeepNow(g);
        else if (how != "discard" && Unsaved(g))
            return $"Layout '{g.Name}' has changes that aren't saved: !fwlayout hide {g.Name} save, or !fwlayout hide {g.Name} discard.";
        int gone = decorations.RemoveAll(d => In(d, g.Name));
        g.Shown = false;
        Log($"Map Themes: {player.Username} hid the firework layout '{g.Name}' ({gone} launchers).");
        return $"Hid layout '{g.Name}'. Its {g.Saved.Count} launcher(s) are kept.";
    }

    // the launchers of a layout (or the ones in no layout) under a new name. Like a document: the new one is on the map from then
    // on, and the old one stays as it was last saved.
    private string SaveAs(WFPlayer player, string name, string from)
    {
        if (grids.ContainsKey(name))
            return $"There is already a layout called '{name}'.";
        if (grids.Count >= MaxGrids)
            return $"There are already {MaxGrids} layouts: delete one first.";
        GridShow made;
        if (from == "")
        {
            var loose = Loose();
            if (loose.Count == 0)
                return "Every launcher on the map is in a layout already.";
            made = LayoutAround(name, loose);
            foreach (Decoration d in loose)
            {
                d.Layout = name;
                d.OnGround = true; // where they stand, on the ground
            }
            made.Shown = true;
        }
        else
        {
            if (!grids.TryGetValue(from, out GridShow? old))
                return $"There is no layout '{from}'.";
            made = new GridShow { Name = name, Cx = old.Cx, Cy = old.Cy, Cz = old.Cz, Shown = old.Shown, EverSaved = true };
            if (old.Shown)
            {
                foreach (Decoration d in OnMap(old.Name).ToList())
                    d.Layout = name;
                old.Shown = false;
                if (!old.EverSaved)
                    grids.Remove(old.Name); // it was never more than what is now the new one
            }
            else
                made.Saved = old.Saved.Select(d => Copy(d, name)).ToList();
        }
        grids[name] = made;
        if (made.Shown)
            KeepNow(made);
        Log($"Map Themes: {player.Username} saved the firework layout '{name}' ({made.Saved.Count} launchers).");
        return $"Saved layout '{name}' with {made.Saved.Count} launcher(s).";
    }

    // after something else changed launchers: the HUD of that player shows what has unsaved changes
    private void TellLayouts(WFPlayer player)
    {
        bool knows;
        lock (gate)
            knows = protocols.TryGetValue(player.SteamId.m_SteamID, out int proto) && proto >= 8;
        if (knows)
            SendGridList(player);
    }

    // for HUDs before 1.42.0, which had a list of saved layouts of its own
    private void SendOldLayoutList(WFPlayer player)
    {
        string body;
        lock (gate)
            body = string.Join(";", grids.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Name}={g.Saved.Count}"));
        if (body.Length > 400)
            body = body.Substring(0, body.LastIndexOf(';', 400));
        SendPlayerChatMessage(player, $"wpl:1:1:{body}");
    }
}
