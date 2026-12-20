using Brutal.ImGuiApi;
using System.Reflection.Emit;
using Brutal.Numerics;
using HarmonyLib;
using Torpedia;
using Torpedia.InputSystem;
using Torpedia.Rendering;
using Torpedia.Ui;
using TorpediaML;

namespace GridShift;

public sealed class GridShiftMod : ITorpediaMod
{
    internal static ModContext Mod = null!;
    internal static bool Usable;

    public void OnLoad(ModContext context)
    {
        Mod = context;
        // Without the load patches a reload would not shift anything
        Usable = Patches.Apply(context, typeof(GridShiftMod).Assembly) == 0;
    }
}

// Opened from the build grid overlay key's context menu: the cell under the mouse becomes the centre of the vessel's
// grid. Applied by a quicksave and a reload: the save data is shifted while the game loads it on the main thread,
// before the vessel, its crew and tasks exist, so nothing that uses grid coordinates runs at the same time.
// Only in port with the vessel out of the water and dry inside, so no sea, water, creatures or travel are involved.
static class Picker
{
    static bool _active;
    static string? _announce;

    static readonly uint Frame = 0xC0FFFFFFu, Fits = 0xFF60E060u, Clashes = 0xFF4040F0u, Hover = 0x60FFFFFFu;

    public static void Announce(string text) => _announce = text;

    public static void Update()
    {
        Reload.Step();
        if (!GameManager.IsInPlay || GameManager.PlayerGridBase is not { } vessel || !vessel)
        {
            _active = false;
            return;
        }
        if (_announce != null)
        {
            Toasts.ShowText(ToastLevel.Success, "GridShift", _announce);
            _announce = null;
        }
        if (!_active)
            return;
        if (PauseMenu.ShowPauseMenu || Refusal(vessel) != null)
        {
            _active = false;
            return;
        }
        Draw(vessel);
    }

    internal static string? Refusal(GridBase vessel) =>
        !GridShiftMod.Usable ? "the mod's load patches failed, see TorpediaML.log"
        : !GameManager.IsDocked || vessel.IsInWater ? "only in port with the vessel out of the water (raise it with the dock winches)"
        : HasWater(vessel) ? "only without water aboard (pump it out first)"
        : Reload.Busy || GameSaver.Busy ? "a save or load is running"
        : !GameSaver.CanSave() ? "the game cannot save right now"
        : null;

    public static void Open() => _active = Start();

    static bool HasWater(GridBase vessel) =>
        vessel.MoleManager is { } water && vessel.Rooms.Any(room => room != null
            && room.AsGridList().Any(c => water.GetWaterTotal(new LocalGridCoord(c.X, c.Y)) > 0f));

    static bool Start()
    {
        string? why = GameManager.PlayerGridBase is { } vessel ? Refusal(vessel) : "no vessel";
        if (why != null)
            Toasts.ShowText(ToastLevel.Warning, "GridShift", why);
        return why == null;
    }

    static void Draw(GridBase vessel)
    {
        var io = ImGui.GetIO();
        // An invisible window over the screen takes the mouse, so the click does not reach the game
        ImGui.SetNextWindowPos(float2.Zero, ImGuiCond.Always, (float2?)null);
        ImGui.SetNextWindowSize(io.DisplaySize, ImGuiCond.Always);
        ImGui.Begin("###GridShiftPicker"u8, ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoFocusOnAppearing);
        bool hovered = ImGui.IsWindowHovered();
        ImGui.End();

        var tilt = VesselTilt.For(vessel);
        float2 origin = vessel.Transform.Position;
        var size = new Grid2((int)vessel.GridSize.X, (int)vessel.GridSize.Y);
        var centre = Centre(vessel);
        Box(in tilt, origin, 0, 0, size.x - 1, size.y - 1, Frame, 1f);
        if (!hovered)
            return;
        var cell = vessel.GetCell(new WorldPosition(tilt.FromDrawn(CameraController.ScreenToWorld(InputController.MousePosition))));
        if (cell == null)
        {
            Tooltip("Point at a cell of the vessel's grid.\nRight click: cancel");
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                _active = false;
            return;
        }
        var pick = cell.Key;
        int dx = centre.x - pick.x, dy = centre.y - pick.y;
        var (min, max) = Occupied(vessel);
        bool fits = min.x + dx >= 0 && min.y + dy >= 0 && max.x + dx < size.x && max.y + dy < size.y;
        // The grid after the shift, the vessel stays where it is
        float2 shifted = origin - new float2(dx, dy);
        Box(in tilt, shifted, 0, 0, size.x - 1, size.y - 1, fits ? Fits : Clashes, 2f);
        Box(in tilt, origin, min.x, min.y, max.x, max.y, fits ? Fits : Clashes, 1f);
        Box(in tilt, origin, pick.x, pick.y, pick.x, pick.y, Hover, 0f);

        string what = $"Cell ({pick.x}, {pick.y}) becomes the grid centre ({centre.x}, {centre.y}): shift by ({dx:+0;-0;0}, {dy:+0;-0;0})";
        if (dx == 0 && dy == 0)
            Tooltip($"Cell ({pick.x}, {pick.y}) is the grid centre already.\nRight click: cancel");
        else if (!fits)
            Tooltip($"{what}\nThe vessel (cells {min.x}..{max.x}, {min.y}..{max.y}) would leave the {size.x} x {size.y} grid.\nRight click: cancel");
        else
            Tooltip($"{what}\nLeft click: quicksave and reload with the shift. Right click: cancel");

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            _active = false;
        else if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && fits && (dx != 0 || dy != 0))
        {
            _active = false;
            Reload.Begin(vessel, dx, dy);
        }
    }

    // Cells (x0, y0) to (x1, y1) of a grid with cell (0, 0) at origin; thickness 0 fills
    static void Box(in Tilt tilt, float2 origin, int x0, int y0, int x1, int y1, uint color, float thickness)
    {
        var min = origin + new float2(x0 - 0.5f, y0 - 0.5f);
        var max = origin + new float2(x1 + 0.5f, y1 + 0.5f);
        if (thickness > 0f)
            WorldDraw.OutlineWorldBox(in tilt, min, max, color, thickness);
        else
            WorldDraw.FillWorldBox(in tilt, min, max, color);
    }

    static void Tooltip(string text)
    {
        ImGui.BeginTooltip();
        ImGui.Text(text);
        ImGui.EndTooltip();
    }

    // Same centre as GridBase.FindWalkableGrid
    internal static Grid2 Centre(GridBase vessel) => new(vessel.GridSize / 2f);

    // Cells taken by structures, crew aboard and loose items
    internal static (Grid2 Min, Grid2 Max) Occupied(GridBase vessel)
    {
        var min = new Grid2(int.MaxValue, int.MaxValue);
        var max = new Grid2(int.MinValue, int.MinValue);
        void Add(Grid2 g)
        {
            min = new Grid2(Math.Min(min.x, g.x), Math.Min(min.y, g.y));
            max = new Grid2(Math.Max(max.x, g.x), Math.Max(max.y, g.y));
        }
        void AddThing(Thing t)
        {
            if (!t || t.IsDestroying)
                return;
            if (t is Structure { GridBounds.CachedGrids: { Count: > 0 } grids })
                grids.ForEach(Add);
            else
                Add(vessel.AsLocalPosition(t.WorldPosition));
        }
        IEnumerable<Thing> structures = vessel.HullPieces.Cast<Thing>().Concat(vessel.Walls).Concat(vessel.Devices).Concat(vessel.Lights)
            .Concat(vessel.Furniture).Concat(vessel.OtherStructures).Concat(vessel.Cables).Concat(vessel.Pipes)
            .Concat(vessel.SprinklerPipes).Concat(vessel.Blueprints).Concat(vessel.BasePillars);
        foreach (var t in structures)
            AddThing(t);
        foreach (var h in vessel.Crew.Concat(vessel.DeadMembers.OfType<Human>()))
            if (h && h.EmbarkedGridBase == vessel)
                AddThing(h);
        foreach (var t in Thing.Referencables.Values)
            if (t is Item { IsDestroying: false, StoredParent: null } item && item.Parent == vessel)
                AddThing(item);
        if (min.x == int.MaxValue)
            return (Centre(vessel), Centre(vessel));
        return (min, max);
    }
}

static class Reload
{
    internal sealed class Pending(string path, long vessel, int dx, int dy)
    {
        public readonly string Path = path;
        public readonly long Vessel = vessel;
        public readonly int DX = dx, DY = dy;
        public bool VesselShifted;
    }

    internal static Pending? Current;
    static CompressedGameSave? _save;

    public static bool Busy => _save is not null;

    // GameSaver.Quicksave, but with the path known
    public static void Begin(GridBase vessel, int dx, int dy)
    {
        if (Picker.Refusal(vessel) is { } why)
        {
            Toasts.ShowText(ToastLevel.Warning, "GridShift", why);
            return;
        }
        var world = GameSaver.CanSave() ? GameSaver.EnsureWorld() : null;
        string? path = world != null ? GameSaver.Rolling(world, SaveKind.Quicksave) : null;
        if (world == null || path == null || !GameSaver.Write(world, path, SaveKind.Quicksave, SaveReason.None, null)
            || world.Quicksaves.Find(s => s.FilePath == path) is not { } save)
        {
            Toasts.ShowText(ToastLevel.Error, "GridShift", "The quicksave could not be started, nothing was shifted");
            return;
        }
        _save = save;
        Current = new Pending(path, vessel.ReferenceId, dx, dy);
        GridShiftMod.Mod.Log($"shift {vessel.Name}#{vessel.ReferenceId} by ({dx}, {dy}): quicksave {path}");
    }

    // Loads once the quicksave is on disk
    public static void Step()
    {
        if (_save is not { } save || GameSaver.Busy || save.Pending)
            return;
        _save = null;
        if (!File.Exists(save.FilePath))
        {
            Current = null;
            Toasts.ShowText(ToastLevel.Error, "GridShift", "The quicksave failed, nothing was shifted");
            return;
        }
        XmlSaveLoad.LoadWorld(save);
    }

    // The save XmlSaveLoad.ProcessLoad is loading, kept by LoadReport for the whole load
    static Pending? Loading()
    {
        if (Current is not { } p || !LoadReport.Active || LoadReport._save is not { } save)
            return null;
        if (save.FilePath == p.Path)
            return p;
        Current = null;
        return null;
    }

    // ProcessLoad: GetWorldData, GetSubmarineData, GetMoleData, then LoadSubmarine and FileManagement.LoadWorld
    public static void Vessel(SubmarineData data, ref Stream? moles)
    {
        if (Loading() is not { } p || data.ReferenceId?.Value != p.Vessel)
            return;
        if (Shift.Check(data, p.DX, p.DY) is { } outside)
        {
            Current = null;
            GridShiftMod.Mod.LogWarning($"not shifted, {outside} would leave the grid");
            Picker.Announce($"Not shifted: {outside} would leave the grid");
            return;
        }
        Shift.Vessel(data, ref moles, p.DX, p.DY);
        p.VesselShifted = true;
    }

    public static void World(WorldData data)
    {
        if (Loading() is not { } p)
            return;
        Current = null;
        if (!p.VesselShifted)
            return;
        Shift.World(data, p.Vessel, p.DX, p.DY);
        GridShiftMod.Mod.Log($"shifted vessel #{p.Vessel} by ({p.DX}, {p.DY})");
        Picker.Announce($"Vessel shifted by ({p.DX}, {p.DY}) in its grid. The quicksave before the shift is kept.");
    }
}

[HarmonyPatch(typeof(GridBaseHandler), nameof(GridBaseHandler.LoadSubmarine), [typeof(SubmarineData), typeof(Stream)])]
static class LoadVesselPatch
{
    static void Prefix(SubmarineData submarineData, ref Stream? moleData) => Reload.Vessel(submarineData, ref moleData);
}

[HarmonyPatch(typeof(FileManagement), nameof(FileManagement.LoadWorld))]
static class LoadWorldPatch
{
    static void Prefix(WorldData data) => Reload.World(data);
}

[HarmonyPatch(typeof(TopBarUi), nameof(TopBarUi.Draw))]
static class UpdatePatch
{
    static void Postfix()
    {
        try
        {
            Picker.Update();
        }
        catch (Exception e)
        {
            GridShiftMod.Mod.LogError(e.ToString());
        }
    }
}

// Right click on the build grid overlay key in the bottom bar opens a menu with the picker
[HarmonyPatch(typeof(BottomBarUi), nameof(BottomBarUi.DrawBar))]
static class BuildGridMenuPatch
{
    const string Popup = "###GridShiftMenu";

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var key = AccessTools.Method(typeof(LensWidgets), nameof(LensWidgets.Key));
        var list = code.ToList();
        int n = 0;
        foreach (var ci in list.Where(ci => ci.Calls(key)))
        {
            ci.opcode = OpCodes.Call;
            ci.operand = AccessTools.Method(typeof(BuildGridMenuPatch), nameof(Key));
            n++;
        }
        if (n == 0)
            throw new InvalidOperationException("no LensWidgets.Key call in BottomBarUi.DrawBar, the game code changed");
        return list;
    }

    static LensResult Key(ReadOnlySpan<byte> id, in IconSource icon, LensSet set, float side, bool lit, in DisabledReason blocked,
        Binding hotkey, ReadOnlySpan<char> name, LensJoin join, ReadOnlySpan<char> hint)
    {
        var result = LensWidgets.Key(id, in icon, set, side, lit, in blocked, hotkey, name, join, hint);
        if (id.SequenceEqual("buildGrid"u8))
            Menu(result.Item.Hovered);
        return result;
    }

    static void Menu(bool hovered)
    {
        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            ImGui.OpenPopup(Popup);
        if (!ImGui.BeginPopup(Popup))
            return;
        string? why = GameManager.PlayerGridBase is { } vessel && vessel ? Picker.Refusal(vessel) : "no vessel";
        if (ImGui.MenuItem("Recentre vessel in grid..."u8, default, selected: false, enabled: why == null))
            Picker.Open();
        if (why != null)
            ImGui.TextDisabled(why);
        ImGui.EndPopup();
    }
}
