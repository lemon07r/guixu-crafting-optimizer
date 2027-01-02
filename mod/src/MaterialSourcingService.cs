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

public enum RestockKind
{
    None,
    Monthly,
    AnnualSeldom,
    AnnualBook,
    RotatingBook,
    Halted,
    DepletedFunds
}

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
    bool IsAcquired = false,
    int StockMax = 0,
    int SharedPoolSiteCount = 1,
    string SharedPoolOtherSites = "",
    RestockKind Restock = RestockKind.None,
    int EffectiveRestockUnits = 0,
    bool IsSameLocation = false,
    bool ViaHubTeleport = false,
    int BestTotalDays = 0,
    int MarginalTotalForNeed = 0);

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
    bool IsRestricted = false,
    int StockCapacity = 0,
    double DailyRegen = 0.0,
    int AccessTier = 0, // 0=Open, 1=Worker, 2=Member(20 contrib), 3=Poach
    bool IsTimed = true,
    bool IsSameLocation = false,
    bool ViaHubTeleport = false,
    int BestTotalDays = 0);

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
    bool HasUndiscoveredHidden,
    int BoughtQty = 0,
    int ShortfallQty = 0,
    int TotalShopStock = 0,
    int TotalGatherStock = 0,
    int HiddenShopCount = 0,
    int HiddenGatherCount = 0,
    string Recommendation = "",
    bool Named = true);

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
    string SortMode,
    int TotalShortfallQty = 0,
    string OverallRecommendation = "");

public sealed record ItemAcquisitionSnapshot(
    string ItemId,
    int TotalShopStock,
    int BestUnitBuyPrice,
    int TotalGatherStock,
    double BestGatherDailyRate,
    bool HasOpenGather,
    bool HasKnownVendor,
    bool HasAnyKnownSource,
    IReadOnlyList<ShopOffer> KnownPools,
    int OpenGatherStock = 0)
{
    /// <summary>Fields that charge contribution per day. OpenGatherStock already holds what this item alone could take there.</summary>
    public IReadOnlyList<SectField> SectFields { get; init; } = Array.Empty<SectField>();
}

public sealed record SectField(string OrganizationId, int AffordableDays, double DailyRate, int Stock);

/// <summary>What the player listed, plus whatever the reserved plans need. Quantities are full needs: building the list subtracts owned stock once.</summary>
public static class ShoppingBasket
{
    private static (Guid World, string Player) _owner;
    private static readonly Dictionary<string, (int Qty, HashSet<string> Sources)> Entries = new(StringComparer.Ordinal);
    private static readonly List<SavedPlan> Listed = new();

    public static int Count => Entries.Keys.Concat(AllPlans.SelectMany(p => p.Needs).Select(n => n.ItemId)).Distinct(StringComparer.Ordinal).Count();

    private static IEnumerable<SavedPlan> AllPlans => Listed.Concat(PlanReservations.Plans);

    /// <summary>Something to clear or remove by hand; reserved plans are released in the planner.</summary>
    public static bool HasOwnEntries => Entries.Count > 0 || Listed.Count > 0;

    public static bool IsOwnEntry(string itemId) => Entries.ContainsKey(itemId) || Listed.Any(p => p.Needs.Any(n => n.ItemId == itemId));

    /// <summary>An heir keeps the world's ID, so the player counts too.</summary>
    public static void EnsureWorld(WorldSnapshot? world)
    {
        if (world == null) return;
        var owner = (world.WorldId, world.PlayerPersonId);
        if (_owner.World != Guid.Empty && _owner != owner) Forget();
        _owner = owner;
    }

    public static void Forget()
    {
        Clear();
        PlanReservations.Clear();
    }

    public static void Add(string itemId, int qty, string sourceLabel = "", WorldSnapshot? world = null)
    {
        EnsureWorld(world);
        if (string.IsNullOrEmpty(itemId) || qty <= 0) return;
        if (!Entries.TryGetValue(itemId, out var cur))
        {
            cur = (0, new HashSet<string>(StringComparer.Ordinal));
            Entries[itemId] = cur;
        }
        if (!string.IsNullOrEmpty(sourceLabel)) cur.Sources.Add(sourceLabel);
        Entries[itemId] = (cur.Qty + qty, cur.Sources);
    }

    public static void AddPlan(WorldSnapshot world, SavedPlan plan)
    {
        EnsureWorld(world);
        Listed.Add(plan);
    }

    /// <summary>A plan that was listed first and is reserved now must not count twice.</summary>
    internal static void Unlist(SavedPlan plan)
    {
        int at = Listed.FindIndex(p => p.ItemId == plan.ItemId && p.RecipeName == plan.RecipeName && p.Tier == plan.Tier
            && p.Units == plan.Units && p.Tray == plan.Tray);
        if (at >= 0) Listed.RemoveAt(at);
    }

    /// <summary>
    /// For a shortage that already excludes owned stock: owned pieces that no entry covers yet are added, because BuildSummary subtracts them.
    /// ownedUsable is owned minus reserve, so it is negative while the reserve is not full.
    /// reservedShare is the part of the shortage that reserved plans, which the list counts already, still have to buy.
    /// </summary>
    public static void AddShort(string itemId, int shortQty, int ownedUsable, string sourceLabel, WorldSnapshot world, int reservedShare = 0)
    {
        shortQty = Math.Max(1, shortQty - reservedShare);
        EnsureWorld(world);
        int listed = Entries.GetValueOrDefault(itemId).Qty + AllPlans.SelectMany(p => p.Needs).Where(n => n.ItemId == itemId).Sum(n => n.Quantity);
        Add(itemId, listed == 0 ? Math.Max(1, shortQty + ownedUsable) : shortQty + Math.Max(0, ownedUsable - listed), sourceLabel, world);
    }

    public static void Remove(string itemId)
    {
        Entries.Remove(itemId);
        for (int i = Listed.Count - 1; i >= 0; i--)
        {
            Listed[i] = Listed[i] with { Needs = Listed[i].Needs.Where(n => n.ItemId != itemId).ToArray() };
            if (Listed[i].Needs.Count == 0) Listed.RemoveAt(i);
        }
    }

    public static void Clear()
    {
        Entries.Clear();
        Listed.Clear();
    }

    public static SourcingSummary BuildSummary(
        WorldSnapshot world,
        IContentCatalog content,
        string? sortMode = null,
        bool subtractOwned = true)
    {
        EnsureWorld(world);
        var reqs = Entries.Select(kv => (Id: kv.Key, kv.Value.Qty, Source: string.Join(", ", kv.Value.Sources)))
            .Concat(AllPlans.SelectMany(p => p.Needs.Select(n => (Id: n.ItemId, Qty: n.Quantity, Source: p.Name(content)))))
            .Select(x => new MissingRequirement(
                Role: x.Source.Length > 0 ? x.Source : x.Id,
                Tier: 0,
                ShortQty: x.Qty,
                AcceptedItemIds: new[] { x.Id },
                BlockedByProtection: false)).ToList();

        return MaterialSourcingService.BuildSummary(world, content, reqs, extraItemIds: null, sortMode: sortMode, subtractOwnedForBasket: subtractOwned);
    }
}

public static class MaterialSourcingService
{
    private const int DisplayMaxShops = 8;
    private const int DisplayMaxOutOfStock = 4;
    private const int DisplayMaxGathers = 6;

    internal readonly record struct TravelEstimate(
        int OverlandDays,
        int BestTotalDays,
        bool TeleportAvailable,
        int TeleportCostStones,
        bool ViaHubTeleport,
        bool IsLocal,
        bool IsSameLocation);

    private sealed record PoolCandidate(
        ShopOffer Offer,
        LocationSlotDefinition Slot,
        ShopItemDefinition Entry,
        ItemDefinition Item,
        double ReputeFactor);

    public static SourcingSummary BuildSingleItemSummary(
        WorldSnapshot world,
        IContentCatalog content,
        string itemId,
        int neededQty = 0,
        string? sortMode = null,
        bool disclosed = false)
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
        return BuildSummary(world, content, reqs, extra, sortMode, disclosed: disclosed ? new[] { itemId } : null);
    }

    public static SourcingSummary BuildSummary(
        WorldSnapshot world,
        IContentCatalog content,
        IReadOnlyList<MissingRequirement> missing,
        IReadOnlyList<string>? extraItemIds = null,
        string? sortMode = null,
        bool subtractOwnedForBasket = false,
        bool fillReserve = false,
        IReadOnlyCollection<string>? disclosed = null)
    {
        string Name(string id) => UiTextHelper.MaterialName(world, content, id, disclosed?.Contains(id) ?? false);
        string activeSort = ModConfig.NormalizeSortMode(sortMode ?? ModConfig.Current.SourcingSortMode);
        WorldCharacter player = world.PlayerCharacter;
        string playerLoc = player.LocationId;
        string playerCounty = CountyOf(playerLoc);
        string? homeLoc = FamilyBirths.PlayerHome(world, content);

        WorldCharacter pool = new CraftingService(content).MaterialPoolAt(world, world.PlayerPersonId, playerLoc);

        // Merge duplicate primary items by summing needed quantities rather than dropping subsequent requirements.
        var mergedOrder = new List<string>();
        var mergedNeeds = new Dictionary<string, int>(StringComparer.Ordinal);
        var mergedAlts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var altPools = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        foreach (MissingRequirement m in missing)
        {
            if (m.AcceptedItemIds.Count == 0) continue;
            string primary = PickBestAcceptedItem(world, content, pool, m.AcceptedItemIds, activeSort);
            int needQty = m.ShortQty;

            if (!mergedNeeds.ContainsKey(primary))
            {
                mergedOrder.Add(primary);
                mergedNeeds[primary] = needQty;
                mergedAlts[primary] = m.AcceptedItemIds.Where(id => id != primary).ToList();
                altPools[primary] = m.AcceptedItemIds;
            }
            else
            {
                mergedNeeds[primary] += needQty;
                foreach (string alt in m.AcceptedItemIds)
                {
                    if (alt != primary && !mergedAlts[primary].Contains(alt, StringComparer.Ordinal))
                    {
                        mergedAlts[primary].Add(alt);
                    }
                }
            }
        }

        if (subtractOwnedForBasket || fillReserve)
        {
            foreach (string id in mergedOrder.Where(id => mergedNeeds[id] > 0))
            {
                int usable = ItemOperations.CountOf(pool, id) - ModConfig.Current.GetReserveFor(id);
                mergedNeeds[id] = Math.Max(0, mergedNeeds[id] - (subtractOwnedForBasket ? usable : Math.Min(0, usable)));
            }
        }

        if (extraItemIds != null)
        {
            foreach (string id in extraItemIds)
            {
                if (!mergedNeeds.ContainsKey(id))
                {
                    mergedOrder.Add(id);
                    mergedNeeds[id] = 0;
                    mergedAlts[id] = Array.Empty<string>().ToList();
                    altPools[id] = new[] { id };
                }
            }
        }

        bool revealAll = ModConfig.Current.RevealUndiscoveredSources;
        var reachableAreas = BuildReachableAreas(world, content);
        var travelCache = new Dictionary<string, TravelEstimate>(StringComparer.Ordinal);
        // Discovery pass over ALL reachable interiors/pools without display truncation.
        var discoveredByItem = new Dictionary<string, (
            List<PoolCandidate> Shops,
            List<ShopOffer> OutOfStock,
            List<GatherSiteOffer> Gathers,
            int HiddenShops,
            int HiddenGathers,
            KnownSources Known)>(StringComparer.Ordinal);

        foreach (string itemId in mergedOrder)
        {
            int needQty = Math.Max(1, mergedNeeds[itemId]);
            discoveredByItem[itemId] = DiscoverItemSources(
                world, content, player, playerCounty, playerLoc, homeLoc,
                reachableAreas, travelCache, itemId, needQty, revealAll);
        }

        // Pre-compute county multi-item coverage bonus for route consolidation.
        var countyItemCoverage = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string itemId in mergedOrder)
        {
            if (mergedNeeds[itemId] <= 0) continue;
            foreach (string cid in discoveredByItem[itemId].Shops.Select(s => s.Offer.CountyId).Distinct(StringComparer.Ordinal))
            {
                countyItemCoverage[cid] = countyItemCoverage.GetValueOrDefault(cid) + 1;
            }
        }

        var reports = new List<ItemSourcingReport>();
        var shopping = new List<(string ShopName, string CountyName, string ItemName, int Qty, int TotalStones, int TravelDays)>();
        var poolPurchased = new Dictionary<(string PoolId, string ItemId), int>();
        var countyGroupsAcc = new Dictionary<string, (string CountyName, int Days, bool TpAvail, int TpCost, List<(string LocId, string LocName, string SlotName, string Kind, ShoppingLine Line)> Lines)>(StringComparer.Ordinal);
        int totalStones = 0;
        int totalShortfall = 0;

        foreach (string itemId in mergedOrder)
        {
            ItemDefinition? def = content.Items.Find(itemId);
            if (def == null) continue;

            int needed = mergedNeeds[itemId];
            int owned = ItemOperations.CountOf(pool, itemId);
            int reserved = ModConfig.Current.GetReserveFor(itemId);
            var disc = discoveredByItem[itemId];
            var alts = mergedAlts[itemId].Take(6).ToList();

            var sortedShopCandidates = SortShopCandidates(disc.Shops, activeSort, Math.Max(1, needed), countyItemCoverage).ToList();
            var sortedOos = SortShops(disc.OutOfStock, activeSort).ToList();
            var sortedGathers = SortGathers(disc.Gathers, activeSort, Math.Max(1, needed)).ToList();

            var otherSources = BuildOtherSources(world, content, itemId, revealAll, disc.Known);
            bool hiddenAny = disc.HiddenShops > 0 || disc.HiddenGathers > 0 || (!revealAll && disc.Known.UnknownPublicCount > 0);
            string otherSummary = string.Join(" · ", otherSources.Take(3).Select(o => $"{o.Label}: {o.Detail}"));

            // Allocate across ALL deduplicated pools (never truncated by display limit!)
            int bought = 0;
            int rem = needed;
            if (needed > 0 && sortedShopCandidates.Count > 0)
            {
                foreach (PoolCandidate cand in sortedShopCandidates)
                {
                    if (rem <= 0) break;
                    ShopOffer s = cand.Offer;
                    var poolKey = (s.PoolId, itemId);
                    int alreadyBoughtFromPool = poolPurchased.GetValueOrDefault(poolKey);
                    int poolAvail = Math.Max(0, s.Stock - alreadyBoughtFromPool);
                    if (poolAvail <= 0) continue;

                    int buy = Math.Min(rem, poolAvail);
                    int cost = ComputeMarginalBuyTotal(world, content, player, cand, alreadyBoughtFromPool, buy);
                    int avgUnit = Math.Max(1, (int)Math.Round(cost / (double)buy));
                    poolPurchased[poolKey] = alreadyBoughtFromPool + buy;
                    bought += buy;
                    rem -= buy;

                    shopping.Add(($"{s.LocationName}·{s.SlotName}", s.CountyName, Name(itemId), buy, cost, s.BestTotalDays));
                    totalStones += cost;

                    if (!countyGroupsAcc.TryGetValue(s.CountyId, out var grp))
                    {
                        grp = (s.CountyName, s.BestTotalDays, s.TeleportAvailable, s.TeleportCostStones, new List<(string, string, string, string, ShoppingLine)>());
                        countyGroupsAcc[s.CountyId] = grp;
                    }
                    string note = s.IsAcquired ? UiTextHelper.L("寄售", "Used") : "";
                    if (s.SharedPoolSiteCount > 1)
                    {
                        string sharedTag = UiTextHelper.L($"共池{s.SharedPoolSiteCount}处", $"Pool×{s.SharedPoolSiteCount}");
                        note = string.IsNullOrEmpty(note) ? sharedTag : $"{note}/{sharedTag}";
                    }
                    grp.Lines.Add((s.LocationId, s.LocationName, s.SlotName, UiTextHelper.L("坊市", "Shop"),
                        new ShoppingLine(itemId, Name(itemId), buy, avgUnit, cost, note)));
                }
            }

            // Spill unfulfilled remainder to alternative accepted items when available in shops.
            if (rem > 0 && altPools.TryGetValue(itemId, out var acceptedPool) && acceptedPool.Count > 1)
            {
                foreach (string altId in acceptedPool)
                {
                    if (rem <= 0 || altId == itemId) continue;
                    ItemDefinition? altDef = content.Items.Find(altId);
                    if (altDef == null) continue;
                    var altDisc = DiscoverItemSources(
                        world, content, player, playerCounty, playerLoc, homeLoc,
                        reachableAreas, travelCache, altId, rem, revealAll);
                    var altSorted = SortShopCandidates(altDisc.Shops, activeSort, rem, countyItemCoverage).ToList();
                    foreach (PoolCandidate cand in altSorted)
                    {
                        if (rem <= 0) break;
                        ShopOffer s = cand.Offer;
                        var poolKey = (s.PoolId, altId);
                        int already = poolPurchased.GetValueOrDefault(poolKey);
                        int avail = Math.Max(0, s.Stock - already);
                        if (avail <= 0) continue;

                        int buy = Math.Min(rem, avail);
                        int cost = ComputeMarginalBuyTotal(world, content, player, cand, already, buy);
                        int avgUnit = Math.Max(1, (int)Math.Round(cost / (double)buy));
                        poolPurchased[poolKey] = already + buy;
                        bought += buy;
                        rem -= buy;

                        shopping.Add(($"{s.LocationName}·{s.SlotName}", s.CountyName, Name(altId), buy, cost, s.BestTotalDays));
                        totalStones += cost;

                        if (!countyGroupsAcc.TryGetValue(s.CountyId, out var grp))
                        {
                            grp = (s.CountyName, s.BestTotalDays, s.TeleportAvailable, s.TeleportCostStones, new List<(string, string, string, string, ShoppingLine)>());
                            countyGroupsAcc[s.CountyId] = grp;
                        }
                        string note = UiTextHelper.L($"替代 {Name(itemId)}", $"Alt for {Name(itemId)}");
                        grp.Lines.Add((s.LocationId, s.LocationName, s.SlotName, UiTextHelper.L("坊市", "Shop"),
                            new ShoppingLine(altId, Name(altId), buy, avgUnit, cost, note)));
                    }
                }
            }

            totalShortfall += Math.Max(0, rem);

            var displayShops = sortedShopCandidates.Select(c => c.Offer).Take(DisplayMaxShops).ToList();
            var displayOos = sortedOos.Take(DisplayMaxOutOfStock).ToList();
            var displayGathers = sortedGathers.Take(DisplayMaxGathers).ToList();
            int totalShopStock = sortedShopCandidates.Sum(c => c.Offer.Stock);
            int totalGatherStock = sortedGathers.Sum(g => g.Stock);

            string rec = BuildItemRecommendation(
                needed, bought, rem, sortedShopCandidates.Select(c => c.Offer).ToList(), sortedOos, sortedGathers);

            reports.Add(new ItemSourcingReport(
                itemId,
                Name(itemId),
                def.Tier,
                owned,
                reserved,
                needed,
                displayShops,
                displayOos,
                displayGathers,
                otherSources,
                alts,
                otherSummary,
                hiddenAny,
                BoughtQty: bought,
                ShortfallQty: Math.Max(0, rem),
                TotalShopStock: totalShopStock,
                TotalGatherStock: totalGatherStock,
                HiddenShopCount: disc.HiddenShops,
                HiddenGatherCount: disc.HiddenGathers,
                Recommendation: rec,
                Named: (disclosed?.Contains(itemId) ?? false) || UiTextHelper.IsNamed(world, content, itemId)));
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
            if (kv.Value.TpAvail && kv.Value.TpCost > 0) totalTpStones += kv.Value.TpCost;
            grouped.Add(new CountyShoppingGroup(kv.Key, kv.Value.CountyName, kv.Value.Days, kv.Value.TpAvail, kv.Value.TpCost, stops, sub));
        }

        string overallRec = BuildOverallRecommendation(reports, grouped, totalShortfall);
        return new SourcingSummary(reports, shopping, grouped, totalStones, totalTpStones, activeSort, totalShortfall, overallRec);
    }

    // One entry per reveal setting: a planner that reveals sources still asks for both.
    private static readonly (WorldSnapshot? World, Dictionary<string, ItemAcquisitionSnapshot> Index)[] _acqIndexCache = new (WorldSnapshot?, Dictionary<string, ItemAcquisitionSnapshot>)[2];
    private static readonly object _acqIndexLock = new();

    public static ItemAcquisitionSnapshot InspectAcquisition(
        WorldSnapshot world,
        IContentCatalog content,
        string itemId,
        bool includeUndiscovered = false)
    {
        if (string.IsNullOrEmpty(itemId) || content.Items.Find(itemId) == null)
        {
            return new ItemAcquisitionSnapshot(itemId, 0, int.MaxValue, 0, 0.0, false, false, false, Array.Empty<ShopOffer>());
        }

        Dictionary<string, ItemAcquisitionSnapshot> index;
        lock (_acqIndexLock)
        {
            ref var cached = ref _acqIndexCache[includeUndiscovered ? 1 : 0];
            if (ReferenceEquals(cached.World, world))
            {
                index = cached.Index;
            }
            else
            {
                index = BuildWorldAcquisitionIndex(world, content, includeUndiscovered);
                cached = (world, index);
            }
        }

        return index.TryGetValue(itemId, out ItemAcquisitionSnapshot? snap)
            ? snap
            : new ItemAcquisitionSnapshot(itemId, 0, int.MaxValue, 0, 0.0, false, false, false, Array.Empty<ShopOffer>());
    }

    private static Dictionary<string, ItemAcquisitionSnapshot> BuildWorldAcquisitionIndex(
        WorldSnapshot world,
        IContentCatalog content,
        bool includeUndiscovered)
    {
        WorldCharacter player = world.PlayerCharacter;
        string playerLoc = player.LocationId;
        string playerCounty = CountyOf(playerLoc);
        string? homeLoc = FamilyBirths.PlayerHome(world, content);
        var reachable = BuildReachableAreas(world, content);
        var travelCache = new Dictionary<string, TravelEstimate>(StringComparer.Ordinal);
        var knownSitesByItem = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        var shopsByItemPool = new Dictionary<string, Dictionary<string, ShopOffer>>(StringComparer.Ordinal);
        var oosByItem = new Dictionary<string, bool>(StringComparer.Ordinal);
        var gatherByItem = new Dictionary<string, (int Stock, double BestRate, bool HasOpen, int OpenStock)>(StringComparer.Ordinal);
        var sectByItem = new Dictionary<string, List<SectField>>(StringComparer.Ordinal);

        foreach (LocationInteriorDefinition interior in content.LocationInteriors)
        {
            string areaId = AreaOf(interior.LocationId);
            if (!reachable.Contains(areaId)) continue;
            string countyId = CountyOf(interior.LocationId);
            if (string.IsNullOrEmpty(countyId)) countyId = areaId;

            TravelEstimate? locTravel = null;

            foreach (LocationSlotDefinition rawSlot in interior.Slots)
            {
                LocationSlotDefinition slot = LocationRuntime.EffectiveSlot(rawSlot, world);
                bool baseVisible = includeUndiscovered
                    || interior.LocationId == playerLoc
                    || (!string.IsNullOrEmpty(homeLoc) && interior.LocationId == homeLoc);

                if (slot.ActionList.Contains("trade.buy") && SectCounters.ClosedTo(content, world.Organizations, player, slot, interior.LocationId) == null)
                {
                    string poolId = MarketPoolDefinition.PoolIdOf(slot.Id);
                    double reputeFactor = MarketRules.LocalBuyFactor(world, content, interior.LocationId, player.PersonId);
                    foreach (ShopItemDefinition entry in MarketRules.ShelfOf(world.ShopStocks, slot))
                    {
                        ItemDefinition? def = content.Items.Find(entry.ItemId);
                        if (def == null) continue;
                        bool visible = baseVisible || IsSlotKnownForItem(world, content, knownSitesByItem, entry.ItemId, slot.Id);
                        if (!visible) continue;

                        int stock = MarketRules.Available(world.ShopStocks, slot, entry);
                        if (stock > 0)
                        {
                            locTravel ??= GetTravelCached(travelCache, world, content, playerCounty, playerLoc, countyId, interior.LocationId);
                            int price = MarketRules.BuyPriceAt(world.ShopStocks, slot, def, content.EconomyModel, entry, player, reputeFactor);
                            var offer = new ShopOffer(
                                entry.ItemId, slot.Id, UiTextHelper.T(slot.DisplayName),
                                interior.LocationId, UiTextHelper.T(interior.DisplayName),
                                countyId, AreaName(content, countyId), poolId,
                                stock, price, locTravel.Value.BestTotalDays, locTravel.Value.IsLocal,
                                locTravel.Value.TeleportAvailable, locTravel.Value.TeleportCostStones,
                                IsSameLocation: locTravel.Value.IsSameLocation,
                                ViaHubTeleport: locTravel.Value.ViaHubTeleport,
                                BestTotalDays: locTravel.Value.BestTotalDays);

                            if (!shopsByItemPool.TryGetValue(entry.ItemId, out var poolMap))
                            {
                                poolMap = new Dictionary<string, ShopOffer>(StringComparer.Ordinal);
                                shopsByItemPool[entry.ItemId] = poolMap;
                            }
                            if (!poolMap.TryGetValue(poolId, out var existing) || IsBetterPoolCounter(offer, existing))
                            {
                                poolMap[poolId] = offer;
                            }
                        }
                        else if (entry.StockMax > 0)
                        {
                            oosByItem[entry.ItemId] = true;
                        }
                    }
                }

                if (slot.ActionList.Contains("facility.gather")
                    && slot.Condition != "sealed" && slot.Condition != "collapsed"
                    && slot.State != "damaged" && slot.State != "vacant" && slot.YieldMax > 0)
                {
                    GatherAccess access = GatherAccessRules.Of(content, world, player, slot, interior.LocationId);
                    if (access.Kind == GatherAccessKind.Denied) continue;

                    for (int band = 0; band <= 2; band++)
                    {
                        string? yId = band == 0 ? slot.YieldItemId : band == 1 ? slot.RareYieldItemId : slot.TreasureYieldItemId;
                        if (string.IsNullOrEmpty(yId)) continue;
                        if (!baseVisible && !IsSlotKnownForItem(world, content, knownSitesByItem, yId, slot.Id)) continue;

                        bool isTimed = GatherRules.UsesTimedGathering(slot, content.Items);
                        double rate;
                        if (isTimed)
                        {
                            double bonus = CraftAffinityRules.HarvestBonusPct(
                                player, content.Items, content.Effects, content.Engravings, content.CultivationMethods, content.CombatMethods, yId);
                            rate = GatherRules.DailyRate(slot, yId, band, player, content.Items, bonus, content.CraftModel)
                                * FieldTending.HarvestSpeed(world, content, slot);
                            if (rate <= 0.0) continue;
                        }
                        else
                        {
                            double avgYield = (slot.YieldMin + slot.YieldMax) * 0.5;
                            rate = band == 0 ? avgYield : band == 1 ? avgYield * 0.10 : avgYield * 0.02;
                        }

                        int stock = GatherRules.Available(slot, world.GatherStocks, band);
                        bool isOpen = access.Kind is GatherAccessKind.Open or GatherAccessKind.Worker
                            || (access.Kind == GatherAccessKind.Member && access.ContributionCost == 0);
                        if (!isOpen && access.Kind == GatherAccessKind.Member && stock > 0
                            && world.Organizations?.FirstOrDefault(o => o.Id == access.OwnerOrganizationId) is { } sect)
                        {
                            if (!sectByItem.TryGetValue(yId, out var fields)) sectByItem[yId] = fields = new List<SectField>();
                            fields.Add(new SectField(sect.Id, ContributionExchangeService.BalanceOf(sect, player.PersonId) / access.ContributionCost, rate, stock));
                        }
                        var prev = gatherByItem.GetValueOrDefault(yId);
                        gatherByItem[yId] = (
                            prev.Stock + stock,
                            Math.Max(prev.BestRate, rate),
                            prev.HasOpen || (isOpen && (stock > 0 || rate > 0)),
                            prev.OpenStock + (isOpen ? stock : 0));
                    }
                }
            }
        }

        var result = new Dictionary<string, ItemAcquisitionSnapshot>(StringComparer.Ordinal);
        var allIds = new HashSet<string>(shopsByItemPool.Keys, StringComparer.Ordinal);
        foreach (string id in oosByItem.Keys) allIds.Add(id);
        foreach (string id in gatherByItem.Keys) allIds.Add(id);

        foreach (string id in allIds)
        {
            var pools = shopsByItemPool.TryGetValue(id, out var pm)
                ? pm.Values.OrderBy(s => s.UnitPrice).ThenBy(s => s.BestTotalDays).ToList()
                : new List<ShopOffer>();
            int totalShopStock = pools.Sum(p => p.Stock);
            int bestBuy = pools.Count > 0 ? pools[0].UnitPrice : int.MaxValue;
            var gInfo = gatherByItem.GetValueOrDefault(id);
            bool hasKnownVendor = pools.Count > 0 || oosByItem.ContainsKey(id);
            bool hasAny = totalShopStock > 0 || gInfo.Stock > 0 || gInfo.BestRate > 0;
            IReadOnlyList<SectField> sectFields = sectByItem.TryGetValue(id, out var paid) ? paid : Array.Empty<SectField>();
            result[id] = new ItemAcquisitionSnapshot(
                id, totalShopStock, bestBuy, gInfo.Stock, gInfo.BestRate, gInfo.HasOpen, hasKnownVendor, hasAny, pools,
                gInfo.OpenStock + GatherFromSects(sectFields, int.MaxValue, new Dictionary<string, int>(StringComparer.Ordinal))) { SectFields = sectFields };
        }

        return result;
    }

    // Each day of gathering costs contribution, and all fields of one organization draw on the same balance.
    private static int GatherFromSects(IReadOnlyList<SectField> fields, int wanted, Dictionary<string, int> daysLeft)
    {
        int got = 0;
        foreach (SectField field in fields.OrderByDescending(f => f.DailyRate))
        {
            int days = daysLeft.GetValueOrDefault(field.OrganizationId, field.AffordableDays);
            int take = Math.Min(Math.Min(wanted - got, field.Stock), (int)Math.Min(int.MaxValue, Math.Floor(days * field.DailyRate + 1e-9)));
            if (take <= 0) continue;
            daysLeft[field.OrganizationId] = days - (int)Math.Ceiling(take / field.DailyRate - 1e-9);
            got += take;
        }
        return got;
    }

    /// <summary>Whether qty pieces can be had after shops and free fields, charging sect days to a budget that several items share.</summary>
    internal static bool TakeSectStock(ItemAcquisitionSnapshot source, int qty, Dictionary<string, int> daysLeft)
    {
        int free = source.OpenGatherStock - GatherFromSects(source.SectFields, int.MaxValue, new Dictionary<string, int>(StringComparer.Ordinal));
        int wanted = qty - source.TotalShopStock - free;
        return wanted <= 0 || GatherFromSects(source.SectFields, wanted, daysLeft) >= wanted;
    }

    /// <summary>The shop that sells the next piece once earlier plans have bought theirs; null when they empty the shops.</summary>
    internal static ShopOffer? PoolAfter(ItemAcquisitionSnapshot source, int bought)
    {
        foreach (ShopOffer pool in source.KnownPools)
        {
            if (bought < pool.Stock) return pool;
            bought -= pool.Stock;
        }
        return null;
    }

    private static bool IsSlotKnownForItem(
        WorldSnapshot world,
        IContentCatalog content,
        Dictionary<string, HashSet<string>> cache,
        string itemId,
        string slotId)
    {
        if (!cache.TryGetValue(itemId, out HashSet<string>? set))
        {
            KnownSources known = SourceKnowledge.KnownSourcesOf(world, content, world.PlayerPersonId, itemId);
            set = new HashSet<string>(
                known.Known.Select(k => k.SlotId).Where(s => !string.IsNullOrEmpty(s))!,
                StringComparer.Ordinal);
            cache[itemId] = set;
        }
        return set.Contains(slotId);
    }

    /// <summary>Stones for qty pieces: shops at their rising unit prices, then free gathering, then catalog price for the rest.</summary>
    public static int EstimateAcquisitionCost(WorldSnapshot world, IContentCatalog content, string itemId, int qty = 1, bool includeUndiscovered = false)
    {
        ItemDefinition? def = content.Items.Find(itemId);
        if (def == null || qty <= 0) return 0;

        ItemAcquisitionSnapshot snap = InspectAcquisition(world, content, itemId, includeUndiscovered);
        int rem = qty;
        int total = 0;
        foreach (ShopOffer p in snap.KnownPools)
        {
            if (rem <= 0) break;
            int take = Math.Min(rem, p.Stock);
            total += MarginalTotalAt(world, content, def, p, take);
            rem -= take;
        }
        if (GameCompat.Knows(world, content, itemId)) rem -= Math.Min(rem, snap.OpenGatherStock);
        return total + rem * MarketRules.BuyPrice(def, content.EconomyModel);
    }

    private static int MarginalTotalAt(WorldSnapshot world, IContentCatalog content, ItemDefinition def, ShopOffer offer, int qty)
    {
        LocationSlotDefinition? raw = content.LocationInteriors.FirstOrDefault(i => i.LocationId == offer.LocationId)?.Slots.FirstOrDefault(s => s.Id == offer.SlotId);
        if (raw == null) return qty * offer.UnitPrice;
        LocationSlotDefinition slot = LocationRuntime.EffectiveSlot(raw, world);
        return MarketRules.ShelfEntry(world.ShopStocks, slot, def.Id) is { } entry
            ? MarketRules.BuyUnitsAt(world.ShopStocks, slot, def, content.EconomyModel, entry, qty, world.PlayerCharacter,
                MarketRules.LocalBuyFactor(world, content, offer.LocationId, world.PlayerPersonId)).Sum()
            : qty * offer.UnitPrice;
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

        var unbought = summary.Items.Where(i => i.ShortfallQty > 0 || (i.Needed > 0 && i.BoughtQty == 0)).ToList();
        if (unbought.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(UiTextHelper.L("仍缺（需采集/补货/其他途径）：", "Remaining Shortfall (Gather / Restock / Other):"));
            foreach (ItemSourcingReport r in unbought)
            {
                int remQty = r.ShortfallQty > 0 ? r.ShortfallQty : r.Needed;
                string hint = r.Gathers.Count > 0
                    ? $"{r.Gathers[0].CountyName}·{r.Gathers[0].LocationName}·{r.Gathers[0].SlotName}"
                    : (!string.IsNullOrEmpty(r.OtherSourcesSummary) ? r.OtherSourcesSummary : UiTextHelper.L("等待补货或探索", "Wait for restock or explore"));
                sb.AppendLine($"  [ ] {r.ItemName} ×{remQty} — {hint}");
            }
        }
        return sb.ToString();
    }

    private static (
        List<PoolCandidate> Shops,
        List<ShopOffer> OutOfStock,
        List<GatherSiteOffer> Gathers,
        int HiddenShops,
        int HiddenGathers,
        KnownSources Known) DiscoverItemSources(
        WorldSnapshot world,
        IContentCatalog content,
        WorldCharacter player,
        string playerCounty,
        string playerLoc,
        string? homeLoc,
        HashSet<string> reachableAreas,
        Dictionary<string, TravelEstimate> travelCache,
        string itemId,
        int needQty,
        bool revealAll)
    {
        ItemDefinition? def = content.Items.Find(itemId);
        if (def == null)
        {
            return (new List<PoolCandidate>(), new List<ShopOffer>(), new List<GatherSiteOffer>(), 0, 0,
                SourceKnowledge.KnownSourcesOf(world, content, world.PlayerPersonId, itemId));
        }
        double harvestBonusPct = CraftAffinityRules.HarvestBonusPct(
            player, content.Items, content.Effects, content.Engravings, content.CultivationMethods, content.CombatMethods, itemId);

        KnownSources known = SourceKnowledge.KnownSourcesOf(world, content, world.PlayerPersonId, itemId);
        var knownSiteIds = new HashSet<string>(
            known.Known.Select(k => k.SlotId).Where(s => !string.IsNullOrEmpty(s))!,
            StringComparer.Ordinal);

        // Group in-stock and out-of-stock shop counters by PoolId so shared county pools are never duplicated.
        var poolInStock = new Dictionary<string, (PoolCandidate Best, HashSet<string> AllLocNames)>(StringComparer.Ordinal);
        var poolOutOfStock = new Dictionary<string, ShopOffer>(StringComparer.Ordinal);
        var gathers = new List<GatherSiteOffer>();
        int hiddenShops = 0;
        int hiddenGathers = 0;

        foreach (LocationInteriorDefinition interior in content.LocationInteriors)
        {
            string areaId = AreaOf(interior.LocationId);
            if (!reachableAreas.Contains(areaId)) continue;
            string countyId = CountyOf(interior.LocationId);
            if (string.IsNullOrEmpty(countyId)) countyId = areaId;

            foreach (LocationSlotDefinition rawSlot in interior.Slots)
            {
                LocationSlotDefinition slot = LocationRuntime.EffectiveSlot(rawSlot, world);
                bool visible = revealAll
                    || knownSiteIds.Contains(slot.Id)
                    || interior.LocationId == playerLoc
                    || (!string.IsNullOrEmpty(homeLoc) && interior.LocationId == homeLoc);

                // Shop check
                if (slot.ActionList.Contains("trade.buy") && SectCounters.ClosedTo(content, world.Organizations, player, slot, interior.LocationId) == null)
                {
                    ShopItemDefinition? entry = MarketRules.ShelfEntry(world.ShopStocks, slot, itemId) ?? SoldOutBook(world, content, slot, def);
                    if (entry != null)
                    {
                        if (!visible)
                        {
                            hiddenShops++;
                        }
                        else
                        {
                            string poolId = MarketPoolDefinition.PoolIdOf(slot.Id);
                            int stock = MarketRules.Available(world.ShopStocks, slot, entry);
                            double reputeFactor = MarketRules.LocalBuyFactor(world, content, interior.LocationId, player.PersonId);
                            int unitPrice = MarketRules.BuyPriceAt(world.ShopStocks, slot, def, content.EconomyModel, entry, player, reputeFactor);
                            TravelEstimate travel = GetTravelCached(travelCache, world, content, playerCounty, playerLoc, countyId, interior.LocationId);
                            RestockKind restockKind = ClassifyRestock(world, content, slot, def, entry, poolId, countyId, out int effRestock);

                            if (stock > 0)
                            {
                                int buyQty = Math.Min(needQty, stock);
                                int[] unitPrices = MarketRules.BuyUnitsAt(world.ShopStocks, slot, def, content.EconomyModel, entry, buyQty, player, reputeFactor);
                                int marginalTotal = unitPrices.Sum();
                                var offer = new ShopOffer(
                                    itemId,
                                    slot.Id,
                                    UiTextHelper.T(slot.DisplayName),
                                    interior.LocationId,
                                    UiTextHelper.T(interior.DisplayName),
                                    countyId,
                                    AreaName(content, countyId),
                                    poolId,
                                    stock,
                                    unitPrice,
                                    travel.BestTotalDays,
                                    travel.IsLocal,
                                    travel.TeleportAvailable,
                                    travel.TeleportCostStones,
                                    IsOutOfStock: false,
                                    entry.RestockPerMonth,
                                    entry.Acquired,
                                    entry.StockMax,
                                    1,
                                    "",
                                    restockKind,
                                    effRestock,
                                    travel.IsSameLocation,
                                    travel.ViaHubTeleport,
                                    travel.BestTotalDays,
                                    marginalTotal);
                                var cand = new PoolCandidate(offer, slot, entry, def, reputeFactor);
                                string locLabel = UiTextHelper.T(interior.DisplayName);

                                if (!poolInStock.TryGetValue(poolId, out var existing))
                                {
                                    poolInStock[poolId] = (cand, new HashSet<string>(StringComparer.Ordinal) { locLabel });
                                }
                                else
                                {
                                    existing.AllLocNames.Add(locLabel);
                                    if (IsBetterPoolCounter(offer, existing.Best.Offer))
                                    {
                                        poolInStock[poolId] = (cand, existing.AllLocNames);
                                    }
                                }
                            }
                            else if (entry.StockMax > 0)
                            {
                                var oosOffer = new ShopOffer(
                                    itemId,
                                    slot.Id,
                                    UiTextHelper.T(slot.DisplayName),
                                    interior.LocationId,
                                    UiTextHelper.T(interior.DisplayName),
                                    countyId,
                                    AreaName(content, countyId),
                                    poolId,
                                    0,
                                    unitPrice,
                                    travel.BestTotalDays,
                                    travel.IsLocal,
                                    travel.TeleportAvailable,
                                    travel.TeleportCostStones,
                                    IsOutOfStock: true,
                                    entry.RestockPerMonth,
                                    entry.Acquired,
                                    entry.StockMax,
                                    1,
                                    "",
                                    restockKind,
                                    effRestock,
                                    travel.IsSameLocation,
                                    travel.ViaHubTeleport,
                                    travel.BestTotalDays,
                                    0);
                                if (!poolOutOfStock.TryGetValue(poolId, out var curOos) || IsBetterPoolCounter(oosOffer, curOos))
                                {
                                    poolOutOfStock[poolId] = oosOffer;
                                }
                            }
                        }
                    }
                }

                // Gather check
                if (slot.ActionList.Contains("facility.gather")
                    && slot.Condition != "sealed"
                    && slot.Condition != "collapsed"
                    && slot.State != "damaged"
                    && slot.State != "vacant"
                    && slot.YieldMax > 0)
                {
                    int band = slot.YieldItemId == itemId ? 0
                        : slot.RareYieldItemId == itemId ? 1
                        : slot.TreasureYieldItemId == itemId ? 2 : -1;
                    if (band >= 0)
                    {
                        if (!visible)
                        {
                            hiddenGathers++;
                        }
                        else
                        {
                            GatherAccess access = GatherAccessRules.Of(content, world, player, slot, interior.LocationId);
                            if (access.Kind != GatherAccessKind.Denied)
                            {
                                bool isTimed = GatherRules.UsesTimedGathering(slot, content.Items);
                                double rate;
                                if (isTimed)
                                {
                                    rate = GatherRules.DailyRate(slot, itemId, band, player, content.Items, harvestBonusPct, content.CraftModel)
                                        * FieldTending.HarvestSpeed(world, content, slot);
                                    if (rate <= 0.0) continue; // Craft tier too low for this node
                                }
                                else
                                {
                                    double avgYield = (slot.YieldMin + slot.YieldMax) * 0.5;
                                    rate = band == 0 ? avgYield
                                        : band == 1 ? avgYield * 0.10
                                        : avgYield * 0.02;
                                }

                                int stock = GatherRules.Available(slot, world.GatherStocks, band);
                                int cap = GatherRules.StockCapacity(slot, band);
                                double dailyRegen = ComputeDailyRegen(slot, cap, band, isTimed);

                                TravelEstimate travel = GetTravelCached(travelCache, world, content, playerCounty, playerLoc, countyId, interior.LocationId);
                                int accessTier = access.Kind switch
                                {
                                    GatherAccessKind.Open => 0,
                                    GatherAccessKind.Worker => 1,
                                    GatherAccessKind.Member => access.ContributionCost == 0 ? 0 : 2,
                                    GatherAccessKind.Poach => 3,
                                    _ => 3
                                };
                                bool restricted = access.Kind == GatherAccessKind.Poach;
                                string accNote = access.Kind switch
                                {
                                    GatherAccessKind.Member when access.ContributionCost == 0 => UiTextHelper.L("家族(免费)", "Clan (Free)"),
                                    GatherAccessKind.Member => UiTextHelper.L($"宗门({access.ContributionCost}贡献/日)", $"Sect ({access.ContributionCost} contrib/d)"),
                                    GatherAccessKind.Worker => UiTextHelper.L("工坊/弟子", "Worker"),
                                    GatherAccessKind.Poach => UiTextHelper.L("禁地(潜入风险)", "Restricted"),
                                    _ => UiTextHelper.L("公开", "Open")
                                };

                                gathers.Add(new GatherSiteOffer(
                                    itemId,
                                    slot.Id,
                                    UiTextHelper.T(slot.DisplayName),
                                    interior.LocationId,
                                    UiTextHelper.T(interior.DisplayName),
                                    countyId,
                                    AreaName(content, countyId),
                                    stock,
                                    rate,
                                    accNote,
                                    travel.BestTotalDays,
                                    travel.IsLocal,
                                    travel.TeleportAvailable,
                                    travel.TeleportCostStones,
                                    restricted,
                                    cap,
                                    dailyRegen,
                                    accessTier,
                                    isTimed,
                                    travel.IsSameLocation,
                                    travel.ViaHubTeleport,
                                    travel.BestTotalDays));
                            }
                        }
                    }
                }
            }
        }

        var shopList = new List<PoolCandidate>(poolInStock.Count);
        foreach (var kv in poolInStock)
        {
            PoolCandidate best = kv.Value.Best;
            int siteCount = kv.Value.AllLocNames.Count;
            string others = siteCount > 1
                ? string.Join("、", kv.Value.AllLocNames.Where(n => n != best.Offer.LocationName).Take(3))
                : string.Empty;
            ShopOffer enriched = best.Offer with { SharedPoolSiteCount = siteCount, SharedPoolOtherSites = others };
            shopList.Add(best with { Offer = enriched });
        }

        var oosList = poolOutOfStock.Values.Where(o => !poolInStock.ContainsKey(o.PoolId)).ToList();
        return (shopList, oosList, gathers, hiddenShops, hiddenGathers, known);
    }

    // A large town's counter drops a sold-out book from its shelf, although January may bring it back (ItemWhereaboutsQuery.ShopsFor).
    private static ShopItemDefinition? SoldOutBook(WorldSnapshot world, IContentCatalog content, LocationSlotDefinition slot, ItemDefinition item) =>
        GameCompat.HidesWhenSoldOut(slot, item) && slot.IsVisible && slot.Pool!.OwnerOf(slot.Id, item.Id) == slot.Id
            && MarketRules.BookArrivalOf(item, content, world.RecipesRequired) != MarketRules.BookArrival.None
            ? new ShopItemDefinition(item.Id, 1, 0)
            : null;

    private static bool IsBetterPoolCounter(ShopOffer a, ShopOffer b)
    {
        if (a.IsSameLocation != b.IsSameLocation) return a.IsSameLocation;
        if (a.BestTotalDays != b.BestTotalDays) return a.BestTotalDays < b.BestTotalDays;
        if (a.TeleportCostStones != b.TeleportCostStones) return a.TeleportCostStones < b.TeleportCostStones;
        return a.LocationId.EndsWith("city", StringComparison.Ordinal) && !b.LocationId.EndsWith("city", StringComparison.Ordinal);
    }

    private static RestockKind ClassifyRestock(
        WorldSnapshot world,
        IContentCatalog content,
        LocationSlotDefinition slot,
        ItemDefinition item,
        ShopItemDefinition entry,
        string poolId,
        string countyId,
        out int effectiveRestock)
    {
        effectiveRestock = 0;
        if (SeldomGoods.AppliesAt(poolId, item))
        {
            return RestockKind.AnnualSeldom;
        }
        if (GameCompat.HidesWhenSoldOut(slot, item))
        {
            return MarketRules.BookArrivalOf(item, content, world.RecipesRequired) switch
            {
                MarketRules.BookArrival.Kept => RestockKind.AnnualBook,
                MarketRules.BookArrival.Rotating => RestockKind.RotatingBook,
                _ => RestockKind.None
            };
        }
        if (entry.RestockPerMonth <= 0)
        {
            return RestockKind.None;
        }
        if (CountyConditions.RestockHalted(world.CountyDisruptions, world.CurrentDate, countyId))
        {
            return RestockKind.Halted;
        }

        int opening = Math.Max(1, entry.StockMax);
        int avail = MarketRules.Available(world.ShopStocks, slot, entry);
        int deficit = Math.Max(0, opening - avail);
        int rawRestock = deficit > 0
            ? Math.Min(deficit, (int)Math.Ceiling((double)deficit * entry.RestockPerMonth / opening))
            : entry.RestockPerMonth;

        int funds = MarketRules.FundsOf(world.ShopFunds, slot, content);
        int sellPrice = Math.Max(1, MarketRules.SellPrice(item, content.EconomyModel));
        int affordable = funds / sellPrice;
        if (deficit > 0 && affordable <= 0)
        {
            return RestockKind.DepletedFunds;
        }

        effectiveRestock = deficit > 0 ? Math.Min(rawRestock, Math.Max(1, affordable)) : entry.RestockPerMonth;
        return RestockKind.Monthly;
    }

    private static double ComputeDailyRegen(LocationSlotDefinition slot, int capacity, int band, bool isTimed)
    {
        if (isTimed)
        {
            return band switch
            {
                0 => Math.Max(0.0, GatherRules.MonthlyRegen(slot) / 30.0),
                1 => capacity / 90.0,
                _ => capacity / 180.0
            };
        }
        return band switch
        {
            0 => Math.Max(0.0, GatherRules.MonthlyRegen(slot) / 30.0),
            1 => capacity / 180.0,
            _ => capacity / 360.0
        };
    }

    private static int ComputeMarginalBuyTotal(
        WorldSnapshot world,
        IContentCatalog content,
        WorldCharacter player,
        PoolCandidate cand,
        int alreadyBought,
        int qty)
    {
        if (qty <= 0) return 0;
        int[] prices = MarketRules.BuyUnitsAt(
            world.ShopStocks, cand.Slot, cand.Item, content.EconomyModel, cand.Entry,
            alreadyBought + qty, player, cand.ReputeFactor);
        int sum = 0;
        for (int i = alreadyBought; i < prices.Length; i++) sum += prices[i];
        return sum > 0 ? sum : qty * cand.Offer.UnitPrice;
    }

    private static IEnumerable<PoolCandidate> SortShopCandidates(
        IEnumerable<PoolCandidate> shops,
        string sortMode,
        int needed,
        Dictionary<string, int> countyItemCoverage)
    {
        return sortMode switch
        {
            "most_stock" => shops
                .OrderBy(c => c.Offer.Stock >= needed ? 0 : 1)
                .ThenByDescending(c => c.Offer.Stock)
                .ThenByDescending(c => countyItemCoverage.GetValueOrDefault(c.Offer.CountyId))
                .ThenBy(c => c.Offer.BestTotalDays)
                .ThenBy(c => c.Offer.MarginalTotalForNeed > 0 ? c.Offer.MarginalTotalForNeed : c.Offer.UnitPrice),
            "closest" => shops
                .OrderBy(c => c.Offer.BestTotalDays)
                .ThenBy(c => c.Offer.IsSameLocation ? 0 : (c.Offer.IsLocal ? 1 : 2))
                .ThenBy(c => c.Offer.TeleportCostStones)
                .ThenBy(c => c.Offer.UnitPrice),
            "fastest" => shops
                .OrderBy(c => c.Offer.BestTotalDays)
                .ThenBy(c => c.Offer.Stock >= needed ? 0 : 1)
                .ThenByDescending(c => c.Offer.Stock)
                .ThenBy(c => c.Offer.TeleportCostStones)
                .ThenBy(c => c.Offer.UnitPrice),
            "easiest" => shops
                .OrderBy(c => c.Offer.IsSameLocation ? 0 : (c.Offer.IsLocal ? 1 : (c.Offer.TeleportAvailable ? 2 : 3)))
                .ThenBy(c => c.Offer.Stock >= needed ? 0 : 1)
                .ThenByDescending(c => countyItemCoverage.GetValueOrDefault(c.Offer.CountyId))
                .ThenBy(c => c.Offer.BestTotalDays)
                .ThenByDescending(c => c.Offer.Stock)
                .ThenBy(c => c.Offer.UnitPrice),
            _ => shops // cheapest
                .OrderBy(c =>
                {
                    int q = Math.Min(needed, Math.Max(1, c.Offer.Stock));
                    int mat = c.Offer.MarginalTotalForNeed > 0 ? c.Offer.MarginalTotalForNeed : q * c.Offer.UnitPrice;
                    int tp = c.Offer.TeleportAvailable ? c.Offer.TeleportCostStones : 0;
                    return (mat + tp) / (double)q;
                })
                .ThenBy(c => c.Offer.Stock >= needed ? 0 : 1)
                .ThenBy(c => c.Offer.BestTotalDays)
        };
    }

    private static IEnumerable<ShopOffer> SortShops(IEnumerable<ShopOffer> shops, string sortMode) => sortMode switch
    {
        "most_stock" => shops.OrderByDescending(s => s.Stock).ThenByDescending(s => s.EffectiveRestockUnits).ThenBy(s => s.BestTotalDays),
        "closest" => shops.OrderBy(s => s.BestTotalDays).ThenBy(s => s.IsSameLocation ? 0 : (s.IsLocal ? 1 : 2)).ThenBy(s => s.TeleportCostStones).ThenBy(s => s.UnitPrice),
        "fastest" => shops.OrderBy(s => s.BestTotalDays).ThenByDescending(s => s.EffectiveRestockUnits).ThenBy(s => s.TeleportCostStones),
        "easiest" => shops.OrderBy(s => s.IsSameLocation ? 0 : (s.IsLocal ? 1 : (s.TeleportAvailable ? 2 : 3))).ThenBy(s => s.BestTotalDays).ThenByDescending(s => s.EffectiveRestockUnits),
        _ => shops.OrderBy(s => s.UnitPrice).ThenBy(s => s.BestTotalDays)
    };

    private static IEnumerable<GatherSiteOffer> SortGathers(IEnumerable<GatherSiteOffer> gathers, string sortMode, int needed) => sortMode switch
    {
        "most_stock" => gathers
            .OrderBy(g => g.Stock >= needed ? 0 : 1)
            .ThenByDescending(g => g.Stock)
            .ThenByDescending(g => g.DailyRate)
            .ThenByDescending(g => g.DailyRegen)
            .ThenBy(g => g.BestTotalDays),
        "closest" => gathers
            .OrderBy(g => g.BestTotalDays)
            .ThenBy(g => g.IsSameLocation ? 0 : (g.IsLocal ? 1 : 2))
            .ThenBy(g => g.TeleportCostStones)
            .ThenByDescending(g => g.DailyRate),
        "fastest" => gathers
            .OrderBy(g =>
            {
                double collectDays = (g.Stock > 0 && g.DailyRate > 0)
                    ? Math.Min(needed, g.Stock) / g.DailyRate + Math.Max(0, needed - g.Stock) / Math.Max(0.01, Math.Min(g.DailyRate, g.DailyRegen > 0 ? g.DailyRegen : 0.01))
                    : 9999.0;
                return g.BestTotalDays + collectDays;
            })
            .ThenByDescending(g => g.DailyRate),
        "easiest" => gathers
            .OrderBy(g => g.AccessTier)
            .ThenBy(g => g.Stock > 0 ? 0 : 1)
            .ThenBy(g => g.BestTotalDays)
            .ThenByDescending(g => g.Stock)
            .ThenByDescending(g => g.DailyRate),
        _ => gathers // cheapest (no contrib cost first, then travel, then rate)
            .OrderBy(g => g.AccessTier >= 2 ? 1 : 0)
            .ThenBy(g => g.TeleportAvailable ? g.TeleportCostStones : 0)
            .ThenBy(g => g.BestTotalDays)
            .ThenByDescending(g => g.DailyRate)
    };

    private static string BuildItemRecommendation(
        int needed,
        int bought,
        int rem,
        IReadOnlyList<ShopOffer> shops,
        IReadOnlyList<ShopOffer> oos,
        IReadOnlyList<GatherSiteOffer> gathers)
    {
        var parts = new List<string>();
        if (needed > 0)
        {
            if (rem == 0 && shops.Count > 0)
            {
                var singleStop = shops.FirstOrDefault(s => s.Stock >= needed);
                if (singleStop != null)
                {
                    parts.Add(UiTextHelper.L(
                        $"一站购齐：{singleStop.CountyName}·{singleStop.LocationName}（存{singleStop.Stock}）",
                        $"1-stop buy: {singleStop.CountyName} · {singleStop.LocationName} (stock {singleStop.Stock})"));
                }
                else
                {
                    parts.Add(UiTextHelper.L($"分站采购可凑齐 {bought} 件", $"Multi-stop purchase covers all {bought}"));
                }
            }
            else if (rem == 0 && bought > 0)
            {
                parts.Add(UiTextHelper.L($"替代坊市可凑齐 {bought} 件", $"Alternative shops cover all {bought}"));
            }
            else if (bought > 0)
            {
                parts.Add(UiTextHelper.L($"坊市可购 {bought}/{needed}，仍缺 {rem}", $"Shops cover {bought}/{needed}, short {rem}"));
            }
            else if (shops.Count == 0)
            {
                parts.Add(UiTextHelper.L($"当前无在售，需自筹 {needed}", $"No shop stock; source {needed} via gather/restock/other"));
            }
        }

        if (gathers.Count > 0)
        {
            GatherSiteOffer bestG = gathers[0];
            if (needed > 0 && bestG.DailyRate > 0)
            {
                int targetG = rem > 0 ? rem : needed;
                double daysNeed = bestG.Stock >= targetG
                    ? targetG / bestG.DailyRate
                    : (bestG.Stock / bestG.DailyRate) + (targetG - bestG.Stock) / Math.Max(0.01, bestG.DailyRegen);
                parts.Add(UiTextHelper.L(
                    $"自采推荐：{bestG.LocationName}（存{bestG.Stock}，{bestG.DailyRate:0.##}/日，约{Math.Ceiling(daysNeed)}日）",
                    $"Best gather: {bestG.LocationName} (stock {bestG.Stock}, {bestG.DailyRate:0.##}/d, ~{Math.Ceiling(daysNeed)}d)"));
            }
            else if (bestG.DailyRegen > 0)
            {
                parts.Add(UiTextHelper.L(
                    $"可持续采集：{bestG.LocationName}（再生 {bestG.DailyRegen:0.##}/日）",
                    $"Sustainable gather: {bestG.LocationName} (+{bestG.DailyRegen:0.##}/d regen)"));
            }
        }

        if ((needed == 0 || rem > 0) && oos.Count > 0)
        {
            ShopOffer firstOos = oos[0];
            string rTxt = firstOos.Restock switch
            {
                RestockKind.Monthly => UiTextHelper.L($"{firstOos.LocationName} 月初补+{firstOos.EffectiveRestockUnits}", $"{firstOos.LocationName} +{firstOos.EffectiveRestockUnits}/mo"),
                RestockKind.AnnualSeldom => UiTextHelper.L($"{firstOos.LocationName} 岁首稀货概率补货", $"{firstOos.LocationName} annual rare arrival"),
                RestockKind.AnnualBook => UiTextHelper.L($"{firstOos.LocationName} 岁首补书", $"{firstOos.LocationName} annual book restock"),
                RestockKind.RotatingBook => UiTextHelper.L($"{firstOos.LocationName} 正月换书，未必再有", $"{firstOos.LocationName} changes books in Month 1; this one may not return"),
                RestockKind.Halted => UiTextHelper.L($"{firstOos.CountyName} 商路受阻停补", $"{firstOos.CountyName} restock halted"),
                RestockKind.DepletedFunds => UiTextHelper.L($"{firstOos.LocationName} 掌柜资金不足", $"{firstOos.LocationName} shop out of funds"),
                _ => string.Empty
            };
            if (!string.IsNullOrEmpty(rTxt)) parts.Add(rTxt);
        }

        return string.Join(" · ", parts);
    }

    private static string BuildOverallRecommendation(
        IReadOnlyList<ItemSourcingReport> reports,
        IReadOnlyList<CountyShoppingGroup> grouped,
        int totalShortfall)
    {
        if (reports.Count == 0) return string.Empty;
        int totalNeeded = reports.Sum(r => r.Needed);
        if (totalNeeded <= 0) return string.Empty;

        int bought = reports.Sum(r => r.BoughtQty);
        if (totalShortfall == 0)
        {
            return UiTextHelper.L(
                $"路线可一次购齐全部 {bought} 件（共 {grouped.Count} 郡）。",
                $"Route fulfills all {bought} needed items across {grouped.Count} county stop(s).");
        }
        return UiTextHelper.L(
            $"可购 {bought}/{totalNeeded} 件（{grouped.Count} 郡），尚缺 {totalShortfall} 件需采集、等补货或用替代料。",
            $"Shops cover {bought}/{totalNeeded} ({grouped.Count} county stop(s)); {totalShortfall} remaining via gather/restock/alts.");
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
            .ThenBy(id =>
            {
                ItemAcquisitionSnapshot acq = InspectAcquisition(world, content, id, ModConfig.Current.RevealUndiscoveredSources);
                return acq.TotalShopStock > 0 ? 0 : (acq.HasAnyKnownSource && GameCompat.Knows(world, content, id) ? 1 : 2);
            })
            .ThenBy(id => sortMode == "cheapest" ? (content.Items.Find(id)?.BaseValueStones ?? 999999) : 0)
            .First();
    }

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
                    case ItemSourceKind.RelicPouch:
                        list.Add(new OtherSourceEntry(ItemSourceKind.RelicPouch, UiTextHelper.L("遗物锦囊", "Relic Pouch"), UiTextHelper.L("机缘/遗物开启", "Relic drop")));
                        break;
                    case ItemSourceKind.Commission:
                        list.Add(new OtherSourceEntry(ItemSourceKind.Commission, UiTextHelper.L("委托悬赏", "Commission"), UiTextHelper.L("坊市/宗门委托", "Commission reward")));
                        break;
                    case ItemSourceKind.StoneGamble:
                        list.Add(new OtherSourceEntry(ItemSourceKind.StoneGamble, UiTextHelper.L("赌石", "Stone Gamble"), UiTextHelper.L("灵石赌矿开出", "Stone workshop")));
                        break;
                    case ItemSourceKind.GhostMarket:
                        list.Add(new OtherSourceEntry(ItemSourceKind.GhostMarket, UiTextHelper.L("鬼市", "Ghost Market"), UiTextHelper.L("鬼市奇货", "Ghost market")));
                        break;
                    case ItemSourceKind.Voyage:
                        list.Add(new OtherSourceEntry(ItemSourceKind.Voyage, UiTextHelper.L("出海行船", "Sea Voyage"), UiTextHelper.L("远航贸易/奇遇", "Sea voyage")));
                        break;
                    case ItemSourceKind.Discourse:
                        list.Add(new OtherSourceEntry(ItemSourceKind.Discourse, UiTextHelper.L("论道/传道", "Discourse"), UiTextHelper.L("论道交流", "Dao discourse")));
                        break;
                    case ItemSourceKind.Expedition:
                        list.Add(new OtherSourceEntry(ItemSourceKind.Expedition, UiTextHelper.L("灵兽历练", "Expedition"), UiTextHelper.L("灵兽外出带回", "Beast expedition")));
                        break;
                    case ItemSourceKind.Auction:
                        list.Add(new OtherSourceEntry(ItemSourceKind.Auction, UiTextHelper.L("拍卖会", "Auction"), UiTextHelper.L("拍卖竞拍", "Auction house")));
                        break;
                }
            }

            ItemCodexPage? codex = ItemCodex.Of(content, null, itemId);
            if (codex != null && codex.Makers.Any(m => m.Kind == CodexMakerKind.Player))
            {
                var rNames = codex.Makers.Where(m => m.Kind == CodexMakerKind.Player).Select(m => UiTextHelper.T(m.Recipe.DisplayName)).Take(2);
                list.Add(new OtherSourceEntry(ItemSourceKind.Holders, UiTextHelper.L("可自制", "Craftable"), string.Join(", ", rNames)));
            }
        }
        catch { }

        try
        {
            if (TreasureBarge.OfferOf(world, content, itemId, revealAll) is { } boat) list.Insert(0, boat);
        }
        catch { }

        return list;
    }

    private static HashSet<string> BuildReachableAreas(WorldSnapshot world, IContentCatalog content)
    {
        var areas = new HashSet<string>(world.CountyIds, StringComparer.Ordinal);
        if (content.InterCountyRoutes?.Routes != null)
        {
            foreach (InterCountyRouteDefinition r in content.InterCountyRoutes.Routes)
            {
                string fromA = AreaOf(r.FromLocationId);
                string toA = AreaOf(r.ToLocationId);
                if (areas.Contains(fromA) && !string.IsNullOrEmpty(toA)) areas.Add(toA);
                if (areas.Contains(toA) && !string.IsNullOrEmpty(fromA)) areas.Add(fromA);
            }
        }
        foreach (string steady in SeldomGoods.SteadyPools)
        {
            string a = AreaOf(steady);
            if (!string.IsNullOrEmpty(a)) areas.Add(a);
        }
        return areas;
    }

    private static TravelEstimate GetTravelCached(
        Dictionary<string, TravelEstimate> cache,
        WorldSnapshot world,
        IContentCatalog content,
        string fromCounty,
        string fromLoc,
        string toCounty,
        string toLoc)
    {
        if (cache.TryGetValue(toLoc, out TravelEstimate cached)) return cached;
        TravelEstimate est = ComputeTravel(world, content, fromCounty, fromLoc, toCounty, toLoc);
        cache[toLoc] = est;
        return est;
    }

    private static TravelEstimate ComputeTravel(
        WorldSnapshot world,
        IContentCatalog content,
        string fromCounty,
        string fromLoc,
        string toCounty,
        string toLoc)
    {
        if (string.IsNullOrEmpty(fromLoc) || string.IsNullOrEmpty(toLoc) || fromLoc == toLoc)
        {
            return new TravelEstimate(0, 0, false, 0, false, true, true);
        }

        WorldCharacter player = world.PlayerCharacter;
        int speed = Math.Max(1, TravelService.SpeedOf(player, content));
        bool sameArea = string.Equals(AreaOf(fromLoc), AreaOf(toLoc), StringComparison.Ordinal);

        int overlandDays = ComputeOverlandDays(world, content, player, speed, fromCounty, fromLoc, toCounty, toLoc);

        // Direct teleport check
        TeleportRouteDefinition? directTp = TeleportLinks.Between(world, content, fromLoc, toLoc);
        if (directTp != null && directTp.Condition == "open")
        {
            // Never prefer paid TP over free 0-day same-area travel
            if (overlandDays == 0)
            {
                return new TravelEstimate(0, 0, false, 0, false, sameArea, false);
            }
            return new TravelEstimate(overlandDays, 0, true, directTp.StoneCost, false, sameArea, false);
        }

        // Hub-assisted teleport check (walk to county hub -> TP -> walk from dest hub)
        if (!sameArea)
        {
            string? fromHub = FindHubInArea(content, AreaOf(fromLoc));
            string? toHub = FindHubInArea(content, AreaOf(toLoc));
            if (!string.IsNullOrEmpty(fromHub) && !string.IsNullOrEmpty(toHub))
            {
                TeleportRouteDefinition? hubTp = TeleportLinks.Between(world, content, fromHub, toHub);
                if (hubTp != null && hubTp.Condition == "open")
                {
                    int toHubDays = fromLoc == fromHub ? 0 : ComputeIntraAreaDays(content, AreaOf(fromLoc), fromLoc, fromHub, speed);
                    int fromHubDays = toLoc == toHub ? 0 : ComputeIntraAreaDays(content, AreaOf(toLoc), toHub, toLoc, speed);
                    int viaHubDays = toHubDays + fromHubDays;
                    if (viaHubDays < overlandDays)
                    {
                        return new TravelEstimate(overlandDays, viaHubDays, true, hubTp.StoneCost, true, sameArea, false);
                    }
                }
            }
        }

        return new TravelEstimate(overlandDays, overlandDays, false, 0, false, sameArea, false);
    }

    private static string? FindHubInArea(IContentCatalog content, string areaId)
    {
        if (string.IsNullOrEmpty(areaId)) return null;
        foreach (LocationInteriorDefinition interior in content.LocationInteriors)
        {
            if (!string.Equals(AreaOf(interior.LocationId), areaId, StringComparison.Ordinal)) continue;
            if (interior.Slots.Any(s => s.ActionList.Contains("facility.teleport")))
            {
                return interior.LocationId;
            }
        }
        return null;
    }

    private static int ComputeIntraAreaDays(IContentCatalog content, string areaId, string fromLoc, string toLoc, int speed)
    {
        if (fromLoc == toLoc) return 0;
        int raw = ErrandService.Route(content, areaId, fromLoc, toLoc)?.Days ?? 0;
        return raw <= 0 ? 0 : TravelService.DaysAtSpeed(raw, speed);
    }

    private static int ComputeOverlandDays(
        WorldSnapshot world,
        IContentCatalog content,
        WorldCharacter player,
        int speed,
        string fromCounty,
        string fromLoc,
        string toCounty,
        string toLoc)
    {
        string startArea = AreaOf(fromLoc);
        string endArea = AreaOf(toLoc);
        if (string.Equals(startArea, endArea, StringComparison.Ordinal))
        {
            return ComputeIntraAreaDays(content, startArea, fromLoc, toLoc, speed);
        }

        if (string.IsNullOrEmpty(startArea) || string.IsNullOrEmpty(endArea))
        {
            return 3;
        }

        // Dijkstra shortest weighted days over InterCountyRouteIndex.AreaGraph
        var graph = InterCountyRouteIndex.AreaGraph(content.InterCountyRoutes);
        var dist = new Dictionary<string, int>(StringComparer.Ordinal) { [startArea] = 0 };
        var pq = new PriorityQueue<string, int>();
        pq.Enqueue(startArea, 0);

        while (pq.TryDequeue(out string? cur, out int d))
        {
            if (d > dist.GetValueOrDefault(cur, int.MaxValue)) continue;
            if (cur == endArea) return Math.Max(1, d);
            if (!graph.TryGetValue(cur, out var neighbors)) continue;
            foreach (string next in neighbors)
            {
                InterCountyRouteDefinition? edge = InterCountyRouteIndex.BetweenAreas(content.InterCountyRoutes, cur, next);
                int rawDays = edge?.Days ?? 2;
                int legDays = Math.Max(1, TravelService.DaysAtSpeed(rawDays, speed));
                int nd = d + legDays;
                if (nd < dist.GetValueOrDefault(next, int.MaxValue))
                {
                    dist[next] = nd;
                    pq.Enqueue(next, nd);
                }
            }
        }

        return 3;
    }

    private static string AreaOf(string locationId) =>
        CountyRef.AreaOf(locationId) ?? CountyRef.Of(locationId) ?? string.Empty;

    internal static string CountyOf(string locationId) =>
        CountyRef.Of(locationId) ?? string.Empty;

    private static string AreaName(IContentCatalog content, string areaId) =>
        UiTextHelper.T(content.Counties.FirstOrDefault(c => c.Id == areaId)?.DisplayName ?? areaId);
}
