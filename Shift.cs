using Torpedia;
using Torpedia.Tasks;

namespace GridShift;

// Moves a vessel by (dx, dy) cells inside its own grid, on freshly read save data. The vessel's world position moves by
// (-dx, -dy), so everything stays where it is in the world and only coordinates local to the vessel change.
static class Shift
{
    static IEnumerable<ThingData> Structures(GridBaseData d) =>
        d.Blueprints.Concat(d.Hulls).Concat(d.Walls).Concat(d.Devices).Concat(d.Furniture).Concat(d.OtherStructures)
            .Concat(d.SprinklerPipes).Concat(d.Pipes).Concat(d.Cables).Concat(d.Pillars);

    static IEnumerable<ThingData> All(GridBaseData d) => Structures(d).Concat(d.Entities).Concat(d.Items);

    // Structure anchors and crew cells must stay inside the grid. Stored items keep stale cells, so items are not checked.
    public static string? Check(GridBaseData d, int dx, int dy)
    {
        int w = (int)d.GridSize.X, h = (int)d.GridSize.Y;
        bool Outside(float x, float y) => x + dx < 0 || y + dy < 0 || x + dx > w - 1 || y + dy > h - 1;
        foreach (var t in Structures(d))
            if (t.GridPosition is { } p && Outside(p.X, p.Y))
                return $"{t.PrefabName}#{t.Id} at ({p.X}, {p.Y})";
        foreach (var t in d.Entities)
            if (t is HumanData { LocalPosition: { } c } && Outside(c.x, c.y))
                return $"{t.PrefabName}#{t.Id} at ({c.x}, {c.y})";
        return null;
    }

    public static void Vessel(SubmarineData d, ref Stream? moles, int dx, int dy)
    {
        d.WorldPosition = new Float2Reference(d.WorldPosition.X - dx, d.WorldPosition.Y - dy);
        foreach (var t in All(d))
        {
            if (t.GridPosition is not { } grid)
                continue;
            t.GridPosition = new Float2Reference(grid.X + dx, grid.Y + dy);
            // Written only together with GridPosition, then local to the vessel
            if (t.BodyPosition is { } body)
                t.BodyPosition = new Float2Reference(body.X + dx, body.Y + dy);
        }
        foreach (var t in d.Entities)
        {
            if (t is not HumanData human)
                continue;
            if (human.LocalPosition is { } c)
                human.LocalPosition = new Grid2(c.x + dx, c.y + dy);
            if (human.HostileHome is { } home)
                human.HostileHome = new Grid2(home.x + dx, home.y + dy);
        }
        foreach (var p in d.LootSpawnPoints)
        {
            p.X += dx;
            p.Y += dy;
        }
        foreach (var f in d.Fires)
        {
            f.X += dx;
            f.Y += dy;
        }
        // Only dry vessels are shifted: the water state is dropped and rebuilt from the structures
        d.Water = null!;
        moles?.Dispose();
        moles = null;
    }

    public static void World(WorldData w, long vessel, int dx, int dy)
    {
        if (w.PlayerPosition is { } p)
            w.PlayerPosition = new Float2Reference(p.X - dx, p.Y - dy);
        void Move(CellSave? c)
        {
            if (c != null && c.Vessel == vessel)
            {
                c.X += dx;
                c.Y += dy;
            }
        }
        foreach (var t in w.Tasks ?? [])
        {
            Move(t.Destination);
            Move(t.Approach);
            Move(t.Post);
            Move(t.Fire);
            t.Goals?.ForEach(Move);
            // Saved paths hold many cells; the crew finds a new one
            t.Path = null!;
            t.HasPath = false;
        }
        // The dock clamps hold the vessel at cells of its grid
        foreach (var port in w.HexSphereData?.WorldData?.Ports ?? [])
        {
            foreach (var clamp in new[] { port.Dock?.LeftClamp, port.Dock?.RightClamp })
            {
                if (clamp == null)
                    continue;
                clamp.AttachX += dx;
                clamp.AttachY += dy;
            }
        }
    }
}
