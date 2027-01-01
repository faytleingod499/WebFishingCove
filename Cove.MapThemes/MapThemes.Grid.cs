using System.Globalization;
using System.Text;
using Cove.Server;
using Cove.Server.Actor;
using Cove.Server.Plugins;

/// <summary>
/// The grid of a firework layout (MapThemes.Layouts.cs). A layout has a center and a name; its launchers stand on a grid of spots
/// 0.94 m apart (the width of a launcher, so neighbours touch), counted from the center: spot (0, 0) is the center itself.
/// Nine spots (3 x 3) make one grid square. A launcher belongs to a layout by its Layout name; its place is the center plus the spot.
/// (Launchers that were not placed on the grid can be anywhere between the spots, until "snap".)
/// Commands (admin, hidden, sent by the HUD):
///     !fwgrid list
///     !fwgrid new &lt;name&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt;           a new layout whose center is that point
///     !fwgrid add &lt;name&gt; &lt;gx&gt; &lt;gz&gt; [rotation] [copy id, 0 for none] [height y]
///     !fwgrid move &lt;id&gt; &lt;gx&gt; &lt;gz&gt; [height y]
/// (without a height: the center's height for add, the launcher's own for move)
///     !fwgrid remove &lt;id&gt;                      removes the launcher
///     !fwgrid pull &lt;name&gt;                      every launcher that is in no layout goes to the nearest free spot of this one
///     !fwgrid snap &lt;name&gt;                      the layout's own launchers go to the nearest free spots
/// The list goes to that player only as chat lines   wpg:&lt;part&gt;:&lt;parts&gt;:&lt;entry&gt;;&lt;entry&gt;...   with an entry per layout:
///     shown    &lt;name&gt;~&lt;cx*100&gt;~&lt;cy*100&gt;~&lt;cz*100&gt;~&lt;id&gt;.&lt;id&gt;...~~&lt;saved launchers, -1 never saved&gt;~&lt;1 unsaved changes&gt;
///     hidden   &lt;name&gt;~h~&lt;saved launchers&gt;
/// (a long layout is split over several entries with the same name).
/// </summary>
public partial class MapThemes
{
    private const float GridSpot = 0.94f;   // meters between spots
    private const int MaxGridSpot = 1000;   // spots either way from the center (940 m: the whole map with its ocean)
    private const int MaxGrids = 30;
    private const float MaxGridRise = 60f;  // meters a launcher can be above or below the center

    private class GridShow
    {
        public string Name = "";
        public float Cx, Cy, Cz;
        public bool Shown;                       // its launchers stand on the map
        public bool EverSaved;
        public List<Decoration> Saved = new();   // the launchers as they were last saved
    }

    private readonly Dictionary<string, GridShow> grids = new(StringComparer.OrdinalIgnoreCase);

    private static bool In(Decoration d, string layout) => d.IsLauncher && string.Equals(d.Layout, layout, StringComparison.OrdinalIgnoreCase);

    private void InitGrid()
    {
        RegisterCommand("fwgrid", (player, args) => Safe(player, () => OnGrid(player, args)));
        SetCommandDescription("fwgrid", "Used by the Wolfpark HUD's Show Manager: the launchers of a layout on its grid (list, new, add, move, remove, pull, snap)");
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
                        grids[name] = new GridShow { Name = name, Cx = x, Cy = y, Cz = z, Shown = true };
                        SaveLayouts();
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
                    if (!g.Shown)
                    {
                        reply = $"Layout '{g.Name}' is hidden: show it first.";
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
                // from HUDs before 1.42.0
                case "delete":
                case "away":
                case "back":
                {
                    string does = action == "away" ? "hide" : action == "back" ? "show" : action;
                    reply = LayoutAction(player, does, args.Length > 1 ? CleanPresetName(args[1]) : "", "save");
                    SaveFile();
                    SaveLayouts();
                    break;
                }
                case "pull":
                case "snap":
                    reply = Pull(player, args, action == "snap");
                    break;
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

    private string Pull(WFPlayer player, string[] args, bool own)
    {
        if (args.Length < 2 || !grids.TryGetValue(CleanPresetName(args[1]), out GridShow? g))
            return "Usage: !fwgrid pull <layout> or !fwgrid snap <layout>";
        if (!g.Shown)
            return $"Layout '{g.Name}' is hidden: show it first.";
        var moving = own ? OnMap(g.Name).ToList() : Loose();
        if (moving.Count == 0)
            return own ? $"Layout '{g.Name}' has no launchers." : "Every launcher on the map is in a layout already.";

        var taken = new HashSet<(int, int)>();
        foreach (Decoration d in own ? new List<Decoration>() : OnMap(g.Name).ToList())
            taken.Add(((int)Math.Round((d.X - g.Cx) / GridSpot), (int)Math.Round((d.Z - g.Cz) / GridSpot)));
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
                continue;
            }
            taken.Add(best.Value);
            if (!own)
                d.OnGround = true; // loose launchers stand on the ground, and stay there
            d.Layout = g.Name;
            d.X = g.Cx + best.Value.Item1 * GridSpot;
            d.Z = g.Cz + best.Value.Item2 * GridSpot;
            d.Rot = (int)Math.Round(d.Rot / 90.0) * 90 % 360; // squared up, one spot big
            d.Size = 100;
            done++;
        }
        SaveFile();
        Log($"Map Themes: {player.Username} {(own ? "snapped" : "added")} {done} launcher(s) to the grid of the layout '{g.Name}'.");
        string reply = own ? $"Snapped {done} launcher(s) of '{g.Name}' to the grid." : $"Added {done} launcher(s) to '{g.Name}'.";
        if (far > 0)
            reply += $" {far} are too far from its center and stayed where they are.";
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
        bool old;
        lock (gate)
        {
            old = !protocols.TryGetValue(player.SteamId.m_SteamID, out int proto) || proto < 8;
            foreach (GridShow g in grids.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (!g.Shown)
                {
                    entries.Add($"{g.Name}~h~{g.Saved.Count}");
                    continue;
                }
                string head = $"{g.Name}~{(int)Math.Round(g.Cx * 100)}~{(int)Math.Round(g.Cy * 100)}~{(int)Math.Round(g.Cz * 100)}~";
                string tail = $"~~{(g.EverSaved ? g.Saved.Count : -1)}~{(Unsaved(g) ? 1 : 0)}";
                var ids = OnMap(g.Name).Select(d => d.Id).ToList();
                if (ids.Count == 0)
                    entries.Add(head + tail);
                for (int i = 0; i < ids.Count; i += 40)
                    entries.Add(head + string.Join(".", ids.Skip(i).Take(40)) + tail);
            }
        }
        if (old)
            SendOldLayoutList(player);
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (string e in entries)
        {
            if (current.Length > 0 && current.Length + e.Length + 1 > 420)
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
