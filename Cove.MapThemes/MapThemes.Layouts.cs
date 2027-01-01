using System.Globalization;
using System.Text;
using Cove.Server;
using Cove.Server.Actor;
using Cove.Server.Plugins;

/// <summary>
/// Saved firework layouts: a named copy of EVERY fireworks launcher (where it stands and all its settings), up to 100 launchers each.
/// fireworklayouts.txt keeps each layout as its own group of sections, one [name / launcher N] section per launcher with named lines.
/// The Wolfpark HUD's launcher menu uses the hidden command  !fwlayout list | save &lt;name&gt; | apply &lt;name&gt; | delete &lt;name&gt;
/// and gets the list back as chat lines to that player only:  wpl:&lt;part&gt;:&lt;parts&gt;:&lt;name&gt;=&lt;launcher count&gt;;... (at most 2 lines)
/// Applying a layout replaces every launcher now on the map with the saved ones (they get new ids).
/// </summary>
public partial class MapThemes
{
    private const string LayoutFileName = "fireworklayouts.txt";
    private const int MaxLayouts = 20;

    private readonly Dictionary<string, List<Decoration>> layouts = new(StringComparer.OrdinalIgnoreCase);
    private string layoutPath = "";
    private DateTime layoutWriteTime;
    private long nextLayoutCheck;

    private void InitLayouts()
    {
        layoutPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, LayoutFileName);
        lock (gate)
        {
            if (!File.Exists(layoutPath))
                SaveLayouts();
            LoadLayouts();
        }
        RegisterCommand("fwlayout", (player, args) => Safe(player, () => OnLayout(player, args)));
        SetCommandDescription("fwlayout", "Used by the Wolfpark HUD's launcher menu: saved firework layouts (list, save, apply, delete)");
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

    private void LoadLayouts()
    {
        var loaded = new Dictionary<string, List<Decoration>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string? name = null;
            Dictionary<string, string>? keys = null;
            void flush()
            {
                if (name != null && keys != null && name != "")
                {
                    if (!loaded.TryGetValue(name, out var list))
                    {
                        if (loaded.Count >= MaxLayouts)
                        {
                            keys = null;
                            return;
                        }
                        list = new List<Decoration>();
                        loaded[name] = list;
                    }
                    string[] pos = keys.TryGetValue("position", out string? pt) ? pt.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
                    if (pos.Length == 3 && TryFloat(pos[0], out float px) && TryFloat(pos[1], out float py) && TryFloat(pos[2], out float pz) && list.Count < MaxLaunchers)
                    {
                        int rot = keys.TryGetValue("rotation", out string? rt) && int.TryParse(rt, out int rr) ? ((rr % 360) + 360) % 360 : 0;
                        int size = keys.TryGetValue("scale", out string? st) && int.TryParse(st, out int ss) ? Math.Clamp(ss, 25, 300) : 100;
                        var made = new Decoration { Theme = LauncherTheme, Kind = LauncherKind, X = px, Y = py, Z = pz, Rot = rot, Size = size, Settings = SettingsFromReadable(keys, DefaultFireworkSettings) };
                        if (keys.TryGetValue("show", out string? sh) && keys.TryGetValue("show_center", out string? sc))
                        {
                            string[] c = sc.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                            string grid = CleanPresetName(sh);
                            if (grid != "" && c.Length == 3 && TryFloat(c[0], out float cx) && TryFloat(c[1], out float cy) && TryFloat(c[2], out float cz))
                            {
                                made.Layout = grid;
                                made.OnGround = keys.TryGetValue("on_ground", out string? og) && IsYes(og);
                                made.SavedGrid = new GridShow { Name = grid, Cx = cx, Cy = cy, Cz = cz };
                            }
                        }
                        list.Add(made);
                    }
                }
                keys = null;
            }
            foreach (string raw in File.ReadAllLines(layoutPath))
            {
                string line = raw.Trim();
                if (line == "" || line.StartsWith("#"))
                    continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    flush();
                    string head = line.Substring(1, line.Length - 2);
                    int slash = head.IndexOf('/');
                    name = CleanPresetName(slash >= 0 ? head.Substring(0, slash) : head);
                    keys = new Dictionary<string, string>();
                    if (name != "" && !loaded.ContainsKey(name) && loaded.Count < MaxLayouts)
                        loaded[name] = new List<Decoration>(); // a layout with no launchers still exists
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq > 0 && keys != null)
                    keys[line.Substring(0, eq).Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_")] = line.Substring(eq + 1).Trim();
            }
            flush();
        }
        catch (Exception e)
        {
            Log($"Map Themes: could not read {LayoutFileName}: {e.Message}");
            return;
        }
        layouts.Clear();
        foreach (var pair in loaded)
            layouts[pair.Key] = pair.Value;
        layoutWriteTime = File.GetLastWriteTimeUtc(layoutPath);
    }

    private void SaveLayouts()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Saved firework layouts: a named copy of every fireworks launcher (up to 100 each). Made in game with the launcher menu");
        sb.AppendLine("# (Wolfpark HUD: stand at a launcher, press L, \"Saved layouts\") or edit them here. Read again about 10 s after you save the file.");
        sb.AppendLine("# Each launcher is a [layout name / launcher N] section: position = x y z, rotation, scale in %, and the firework lines");
        sb.AppendLine("# (height, radius, shape, color, effects ... listed in fireworkpresets.txt). Lines you leave out use the defaults.");
        foreach (var pair in layouts.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("# ========================================");
            sb.AppendLine($"# Layout {pair.Key}: {pair.Value.Count} launcher(s)");
            if (pair.Value.Count == 0)
                sb.AppendLine($"[{pair.Key}]");
            int n = 0;
            foreach (Decoration d in pair.Value)
            {
                n++;
                sb.AppendLine();
                sb.AppendLine($"[{pair.Key} / launcher {n}]");
                if (d.Layout != "" && d.SavedGrid != null)
                {
                    sb.AppendLine($"show = {d.Layout}");
                    sb.AppendLine($"show_center = {d.SavedGrid.Cx.ToString("0.00", CultureInfo.InvariantCulture)} {d.SavedGrid.Cy.ToString("0.00", CultureInfo.InvariantCulture)} {d.SavedGrid.Cz.ToString("0.00", CultureInfo.InvariantCulture)}");
                    if (d.OnGround)
                        sb.AppendLine("on_ground = yes");
                }
                sb.AppendLine($"position = {d.X.ToString("0.00", CultureInfo.InvariantCulture)} {d.Y.ToString("0.00", CultureInfo.InvariantCulture)} {d.Z.ToString("0.00", CultureInfo.InvariantCulture)}");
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

    private void OnLayout(WFPlayer player, string[] args)
    {
        string action = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        string name = args.Length > 1 ? CleanPresetName(args[1]) : "";
        string reply = "";
        lock (gate)
        {
            if (action == "save")
            {
                var current = decorations.Where(d => d.IsLauncher).ToList();
                if (name == "")
                    reply = "Give the layout a name: letters, digits, _ and -.";
                else if (current.Count == 0)
                    reply = "There are no launchers to save.";
                else if (!layouts.ContainsKey(name) && layouts.Count >= MaxLayouts)
                    reply = $"There are already {MaxLayouts} saved layouts: delete one first.";
                else
                {
                    bool replaced = layouts.ContainsKey(name);
                    layouts[name] = current.Select(d =>
                    {
                        // a launcher on a show grid remembers the grid, so applying puts it back on it
                        GridShow? g = d.Layout != "" && grids.TryGetValue(d.Layout, out GridShow? found) ? found : null;
                        return new Decoration
                        {
                            Theme = LauncherTheme, Kind = LauncherKind, X = d.X, Y = d.Y, Z = d.Z, Rot = d.Rot, Size = d.Size, Settings = d.Settings,
                            Layout = g?.Name ?? "", OnGround = g != null && d.OnGround,
                            SavedGrid = g == null ? null : new GridShow { Name = g.Name, Cx = g.Cx, Cy = g.Cy, Cz = g.Cz },
                        };
                    }).ToList();
                    SaveLayouts();
                    reply = $"{(replaced ? "Replaced" : "Saved")} layout '{name}' with {current.Count} launcher(s).";
                    Log($"Map Themes: {player.Username} saved the firework layout '{name}' ({current.Count} launchers).");
                }
            }
            else if (action == "apply")
            {
                if (name == "" || !layouts.TryGetValue(name, out var saved))
                    reply = $"There is no saved layout '{name}'.";
                else
                {
                    int old = decorations.RemoveAll(d => d.IsLauncher);
                    foreach (Decoration s in saved.Take(MaxLaunchers))
                    {
                        string grid = GridFor(s);
                        decorations.Add(new Decoration { Theme = LauncherTheme, Kind = LauncherKind, X = s.X, Y = s.Y, Z = s.Z, Rot = s.Rot, Size = s.Size, Id = NextId(), Settings = s.Settings,
                            Layout = grid, OnGround = grid != "" && s.OnGround });
                    }
                    SaveFile();
                    Changed();
                    reply = $"Applied layout '{name}': {saved.Count} launcher(s) now (replaced {old}).";
                    Log($"Map Themes: {player.Username} applied the firework layout '{name}' ({saved.Count} launchers, replaced {old}).");
                }
            }
            else if (action == "delete")
            {
                if (name != "" && layouts.Remove(name))
                {
                    SaveLayouts();
                    reply = $"Deleted layout '{name}'.";
                }
                else
                    reply = $"There is no saved layout '{name}'.";
            }
        }
        if (reply != "")
            SendPlayerChatMessage(player, reply);
        SendLayoutList(player);
    }

    // the show layout a saved launcher goes back to: the one it was on (made again if it was deleted), or none ("") when a layout
    // of that name now has another center
    private string GridFor(Decoration s)
    {
        if (s.Layout == "" || s.SavedGrid == null)
            return "";
        if (grids.TryGetValue(s.Layout, out GridShow? g))
            return Math.Abs(g.Cx - s.SavedGrid.Cx) < 0.03 && Math.Abs(g.Cz - s.SavedGrid.Cz) < 0.03 ? g.Name : "";
        if (grids.Count >= MaxGrids)
            return "";
        grids[s.Layout] = new GridShow { Name = s.Layout, Cx = s.SavedGrid.Cx, Cy = s.SavedGrid.Cy, Cz = s.SavedGrid.Cz };
        return s.Layout;
    }

    private void SendLayoutList(WFPlayer player)
    {
        var entries = new List<string>();
        lock (gate)
        {
            foreach (var pair in layouts.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                entries.Add(pair.Key + "=" + pair.Value.Count);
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
            SendPlayerChatMessage(player, $"wpl:{i + 1}:{parts.Count}:{parts[i]}");
    }
}
