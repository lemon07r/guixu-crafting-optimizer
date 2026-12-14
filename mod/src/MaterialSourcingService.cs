using System;
using System.Collections.Generic;
using System.Linq;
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
    string SlotName,
    string CountyName,
    int Stock,
    int UnitPrice,
    int TravelDays,
    bool IsLocal);

public sealed record GatherSiteOffer(
    string ItemId,
    string SlotName,
    string CountyName,
    int Stock,
    double DailyRate,
    string AccessNote,
    int TravelDays,
    bool IsLocal);

public sealed record ItemSourcingReport(
    string ItemId,
    string ItemName,
    int Tier,
    int Owned,
    int Needed,
    IReadOnlyList<ShopOffer> Shops,
    IReadOnlyList<GatherSiteOffer> Gathers,
    string OtherSourcesSummary,
    bool HasUndiscoveredHidden);

public sealed record SourcingSummary(
    IReadOnlyList<ItemSourcingReport> Items,
    IReadOnlyList<(string ShopName, string CountyName, string ItemName, int Qty, int TotalStones, int TravelDays)> ShoppingList,
    int EstimatedTotalStones);

public static class MaterialSourcingService
{
    public static SourcingSummary BuildSummary(
        WorldSnapshot world,
        IContentCatalog content,
        IReadOnlyList<MissingRequirement> missing,
        IReadOnlyList<string>? extraItemIds = null)
    {
        var candidateIds = new List<(string ItemId, int Needed)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (MissingRequirement m in missing)
        {
            foreach (string id in m.AcceptedItemIds.Take(4))
            {
                if (seen.Add(id))
                {
                    candidateIds.Add((id, m.ShortQty));
                }
            }
        }
        if (extraItemIds != null)
        {
            foreach (string id in extraItemIds)
            {
                if (seen.Add(id))
                {
                    candidateIds.Add((id, 1));
                }
            }
        }

        WorldCharacter player = world.PlayerCharacter;
        bool revealAll = ModConfig.Current.RevealUndiscoveredSources;
        string playerLoc = player.LocationId;
        string playerCounty = CountyOf(playerLoc);

        var reports = new List<ItemSourcingReport>();
        var shopping = new List<(string ShopName, string CountyName, string ItemName, int Qty, int TotalStones, int TravelDays)>();
        int totalStones = 0;

        foreach (var (itemId, needed) in candidateIds)
        {
            ItemDefinition? def = content.Items.Find(itemId);
            if (def == null) continue;

            int owned = ItemOperations.CountOf(player, itemId);
            KnownSources known = SourceKnowledge.KnownSourcesOf(world, content, world.PlayerPersonId, itemId);
            var knownSiteIds = new HashSet<string>(
                known.Known.Select(k => k.SlotId).Where(s => !string.IsNullOrEmpty(s))!,
                StringComparer.Ordinal);
            KnowledgeLedger ledger = KnowledgeLedger.FromSnapshot(world.Knowledge);
            var homeLocs = new Dictionary<string, string>(StringComparer.Ordinal);

            var shops = new List<ShopOffer>();
            var gathers = new List<GatherSiteOffer>();
            bool hiddenAny = false;

            foreach (LocationInteriorDefinition interior in content.LocationInteriors)
            {
                string countyId = CountyOf(interior.LocationId);
                if (!world.CountyIds.Contains(countyId, StringComparer.Ordinal)) continue;

                foreach (LocationSlotDefinition slot in interior.Slots)
                {
                    bool visible = revealAll || knownSiteIds.Contains(slot.Id) || SlotVisibility.CanSee(world, ledger, homeLocs, player, slot);

                    // Shop check
                    if (slot.ShopStock.Count > 0 && SectCounters.ClosedTo(content, world.Organizations, player, slot, interior.LocationId) == null)
                    {
                        int stock = MarketRules.Held(world.ShopStocks, slot, itemId);
                        if (stock > 0)
                        {
                            ShopItemDefinition? entry = MarketRules.PoolEntry(slot, itemId);
                            if (entry != null)
                            {
                                if (!visible)
                                {
                                    hiddenAny = true;
                                }
                                else
                                {
                                    int price = MarketRules.BuyPriceAt(world.ShopStocks, slot, def, content.EconomyModel, entry, player);
                                    int days = TravelDaysBetween(content, playerCounty, playerLoc, countyId, interior.LocationId);
                                    shops.Add(new ShopOffer(
                                        itemId,
                                        UiTextHelper.T(slot.DisplayName),
                                        CountyName(content, countyId),
                                        stock,
                                        price,
                                        days,
                                        countyId == playerCounty));
                                }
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
                                    int days = TravelDaysBetween(content, playerCounty, playerLoc, countyId, interior.LocationId);
                                    string accNote = access.Kind == GatherAccessKind.Member
                                        ? UiTextHelper.L("宗门(20贡献)", "Sect (20 contrib)")
                                        : access.Kind == GatherAccessKind.Poach
                                            ? UiTextHelper.L("禁地(潜入风险)", "Restricted")
                                            : UiTextHelper.L("公开", "Open");
                                    gathers.Add(new GatherSiteOffer(
                                        itemId,
                                        UiTextHelper.T(slot.DisplayName),
                                        CountyName(content, countyId),
                                        stock,
                                        rate,
                                        accNote,
                                        days,
                                        countyId == playerCounty));
                                }
                            }
                        }
                    }
                }
            }

            shops = shops.OrderBy(s => s.TravelDays).ThenBy(s => s.UnitPrice).Take(5).ToList();
            gathers = gathers.OrderBy(g => g.TravelDays).ThenByDescending(g => g.DailyRate).Take(4).ToList();

            string otherSummary = "";
            if (revealAll)
            {
                var kinds = ItemSources.Of(content, itemId).Where(k => k != ItemSourceKind.Shop && k != ItemSourceKind.Gather);
                otherSummary = string.Join(", ", kinds.Take(4));
            }
            else if (known.UnknownPublicCount > 0)
            {
                hiddenAny = true;
            }

            reports.Add(new ItemSourcingReport(
                itemId,
                UiTextHelper.T(def.DisplayName),
                def.Tier,
                owned,
                needed,
                shops,
                gathers,
                otherSummary,
                hiddenAny));

            if (needed > 0 && shops.Count > 0)
            {
                int rem = needed;
                foreach (ShopOffer s in shops)
                {
                    if (rem <= 0) break;
                    int buy = Math.Min(rem, s.Stock);
                    int cost = buy * s.UnitPrice;
                    shopping.Add((s.SlotName, s.CountyName, UiTextHelper.T(def.DisplayName), buy, cost, s.TravelDays));
                    totalStones += cost;
                    rem -= buy;
                }
            }
        }

        return new SourcingSummary(reports, shopping, totalStones);
    }

    private static string CountyOf(string locationId) =>
        CountyRef.Of(locationId) ?? string.Empty;

    private static string CountyName(IContentCatalog content, string countyId) =>
        UiTextHelper.T(content.Counties.FirstOrDefault(c => c.Id == countyId)?.DisplayName ?? countyId);

    private static int TravelDaysBetween(IContentCatalog content, string fromCounty, string fromLoc, string toCounty, string toLoc)
    {
        if (string.IsNullOrEmpty(fromCounty) || string.IsNullOrEmpty(toCounty)) return 0;
        if (CountyRef.SameCounty(fromCounty, toCounty))
        {
            return ErrandService.Route(content, toCounty, fromLoc, toLoc)?.Days ?? 0;
        }
        return InterCountyRouteIndex.BetweenCounties(content.InterCountyRoutes, fromCounty, toCounty)?.Days ?? 1;
    }
}
