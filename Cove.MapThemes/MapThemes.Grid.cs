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
/// The list goes to that player only as chat lines:   wpg:&lt;part&gt;:&lt;parts&gt;:&lt;name&gt;~&lt;cx*100&gt;~&lt;cy*100&gt;~&lt;cz*100&gt;~&lt;id&gt;.&lt;id&gt;...;...
/// (a long layout is split over several entries with the same name).
/// </summary>
public partial class MapThemes
{
    private const float GridSpot = 0.94f;   // meters between spots
    private const int MaxGridSpot = 150;    // spots either way from the center (about 141 m)
    private const int MaxGrids = 20;
    private const float MaxGridRise = 60f;  // meters a launcher can be above or below the center

    private class GridShow
    {
        public string Name = "";
        public float Cx, Cy, Cz;
    }

    private readonly Dictionary<string, GridShow> grids = new(StringComparer.OrdinalIgnoreCase);

    private void InitGrid()
    {
        RegisterCommand("fwgrid", (player, args) => Safe(player, () => OnGrid(player, args)));
        SetCommandDescription("fwgrid", "Used by the Wolfpark HUD's Show Manager: layouts on a grid (list, new, add, move, remove, delete)");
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
                        SaveFile();
                        reply = $"Deleted layout '{name}' and its {gone} launcher(s).";
                        Log($"Map Themes: {player.Username} deleted the show layout '{name}' ({gone} launchers).");
                    }
                    break;
                }
            }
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
                if (ids.Count == 0)
                    entries.Add(head);
                for (int i = 0; i < ids.Count; i += 40)
                    entries.Add(head + string.Join(".", ids.Skip(i).Take(40)));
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
