using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TrapdoorLadders.Tests;

/// <summary>
/// In-game integration test for trapdoorladders. Once the world is running it:
///  1. finds every trapdoor block the game registered (not a hand-written list),
///  2. places each one in every orientation through vanilla placement code and checks Block.IsClimbable,
///  3. builds a ladder shaft per trapdoor, orientation and position, and lets player-shaped bots
///     climb it under the server's own physics,
///  4. removes the mod's Harmony patch and repeats 2 and 3 as a control,
/// then writes a report to the data folder and stops the server.
/// </summary>
public class TrapdoorLaddersTestSystem : ModSystem
{
    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    public override void StartServerSide(ICoreServerAPI api) =>
        api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () => new TestRun(api).Start());
}

/// <summary>A trapdoor as it ends up in the world: a block type and, for block-entity trapdoors, how it was placed.</summary>
internal sealed class TrapdoorVariant(Block block, BlockFacing? face = null, Vec3f? hit = null)
{
    public Block Block { get; } = block;
    public BlockFacing? Face { get; } = face;
    public Vec3f? Hit { get; } = hit;
    public bool IsLegacy => Block is BlockTrapdoor;

    // Filled in once the variant has been placed and opened.
    public string Label { get; set; } = block.Code.ToShortString();
    public BlockFacing? OpenSide { get; set; }
    public Cuboidf[] OpenBoxes { get; set; } = [];
}

/// <summary>One ladder shaft climbed by a bot.</summary>
internal sealed class ClimbCase(TrapdoorVariant variant, bool hatchOnTop, BlockPos shaft)
{
    public TrapdoorVariant Variant { get; } = variant;
    public bool HatchOnTop { get; } = hatchOnTop;   // trapdoor above the ladders, else below them
    public BlockPos Shaft { get; } = shaft;         // bottom cell of the shaft
    public BlockFacing Side => Variant.OpenSide!;   // wall the open trapdoor and the ladders sit against
    public string Scenario => HatchOnTop ? "trapdoor above ladder" : "trapdoor below ladder";

    public Entity? Bot { get; set; }
    public bool Reached { get; set; }
    public double MaxRise { get; set; }
    public (bool Reached, double MaxRise) WithMod { get; set; }
    public (bool Reached, double MaxRise) WithoutMod { get; set; }
}

internal sealed class TestRun(ICoreServerAPI api)
{
    private const string ModHarmonyId = "trapdoorladders";
    private const string Tag = "[trapdoorladders-test]";
    private const int ShaftDepth = 5;        // 4 ladders + 1 trapdoor; the bot must stand on the floor above
    private const int Spacing = 3;           // between shaft centres
    private const int TicksPerSecond = 30;   // the server's physics rate
    private const float TickSeconds = 1f / TicksPerSecond;
    private const int SimulatedTicks = 10 * TicksPerSecond;
    private static readonly float WalkSpeed = GlobalConstants.BaseMoveSpeed * TickSeconds;   // as EntityControls.CalcMovementVectors

    private readonly IBlockAccessor ba = api.World.BlockAccessor;
    private readonly SortedDictionary<string, (int Pass, int Fail)> checkCounts = new();
    private readonly List<string> failures = [];
    private readonly StringBuilder inventory = new();

    private BlockPos origin = null!;
    private BlockPos probe = null!;
    private Block stone = null!;
    private List<Block> ladders = [];
    private List<TrapdoorVariant> variants = [];
    private List<ClimbCase> cases = [];

    public void Start() => Guard(() =>
    {
        var spawn = api.World.DefaultSpawnPosition.AsBlockPos;
        origin = new BlockPos(spawn.X, api.WorldManager.MapSizeY - 24, spawn.Z, 0);
        probe = origin.AddCopy(-6, 0, -6);
        stone = Find("rock-granite");
        ladders = api.World.Blocks.Where(b => b?.Code != null && b.Climbable && b.Code.Path.StartsWith("ladder-")).ToList();

        DiscoverTrapdoors();
        int maxCases = variants.Select(v => v.Block).Distinct().Count() * 4 * 2;
        int extent = (int)Math.Ceiling(Math.Sqrt(maxCases)) * Spacing + 4;
        LoadArea(probe.X - 2, probe.Z - 2, origin.X + extent + 2, origin.Z + extent + 2, () =>
        {
            CheckEveryVariant("with mod", expectClimbable: true);
            BuildShafts();
            Simulate("with mod", () =>
            {
                foreach (var c in cases) c.WithMod = (c.Reached, c.MaxRise);

                new Harmony(ModHarmonyId).UnpatchAll(ModHarmonyId);
                Expect("control: mod patch removed", "Harmony", Harmony.HasAnyPatches(ModHarmonyId), false);
                CheckEveryVariant("without mod", expectClimbable: false);

                Simulate("without mod", () =>
                {
                    foreach (var c in cases) c.WithoutMod = (c.Reached, c.MaxRise);
                    Finish();
                });
            });
        });
    });

    // ---------------------------------------------------------------- discovery

    private static bool IsTrapdoor(Block b) => b is BlockTrapdoor || b.HasBehavior<BlockBehaviorTrapDoor>();

    private void DiscoverTrapdoors()
    {
        var blocks = api.World.Blocks.Where(b => b?.Code != null).ToList();
        var trapdoors = blocks.Where(IsTrapdoor).ToList();

        var unrecognised = blocks.Where(b => b.Code.Path.Contains("trapdoor") && !IsTrapdoor(b)).ToList();
        Expect("inventory: every block named *trapdoor* is a recognised trapdoor",
            unrecognised.Count == 0 ? "all" : string.Join(", ", unrecognised.Select(b => b.Code)), unrecognised.Count == 0, true);

        foreach (var family in trapdoors.GroupBy(Family).OrderBy(g => g.Key))
            inventory.AppendLine($"  {family.Key,-32} {family.Count(),3} blocks: {string.Join(" ", family.Select(b => b.Code.Path))}");

        var placements =
            from face in BlockFacing.ALLFACES
            from dir in BlockFacing.ALLFACES
            where dir.Axis != face.Axis
            select (face, hit: face.PlaneCenter.Clone().Add(dir.Normalf.Clone().Mul(0.4f)));

        foreach (var block in trapdoors)
        {
            if (block is BlockTrapdoor)
            {
                if (block.Variant["state"] != "opened") continue;
                Expect("inventory: legacy opened trapdoor has a closed counterpart", block.Code.Path, Closed(block) != null, true);
                variants.Add(new TrapdoorVariant(block));
            }
            else
            {
                variants.AddRange(placements.Select(p => new TrapdoorVariant(block, p.face, p.hit)));
            }
        }
    }

    private static string Family(Block b) => b is BlockTrapdoor
        ? "trapdoor (legacy, BlockTrapdoor)"
        : $"trapdoor-{b.FirstCodePart(1)} (block entity)";

    // ---------------------------------------------------------------- IsClimbable checks

    /// <summary>Places every variant in the probe column and checks IsClimbable in each arrangement.</summary>
    private void CheckEveryVariant(string phase, bool expectClimbable)
    {
        var wood = LadderFor("wood", BlockFacing.NORTH);
        string open = expectClimbable ? "climbable" : "not climbable (vanilla)";
        var at = probe;

        foreach (var v in variants)
        {
            Clear(at, 4);
            ba.SetBlock(wood.Id, at);
            Place(v, at.UpCopy(), open: true);
            if (phase == "with mod") Describe(v, at.UpCopy());
            Expect($"{phase}: open, ladder below -> {open}", v.Label, Climbable(at.UpCopy()), expectClimbable);
            SetOpen(v, at.UpCopy(), false);
            Expect($"{phase}: closed, ladder below -> not climbable", v.Label, Climbable(at.UpCopy()), false);

            Clear(at, 4);
            Place(v, at, open: true);
            ba.SetBlock(wood.Id, at.UpCopy());
            Expect($"{phase}: open, ladder above -> {open}", v.Label, Climbable(at), expectClimbable);
            SetOpen(v, at, false);
            Expect($"{phase}: closed, ladder above -> not climbable", v.Label, Climbable(at), false);
        }

        // Once per block type: other ladder kinds, no ladder, and no chaining through another trapdoor.
        foreach (var v in variants.GroupBy(v => v.Block).Select(g => g.First()))
        {
            foreach (var kind in ladders.Select(l => l.FirstCodePart(1)).Distinct())
            {
                Clear(at, 4);
                ba.SetBlock(LadderFor(kind, BlockFacing.NORTH).Id, at);
                Place(v, at.UpCopy(), open: true);
                Expect($"{phase}: open, {kind} ladder below -> {open}", v.Label, Climbable(at.UpCopy()), expectClimbable);
            }

            Clear(at, 4);
            Place(v, at.UpCopy(), open: true);
            Expect($"{phase}: open, no ladder -> not climbable", v.Label, Climbable(at.UpCopy()), false);

            Clear(at, 4);
            ba.SetBlock(wood.Id, at);
            Place(v, at.UpCopy(), open: true);
            Place(v, at.UpCopy(2), open: true);
            Expect($"{phase}: open trapdoor on top of a climbable trapdoor -> not climbable (no chaining)", v.Label, Climbable(at.UpCopy(2)), false);
        }

        Clear(at, 4);
    }

    /// <summary>Records which wall the open trapdoor covers and labels the variant by its resulting orientation.</summary>
    private void Describe(TrapdoorVariant v, BlockPos pos)
    {
        v.OpenBoxes = ba.GetBlock(pos).GetCollisionBoxes(ba, pos) ?? [];
        v.OpenSide = SideOf(v.OpenBoxes);
        if (!v.IsLegacy)
        {
            var door = ba.GetBlockEntity(pos).GetBehavior<BEBehaviorTrapDoor>();
            v.Label = $"{v.Block.Code.ToShortString()} attached={BlockFacing.ALLFACES[door.AttachedFace].Code} rot={door.RotDeg}";
        }
        Expect("geometry: open trapdoor stands upright against one wall", v.Label, v.OpenSide is { IsHorizontal: true }, true);
    }

    // ---------------------------------------------------------------- climbing simulation

    /// <summary>
    /// One shaft per block type, open-trapdoor wall and scenario. Orientations of the same block that open against
    /// the same wall must produce identical collision boxes (checked), so climbing one of them covers them all.
    /// </summary>
    private void BuildShafts()
    {
        var representatives = new List<TrapdoorVariant>();
        foreach (var group in variants.Where(v => v.OpenSide is { IsHorizontal: true }).GroupBy(v => (v.Block, v.OpenSide)))
        {
            var first = group.First();
            foreach (var other in group.Skip(1))
                Expect("geometry: same block opening against the same wall has identical collision boxes",
                    other.Label, SameBoxes(first.OpenBoxes, other.OpenBoxes), true);
            representatives.Add(first);
        }

        var layout = representatives.SelectMany(v => new[] { (v, top: true), (v, top: false) }).ToList();
        int columns = (int)Math.Ceiling(Math.Sqrt(layout.Count));
        int width = columns * Spacing + 3;

        // A solid block of stone with one shaft drilled per case; its top is the floor the bots climb out onto.
        var bulk = api.World.GetBlockAccessorBulkUpdate(true, true);
        for (int dx = 0; dx < width; dx++)
        for (int dz = 0; dz < width; dz++)
        for (int dy = -1; dy <= ShaftDepth + 3; dy++)
            bulk.SetBlock(dy < ShaftDepth ? stone.Id : 0, origin.AddCopy(dx, dy, dz));
        bulk.Commit();

        for (int i = 0; i < layout.Count; i++)
        {
            var (v, top) = layout[i];
            var shaft = origin.AddCopy(2 + i % columns * Spacing, 0, 2 + i / columns * Spacing);
            var c = new ClimbCase(v, top, shaft);
            var ladder = LadderFor("wood", c.Side);
            int trapdoorAt = top ? ShaftDepth - 1 : 0;

            for (int y = 0; y < ShaftDepth; y++)
            {
                var pos = shaft.UpCopy(y);
                ba.SetBlock(0, pos);
                if (y == trapdoorAt) Place(v, pos, open: true);
                else ba.SetBlock(ladder.Id, pos);
            }
            var trapdoorPos = shaft.UpCopy(trapdoorAt);
            Expect("shaft: rebuilt trapdoor opens against the expected wall", v.Label,
                SideOf(ba.GetBlock(trapdoorPos).GetCollisionBoxes(ba, trapdoorPos) ?? []) == c.Side, true);
            cases.Add(c);
        }
    }

    /// <summary>
    /// Spawns a player-shaped bot at the bottom of every shaft, walks it into the wall the ladders are on, and runs
    /// the bot's vanilla physics (EntityBehaviorControlledPhysics) at the server's 30 ticks per second.
    /// The server itself only ticks entities near a connected player, and none are online, so the test drives the
    /// same per-tick routine the server's physics loop calls.
    /// </summary>
    private void Simulate(string phase, Action then)
    {
        var botType = api.World.GetEntityType(new AssetLocation("playerbot"));
        foreach (var c in cases)
        {
            var bot = api.World.ClassRegistry.CreateEntity(botType);
            bot.AlwaysActive = true;
            bot.Pos.SetPos(c.Shaft.X + 0.5, c.Shaft.Y, c.Shaft.Z + 0.5);
            api.World.SpawnEntity(bot);
            c.Bot = bot;
            c.Reached = false;
            c.MaxRise = 0;
        }

        // Give the server a moment to finish spawning, then simulate.
        api.Event.RegisterCallback(_ => Guard(() =>
        {
            api.Logger.Notification($"{Tag} {phase}: simulating {cases.Count} bots for {SimulatedTicks / TicksPerSecond}s of game time");
            var physics = cases.Select(c => c.Bot!.GetBehavior<EntityBehaviorControlledPhysics>()
                ?? throw new InvalidOperationException("playerbot has no controlledphysics behavior")).ToArray();
            for (int tick = 0; tick < SimulatedTicks; tick++)
            {
                for (int i = 0; i < cases.Count; i++)
                {
                    Steer(cases[i]);
                    physics[i].OnPhysicsTick(TickSeconds);
                    physics[i].AfterPhysicsTick(TickSeconds);
                }
            }
            foreach (var c in cases)
            {
                Steer(c);   // final measurement
                c.Bot!.Die(EnumDespawnReason.Removed);
                c.Bot = null;
            }
            then();
        }), 500);
    }

    private void Steer(ClimbCase c)
    {
        var bot = (EntityAgent)c.Bot!;
        double rise = bot.Pos.Y - c.Shaft.Y;
        c.MaxRise = Math.Max(c.MaxRise, rise);
        if (bot.OnGround && rise >= ShaftDepth - 0.01) c.Reached = true;   // standing on the floor above the shaft

        // Like holding "forward" while facing the ladder; stop once out so the bot doesn't wander off.
        float speed = c.Reached ? 0 : WalkSpeed;
        var push = c.Side.Normalf;
        bot.Controls.WalkVector.Set(push.X * speed, 0, push.Z * speed);
    }

    // ---------------------------------------------------------------- report

    private void Finish()
    {
        var climbs = new StringBuilder();
        foreach (var c in cases.OrderBy(c => c.Scenario).ThenBy(c => c.Variant.Label))
        {
            Expect($"climb with mod: {c.Scenario} -> bot reaches the floor above", c.Variant.Label, c.WithMod.Reached, true);
            Expect($"climb without mod (control): {c.Scenario} -> bot is stuck", c.Variant.Label, c.WithoutMod.Reached, false);

            climbs.AppendLine($"  {c.Scenario,-22} {Verdict(c.WithMod),-24} {Verdict(c.WithoutMod),-24} {c.Variant.Label} (against {c.Side.Code} wall)");
        }

        var r = new StringBuilder();
        r.AppendLine($"Trapdoor Ladders integration test, Vintage Story {GameVersion.ShortGameVersion}");
        r.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        r.AppendLine();
        r.AppendLine($"Trapdoor blocks registered by the game ({variants.Select(v => v.Block).Distinct().Count()} open-able types, {variants.Count} type/orientation variants):");
        r.Append(inventory);
        r.AppendLine();
        r.AppendLine("Checks:");
        foreach (var (name, (pass, fail)) in checkCounts)
            r.AppendLine($"  {(fail == 0 ? "PASS" : "FAIL")} {pass,5}/{pass + fail,-5} {name}");
        r.AppendLine();
        r.AppendLine($"Climbs ({cases.Count} shafts, {SimulatedTicks / TicksPerSecond}s of game time per phase; rise = highest feet position above the shaft bottom, floor is at {ShaftDepth}):");
        r.AppendLine($"  {"scenario",-22} {"with mod",-24} {"without mod",-24} trapdoor");
        r.Append(climbs);
        r.AppendLine();
        if (failures.Count > 0)
        {
            r.AppendLine($"Failures ({failures.Count}):");
            foreach (var f in failures.Take(200)) r.AppendLine("  " + f);
            r.AppendLine();
        }
        int passed = checkCounts.Values.Sum(c => c.Pass), failed = checkCounts.Values.Sum(c => c.Fail);
        r.AppendLine($"{passed} passed, {failed} failed");
        r.AppendLine($"RESULT: {(failed == 0 ? "PASS" : "FAIL")}");

        WriteReportAndStop(r.ToString());
    }

    private static string Verdict((bool Reached, double MaxRise) run) =>
        $"{(run.Reached ? "climbed out" : "stuck")} (rise {run.MaxRise:0.00})";

    private void WriteReportAndStop(string text)
    {
        var path = Path.Combine(GamePaths.DataPath, "trapdoorladders-test-report.txt");
        File.WriteAllText(path, text);
        api.Logger.Notification($"{Tag} report written to {path}");
        api.Server.ShutDown();
    }

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception e)
        {
            api.Logger.Error($"{Tag} {e}");
            WriteReportAndStop($"Test run crashed:\n{e}\n\nRESULT: ERROR\n");
        }
    }

    private void Expect(string check, string subject, bool actual, bool expected)
    {
        var (pass, fail) = checkCounts.GetValueOrDefault(check);
        if (actual == expected) pass++;
        else
        {
            fail++;
            failures.Add($"{check}: {subject} (expected {expected}, got {actual})");
        }
        checkCounts[check] = (pass, fail);
    }

    // ---------------------------------------------------------------- world helpers

    private void LoadArea(int x1, int z1, int x2, int z2, Action then)
    {
        int size = GlobalConstants.ChunkSize;
        var columns = (from cx in Enumerable.Range(x1 / size, x2 / size - x1 / size + 1)
                       from cz in Enumerable.Range(z1 / size, z2 / size - z1 / size + 1)
                       select (cx, cz)).ToList();
        foreach (var (cx, cz) in columns)
            api.WorldManager.LoadChunkColumnPriority(cx, cz, new ChunkLoadOptions { KeepLoaded = true });

        var deadline = DateTime.UtcNow.AddMinutes(2);
        long listener = 0;
        listener = api.Event.RegisterGameTickListener(_ => Guard(() =>
        {
            bool loaded = columns.All(c => ba.GetChunkAtBlockPos(new BlockPos(c.cx * size, origin.Y, c.cz * size, 0)) != null);
            if (!loaded && DateTime.UtcNow < deadline) return;
            api.Event.UnregisterGameTickListener(listener);
            if (!loaded) throw new TimeoutException($"Chunks around {origin} did not load");
            then();
        }), 250);
    }

    private void Place(TrapdoorVariant v, BlockPos pos, bool open)
    {
        if (v.IsLegacy)
        {
            ba.SetBlock((open ? v.Block : Closed(v.Block)!).Id, pos);
            return;
        }
        // Vanilla placement path: sets the block, then lets the trapdoor orient itself from the click.
        var click = new BlockSelection { Position = pos.Copy(), Face = v.Face, HitPosition = new Vec3d(v.Hit!.X, v.Hit.Y, v.Hit.Z) };
        var behavior = (BlockBehaviorTrapDoor)v.Block.GetBehavior(typeof(BlockBehaviorTrapDoor), true);
        behavior.placeDoor(api.World, null, new ItemStack(v.Block), click, pos.Copy(), ba);
        if (open) SetOpen(v, pos, true);
    }

    private void SetOpen(TrapdoorVariant v, BlockPos pos, bool open)
    {
        if (v.IsLegacy) ba.ExchangeBlock((open ? v.Block : Closed(v.Block)!).Id, pos);
        else ba.GetBlockEntity(pos).GetBehavior<BEBehaviorTrapDoor>().ToggleDoorState(null, open);
    }

    private bool Climbable(BlockPos pos) => ba.GetBlock(pos).IsClimbable(pos);

    private void Clear(BlockPos bottom, int height)
    {
        for (int y = 0; y < height; y++) ba.SetBlock(0, bottom.UpCopy(y));
    }

    private Block? Closed(Block legacyOpened) => api.World.GetBlock(legacyOpened.CodeWithVariant("state", "closed"));

    private Block LadderFor(string kind, BlockFacing side) =>
        ladders.First(l => l.FirstCodePart(1) == kind && SideOf(l.CollisionBoxes) == side);

    private Block Find(string code) =>
        api.World.GetBlock(new AssetLocation(code)) ?? throw new InvalidOperationException($"Block {code} not found");

    /// <summary>Which face of the cell a thin, full-size slab covers, or null if the boxes are not such a slab.</summary>
    private static BlockFacing? SideOf(Cuboidf[] boxes)
    {
        if (boxes.Length == 0) return null;
        float x1 = boxes.Min(b => b.X1), y1 = boxes.Min(b => b.Y1), z1 = boxes.Min(b => b.Z1);
        float x2 = boxes.Max(b => b.X2), y2 = boxes.Max(b => b.Y2), z2 = boxes.Max(b => b.Z2);
        bool full(float a, float b) => b - a > 0.9f;
        bool thin(float a, float b) => b - a < 0.5f;

        if (thin(x1, x2) && full(y1, y2) && full(z1, z2)) return x1 + x2 < 1 ? BlockFacing.WEST : BlockFacing.EAST;
        if (thin(z1, z2) && full(x1, x2) && full(y1, y2)) return z1 + z2 < 1 ? BlockFacing.NORTH : BlockFacing.SOUTH;
        if (thin(y1, y2) && full(x1, x2) && full(z1, z2)) return y1 + y2 < 1 ? BlockFacing.DOWN : BlockFacing.UP;
        return null;
    }

    private static bool SameBoxes(Cuboidf[] a, Cuboidf[] b) =>
        a.Length == b.Length && a.Zip(b).All(p =>
            Math.Abs(p.First.X1 - p.Second.X1) < 1e-3 && Math.Abs(p.First.Y1 - p.Second.Y1) < 1e-3 && Math.Abs(p.First.Z1 - p.Second.Z1) < 1e-3 &&
            Math.Abs(p.First.X2 - p.Second.X2) < 1e-3 && Math.Abs(p.First.Y2 - p.Second.Y2) < 1e-3 && Math.Abs(p.First.Z2 - p.Second.Z2) < 1e-3);
}
