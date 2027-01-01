using System.Globalization;
using System.Text;
using Cove.Server;
using Cove.Server.Actor;
using Cove.Server.Plugins;

/// <summary>
/// Show layouts on a grid (the Wolfpark HUD's Show Manager). A layout has a center and a name; its launchers stand on a grid of
/// spots 0.94 m apart (the width of a launcher, so neighbours touch), counted from the center: spot (0, 0) is the center itself.
/// Nine spots (3 x 3) make one grid square. A launcher belongs to a layout by its Layout name; its place is the center plus the spot.
/// Commands (admin, hidden, sent by the HUD):
///     !fwgrid list
///     !fwgrid new &lt;name&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt;           a new layout whose center is that point
///     !fwgrid add &lt;name&gt; &lt;gx&gt; &lt;gz&gt; [rotation] [copy id, 0 for none] [height y]
///     !fwgrid move &lt;id&gt; &lt;gx&gt; &lt;gz&gt; [height y]
/// (without a height: the center's height for add, the launcher's own for move)
///     !fwgrid remove &lt;id&gt;                      removes the launcher
///     !fwgrid delete &lt;name&gt;                    the layout and its launchers
///     !fwgrid away &lt;name&gt;                      takes the layout's launchers off the map; the layout keeps them
///     !fwgrid back &lt;name&gt;                      puts them on the map again
///     !fwgrid clear &lt;name&gt;                     removes the layout's launchers for good (also the ones put away), the layout stays
///     !fwgrid pull &lt;name&gt; [saved layout]        moves every launcher that is in no layout onto the nearest free spots, or brings
///                                            in the launchers of a saved layout (!fwlayout) that way; the others stay as they are
/// The list goes to that player only as chat lines:   wpg:&lt;part&gt;:&lt;parts&gt;:&lt;name&gt;~&lt;cx*100&gt;~&lt;cy*100&gt;~&lt;cz*100&gt;~&lt;id&gt;.&lt;id&gt;...~&lt;put away&gt;;...
/// (a long layout is split over several entries with the same name).
/// </summary>
public partial class MapThemes
{
    private const float GridSpot = 0.94f;   // meters between spots
    private const int MaxGridSpot = 1000;   // spots either way from the center (940 m: the whole map with its ocean)
    private const int MaxGrids = 20;
    private const float MaxGridRise = 60f;  // meters a launcher can be above or below the center

    private class GridShow
    {
        public string Name = "";
        public float Cx, Cy, Cz;
    }

    private readonly Dictionary<string, GridShow> grids = new(StringComparer.OrdinalIgnoreCase);

    // launchers that were put away: they belong to their layout, but don't stand on the map, don't fire and don't count
    private readonly List<Decoration> away = new();

    private static bool In(Decoration d, string layout) => d.IsLauncher && string.Equals(d.Layout, layout, StringComparison.OrdinalIgnoreCase);

    private void InitGrid()
    {
        RegisterCommand("fwgrid", (player, args) => Safe(player, () => OnGrid(player, args)));
        SetCommandDescription("fwgrid", "Used by the Wolfpark HUD's Show Manager: layouts on a grid (list, new, add, move, remove, delete, pull, away, back, clear)");
        SetCommandAccess("fwgrid", CommandAccess.Admin);
        try
        {
            CoveServer.AddQuietCommand("fwgrid");
        }
        catch (Exception) { }
    }

    private static bool Spot(string text, out int v) => int.TryParse(text, out v) && Math.Abs(v) <= MaxGridSpot;

    private void OnGrid(WFPlayer player, string[] args)
    {
        string action = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        string reply = "";
        lock (gate)
        {
            switch (action)
            {
                case "new":
                {
                    string name = args.Length > 1 ? CleanPresetName(args[1]) : "";
                    if (name == "" || args.Length < 5 || !TryFloat(args[2], out float x) || !TryFloat(args[3], out float y) || !TryFloat(args[4], out float z))
                        reply = "Usage: !fwgrid new <name> <x> <y> <z>";
                    else if (grids.ContainsKey(name))
                        reply = $"There is already a layout called '{name}'.";
                    else if (grids.Count >= MaxGrids)
                        reply = $"There are already {MaxGrids} layouts: delete one first.";
                    else
                    {
                        grids[name] = new GridShow { Name = name, Cx = x, Cy = y, Cz = z };
                        SaveFile();
                        reply = $"Created layout '{name}'.";
                        Log($"Map Themes: {player.Username} created the show layout '{name}' at {x:0.0} {y:0.0} {z:0.0}.");
                    }
                    break;
                }
                case "add":
                {
                    if (args.Length < 4 || !grids.TryGetValue(CleanPresetName(args[1]), out GridShow? g))
                    {
                        reply = "Usage: !fwgrid add <layout> <gx> <gz> [rotation] [copy id]";
                        break;
                    }
                    if (!Spot(args[2], out int gx) || !Spot(args[3], out int gz))
                    {
                        reply = $"The spot numbers go from -{MaxGridSpot} to {MaxGridSpot}.";
                        break;
                    }
                    if (decorations.Count(d => d.IsLauncher) >= MaxLaunchers)
                    {
                        reply = $"There are already {MaxLaunchers} fireworks launchers, the most there can be.";
                        break;
                    }
                    if (SpotTaken(g, gx, gz, 0))
                    {
                        reply = "That spot already has a launcher.";
                        break;
                    }
                    int rot = args.Length > 4 && int.TryParse(args[4], out int r) ? ((r % 360) + 360) % 360 : 0;
                    string settings = DefaultFireworkSettings;
                    if (args.Length > 5 && int.TryParse(args[5], out int copy))
                    {
                        Decoration? from = decorations.FirstOrDefault(d => d.IsLauncher && d.Id == copy);
                        if (from != null)
                            settings = from.Settings;
                    }
                    decorations.Add(new Decoration
                    {
                        Theme = LauncherTheme, Kind = LauncherKind, Id = NextId(), Settings = settings, Layout = g.Name, Rot = rot, Size = 100,
                        X = g.Cx + gx * GridSpot, Y = GridHeight(g, args, 6, g.Cy), Z = g.Cz + gz * GridSpot,
                    });
                    SaveFile();
                    break;
                }
                case "move":
                {
                    Decoration? d = args.Length > 3 && int.TryParse(args[1], out int id) ? decorations.FirstOrDefault(x => x.IsLauncher && x.Id == id) : null;
                    if (d == null || d.Layout == "" || !grids.TryGetValue(d.Layout, out GridShow? g) || !Spot(args[2], out int gx) || !Spot(args[3], out int gz))
                    {
                        reply = "Usage: !fwgrid move <launcher id> <gx> <gz> (the launcher must belong to a layout)";
                        break;
                    }
                    if (SpotTaken(g, gx, gz, d.Id))
                    {
                        reply = "That spot already has a launcher.";
                        break;
                    }
                    d.X = g.Cx + gx * GridSpot;
                    d.Z = g.Cz + gz * GridSpot;
                    d.Y = GridHeight(g, args, 4, d.Y);
                    if (args.Length > 4)
                        d.OnGround = false; // it was put at a height
                    SaveFile();
                    break;
                }
                case "remove":
                {
                    int id = args.Length > 1 && int.TryParse(args[1], out int n) ? n : 0;
                    if (decorations.RemoveAll(x => x.IsLauncher && x.Id == id) == 0)
                        reply = $"There is no launcher {id}.";
                    else
                        SaveFile();
                    break;
                }
                case "delete":
                {
                    string name = args.Length > 1 ? CleanPresetName(args[1]) : "";
                    if (!grids.Remove(name))
                        reply = $"There is no layout '{name}'.";
                    else
                    {
                        int gone = decorations.RemoveAll(x => x.IsLauncher && string.Equals(x.Layout, name, StringComparison.OrdinalIgnoreCase));
                        gone += away.RemoveAll(x => In(x, name));
                        SaveFile();
                        reply = $"Deleted layout '{name}' and its {gone} launcher(s).";
                        Log($"Map Themes: {player.Username} deleted the show layout '{name}' ({gone} launchers).");
                    }
                    break;
                }
            }
            if (action is "away" or "back" or "clear")
            {
                if (args.Length > 1 && grids.TryGetValue(CleanPresetName(args[1]), out GridShow? show))
                    reply = action == "away" ? PutAway(player, show) : action == "back" ? BringBack(player, show) : ClearShow(player, show);
                else
                    reply = $"Usage: !fwgrid {action} <layout>";
            }
            if (action == "pull")
                reply = Pull(player, args);
            if (action != "list")
                Changed();
        }
        if (reply != "")
            SendPlayerChatMessage(player, reply);
        SendGridList(player);
    }

    // the height given in a command, or the fallback; never far from the layout's center
    private static float GridHeight(GridShow g, string[] args, int at, float fallback)
    {
        float y = args.Length > at && TryFloat(args[at], out float v) ? v : fallback;
        return Math.Max(g.Cy - MaxGridRise, Math.Min(g.Cy + MaxGridRise, y));
    }

    private string PutAway(WFPlayer player, GridShow g)
    {
        var mine = decorations.Where(d => In(d, g.Name)).ToList();
        if (mine.Count == 0)
            return $"Layout '{g.Name}' has no launchers on the map.";
        decorations.RemoveAll(d => In(d, g.Name));
        away.AddRange(mine);
        SaveFile();
        Log($"Map Themes: {player.Username} put away the {mine.Count} launcher(s) of the show layout '{g.Name}'.");
        return $"Put away {mine.Count} launcher(s) of '{g.Name}'. The layout keeps them.";
    }

    private string BringBack(WFPlayer player, GridShow g)
    {
        var mine = away.Where(d => In(d, g.Name)).ToList();
        if (mine.Count == 0)
            return $"Layout '{g.Name}' has no launchers put away.";
        int done = 0, taken = 0, full = 0;
        foreach (Decoration d in mine)
        {
            if (decorations.Count(x => x.IsLauncher) >= MaxLaunchers)
            {
                full++;
                continue;
            }
            // a launcher was placed there meanwhile
            if (SpotTaken(g, (int)Math.Round((d.X - g.Cx) / GridSpot), (int)Math.Round((d.Z - g.Cz) / GridSpot), 0))
            {
                taken++;
                continue;
            }
            away.Remove(d);
            decorations.Add(d);
            done++;
        }
        if (done > 0)
            SaveFile();
        Log($"Map Themes: {player.Username} brought back {done} launcher(s) of the show layout '{g.Name}'.");
        string reply = $"Brought back {done} launcher(s) of '{g.Name}'.";
        if (taken > 0)
            reply += $" {taken} stayed away: another launcher is on their spot.";
        if (full > 0)
            reply += $" {full} stayed away: the map holds {MaxLaunchers}.";
        return reply;
    }

    private string ClearShow(WFPlayer player, GridShow g)
    {
        int gone = decorations.RemoveAll(d => In(d, g.Name)) + away.RemoveAll(d => In(d, g.Name));
        if (gone == 0)
            return $"Layout '{g.Name}' has no launchers.";
        SaveFile();
        Log($"Map Themes: {player.Username} removed the {gone} launcher(s) of the show layout '{g.Name}'.");
        return $"Removed {gone} launcher(s) from '{g.Name}'. The layout itself is still there.";
    }

    private string Pull(WFPlayer player, string[] args)
    {
        if (args.Length < 2 || !grids.TryGetValue(CleanPresetName(args[1]), out GridShow? g))
            return "Usage: !fwgrid pull <layout> [saved layout]";
        var loose = decorations.Where(d => d.IsLauncher && d.Layout == "").ToList();
        var moving = new List<Decoration>();
        int there = 0, full = 0;
        string from = args.Length > 2 ? CleanPresetName(args[2]) : "";
        if (from == "")
            moving = loose;
        else
        {
            if (!layouts.TryGetValue(from, out var saved))
                return $"There is no saved layout '{from}'.";
            // launchers the map already has are not doubled: a loose one on the same place is taken itself, and one that an
            // earlier pull put on this grid close by (with the same settings) stays
            var mine = decorations.Where(d => d.IsLauncher && string.Equals(d.Layout, g.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (Decoration s in saved)
            {
                Decoration? same = loose.FirstOrDefault(d => Flat(d, s) < 0.15);
                if (same != null)
                {
                    loose.Remove(same);
                    same.Settings = s.Settings;
                    moving.Add(same);
                    continue;
                }
                same = mine.Where(d => d.Settings == s.Settings && Flat(d, s) < 1.5).OrderBy(d => Flat(d, s)).FirstOrDefault();
                if (same != null)
                {
                    mine.Remove(same);
                    there++;
                    continue;
                }
                if (decorations.Count(d => d.IsLauncher) >= MaxLaunchers)
                {
                    full++;
                    continue;
                }
                var copy = new Decoration { Theme = LauncherTheme, Kind = LauncherKind, Id = NextId(), X = s.X, Y = s.Y, Z = s.Z, Rot = s.Rot, Size = s.Size, Settings = s.Settings,
                    OnGround = s.Layout == "" || s.OnGround };
                decorations.Add(copy);
                moving.Add(copy);
                if (s.Layout == "")
                    continue;
                copy.Layout = "?"; // came from a grid: it keeps its height (see below)
            }
        }
        if (moving.Count == 0)
            return there > 0 ? $"All {there} launcher(s) of '{from}' are on the grid already." : "There are no launchers to pull onto the grid.";

        var taken = new HashSet<(int, int)>();
        foreach (Decoration d in decorations)
        {
            if (d.IsLauncher && string.Equals(d.Layout, g.Name, StringComparison.OrdinalIgnoreCase))
                taken.Add(((int)Math.Round((d.X - g.Cx) / GridSpot), (int)Math.Round((d.Z - g.Cz) / GridSpot)));
        }
        int done = 0, far = 0;
        // the ones nearest to the middle of a spot choose first
        foreach (Decoration d in moving.OrderBy(d => OffSpot(d.X - g.Cx) + OffSpot(d.Z - g.Cz)).ToList())
        {
            double wx = (d.X - g.Cx) / GridSpot, wz = (d.Z - g.Cz) / GridSpot;
            (int, int)? best = null;
            double bestOff = double.MaxValue;
            for (int gx = (int)Math.Round(wx) - 12; gx <= (int)Math.Round(wx) + 12; gx++)
            {
                for (int gz = (int)Math.Round(wz) - 12; gz <= (int)Math.Round(wz) + 12; gz++)
                {
                    double off = (gx - wx) * (gx - wx) + (gz - wz) * (gz - wz);
                    if (off >= bestOff || Math.Abs(gx) > MaxGridSpot || Math.Abs(gz) > MaxGridSpot || taken.Contains((gx, gz)))
                        continue;
                    best = (gx, gz);
                    bestOff = off;
                }
            }
            if (best == null)
            {
                far++;
                if (d.Layout == "?")
                    d.Layout = "";
                d.OnGround = false;
                continue;
            }
            taken.Add(best.Value);
            d.OnGround = d.Layout != "?" || d.OnGround; // loose launchers stand on the ground, and stay there
            d.Layout = g.Name;
            d.X = g.Cx + best.Value.Item1 * GridSpot;
            d.Z = g.Cz + best.Value.Item2 * GridSpot;
            d.Rot = (int)Math.Round(d.Rot / 90.0) * 90 % 360; // squared up, one spot big
            d.Size = 100;
            done++;
        }
        SaveFile();
        Log($"Map Themes: {player.Username} pulled {done} launcher(s) onto the show layout '{g.Name}'{(from == "" ? "" : $" from the saved layout '{from}'")}.");
        string reply = $"Pulled {done} launcher(s) onto '{g.Name}'.";
        if (there > 0)
            reply += $" {there} were on it already.";
        if (far > 0)
            reply += $" {far} are too far from its center and stayed loose.";
        if (full > 0)
            reply += $" {full} did not fit: the map holds {MaxLaunchers}.";
        return reply;
    }

    private static double Flat(Decoration a, Decoration b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

    private static double OffSpot(double meters) => Math.Abs(meters / GridSpot - Math.Round(meters / GridSpot));

    // is a launcher of that layout on the spot (ignoring the launcher 'except')?
    private bool SpotTaken(GridShow g, int gx, int gz, int except)
    {
        foreach (Decoration d in decorations)
        {
            if (!d.IsLauncher || d.Id == except || !string.Equals(d.Layout, g.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            if ((int)Math.Round((d.X - g.Cx) / GridSpot) == gx && (int)Math.Round((d.Z - g.Cz) / GridSpot) == gz)
                return true;
        }
        return false;
    }

    private void SendGridList(WFPlayer player)
    {
        var entries = new List<string>();
        lock (gate)
        {
            foreach (GridShow g in grids.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                string head = $"{g.Name}~{(int)Math.Round(g.Cx * 100)}~{(int)Math.Round(g.Cy * 100)}~{(int)Math.Round(g.Cz * 100)}~";
                var ids = decorations.Where(d => d.IsLauncher && string.Equals(d.Layout, g.Name, StringComparison.OrdinalIgnoreCase)).Select(d => d.Id).ToList();
                string tail = "~" + away.Count(d => In(d, g.Name));
                if (ids.Count == 0)
                    entries.Add(head + tail);
                for (int i = 0; i < ids.Count; i += 40)
                    entries.Add(head + string.Join(".", ids.Skip(i).Take(40)) + tail);
            }
        }
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (string e in entries)
        {
            if (current.Length > 0 && current.Length + e.Length + 1 > 380)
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
            SendPlayerChatMessage(player, $"wpg:{i + 1}:{parts.Count}:{parts[i]}");
    }
}
