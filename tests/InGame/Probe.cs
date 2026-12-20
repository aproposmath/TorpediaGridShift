using Brutal.Numerics;
using HarmonyLib;
using Torpedia;
using Torpedia.App;
using Torpedia.Ui;
using TorpediaML;

[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Torpedia")]

namespace GridShiftProbe;

// Continues the newest save, shifts the player vessel by PROBE_SHIFT (or the first shift that fits), and compares
// every thing aboard before and after the reload, then lets the game run on.
public sealed class ProbeMod : ITorpediaMod
{
    internal static ModContext Ctx = null!;

    public void OnLoad(ModContext context)
    {
        Ctx = context;
        context.Harmony.PatchAll(typeof(ProbeMod).Assembly);
    }

    internal static void Log(string s) => Ctx.Log(s);

    internal static void Done()
    {
        File.WriteAllText(Path.Combine(Ctx.ModDirectory, "done"), "");
    }
}

[HarmonyPatch(typeof(MainMenuUi), nameof(MainMenuUi.Draw))]
static class AutoContinue
{
    static int _frames;
    internal static bool Done;

    static void Postfix()
    {
        if (!Done && ++_frames == 120)
        {
            Done = true;
            if (Environment.GetEnvironmentVariable("PROBE_NEWGAME") == "1")
            {
                ProbeMod.Log("quick start a new game");
                Torpedia.App.LaunchSequencer.TryQuickStart(automated: true);
            }
            else
            {
                ProbeMod.Log("continue newest save");
                MainMenuUi.Run(MainMenuUi.MainChoice.Continue);
            }
        }
    }
}

[HarmonyPatch(typeof(ModsChangedPopup), nameof(ModsChangedPopup.OpenIfChanged))]
static class SkipModsChanged
{
    static bool Prefix(ref bool __result)
    {
        __result = false;
        return false;
    }
}

[HarmonyPatch(typeof(TopBarUi), nameof(TopBarUi.Draw))]
static class Driver
{
    record struct Spot(string Name, float2 World, float2 Local, bool Loose);

    static int _phase;
    static double _at;
    static GridBase? _old;
    static Dictionary<long, Spot> _before = [];
    static float2 _oldPosition;
    static int _dx, _dy, _rooms, _failures;
    static float _water;
    static long _vesselId;
    static Dictionary<(int, int), (int, int, byte, byte)> _moles = [];

    static Dictionary<(int, int), (int, int, byte, byte)> Moles(GridBase v)
    {
        var d = new Dictionary<(int, int), (int, int, byte, byte)>();
        using var r = new BinaryReader(v.MoleManager.SerializeMoleData());
        r.ReadUInt32();
        uint n = r.ReadUInt32();
        for (uint i = 0; i < n; i++)
        {
            int x = r.ReadUInt16(), y = r.ReadUInt16();
            d[(x, y)] = (r.Read7BitEncodedInt(), r.Read7BitEncodedInt(), r.ReadByte(), r.ReadByte());
        }
        return d;
    }

    static void Postfix()
    {
        try
        {
            Step();
        }
        catch (Exception e)
        {
            ProbeMod.Ctx.LogError("probe: " + e);
            _phase = 99;
            ProbeMod.Done();
        }
    }

    static Dictionary<long, Spot> Snapshot(GridBase v)
    {
        var d = new Dictionary<long, Spot>();
        void Add(Thing t, bool loose)
        {
            if (t && !t.IsDestroying && t.ReferenceId != 0)
                d[t.ReferenceId] = new Spot($"{t.DefId}#{t.ReferenceId}", t.Transform.Position, t.Transform.Position - v.Transform.Position, loose);
        }
        foreach (var t in v.HullPieces.Cast<Thing>().Concat(v.Walls).Concat(v.Devices).Concat(v.Lights).Concat(v.Furniture)
                     .Concat(v.OtherStructures).Concat(v.Cables).Concat(v.Pipes).Concat(v.SprinklerPipes).Concat(v.Blueprints))
            Add(t, false);
        foreach (var h in v.Crew)
            Add(h, true);
        foreach (var t in Thing.Referencables.Values)
            if (t is Item { IsDestroying: false, StoredParent: null } item && item.Parent == v)
                Add(item, true);
        return d;
    }

    static (Grid2 Min, Grid2 Max) Occupied(GridBase v) =>
        ((Grid2, Grid2))AccessTools.Method(AccessTools.TypeByName("GridShift.Picker"), "Occupied").Invoke(null, [v])!;

    static void Step()
    {
        if (!AutoContinue.Done || !GameManager.IsInPlay || GameManager.PlayerGridBase is not { } v || !v)
            return;
        double now = GameTime.UnscaledElapsedTime;
        switch (_phase)
        {
            case 0 when GameManager.IsDocked && v.IsInWater:
                // The mod works only out of the water: reel the dock winches in
                if (_at == 0)
                {
                    _at = now + 120;
                    GameManager.ChangeGameSpeed(1f);
                    ProbeMod.Log("raising the vessel with the dock winches");
                }
                if (now > _at)
                    throw new InvalidOperationException("the winches did not lift the vessel out of the water");
                // The dock clamps window's lift button
                GameManager.CurrentPort.PortModel.PortGridBase.ReelBoth(-1f);
                break;
            case 0:
                ProbeMod.Log($"docked {GameManager.IsDocked}, in water {v.IsInWater}, vessel at {v.Transform.Position}");
                // Let it settle on the clamps, then measure the drift without a shift
                _at = now + 8;
                _phase = 10;
                break;
            case 10 when now > _at:
                _oldPosition = v.Transform.Position;
                _at = now + 5;
                _phase = 11;
                break;
            case 11 when now > _at:
                ProbeMod.Log($"settled: vessel at {v.Transform.Position}, drift over 5 s without a shift {float2.Distance(v.Transform.Position, _oldPosition):0.000}");
                _at = now + 3;
                // PROBE_HOLD=1: stop here, for driving the UI from outside
                _phase = Environment.GetEnvironmentVariable("PROBE_HOLD") == "1" ? 98 : 1;
                GameManager.ChangeGameSpeed(0f);
                break;
            case 1 when now > _at && !GameSaver.CanSave():
                ProbeMod.Log($"cannot save yet: in world {GameSaver.InWorld()}, diorama {MenuDiorama.IsActive}, game over {GameOverSequence.Active}, busy {GameSaver.Busy}, sub {GameManager.PlayerSubmarine != null}, editor {GameManager.UsingGameEditor}");
                _at = now + 2;
                break;
            case 1 when now > _at:
            {
                var (min, max) = Occupied(v);
                int w = (int)v.GridSize.X, h = (int)v.GridSize.Y;
                ProbeMod.Log($"vessel {v.Name}#{v.ReferenceId} grid {w}x{h} at {v.Transform.Position}, occupied ({min.x},{min.y})..({max.x},{max.y}), rooms {v.Rooms.Count}, docked {GameManager.IsDocked}, in water {v.IsInWater}");
                var wanted = Environment.GetEnvironmentVariable("PROBE_SHIFT")?.Split(',').Select(int.Parse).ToArray();
                var candidates = wanted != null ? [(wanted[0], wanted[1])] : new[] { (3, 2), (-3, 2), (3, -2), (-3, -2), (1, 1), (-1, -1), (1, 0), (-1, 0) };
                foreach (var (dx, dy) in candidates)
                    if (min.x + dx >= 0 && min.y + dy >= 0 && max.x + dx < w && max.y + dy < h)
                    {
                        (_dx, _dy) = (dx, dy);
                        break;
                    }
                if (_dx == 0 && _dy == 0)
                    throw new InvalidOperationException("no shift fits");
                _old = v;
                _vesselId = v.ReferenceId;
                _oldPosition = v.Transform.Position;
                _rooms = v.Rooms.Count;
                _water = v.TotalWater;
                _before = Snapshot(v);
                _moles = Moles(v);
                ProbeMod.Log($"shift by ({_dx}, {_dy}), {_before.Count} things");
                AccessTools.Method(AccessTools.TypeByName("GridShift.Reload"), "Begin").Invoke(null, [v, _dx, _dy]);
                _phase = 2;
                break;
            }
            case 2 when v != _old:
                _at = now + 2;
                _phase = 3;
                break;
            case 3 when now > _at:
                Compare(v);
                // Run a while on the clamps: they must hold the vessel where it was
                GameManager.ChangeGameSpeed(1f);
                _at = now + 5;
                _phase = 30;
                break;
            case 30 when now > _at:
            {
                var shift = new float2(_dx, _dy);
                float drift = float2.Distance(v.Transform.Position, _oldPosition - shift);
                ProbeMod.Log($"after 5 s on the clamps: vessel at {v.Transform.Position}, {drift:0.000} from where it was");
                if (drift > 0.1f)
                {
                    _failures++;
                    ProbeMod.Ctx.LogError($"FAIL the vessel moved {drift:0.000} in the world");
                }
                GameManager.ChangeGameSpeed(4f);
                _at = now + double.Parse(Environment.GetEnvironmentVariable("PROBE_SECONDS") ?? "30");
                _phase = 4;
                break;
            }
            case 4 when now <= _at:
                // Back into the sea
                GameManager.CurrentPort?.PortModel?.PortGridBase?.ReelBoth(1f);
                break;
            case 4:
                GameManager.ChangeGameSpeed(0f);
                // The mod drops the water data of the dry vessel; the game refills the sea around it
                var after = Moles(v);
                float roomWater = v.Rooms.Sum(r => r.AsGridList().Sum(c => v.MoleManager.GetWaterTotal(new LocalGridCoord(c.X, c.Y))));
                if (!after.Values.Any(m => (m.Item4 & 1) != 0))
                    ProbeMod.Ctx.LogError("FAIL no sea cells after lowering the vessel");
                if (roomWater > 0f)
                    ProbeMod.Ctx.LogError($"FAIL room water {roomWater} after lowering the vessel");
                ProbeMod.Log($"after running: {after.Count} moles (sea {after.Values.Count(m => (m.Item4 & 1) != 0)}, water level sum {after.Values.Sum(m => m.Item1)}), before the shift {_moles.Count} (sea {_moles.Values.Count(m => (m.Item4 & 1) != 0)}, level sum {_moles.Values.Sum(m => m.Item1)})");
                ProbeMod.Log($"after running: in water {v.IsInWater}, rooms {v.Rooms.Count}, room water {roomWater}, crew {string.Join(", ", v.Crew.Select(c => $"{c.Persona.Name} {(c.IsDead ? "dead" : "alive")} at {c.LocalGridCoord.X},{c.LocalGridCoord.Y} task {c.Task?.GetType().Name ?? "-"}"))}");
                Picker(v);
                _at = now + 2;
                _phase = 5;
                break;
            case 5 when now > _at:
                ProbeMod.Log($"probe done, {_failures} failure(s)");
                _phase = 99;
                ProbeMod.Done();
                break;
        }
    }

    static void Compare(GridBase v)
    {
        var shift = new float2(_dx, _dy);
        ProbeMod.Log($"reloaded {v.Name}#{v.ReferenceId} at {v.Transform.Position} (was {_oldPosition}), rooms {v.Rooms.Count} (was {_rooms}), water {v.TotalWater} (was {_water})");
        void Fail(string s)
        {
            _failures++;
            if (_failures <= 30)
                ProbeMod.Ctx.LogError("FAIL " + s);
        }
        if (v.ReferenceId != _vesselId)
            Fail($"vessel id {v.ReferenceId}");
        if (float2.Distance(v.Transform.Position, _oldPosition - shift) > 0.01f)
            Fail($"vessel position {v.Transform.Position}, expected {_oldPosition - shift}");
        if (v.Rooms.Count != _rooms)
            Fail($"rooms {v.Rooms.Count}, expected {_rooms}");
        if (MathF.Abs(v.TotalWater - _water) > 0.01f * MathF.Max(1f, _water))
            Fail($"water {v.TotalWater}, expected {_water}");
        var after = Snapshot(v);
        int moved = 0;
        foreach (var (id, b) in _before)
        {
            if (!after.TryGetValue(id, out var a))
            {
                Fail($"{b.Name} missing after the reload");
                continue;
            }
            float tolerance = b.Loose ? 0.25f : 0.01f;
            if (float2.Distance(a.World, b.World) > tolerance)
                Fail($"{b.Name} world {a.World}, was {b.World}");
            if (float2.Distance(a.Local, b.Local + shift) > tolerance)
                Fail($"{b.Name} local {a.Local}, expected {b.Local + shift}");
            moved++;
        }
        foreach (var id in after.Keys.Except(_before.Keys))
            Fail($"{after[id].Name} new after the reload");
        ProbeMod.Log($"compared {moved} things, {_failures} failure(s)");
    }

    // Shows the picker over the vessel's middle for the screenshot
    static void Picker(GridBase v)
    {
        var picker = AccessTools.TypeByName("GridShift.Picker");
        AccessTools.Field(picker, "_active").SetValue(null, true);
        var (min, max) = Occupied(v);
        float2 screen = WorldDraw.WorldToScreen(v.Transform.Position + new float2((min.x + max.x) / 2, (min.y + max.y) / 2));
        File.WriteAllText(Path.Combine(ProbeMod.Ctx.ModDirectory, "mouse"), $"{(int)screen.X} {(int)screen.Y}");
    }
}
