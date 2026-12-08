using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace TrapdoorLadders;

/// <summary>
/// Makes open trapdoors climbable when a ladder is directly above or below them.
/// </summary>
public class TrapdoorLaddersSystem : ModSystem
{
    public const string HarmonyId = "trapdoorladders";

    private Harmony? harmony;

    public override void Start(ICoreAPI api)
    {
        // In singleplayer the client and server share one process, so patch only once.
        if (Harmony.HasAnyPatches(HarmonyId)) return;

        harmony = new Harmony(HarmonyId);
        harmony.PatchAll(typeof(TrapdoorLaddersSystem).Assembly);
        api.Logger.Notification("[trapdoorladders] Open trapdoors next to ladders are now climbable.");
    }

    public override void Dispose()
    {
        harmony?.UnpatchAll(HarmonyId);
        harmony = null;
    }
}

/// <summary>
/// Reports an open trapdoor as climbable when it sits directly above or below a ladder.
/// Vanilla climbing physics then treats it exactly like a ladder.
/// </summary>
[HarmonyPatch(typeof(Block), nameof(Block.IsClimbable))]
internal static class BlockIsClimbablePatch
{
    private static void Postfix(Block __instance, BlockPos pos, ICoreAPI ___api, ref bool __result)
    {
        if (__result || pos == null || !IsOpenTrapdoor(__instance, pos)) return;

        var blocks = ___api.World.BlockAccessor;
        __result = IsLadder(blocks.GetBlock(pos.UpCopy())) || IsLadder(blocks.GetBlock(pos.DownCopy()));
    }

    private static bool IsOpenTrapdoor(Block block, BlockPos pos) => block switch
    {
        // Legacy trapdoors keep their state in the block code: trapdoor-{closed|opened}-...
        BlockTrapdoor => block.Variant["state"] == "opened",
        // Current trapdoors (wood, metal) keep it in the block entity.
        _ when block.HasBehavior<BlockBehaviorTrapDoor>() => block.GetBEBehavior<BEBehaviorTrapDoor>(pos)?.Opened == true,
        _ => false,
    };

    // Reads the block type's own Climbable flag rather than calling IsClimbable, so a trapdoor
    // made climbable by this patch never counts as a ladder for its neighbours: no chaining, no recursion.
    private static bool IsLadder(Block block) => block.Climbable;
}
