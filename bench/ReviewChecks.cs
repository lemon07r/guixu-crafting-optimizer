using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using CraftingOptimizer;
using Xgame.Application.Cognition;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Items;
using Xgame.Application.World;
using Xgame.Domain.Content;
using Xgame.Domain.Cultivation;
using Xgame.Domain.Society;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Ui;
using Xgame.Infrastructure.Modding;

namespace CraftingOptimizerBench;

internal static partial class Program
{
    private static void VerifyProtectionAndReserves(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [22] Protection and reserves: planner, apply and shopping ===");
        ModConfig config = ModConfig.Current;
        CraftingRecipeDefinition sword = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "sword");
        ForgeModelDefinition forge = catalog.CraftModel.ForgeOf(sword.CraftDiscipline)!;
        var stacks = catalog.Items.All.Where(d => d.CanDiscard && d.Tier == 1 && d.Rarity != "wonder" && ForgeRules.IsMaterial(d, forge)).Select(d => new ItemStack(d.Id, 30)).ToList();
        var owned = stacks.ToDictionary(x => x.ItemId, x => x.Quantity);
        WorldSnapshot stocked = WithPlayer(world, crafter with { Possessions = stacks });
        PlannedRecipeEntry open = RecipePlannerService.Plan(stocked, catalog, sword, 6, targetTier: 1, scope: PlannerScope.TheoreticalAll, toolTier: 5).Entries.First(e => e.CanApplyDirectly);
        var (id, qty) = open.Plan.Inputs[0];
        string Blocked(params (string, int)[] byHand) => TrayBuilder.Restriction(catalog, sword, owned, open.Plan.Inputs, byHand, open.Mode);
        Assert(Blocked() == "", "An unrestricted plan may be applied");
        config.ProtectedItemIds.Add(id);
        Assert(Blocked().Length > 0, "A material protected after planning must be refused");
        Assert(Blocked((id, qty)) == "", "A protected material that the player placed by hand stays allowed");
        PlannerResult all = RecipePlannerService.Plan(stocked, catalog, sword, 6, targetTier: 1, scope: PlannerScope.TheoreticalAll, toolTier: 5);
        Assert(all.Entries.Where(e => e.Plan.Inputs.Any(i => i.ItemId == id)).All(e => !e.CanApplyDirectly && e.UnmetRequirements.Count > 0), "All Catalog must not offer Apply for a protected material");
        config.ProtectedItemIds.Remove(id);
        config.SetReserveFor(id, 31 - qty);
        Assert(Blocked().Contains($"{31 - qty}"), "A reserve raised after planning must be refused and named");
        config.SetReserveFor(id, 0);

        // 0 owned, 5 reserved, 6 for sale: one is usable.
        bool reveal = config.RevealUndiscoveredSources;
        config.RevealUndiscoveredSources = true;
        int reached = 0;
        foreach (ItemDefinition d in catalog.Items.All.Where(d => d.CanDiscard && d.Tier is 1 or 2 && d.Rarity != "wonder"))
        {
            ItemAcquisitionSnapshot acq = MaterialSourcingService.InspectAcquisition(world, catalog, d.Id, true);
            int supply = acq.TotalShopStock + (GameCompat.Knows(world, catalog, d.Id) ? acq.OpenGatherStock : 0);
            if (acq.TotalShopStock < 2) continue;
            config.SetReserveFor(d.Id, supply - 1);
            foreach (CraftingRecipeDefinition r in catalog.CraftingRecipes.All.Where(r => r.IsForge && (catalog.CraftModel.ForgeOf(r.CraftDiscipline)?.KindOf(r.ForgeClass)?.SlotList.Any(x => x.Accepts(d)) ?? false)).Take(2))
            {
                WorldSnapshot none = WithPlayer(world, crafter with { Possessions = catalog.Items.All.Where(x => x.CanDiscard && x.Tier == 1 && x.Rarity != "wonder" && x.Id != d.Id).Select(x => new ItemStack(x.Id, 30)).ToList() });
                foreach (PlannedIngredient line in RecipePlannerService.Plan(none, catalog, r, 6, targetTier: 1, batchCount: 3, toolTier: 5).Entries.SelectMany(e => e.Ingredients).Where(i => i.ItemId == d.Id))
                {
                    reached++;
                    Assert(line.TotalNeed <= 1 && line.MissingQty == line.TotalNeed + supply - 1 && line.Reserve == supply - 1, $"{d.Id}: {supply} for sale, {supply - 1} reserved, yet {line.TotalNeed} planned and {line.MissingQty} to buy");
                }
            }
            config.SetReserveFor(d.Id, 0);
            if (reached > 2) break;
        }
        config.RevealUndiscoveredSources = reveal;
        Assert(reached > 0, "Suite must reach a plan that has to fill a reserve first");

        string mat = stacks[0].ItemId;
        WorldSnapshot empty = WithPlayer(world, crafter with { Possessions = new[] { new ItemStack(mat, 2) } });
        config.SetReserveFor(mat, 5);
        ShoppingBasket.Clear();
        ShoppingBasket.AddShort(mat, 4, 2 - 5, "test", empty);
        Assert(ShoppingBasket.BuildSummary(empty, catalog).Items.Single().Needed == 4, "Need 1, own 2, keep 5: the list must say 4");
        ShoppingBasket.Clear();
        var need = new[] { new MissingRequirement("x", 1, 1, new[] { mat }, false) };
        Assert(MaterialSourcingService.BuildSummary(empty, catalog, need, fillReserve: true).Items.Single().Needed == 4, "A tray shortage must include the unfilled reserve");
        config.SetReserveFor(mat, 0);
        Console.WriteLine($"  PASS: protected and reserved stock refused, hand-placed kept, {reached} plans fill the reserve first.");
    }

    private static void VerifySaveMatsTies(IContentCatalog catalog, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [26] Save Mats: the cheapest of the smallest trays ===");
        // Without a world the price does not depend on what shops hold now, as in the oracle cases these come from.
        void Check(string expected, (string, int)[] placed, params (string Id, int Quantity)[] stock)
        {
            WorldCharacter owner = crafter with { Possessions = stock.Select(x => new ItemStack(x.Id, x.Quantity)).ToList() };
            CraftingRecipeDefinition recipe = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "talisman.blank_wood");
            OptimizationPlan plan = CraftOptimizer.Optimize(new(null, owner, catalog, recipe, placed, 5, OptimizeMode.Balanced, TargetTier: placed.Length > 0 ? 2 : 1, Frugal: true, ToolTier: 3));
            string got = string.Join(",", plan.Inputs.OrderBy(x => x.ItemId, StringComparer.Ordinal).Select(x => $"{x.ItemId}:{x.Quantity}"));
            var market = new MarketValuationContext(null, catalog);
            double Cost(string tray) => tray.Split(',').Select(x => x.Split(':')).Sum(x => int.Parse(x[1]) * market.GetUnitCost(catalog.Items.Find(x[0])!, 9, null, OptimizeMode.Balanced));
            Assert(plan.Inputs.Sum(x => x.Quantity) == 3 && Cost(got) <= Cost(expected) + 1e-9, $"Save Mats used {got} ({Cost(got):F2}), {expected} costs {Cost(expected):F2}");
        }
        Check("item.charred_bone_wood:2,item.crimson_heart_ironwood:1", new[] { ("item.charred_bone_wood", 2) }, ("item.crimson_heart_ironwood", 4), ("item.charred_bone_wood", 5));
        Check("item.sea_green_wood:3", Array.Empty<(string, int)>(), ("item.jade_capital_catalpa", 2), ("item.sea_green_wood", 8), ("item.azure_dragonwood", 8));
        Console.WriteLine("  PASS: a cheaper wood joins a started tray; a short cheapest wood does not force a dearer tier.");
    }

    private static void VerifyFinalReview(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [27] Extra-Wonder fill, hidden names, shared contribution in plans ===");
        Assert(typeof(BuildingRoomScene).GetField("_auxWonder", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType == typeof(bool), "The game's extra-Wonder option must be readable");
        Assert(CraftingUiPatches.SolverFills(auxWonder: false) && !CraftingUiPatches.SolverFills(auxWonder: true), "With extra Wonders on the game fills, so the tray must not be cleared");

        ItemDefinition hidden = catalog.Items.All.First(d => d.CraftClass.Length > 0 && !ItemFamiliarity.Knows(world, catalog, world.PlayerPersonId, d.Id)
            && MaterialSourcingService.InspectAcquisition(world, catalog, d.Id).TotalShopStock == 0);
        ItemDefinition open = catalog.Items.All.First(d => d.CraftClass.Length > 0 && ItemFamiliarity.Knows(world, catalog, world.PlayerPersonId, d.Id));
        ItemSourcingReport Card(WorldSnapshot w, bool disclosed = false) => MaterialSourcingService.BuildSingleItemSummary(w, catalog, hidden.Id, 1, disclosed: disclosed).Items[0];
        Assert(Card(world) is { Named: false } masked && masked.ItemName == ItemFamiliarity.UnknownName(hidden), $"The card names {hidden.DisplayName}, which is not appraised");
        Assert(Card(world, disclosed: true).ItemName == hidden.DisplayName, "What the game itself shows must keep its name");
        Assert(Card(CognitionService.NoteToldByShop(world, catalog, world.PlayerPersonId, hidden.Id)).ItemName == hidden.DisplayName, "Once appraised, the card must name it");
        Assert(UiTextHelper.MaterialName(world, catalog, open.Id) == open.DisplayName, "A known material keeps its name");
        int maskedLines = 0;
        foreach (CraftingRecipeDefinition r in catalog.CraftingRecipes.All.Where(r => r.IsForge && (catalog.CraftModel.ForgeOf(r.CraftDiscipline) ?? catalog.CraftModel.ForgeRules).WonderMinOf(r.ForgeClass, 5) > 0).Take(6))
        {
            foreach (PlannedRecipeEntry e in RecipePlannerService.Plan(world, catalog, r, 6, targetTier: 5, batchCount: 3, scope: PlannerScope.TheoreticalAll, toolTier: 5).Entries)
            {
                foreach (PlannedIngredient i in e.Ingredients.Where(i => !UiTextHelper.IsNamed(world, catalog, i.ItemId)))
                {
                    maskedLines++;
                    string name = catalog.Items.Find(i.ItemId)!.DisplayName;
                    Assert(!i.Named && i.ItemName != name && !e.MultiBatchNote.Contains(name), $"All Catalog names {name}, which is not appraised");
                }
            }
        }
        Assert(maskedLines > 0, "Suite must plan with an unappraised material");

        bool reveal = ModConfig.Current.RevealUndiscoveredSources;
        ModConfig.Current.RevealUndiscoveredSources = true;
        WorldSnapshot wide = WithPlayer(world, crafter with { Possessions = Array.Empty<ItemStack>(), Crafts = new CraftState(new Dictionary<string, int> { ["炼丹"] = 5, ["炼器"] = 5, ["符箓"] = 5, ["阵法"] = 5, ["灵植"] = 9, ["灵矿"] = 9 }, new Dictionary<string, int>()) })
            with { CountyIds = catalog.LocationInteriors.Select(i => CountyRef.Of(i.LocationId)).OfType<string>().Distinct().ToArray() };
        int shared = 0, warned = 0;
        foreach (string org in new[] { "org.danxia" }.Concat(wide.Organizations!.Select(o => o.Id)).Distinct())
        {
            if (shared >= 5) break;
            WorldSnapshot poor = wide with
            {
                Organizations = wide.Organizations!.Select(o => o.Id != org ? o : o with
                {
                    ExtraMembers = o.ExtraMemberList.Append(new OrganizationExtraMember(world.PlayerPersonId, "内门弟子")).ToList(),
                    MemberContributions = new Dictionary<string, int> { [world.PlayerPersonId] = 12 }
                }).ToArray()
            };
            var fields = catalog.Items.All.Where(d => MaterialSourcingService.InspectAcquisition(poor, catalog, d.Id, true).SectFields.Any(f => f.OrganizationId == org)).Select(d => d.Id).ToHashSet();
            if (fields.Count < 2) continue;
            foreach (CraftingRecipeDefinition r in catalog.CraftingRecipes.All.Where(r => r.IsForge && r.ForgeClass.Length > 0))
            {
                foreach (PlannedRecipeEntry e in RecipePlannerService.Plan(poor, catalog, r, 6, targetTier: 1, batchCount: 99, toolTier: 5).Entries)
                {
                    if (e.Ingredients.Count(i => fields.Contains(i.ItemId)) == 0) continue;
                    var days = new Dictionary<string, int>();
                    bool paid = e.Ingredients.All(i => !GameCompat.Knows(poor, catalog, i.ItemId) || MaterialSourcingService.TakeSectStock(MaterialSourcingService.InspectAcquisition(poor, catalog, i.ItemId, true), i.MissingQty, days));
                    if (paid) shared++; else warned++;
                    Assert(paid || (e.BatchCount == 1 && !e.IsObtainableNow), $"{r.Id} {e.Label}: {e.BatchCount} batches planned, but contribution does not pay for them");
                }
            }
        }
        ModConfig.Current.RevealUndiscoveredSources = reveal;
        Assert(shared > 0, "Suite must plan from sect fields");
        Console.WriteLine($"  PASS: {maskedLines} hidden names, {shared} plans within contribution, {warned} single batches marked as not payable.");
    }

    private static void VerifyTraySafetyAndSession(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [23] Fill hooks, tray restore, hidden names, planner session, window order ===");
        foreach (var (topUp, fill) in new[] { (false, true), (true, false), (false, false), (true, true) })
        {
            CraftingUiPatches.SetRedoHooks(topUp, fill, fill);
            Assert(CraftingUiPatches.CanRedoForge == (topUp && fill) && CraftingUiPatches.CanRedoAlchemy == (topUp && fill), $"Redo needs both hooks (top-up {topUp}, fill {fill})");
        }
        CraftingUiPatches.SetRedoHooks(true, false, true);
        Assert(!CraftingUiPatches.CanRedoForge && CraftingUiPatches.CanRedoAlchemy, "A failed forge hook must not disable alchemy");
        CraftingUiPatches.SetRedoHooks(false, false, false);

        var saved = new (string, int)?[] { ("a", 2), null, ("b", 1) };
        List<(string ItemId, int Quantity)?> After(bool failed, params (string, int)?[] now)
        {
            var tray = new List<(string ItemId, int Quantity)?>(now);
            CraftingUiPatches.RestoreTray(tray, saved, failed);
            return tray;
        }
        Assert(After(true, ("new", 9), null, null).SequenceEqual(After(false, null, null, null)) && After(true, ("new", 9), null, null)[0] == ("a", 2), "A Fill that fails halfway must give the old tray back");
        Assert(After(false, ("new", 9), null, null)[0] == ("new", 9), "A Fill that works must keep the new tray");

        ItemDefinition hidden = catalog.Items.All.First(d => d.Tier == 5 && ItemTaxonomy.IsWonderMaterial(d) && !ItemFamiliarity.Knows(world, catalog, world.PlayerPersonId, d.Id));
        Assert(!CraftingUiPatches.MayName(world, catalog, hidden.Id, false), "F9 must not name an unappraised bag item");
        Assert(CraftingUiPatches.MayName(world, catalog, hidden.Id, true), "F9 may name what a shop shows");
        Assert(CraftingUiPatches.MayName(CognitionService.NoteToldByShop(world, catalog, world.PlayerPersonId, hidden.Id), catalog, hidden.Id, false), "F9 must name an appraised item");

        CraftingRecipeDefinition sword = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "sword");
        WorldSnapshot stocked = WithPlayer(world, crafter with { Possessions = catalog.Items.All.Where(d => d.CanDiscard && d.Tier == 1 && d.CraftClass.Length > 0).Select(d => new ItemStack(d.Id, 9)).ToList() });
        int started = 0;
        IEnumerable<PlannerResult?> Steps(int tier)
        {
            started++;
            return RecipePlannerService.PlanSteps(stocked, catalog, sword, 6, targetTier: tier, batchCount: 3, toolTier: 5);
        }
        var session = new PlannerSession();
        session.Request(1, () => Steps(1));
        int slices = 1;
        while (!session.Step(0)) slices++;
        string Shape(PlannerResult r) => string.Join("|", r.Entries.Select(e => $"{e.Label} {e.BatchCount} {string.Join(",", e.Ingredients.Select(i => $"{i.ItemId}:{i.TotalNeed}"))}"));
        Assert(slices > 5 && Shape(session.Result!) == Shape(RecipePlannerService.Plan(stocked, catalog, sword, 6, targetTier: 1, batchCount: 3, toolTier: 5)), $"Sliced planning ({slices}) must end in the same plans");
        PlannerResult first = session.Result!;
        session.Request(1, () => Steps(1));
        Assert(started == 1 && ReferenceEquals(first, session.Result) && !session.Running, "The same inputs must reuse the result");
        session.Request(2, () => Steps(2));
        Assert(session.Result == null && session.Running, "Changed inputs must drop the old result at once");
        session.Step(0);
        session.Request(1, () => Steps(1));
        while (!session.Step(0)) { }
        Assert(Shape(session.Result!) == Shape(first), "A replaced plan must never deliver its result");
        session.Request(3, () => Steps(1));
        session.Cancel();
        Assert(!session.Running && session.Result == null && !session.Step(50), "A cancelled plan must stop");
        session.Request(4, () => Enumerable.Range(0, 1).Select<int, PlannerResult?>(_ => throw new InvalidOperationException()));
        bool thrown = false;
        try { session.Step(0); } catch (InvalidOperationException) { thrown = true; }
        Assert(thrown && !session.Running, "A failed plan must stop instead of failing every frame");

        // F9 is also the game's quick load: whatever the mod does not take has to reach the game, and the other way round.
        var f9 = CraftingOptimizerMod.ParseHotkey("F9", default);
        var chord = CraftingOptimizerMod.ParseHotkey("Ctrl+F9", default);
        Assert(CraftingOptimizerMod.Matches(f9, Godot.Key.F9, false, false, false, false) && !CraftingOptimizerMod.Matches(f9, Godot.Key.F9, false, true, false, false)
            && !CraftingOptimizerMod.Matches(f9, Godot.Key.F5, false, false, false, false) && !CraftingOptimizerMod.Matches(f9, Godot.Key.F9, false, false, false, true), "Plain F9 must match only itself, and not while typing");
        Assert(CraftingOptimizerMod.Matches(chord, Godot.Key.F9, true, false, false, true) && !CraftingOptimizerMod.Matches(chord, Godot.Key.F9, false, false, false, false), "A chord needs its modifier");
        foreach (bool enabled in new[] { true, false })
        foreach (string? hovered in new[] { null, "a" })
        foreach (bool mayName in new[] { true, false })
        foreach (string? shown in new[] { null, "a", "b" })
        foreach (bool isOpen in new[] { true, false })
        {
            var action = CraftingOptimizerMod.DecideSourceKey(enabled, hovered, mayName, isOpen, shown);
            bool idle = !enabled || (hovered == null && !isOpen);
            var expected = idle ? CraftingOptimizerMod.SourceKeyAction.LeaveToGame
                : hovered == null || (mayName && isOpen && shown == hovered) ? CraftingOptimizerMod.SourceKeyAction.Close
                : mayName ? CraftingOptimizerMod.SourceKeyAction.Open : CraftingOptimizerMod.SourceKeyAction.Ignore;
            Assert(action == expected, $"F9 (enabled {enabled}, hovered {hovered}, known {mayName}, open {isOpen}, showing {shown}) gives {action}, expected {expected}");
        }
        Assert(typeof(CraftingOptimizerMod).GetMethod("OnBootstrapProcess", BindingFlags.Static | BindingFlags.NonPublic) == null, "No second place may act on the hotkeys");

        var windows = new WindowStack<string>();
        foreach (string w in new[] { "settings", "planner", "sourcing" }) windows.Raise(w);
        Assert(windows.Top == "sourcing", "Sourcing opened from the planner must be on top");
        windows.Remove("sourcing");
        Assert(windows.Top == "planner", "Closing sourcing must return to the planner");
        windows.Raise("settings");
        Assert(windows.Top == "settings" && windows.Open.Count == 2, "Reopening a window must raise it, not list it twice");
        Console.WriteLine($"  PASS: hooks gate each room, tray restored, names masked, plan in {slices} slices, windows close newest first.");
    }

    private static void VerifySectFieldsAndBooks(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [24] Sect fields share contribution; sold-out books keep their restock note; rising prices ===");
        bool reveal = ModConfig.Current.RevealUndiscoveredSources;
        ModConfig.Current.RevealUndiscoveredSources = true;
        WorldSnapshot wide = world with { CountyIds = catalog.LocationInteriors.Select(i => CountyRef.Of(i.LocationId)).OfType<string>().Distinct().ToArray() };
        var fields = (from i in catalog.LocationInteriors from s in i.Slots
                      where GatherAccessRules.IsSectField(s) && s.YieldMax > 0
                      let org = GatherAccessRules.OwnerOf(catalog, wide, i.LocationId)
                      where wide.Organizations!.Any(o => o.Id == org)
                      select org).Distinct().ToList();
        int tested = 0, shared = 0;
        foreach (string org in fields)
        {
            WorldSnapshot With(int contribution) => WithPlayer(wide, crafter with { Crafts = new CraftState(new Dictionary<string, int> { ["灵植"] = 9, ["灵矿"] = 9 }, new Dictionary<string, int>()) }) with
            {
                Organizations = wide.Organizations!.Select(o => o.Id != org ? o : o with
                {
                    ExtraMembers = o.ExtraMemberList.Append(new OrganizationExtraMember(world.PlayerPersonId, "内门弟子")).ToList(),
                    MemberContributions = new Dictionary<string, int> { [world.PlayerPersonId] = contribution }
                }).ToArray()
            };
            WorldSnapshot poor = With(1), rich = With(1_000_000), broke = With(0);
            var paid = catalog.Items.All.Where(d => MaterialSourcingService.InspectAcquisition(rich, catalog, d.Id, true).SectFields.Any(f => f.OrganizationId == org && f.Stock > f.DailyRate * 2)).ToList();
            foreach (ItemDefinition d in paid)
            {
                tested++;
                ItemAcquisitionSnapshot p = MaterialSourcingService.InspectAcquisition(poor, catalog, d.Id, true), b = MaterialSourcingService.InspectAcquisition(broke, catalog, d.Id, true), r = MaterialSourcingService.InspectAcquisition(rich, catalog, d.Id, true);
                double perDay = p.SectFields.Max(f => f.DailyRate);
                Assert(p.OpenGatherStock - b.OpenGatherStock <= perDay + 1e-6 && r.OpenGatherStock - b.OpenGatherStock == r.SectFields.Sum(f => f.Stock), $"{d.Id}: 1 contribution buys one day ({perDay:F2}), not {p.OpenGatherStock - b.OpenGatherStock}");
            }
            var oneDay = paid.Select(d => MaterialSourcingService.InspectAcquisition(poor, catalog, d.Id, true)).Where(a => a.SectFields.Max(f => f.DailyRate) >= 1).Take(2).ToList();
            if (oneDay.Count == 2)
            {
                shared++;
                var days = new Dictionary<string, int>();
                bool one = MaterialSourcingService.TakeSectStock(oneDay[0], oneDay[0].TotalShopStock + oneDay[0].OpenGatherStock, days);
                bool two = MaterialSourcingService.TakeSectStock(oneDay[1], oneDay[1].TotalShopStock + oneDay[1].OpenGatherStock, days);
                Assert(one && !two, $"{org}: one day of contribution cannot pay for both {oneDay[0].ItemId} and {oneDay[1].ItemId}");
            }
        }
        Assert(tested > 0 && shared > 0, $"Suite must reach paid sect fields (items {tested}, shared budgets {shared})");

        int soldOut = 0;
        foreach (LocationInteriorDefinition site in catalog.LocationInteriors)
        {
            foreach (LocationSlotDefinition raw in site.Slots.Where(x => x.ActionList.Contains("trade.buy")))
            {
                LocationSlotDefinition slot = LocationRuntime.EffectiveSlot(raw, wide);
                foreach (ShopItemDefinition entry in MarketRules.ShelfOf(wide.ShopStocks, slot))
                {
                    if (catalog.Items.Find(entry.ItemId) is not { Category: "book" } book || !MarketRules.HidesWhenSoldOut(slot, book) || slot.Pool?.OwnerOf(slot.Id, book.Id) != slot.Id) continue;
                    RestockKind expected = MarketRules.BookArrivalOf(book, catalog, wide.RecipesRequired) switch
                    {
                        MarketRules.BookArrival.Kept => RestockKind.AnnualBook,
                        MarketRules.BookArrival.Rotating => RestockKind.RotatingBook,
                        _ => RestockKind.None
                    };
                    int held = MarketRules.Available(wide.ShopStocks, slot, entry);
                    if (expected == RestockKind.None || held <= 0 || soldOut >= 8) continue;
                    var stocks = new Dictionary<string, int>(wide.ShopStocks ?? new Dictionary<string, int>());
                    Assert(MarketRules.TakeFromShop(stocks, slot, entry, held), $"{book.Id}: could not sell out");
                    WorldSnapshot after = wide with { ShopStocks = stocks };
                    if (MarketRules.ShelfEntry(stocks, slot, book.Id) != null) continue;
                    soldOut++;
                    var report = MaterialSourcingService.BuildSingleItemSummary(after, catalog, book.Id, 1).Items[0];
                    Assert(report.OutOfStockShops.Any(o => o.SlotId == slot.Id && o.Restock == expected), $"{book.Id} sold out in {slot.Id}: must still say {expected}");
                }
            }
        }
        Assert(soldOut > 0, "Suite must sell out a yearly book");

        int rising = 0, priced = 0;
        foreach (string id in catalog.LocationInteriors.SelectMany(i => i.Slots).SelectMany(x => x.ShopStock).Select(x => x.ItemId).Distinct())
        {
            ItemAcquisitionSnapshot acq = MaterialSourcingService.InspectAcquisition(world, catalog, id, true);
            if (acq.KnownPools.Count == 0 || acq.KnownPools[0].Stock < 2) continue;
            ShopOffer shop = acq.KnownPools[0];
            LocationSlotDefinition slot = LocationRuntime.EffectiveSlot(catalog.LocationInteriors.First(i => i.LocationId == shop.LocationId).Slots.First(x => x.Id == shop.SlotId), world);
            int[] units = MarketRules.BuyUnitsAt(world.ShopStocks, slot, catalog.Items.Find(id), catalog.EconomyModel, MarketRules.ShelfEntry(world.ShopStocks, slot, id)!, shop.Stock,
                world.PlayerCharacter, MarketRules.LocalBuyFactor(world, catalog, shop.LocationId, world.PlayerPersonId));
            priced++;
            if (units[^1] > units[0]) rising++;
            Assert(MaterialSourcingService.EstimateAcquisitionCost(world, catalog, id, shop.Stock, true) == units.Sum(), $"{id}: buying out {shop.SlotId} costs {units.Sum()} in the game");
        }
        Assert(priced > 0 && rising > 0, $"Suite must price shelves whose unit price rises ({rising} of {priced})");
        ModConfig.Current.RevealUndiscoveredSources = reveal;
        Console.WriteLine($"  PASS: {tested} sect yields, {shared} shared budgets, {soldOut} sold-out books, {rising} of {priced} shelves with rising prices.");
    }

    private static readonly Regex Han = new("[\u3400-\u9fff]");

    /// <summary>Builds the windows' texts in English with the game's own table and looks for Chinese and for labels the table would replace.</summary>
    private static void VerifyEnglishText(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter, PckContentFileSystem pck)
    {
        Console.WriteLine("\n=== [25] English text: no raw Chinese names, no label the game's table would change ===");
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var reader = new StreamReader(pck.OpenRead("content/localization/en.po")))
        {
            foreach (ModPoEntry entry in ModPo.Parse(reader.ReadToEnd()).Entries.Where(e => e.Context.Length == 0 && e.Text.Length > 0)) table[entry.Id] = entry.Text;
        }
        Assert(table.Count > 100000, $"English table has only {table.Count} entries");

        // Godot translates label texts by itself, so an English text of ours must not be a key of the table.
        using (var file = new PEReader(File.OpenRead(typeof(CraftOptimizer).Assembly.Location)))
        {
            MetadataReader meta = file.GetMetadataReader();
            for (UserStringHandle h = MetadataTokens.UserStringHandle(1); !h.IsNil; h = meta.GetNextHandle(h))
            {
                string text = meta.GetUserString(h).Trim();
                if (text.Length > 1 && !Han.IsMatch(text) && table.TryGetValue(text, out string? other)) Assert(other == text, $"The game would show \"{other}\" for our \"{text}\"");
            }
        }

        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        UiTextHelper.ForceEnglish = true;
        UiTextHelper.HeadlessTable = s =>
        {
            if (table.TryGetValue(s, out string? text)) return text;
            if (Han.IsMatch(s)) unknown.Add(s);
            return s;
        };
        int texts = 0;
        var raw = new SortedSet<string>(StringComparer.Ordinal);
        void Check(string where, string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            texts++;
            if (Han.IsMatch(text) && !unknown.Any(text.Contains)) raw.Add($"{where}: {text}");
            if (text.Contains(" ,")) raw.Add($"{where}: space before a comma: {text}");
        }
        // Every string of the mod's own records. Content definitions and keys keep their Chinese on purpose.
        void Walk(string where, object? value, int depth = 0)
        {
            if (value == null || depth > 7) return;
            if (value is string s) { Check(where, s); return; }
            if (value is System.Collections.IEnumerable many) { foreach (object? x in many) Walk(where, x, depth + 1); return; }
            Type type = value.GetType();
            if (type.Assembly != typeof(CraftOptimizer).Assembly) return;
            foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length == 0 && !p.Name.EndsWith("Id") && !p.Name.EndsWith("Ids")) Walk($"{where}.{p.Name}", p.GetValue(value), depth + 1);
            }
        }
        void CheckPlan(string where, OptimizationPlan plan)
        {
            foreach (MissingRequirement m in plan.Missing) { Check(where + " missing", UiTextHelper.T(m.Role)); if (Regex.IsMatch(UiTextHelper.T(m.Role), "^[a-z_.]+$")) raw.Add($"{where}: internal name {m.Role}"); Check(where + " reason", m.Reason); }
            Check(where + " warning", plan.TargetWarning);
            Check(where + " outcome", RecipePlannerService.OutcomeText(plan));
        }
        try
        {
            WorldSnapshot wide = WithPlayer(world, crafter with { Possessions = catalog.Items.All.Where(d => d.CanDiscard && d.Tier is 1 or 2 or 3 && d.CraftClass.Length > 0).Select(d => new ItemStack(d.Id, 9)).ToList() })
                with { CountyIds = catalog.LocationInteriors.Select(i => CountyRef.Of(i.LocationId)).OfType<string>().Distinct().ToArray() };
            foreach (ItemDefinition d in catalog.Items.All)
            {
                Check("item name", UiTextHelper.ItemName(catalog, d.Id));
                Check("uses of " + d.Id, MaterialValuer.UsesText(MaterialValuer.UsesOf(catalog, d.Id)));
            }
            foreach (ItemDefinition d in catalog.Items.All.Where(d => d.CraftClass.Length > 0 || d.Category == "book").Where((_, i) => i % 4 == 0))
            {
                SourcingSummary summary = MaterialSourcingService.BuildSingleItemSummary(wide, catalog, d.Id, 3);
                Walk("sourcing " + d.Id, summary);
                Check("checklist " + d.Id, MaterialSourcingService.ExportChecklist(summary));
            }
            var gear = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
            foreach (CraftingRecipeDefinition recipe in catalog.CraftingRecipes.All.Where(r => r.IsForge && r.ForgeClass.Length > 0))
            {
                string at = recipe.Id;
                ForgeModelDefinition forge = catalog.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? catalog.CraftModel.ForgeRules;
                Check(at, UiTextHelper.T(recipe.DisplayName));
                OptimizationRequest Request(WorldCharacter owner, OptimizeMode mode) => new(wide, owner, catalog, recipe, Array.Empty<(string, int)>(), 6, mode, TargetTier: 1, ToolTier: 5);
                OptimizationRequest full = Request(wide.PlayerCharacter, OptimizeMode.Balanced), bare = Request(crafter with { Possessions = Array.Empty<ItemStack>() }, OptimizeMode.Balanced);
                OptimizationPlan plan = CraftOptimizer.Optimize(full), none = CraftOptimizer.Optimize(bare);
                foreach (var (req, p) in new[] { (full, plan), (bare, none), (full with { Placed = plan.Inputs.Take(1).ToList() }, CraftPreviewBuilder.EvaluatePlaced(full with { Placed = plan.Inputs.Take(1).ToList() })) })
                {
                    CheckPlan(at, p);
                    RichCraftPreview rich = CraftPreviewBuilder.BuildRichPreview(p, req);
                    Check(at + " class", rich.ClassName);
                    Check(at + " output", rich.OutputName);
                    Check(at + " cost", CraftPreviewBuilder.CostText(rich, 5));
                    Walk(at + " stats", rich.GuaranteedStats);
                    Walk(at + " effects", rich.ConsumableEffects);
                    Walk(at + " warnings", rich.Warnings);
                    Check(at + " tooltip", CraftPreviewBuilder.BuildTooltip(p, OptimizeMode.Balanced, catalog, forge, recipe, req, p));
                    Check(at + " pill", CraftPreviewBuilder.BuildPillText(p, OptimizeMode.Balanced, catalog));
                }
                foreach (ExplorableTarget target in RecipePlannerService.ListExplorableSpecialties(catalog, recipe).Concat(RecipePlannerService.ListExplorableBiases(catalog, recipe))) Walk(at + " target", target);
                foreach (GearSpecialtyDefinition sp in gear.SpecialtyList)
                {
                    foreach (string stat in forge.Bias.Values.Distinct()) Check(at + " targets", CraftOptimizer.CheckTargetCompatibility(catalog, recipe, stat, sp.Materials.First()).Message);
                }
            }
            foreach (string cls in new[] { "sword", "armor", "material_bag" }.Concat(catalog.CraftingRecipes.All.Where(r => r.IsForge && r.CraftDiscipline == "炼丹").Take(2).Select(r => r.ForgeClass)))
            {
                foreach (PlannerScope scope in Enum.GetValues<PlannerScope>())
                {
                    PlannerResult result = RecipePlannerService.Plan(wide, catalog, catalog.CraftingRecipes.All.First(r => r.ForgeClass == cls), 6, targetTier: 2, batchCount: 10, scope: scope, toolTier: 1);
                    foreach (string line in result.GlobalUnmetRequirements.Append(result.Compatibility.Message)) Check("planner " + cls, line);
                    foreach (PlannedRecipeEntry e in result.Entries)
                    {
                        Check("planner label", e.Label);
                        Check("planner trays", e.MultiBatchNote);
                        Walk("planner lines", e.Ingredients);
                        Walk("planner unmet", e.UnmetRequirements);
                        foreach (PlannedBatch b in e.Batches) CheckPlan("planner batch", b.Plan);
                    }
                }
            }
        }
        finally
        {
            UiTextHelper.ForceEnglish = false;
            UiTextHelper.HeadlessTable = null;
        }
        foreach (string line in raw.Take(25)) Assert(false, "English text " + line);
        if (unknown.Count > 0) Console.WriteLine($"  Not in the game's table as a whole ({unknown.Count}): {string.Join(" / ", unknown.Take(40))}");
        Assert(raw.Count == 0, $"{raw.Count} English texts are wrong");
        Console.WriteLine($"  PASS: {texts} texts, {table.Count} table entries.");
    }
}
