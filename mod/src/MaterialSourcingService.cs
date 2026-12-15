using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xgame.Application.Cognition;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Items;
using Xgame.Application.World;
using Xgame.Domain.Content;
using Xgame.Domain.Maps;
using Xgame.Domain.World;

namespace CraftingOptimizer;

public sealed record ShopOffer(
    string ItemId,
    string SlotId,
    string SlotName,
    string LocationId,
    string LocationName,
    string CountyId,
    string CountyName,
    string PoolId,
    int Stock,
    int UnitPrice,
    int TravelDays,
    bool IsLocal,
    bool TeleportAvailable = false,
    int TeleportCostStones = 0,
    bool IsOutOfStock = false,
    int RestockPerMonth = 0,
    bool IsAcquired = false);

public sealed record GatherSiteOffer(
    string ItemId,
    string SlotId,
    string SlotName,
    string LocationId,
    string LocationName,
    string CountyId,
    string CountyName,
    int Stock,
    double DailyRate,
    string AccessNote,
    int TravelDays,
    bool IsLocal,
    bool TeleportAvailable = false,
    int TeleportCostStones = 0,
    bool IsRestricted = false);

public sealed record OtherSourceEntry(
    ItemSourceKind Kind,
    string Label,
    string Detail);

public sealed record ItemSourcingReport(
    string ItemId,
    string ItemName,
    int Tier,
    int Owned,
    int Reserved,
    int Needed,
    IReadOnlyList<ShopOffer> Shops,
    IReadOnlyList<ShopOffer> OutOfStockShops,
    IReadOnlyList<GatherSiteOffer> Gathers,
    IReadOnlyList<OtherSourceEntry> OtherSources,
    IReadOnlyList<string> AlternativeItemIds,
    string OtherSourcesSummary,
    bool HasUndiscoveredHidden);

public sealed record ShoppingLine(
    string ItemId,
    string ItemName,
    int Qty,
    int UnitPrice,
    int TotalStones,
    string Note);

public sealed record ShoppingStop(
    string LocationId,
    string LocationName,
    string SlotName,
    string StopKind,
    IReadOnlyList<ShoppingLine> Lines,
    int SubtotalStones);

public sealed record CountyShoppingGroup(
    string CountyId,
    string CountyName,
    int TravelDays,
    bool TeleportAvailable,
    int TeleportCostStones,
    IReadOnlyList<ShoppingStop> Stops,
    int SubtotalStones);

public sealed record SourcingSummary(
    IReadOnlyList<ItemSourcingReport> Items,
    IReadOnlyList<(string ShopName, string CountyName, string ItemName, int Qty, int TotalStones, int TravelDays)> ShoppingList,
    IReadOnlyList<CountyShoppingGroup> GroupedShopping,
    int EstimatedTotalStones,
    int EstimatedTeleportStones,
    string SortMode);

public static class ShoppingBasket
{
    private static readonly Dictionary<string, (int Qty, HashSet<string> Sources)> Entries = new(StringComparer.Ordinal);

    public static int Count => Entries.Count;

    public static IReadOnlyDictionary<string, int> Quantities =>
        Entries.ToDictionary(kv => kv.Key, kv => kv.Value.Qty, StringComparer.Ordinal);

    public static void Add(string itemId, int qty, string sourceLabel = "")
    {
        if (string.IsNullOrEmpty(itemId) || qty <= 0) return;
        if (!Entries.TryGetValue(itemId, out var cur))
        {
            cur = (0, new HashSet<string>(StringComparer.Ordinal));
            Entries[itemId] = cur;
        }
        if (!string.IsNullOrEmpty(sourceLabel)) cur.Sources.Add(sourceLabel);
        Entries[itemId] = (cur.Qty + qty, cur.Sources);
    }

    public static void AddMissing(IReadOnlyList<MissingRequirement> missing, string sourceLabel = "")
    {
        foreach (MissingRequirement m in missing)
        {
            if (m.ShortQty <= 0 || m.AcceptedItemIds.Count == 0) continue;
            Add(m.AcceptedItemIds[0], m.ShortQty, sourceLabel);
        }
    }

    public static void Remove(string itemId) => Entries.Remove(itemId);

    public static void Clear() => Entries.Clear();

    public static SourcingSummary BuildSummary(WorldSnapshot world, IContentCatalog content, string? sortMode = null)
    {
        var reqs = Entries.Select(kv => new MissingRequirement(
            Role: kv.Value.Sources.Count > 0 ? string.Join(", ", kv.Value.Sources) : kv.Key,
            Tier: 0,
            ShortQty: kv.Value.Qty,
            AcceptedItemIds: new[] { kv.Key },
            BlockedByProtection: false)).ToList();

        return MaterialSourcingService.BuildSummary(world, content, reqs, extraItemIds: null, sortMode: sortMode, subtractOwnedForBasket: false);
    }
}

public static class MaterialSourcingService
{
    public static SourcingSummary BuildSingleItemSummary(
        WorldSnapshot world,
        IContentCatalog content,
        string itemId,
        int neededQty = 0,
        string? sortMode = null)
    {
        if (string.IsNullOrEmpty(itemId) || content.Items.Find(itemId) == null)
        {
            return new SourcingSummary(
                Array.Empty<ItemSourcingReport>(),
                Array.Empty<(string, string, string, int, int, int)>(),
                Array.Empty<CountyShoppingGroup>(),
                0, 0, ModConfig.NormalizeSortMode(sortMode ?? ModConfig.Current.SourcingSortMode));
        }

        var reqs = neededQty > 0
            ? new[] { new MissingRequirement(itemId, 0, neededQty, new[] { itemId }, false) }
            : Array.Empty<MissingRequirement>();
        var extra = neededQty <= 0 ? new[] { itemId } : null;
        return BuildSummary(world, content, reqs, extra, sortMode);
    }

    public static SourcingSummary BuildSummary(
        WorldSnapshot world,
        IContentCatalog content,
        IReadOnlyList<MissingRequirement> missing,
        IReadOnlyList<string>? extraItemIds = null,
        string? sortMode = null,
        bool subtractOwnedForBasket = false)
    {
        string activeSort = ModConfig.NormalizeSortMode(sortMode ?? ModConfig.Current.SourcingSortMode);
        WorldCharacter player = world.PlayerCharacter;
        string playerLoc = player.LocationId;
        string playerCounty = CountyOf(playerLoc);

        WorldCharacter pool = new CraftingService(content).MaterialPoolAt(world, world.PlayerPersonId, playerLoc);

        // One primary item per MissingRequirement so alternatives are never double-counted
        var candidateList = new List<(string ItemId, int Needed, IReadOnlyList<string> Alternatives)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (MissingRequirement m in missing)
        {
            if (m.AcceptedItemIds.Count == 0) continue;
            string primary = PickBestAcceptedItem(world, content, pool, m.AcceptedItemIds, activeSort);
            int needQty = m.ShortQty;
            if (subtractOwnedForBasket)
            {
                int ownedPool = ItemOperations.CountOf(pool, primary);
                int usable = Math.Max(0, ownedPool - ModConfig.Current.GetReserveFor(primary));
                needQty = Math.Max(0, m.ShortQty - usable);
            }
            if (seen.Add(primary))
            {
                var alts = m.AcceptedItemIds.Where(id => id != primary).Take(5).ToList();
                candidateList.Add((primary, needQty, alts));
            }
        }

        if (extraItemIds != null)
        {
            foreach (string id in extraItemIds)
            {
                if (seen.Add(id))
                {
                    candidateList.Add((id, 0, Array.Empty<string>()));
                }
            }
        }

        bool revealAll = ModConfig.Current.RevealUndiscoveredSources;
        var reports = new List<ItemSourcingReport>();
        var shopping = new List<(string ShopName, string CountyName, string ItemName, int Qty, int TotalStones, int TravelDays)>();
        var poolPurchased = new Dictionary<(string PoolId, string ItemId), int>();
        var countyGroupsAcc = new Dictionary<string, (string CountyName, int Days, bool TpAvail, int TpCost, List<(string LocId, string LocName, string SlotName, string Kind, ShoppingLine Line)> Lines)>(StringComparer.Ordinal);
        int totalStones = 0;

        foreach (var (itemId, needed, alts) in candidateList)
        {
            ItemDefinition? def = content.Items.Find(itemId);
            if (def == null) continue;

            int owned = ItemOperations.CountOf(pool, itemId);
            int reserved = ModConfig.Current.GetReserveFor(itemId);
            KnownSources known = SourceKnowledge.KnownSourcesOf(world, content, world.PlayerPersonId, itemId);
            var knownSiteIds = new HashSet<string>(
                known.Known.Select(k => k.SlotId).Where(s => !string.IsNullOrEmpty(s))!,
                StringComparer.Ordinal);
            KnowledgeLedger ledger = KnowledgeLedger.FromSnapshot(world.Knowledge);
            var homeLocs = new Dictionary<string, string>(StringComparer.Ordinal);

            var shops = new List<ShopOffer>();
            var outOfStock = new List<ShopOffer>();
            var gathers = new List<GatherSiteOffer>();
            bool hiddenAny = false;
            var seenPools = new HashSet<string>(StringComparer.Ordinal);

            foreach (LocationInteriorDefinition interior in content.LocationInteriors)
            {
                string countyId = CountyOf(interior.LocationId);
                if (!world.CountyIds.Contains(countyId, StringComparer.Ordinal)) continue;

                foreach (LocationSlotDefinition slot in interior.Slots)
                {
                    bool visible = revealAll || knownSiteIds.Contains(slot.Id) || SlotVisibility.CanSee(world, ledger, homeLocs, player, slot);

                    // Shop check via MarketRules.ShelfOf (includes acquired stock!)
                    if (slot.ActionList.Contains("trade.buy") && SectCounters.ClosedTo(content, world.Organizations, player, slot, interior.LocationId) == null)
                    {
                        ShopItemDefinition? entry = MarketRules.ShelfEntry(world.ShopStocks, slot, itemId);
                        if (entry != null)
                        {
                            string poolId = MarketPoolDefinition.PoolIdOf(slot.Id);
                            int stock = MarketRules.Available(world.ShopStocks, slot, entry);
                            if (!visible)
                            {
                                hiddenAny = true;
                            }
                            else if (stock > 0)
                            {
                                // Avoid showing duplicate shared-pool counters unless different location
                                if (seenPools.Add(poolId + "@" + interior.LocationId))
                                {
                                    int price = MarketRules.BuyPriceAt(world.ShopStocks, slot, def, content.EconomyModel, entry, player);
                                    var (days, tpAvail, tpCost) = ComputeTravel(world, content, playerCounty, playerLoc, countyId, interior.LocationId);
                                    shops.Add(new ShopOffer(
                                        itemId,
                                        slot.Id,
                                        UiTextHelper.T(slot.DisplayName),
                                        interior.LocationId,
                                        UiTextHelper.T(interior.DisplayName),
                                        countyId,
                                        CountyName(content, countyId),
                                        poolId,
                                        stock,
                                        price,
                                        days,
                                        countyId == playerCounty,
                                        tpAvail,
                                        tpCost,
                                        IsOutOfStock: false,
                                        entry.RestockPerMonth,
                                        entry.Acquired));
                                }
                            }
                            else if (entry.StockMax > 0)
                            {
                                var (days, tpAvail, tpCost) = ComputeTravel(world, content, playerCounty, playerLoc, countyId, interior.LocationId);
                                outOfStock.Add(new ShopOffer(
                                    itemId,
                                    slot.Id,
                                    UiTextHelper.T(slot.DisplayName),
                                    interior.LocationId,
                                    UiTextHelper.T(interior.DisplayName),
                                    countyId,
                                    CountyName(content, countyId),
                                    poolId,
                                    0,
                                    MarketRules.BuyPriceAt(world.ShopStocks, slot, def, content.EconomyModel, entry, player),
                                    days,
                                    countyId == playerCounty,
                                    tpAvail,
                                    tpCost,
                                    IsOutOfStock: true,
                                    entry.RestockPerMonth,
                                    entry.Acquired));
                            }
                        }
                    }

                    // Gather check
                    if (slot.FacilityTagList.Contains("facility.gather", StringComparer.Ordinal))
                    {
                        int band = slot.YieldItemId == itemId ? 0
                            : slot.RareYieldItemId == itemId ? 1
                            : slot.TreasureYieldItemId == itemId ? 2 : -1;
                        if (band >= 0)
                        {
                            if (!visible)
                            {
                                hiddenAny = true;
                            }
                            else
                            {
                                double rate = GatherRules.DailyRate(slot, itemId, band, player, content.Items, 0.0, content.CraftModel);
                                int stock = world.GatherStocks?.GetValueOrDefault(slot.Id) ?? slot.StockMax;
                                GatherAccess access = GatherAccessRules.Of(content, world, player, slot, interior.LocationId);
                                if (access.Kind != GatherAccessKind.Denied)
                                {
                                    var (days, tpAvail, tpCost) = ComputeTravel(world, content, playerCounty, playerLoc, countyId, interior.LocationId);
                                    bool restricted = access.Kind == GatherAccessKind.Poach;
                                    string accNote = access.Kind == GatherAccessKind.Member
                                        ? UiTextHelper.L("宗门(20贡献)", "Sect (20 contrib)")
                                        : restricted
                                            ? UiTextHelper.L("禁地(潜入风险)", "Restricted")
                                            : UiTextHelper.L("公开", "Open");
                                    gathers.Add(new GatherSiteOffer(
                                        itemId,
                                        slot.Id,
                                        UiTextHelper.T(slot.DisplayName),
                                        interior.LocationId,
                                        UiTextHelper.T(interior.DisplayName),
                                        countyId,
                                        CountyName(content, countyId),
                                        stock,
                                        rate,
                                        accNote,
                                        days,
                                        countyId == playerCounty,
                                        tpAvail,
                                        tpCost,
                                        restricted));
                                }
                            }
                        }
                    }
                }
            }

            shops = SortShops(shops, activeSort).Take(8).ToList();
            outOfStock = SortShops(outOfStock, activeSort).Take(4).ToList();
            gathers = SortGathers(gathers, activeSort).Take(6).ToList();

            var otherSources = BuildOtherSources(world, content, itemId, revealAll, known);
            if (!revealAll && known.UnknownPublicCount > 0)
            {
                hiddenAny = true;
            }
            string otherSummary = string.Join(" · ", otherSources.Take(3).Select(o => $"{o.Label}: {o.Detail}"));

            reports.Add(new ItemSourcingReport(
                itemId,
                UiTextHelper.T(def.DisplayName),
                def.Tier,
                owned,
                reserved,
                needed,
                shops,
                outOfStock,
                gathers,
                otherSources,
                alts,
                otherSummary,
                hiddenAny));

            if (needed > 0 && shops.Count > 0)
            {
                int rem = needed;
                foreach (ShopOffer s in shops)
                {
                    if (rem <= 0) break;
                    var poolKey = (s.PoolId, itemId);
                    int alreadyBoughtFromPool = poolPurchased.GetValueOrDefault(poolKey);
                    int poolAvail = Math.Max(0, s.Stock - alreadyBoughtFromPool);
                    if (poolAvail <= 0) continue;

                    int buy = Math.Min(rem, poolAvail);
                    poolPurchased[poolKey] = alreadyBoughtFromPool + buy;
                    int cost = buy * s.UnitPrice;
                    shopping.Add(($"{s.LocationName}·{s.SlotName}", s.CountyName, UiTextHelper.T(def.DisplayName), buy, cost, s.TravelDays));
                    totalStones += cost;
                    rem -= buy;

                    if (!countyGroupsAcc.TryGetValue(s.CountyId, out var grp))
                    {
                        grp = (s.CountyName, s.TravelDays, s.TeleportAvailable, s.TeleportCostStones, new List<(string, string, string, string, ShoppingLine)>());
                        countyGroupsAcc[s.CountyId] = grp;
                    }
                    string note = s.IsAcquired ? UiTextHelper.L("寄售", "Used") : "";
                    grp.Lines.Add((s.LocationId, s.LocationName, s.SlotName, UiTextHelper.L("坊市", "Shop"),
                        new ShoppingLine(itemId, UiTextHelper.T(def.DisplayName), buy, s.UnitPrice, cost, note)));
                }
            }
        }

        var grouped = new List<CountyShoppingGroup>();
        int totalTpStones = 0;
        foreach (var kv in countyGroupsAcc.OrderBy(x => x.Value.Days).ThenBy(x => x.Key, StringComparer.Ordinal))
        {
            var stops = kv.Value.Lines
                .GroupBy(l => (l.LocId, l.LocName, l.SlotName, l.Kind))
                .Select(g =>
                {
                    var lines = g.Select(x => x.Line).ToList();
                    return new ShoppingStop(g.Key.LocId, g.Key.LocName, g.Key.SlotName, g.Key.Kind, lines, lines.Sum(l => l.TotalStones));
                })
                .ToList();
            int sub = stops.Sum(s => s.SubtotalStones);
            if (kv.Value.TpAvail) totalTpStones += kv.Value.TpCost;
            grouped.Add(new CountyShoppingGroup(kv.Key, kv.Value.CountyName, kv.Value.Days, kv.Value.TpAvail, kv.Value.TpCost, stops, sub));
        }

        return new SourcingSummary(reports, shopping, grouped, totalStones, totalTpStones, activeSort);
    }

    public static int EstimateAcquisitionCost(WorldSnapshot world, IContentCatalog content, string itemId, int qty = 1)
    {
        ItemDefinition? def = content.Items.Find(itemId);
        if (def == null || qty <= 0) return 0;

        string playerCounty = CountyOf(world.PlayerCharacter.LocationId);
        int bestUnit = int.MaxValue;
        foreach (LocationInteriorDefinition interior in content.LocationInteriors)
        {
            string cid = CountyOf(interior.LocationId);
            if (!world.CountyIds.Contains(cid, StringComparer.Ordinal)) continue;
            foreach (LocationSlotDefinition slot in interior.Slots)
            {
                if (!slot.ActionList.Contains("trade.buy")) continue;
                ShopItemDefinition? entry = MarketRules.ShelfEntry(world.ShopStocks, slot, itemId);
                if (entry == null) continue;
                int stock = MarketRules.Available(world.ShopStocks, slot, entry);
                if (stock <= 0) continue;
                int p = MarketRules.BuyPriceAt(world.ShopStocks, slot, def, content.EconomyModel, entry, world.PlayerCharacter);
                if (p > 0 && p < bestUnit) bestUnit = p;
            }
        }
        if (bestUnit < int.MaxValue) return bestUnit * qty;
        return MarketRules.BuyPrice(def, content.EconomyModel) * qty;
    }

    public static string ExportChecklist(SourcingSummary summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine(UiTextHelper.L("=== 炼制寻材采购清单 ===", "=== Crafting Material Shopping Checklist ==="));
        if (summary.GroupedShopping.Count > 0)
        {
            foreach (CountyShoppingGroup cg in summary.GroupedShopping)
            {
                string tpTxt = cg.TeleportAvailable
                    ? UiTextHelper.L($" | 传送 {cg.TeleportCostStones}灵石", $" | TP {cg.TeleportCostStones}s")
                    : UiTextHelper.L($" | 陆行 {cg.TravelDays}日", $" | {cg.TravelDays}d");
                sb.AppendLine($"[{cg.CountyName}{tpTxt}] ({cg.SubtotalStones} {UiTextHelper.L("灵石", "stones")})");
                foreach (ShoppingStop stop in cg.Stops)
                {
                    sb.AppendLine($"  • {stop.LocationName} · {stop.SlotName}");
                    foreach (ShoppingLine line in stop.Lines)
                    {
                        sb.AppendLine($"    [ ] {line.ItemName} ×{line.Qty} ({line.TotalStones} {UiTextHelper.L("灵石", "stones")})");
                    }
                }
            }
            sb.AppendLine(UiTextHelper.L(
                $"合计：{summary.EstimatedTotalStones} 灵石" + (summary.EstimatedTeleportStones > 0 ? $" + 传送 {summary.EstimatedTeleportStones} 灵石" : ""),
                $"Total: {summary.EstimatedTotalStones} stones" + (summary.EstimatedTeleportStones > 0 ? $" + {summary.EstimatedTeleportStones} TP" : "")));
        }

        var unbought = summary.Items.Where(i => i.Needed > 0 && i.Shops.Count == 0).ToList();
        if (unbought.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(UiTextHelper.L("需采集/其他途径获取：", "Gather / Other Sources Needed:"));
            foreach (ItemSourcingReport r in unbought)
            {
                string hint = r.Gathers.Count > 0
                    ? $"{r.Gathers[0].CountyName}·{r.Gathers[0].LocationName}·{r.Gathers[0].SlotName}"
                    : r.OtherSourcesSummary;
                sb.AppendLine($"  [ ] {r.ItemName} ×{r.Needed} — {hint}");
            }
        }
        return sb.ToString();
    }

    private static string PickBestAcceptedItem(
        WorldSnapshot world,
        IContentCatalog content,
        WorldCharacter pool,
        IReadOnlyList<string> accepted,
        string sortMode)
    {
        if (accepted.Count == 1) return accepted[0];
        return accepted
            .OrderBy(id =>
            {
                int owned = Math.Max(0, ItemOperations.CountOf(pool, id) - ModConfig.Current.GetReserveFor(id));
                return owned > 0 ? 0 : 1;
            })
            .ThenBy(id => sortMode == "cheapest" ? (content.Items.Find(id)?.BaseValueStones ?? 999999) : 0)
            .First();
    }

    private static IEnumerable<ShopOffer> SortShops(IEnumerable<ShopOffer> shops, string sortMode) => sortMode switch
    {
        "closest" => shops.OrderBy(s => s.TeleportAvailable ? 0 : 1).ThenBy(s => s.TravelDays).ThenBy(s => s.UnitPrice),
        "fastest" => shops.OrderBy(s => s.TeleportAvailable ? 0 : 1).ThenBy(s => s.TeleportCostStones).ThenBy(s => s.TravelDays),
        "easiest" => shops.OrderByDescending(s => s.Stock).ThenBy(s => s.TravelDays).ThenBy(s => s.UnitPrice),
        _ => shops.OrderBy(s => s.UnitPrice).ThenBy(s => s.TravelDays)
    };

    private static IEnumerable<GatherSiteOffer> SortGathers(IEnumerable<GatherSiteOffer> gathers, string sortMode) => sortMode switch
    {
        "closest" => gathers.OrderBy(g => g.TeleportAvailable ? 0 : 1).ThenBy(g => g.TravelDays).ThenByDescending(g => g.DailyRate),
        "fastest" => gathers.OrderByDescending(g => g.DailyRate).ThenBy(g => g.TravelDays),
        "easiest" => gathers.OrderBy(g => g.IsRestricted ? 1 : 0).ThenByDescending(g => g.Stock).ThenByDescending(g => g.DailyRate),
        _ => gathers.OrderBy(g => g.TravelDays).ThenByDescending(g => g.DailyRate)
    };

    private static IReadOnlyList<OtherSourceEntry> BuildOtherSources(
        WorldSnapshot world,
        IContentCatalog content,
        string itemId,
        bool revealAll,
        KnownSources known)
    {
        var list = new List<OtherSourceEntry>();
        try
        {
            ItemWhereabouts wb = ItemWhereaboutsQuery.Of(world, content, itemId);
            foreach (WhereaboutsRoute route in wb.Routes)
            {
                if (route.Kind is ItemSourceKind.Shop or ItemSourceKind.Gather)
                {
                    // Check appointed traders on Shop route
                    if (route.Kind == ItemSourceKind.Shop && route.People != null && route.People.Count > 0)
                    {
                        list.Add(new OtherSourceEntry(ItemSourceKind.Shop,
                            UiTextHelper.L("行商/特派", "Trader"),
                            string.Join(", ", route.People.Take(3).Select(UiTextHelper.T))));
                    }
                    continue;
                }

                if (!revealAll && route.Kind is ItemSourceKind.Ruins or ItemSourceKind.Sanctuary)
                {
                    bool hasKnownRealm = known.Known.Any(k => !string.IsNullOrEmpty(k.LineId));
                    if (!hasKnownRealm) continue;
                }

                switch (route.Kind)
                {
                    case ItemSourceKind.Beast:
                        var beastNames = route.Species
                            .Select(sid => content.BeastCatalog.Species.FirstOrDefault(b => b.Id == sid)?.Name ?? sid)
                            .Select(UiTextHelper.T)
                            .Take(3);
                        list.Add(new OtherSourceEntry(ItemSourceKind.Beast, UiTextHelper.L("妖兽掉落", "Beast Drop"), string.Join(", ", beastNames)));
                        break;
                    case ItemSourceKind.Garden:
                        var gBeasts = route.Species
                            .Select(sid => content.BeastCatalog.Species.FirstOrDefault(b => b.Id == sid)?.Name ?? sid)
                            .Select(UiTextHelper.T)
                            .Take(3);
                        list.Add(new OtherSourceEntry(ItemSourceKind.Garden, UiTextHelper.L("灵兽园产出", "Beast Garden"), string.Join(", ", gBeasts)));
                        break;
                    case ItemSourceKind.Ruins:
                    case ItemSourceKind.Sanctuary:
                        var rNames = route.Lines
                            .Select(lid => content.RealmLines.FirstOrDefault(r => r.Id == lid)?.DisplayName ?? lid)
                            .Select(UiTextHelper.T)
                            .Take(3);
                        list.Add(new OtherSourceEntry(route.Kind, UiTextHelper.L("秘境/洞天", "Ruins"), string.Join(", ", rNames)));
                        break;
                    case ItemSourceKind.SectExchange:
                        list.Add(new OtherSourceEntry(ItemSourceKind.SectExchange, UiTextHelper.L("宗门兑换", "Sect Exchange"),
                            string.Join(", ", route.Sects.Take(3).Select(UiTextHelper.T))));
                        break;
                    case ItemSourceKind.Jinyuan:
                        list.Add(new OtherSourceEntry(ItemSourceKind.Jinyuan, UiTextHelper.L("金源/上界", "Jinyuan"), UiTextHelper.L("上界商路", "Upper Realm")));
                        break;
                }
            }

            // Check if craftable by player
            ItemCodexPage? codex = ItemCodex.Of(content, null, itemId);
            if (codex != null && codex.Makers.Any(m => m.Kind == CodexMakerKind.Player))
            {
                var rNames = codex.Makers.Where(m => m.Kind == CodexMakerKind.Player).Select(m => UiTextHelper.T(m.Recipe.DisplayName)).Take(2);
                list.Add(new OtherSourceEntry(ItemSourceKind.Holders, UiTextHelper.L("可自制", "Craftable"), string.Join(", ", rNames)));
            }
        }
        catch { }

        return list;
    }

    private static (int Days, bool TeleportAvailable, int TeleportCostStones) ComputeTravel(
        WorldSnapshot world,
        IContentCatalog content,
        string fromCounty,
        string fromLoc,
        string toCounty,
        string toLoc)
    {
        if (string.IsNullOrEmpty(fromLoc) || string.IsNullOrEmpty(toLoc) || fromLoc == toLoc)
        {
            return (0, false, 0);
        }

        TeleportRouteDefinition? tp = TeleportLinks.Between(world, content, fromLoc, toLoc);
        if (tp != null && tp.Condition == "open")
        {
            return (0, true, tp.StoneCost);
        }

        if (CountyRef.SameCounty(fromCounty, toCounty))
        {
            int d = ErrandService.Route(content, toCounty, fromLoc, toLoc)?.Days ?? 0;
            return (d, false, 0);
        }

        // BFS over InterCountyRouteIndex.AreaGraph for accurate multi-county overland days
        var direct = InterCountyRouteIndex.BetweenCounties(content.InterCountyRoutes, fromCounty, toCounty);
        if (direct != null)
        {
            return (Math.Max(1, direct.Days), false, 0);
        }

        string? startArea = CountyRef.AreaOf(fromCounty);
        string? endArea = CountyRef.AreaOf(toCounty);
        if (!string.IsNullOrEmpty(startArea) && !string.IsNullOrEmpty(endArea))
        {
            var graph = InterCountyRouteIndex.AreaGraph(content.InterCountyRoutes);
            var visited = new HashSet<string>(StringComparer.Ordinal) { startArea };
            var queue = new Queue<(string Area, int Days)>();
            queue.Enqueue((startArea, 0));
            while (queue.Count > 0)
            {
                var (cur, days) = queue.Dequeue();
                if (cur == endArea) return (days, false, 0);
                if (!graph.TryGetValue(cur, out var neighbors)) continue;
                foreach (string next in neighbors)
                {
                    if (!visited.Add(next)) continue;
                    int leg = InterCountyRouteIndex.BetweenAreas(content.InterCountyRoutes, cur, next)?.Days ?? 2;
                    queue.Enqueue((next, days + Math.Max(1, leg)));
                }
            }
        }

        return (3, false, 0);
    }

    private static string CountyOf(string locationId) =>
        CountyRef.Of(locationId) ?? string.Empty;

    private static string CountyName(IContentCatalog content, string countyId) =>
        UiTextHelper.T(content.Counties.FirstOrDefault(c => c.Id == countyId)?.DisplayName ?? countyId);
}
