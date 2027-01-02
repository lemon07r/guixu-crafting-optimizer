using System;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Items;
using Xgame.Application.World;
using Xgame.Domain.Content;
using Xgame.Domain.World;

namespace CraftingOptimizer;

/// <summary>Kept apart from other sourcing: these types do not exist before 2.3.0, and there only this class may fail to load.</summary>
internal static class TreasureBarge
{
    /// <summary>The barge sells one of each treasure per season, for goods at part value or stones.</summary>
    public static OtherSourceEntry? OfferOf(WorldSnapshot world, IContentCatalog content, string itemId, bool revealAll)
    {
        bool aware = revealAll || world.TreasureBoat != null || TreasureBoatService.IsPresent(world);
        if (!aware || !world.CountyIds.Contains(MaterialSourcingService.CountyOf(TreasureBoatService.LocationId), StringComparer.Ordinal)) return null;
        BoatTreasure? good = TreasureBoatService.Goods(world, content).FirstOrDefault(g => g.Key == itemId);
        if (good == null) return null;

        int wantPct = 100 + TreasureBoatService.WantBonusPct;
        var wants = TreasureBoatService.Wants(world, content).Where(w => w.Left > 0).ToList();
        string wantZh = string.Join("、", wants.Select(w => $"{UiTextHelper.ItemName(content, w.ItemId)}（还收 {w.Left} 件）"));
        string wantEn = string.Join(", ", wants.Select(w => $"{UiTextHelper.ItemName(content, w.ItemId)} ({w.Left} more)"));
        WorldDate until = TreasureBoatService.SeasonStart(TreasureBoatService.SeasonOf(world.CurrentDate) + 1);
        return new OtherSourceEntry(ItemSourceKind.Shop, UiTextHelper.L("易宝舟", "Treasure Barge"), UiTextHelper.L(
            $"仅 1 件，作价 {good.Price} 灵石，{until.Year} 年 {until.Month} 月换货；以物抵价按 {TreasureBoatService.PlainPct}% 计" + (wants.Count > 0 ? $"，秘客所求按 {wantPct}%：{wantZh}" : ""),
            $"1 only, {good.Price} stones, until Year {until.Year} Month {until.Month}; goods count at {TreasureBoatService.PlainPct}% of value" + (wants.Count > 0 ? $", or {wantPct}% if wanted: {wantEn}" : "")));
    }
}
