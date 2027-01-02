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
        bool charged = false, starved = false;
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
                    if (paid && !charged && e.Ingredients.Any(i => fields.Contains(i.ItemId) && i.MissingQty > 0))
                    {
                        // Contribution that a reserved plan spends is gone for the next one.
                        charged = true;
                        PlanReservations.Add(poor, SavedPlan.Of(e, r.DisplayName));
                        foreach (PlannedRecipeEntry next in RecipePlannerService.Plan(poor, catalog, r, 6, targetTier: 1, batchCount: 99, toolTier: 5).Entries.Where(n => n.IsObtainableNow))
                        {
                            var both = e.Ingredients.Concat(next.Ingredients).GroupBy(i => i.ItemId).Select(g => (g.Key, Qty: g.Sum(i => i.TotalNeed)));
                            var spent = new Dictionary<string, int>();
                            Assert(both.All(b => MaterialSourcingService.TakeSectStock(MaterialSourcingService.InspectAcquisition(poor, catalog, b.Key, true), b.Qty, spent)), $"{r.Id} {next.Label}: does not fit beside the reserved plan");
                        }
                        ShoppingBasket.Forget();
                    }
                    if (paid && !starved && e.Ingredients.Any(i => fields.Contains(i.ItemId) && i.MissingQty > 0
                        && !MaterialSourcingService.TakeSectStock(MaterialSourcingService.InspectAcquisition(poor, catalog, i.ItemId, true), i.MissingQty, new Dictionary<string, int> { [org] = 0 }))
                        && fields.FirstOrDefault(id => GameCompat.Knows(poor, catalog, id) && e.Ingredients.All(i => i.ItemId != id)) is { } other)
                    {
                        // Contribution covers part of this reservation, so it spends none.
                        starved = true;
                        PlanReservations.Add(poor, new SavedPlan("", r.DisplayName, 1, 1, new[] { (other, 9999) }));
                        PlannedRecipeEntry? beside = RecipePlannerService.Plan(poor, catalog, r, 6, targetTier: 1, batchCount: 99, toolTier: 5).Entries.FirstOrDefault(n => n.Label == e.Label);
                        Assert(beside is { IsObtainableNow: true } && beside.BatchCount == e.BatchCount, $"{r.Id} {e.Label}: a reservation that cannot be paid leaves {beside?.BatchCount} of {e.BatchCount} batches");
                        ShoppingBasket.Forget();
                    }
                    Assert(paid || (e.BatchCount == 1 && !e.IsObtainableNow), $"{r.Id} {e.Label}: {e.BatchCount} batches planned, but contribution does not pay for them");
                }
            }
        }
        ModConfig.Current.RevealUndiscoveredSources = reveal;
        Assert(shared > 0 && charged && starved, "Suite must plan from sect fields");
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
                CraftingRecipeDefinition made = catalog.CraftingRecipes.All.First(r => r.ForgeClass == cls);
                WorldSnapshot novice = WithPlayer(wide, wide.PlayerCharacter with { Realm = catalog.CultivationModel.Realms[1].Id, Crafts = new CraftState(new Dictionary<string, int>(), new Dictionary<string, int>()) });
                foreach (ItemDefinition product in new CraftingService(catalog).RecipeProducts(made)) Walk("wear " + cls, WearAdvice.For(novice, catalog, made, product.Id, commissioned: true));
                foreach (string line in RecipePlannerService.Plan(novice, catalog, made, 6, targetTier: 3, toolTier: 1, roomToolTier: 4).GlobalUnmetRequirements) Check("planner novice", line);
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

    private static void VerifyBeginnerAndSetPlanning(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [28] Untrained crafter, wearing the result, waste, reserved plans ===");
        ModConfig config = ModConfig.Current;
        bool reveal = config.RevealUndiscoveredSources;
        CraftingRecipeDefinition sword = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "sword");
        CraftState Skill(int tier) => new(new Dictionary<string, int> { ["炼器"] = tier }, new Dictionary<string, int>());
        WorldSnapshot With(int skill, params (string Id, int Qty)[] items) =>
            WithPlayer(world, crafter with { Crafts = Skill(skill), Possessions = items.Select(i => new ItemStack(i.Id, i.Qty)).ToArray() });
        const string ore = "item.black_sand_ore";
        Assert(catalog.Items.Find(ore) != null, "Black Sand Ore must exist");

        PlannedRecipeEntry? untrained = RecipePlannerService.Plan(With(0, (ore, 12)), catalog, sword, 6, targetTier: 1).Entries.FirstOrDefault(e => e.TotalMissingCount == 0);
        Assert(untrained is { CanApplyDirectly: true } && untrained.UnmetRequirements.Count == 0, "An untrained crafter can make Grade 1, so an owned Grade 1 tray is ready: " + string.Join(" / ", untrained?.UnmetRequirements ?? Array.Empty<string>()));
        Assert(RecipePlannerService.Plan(With(0, (ore, 12)), catalog, sword, 6, targetTier: 2).GlobalUnmetRequirements.Count > 0, "Grade 2 stays out of reach without skill");

        var service = new CraftingService(catalog);
        string ProductAt(int tier) => service.RecipeProducts(sword).First(p => p.Tier == tier).Id;
        WorldCharacter novice = crafter with { Realm = catalog.CultivationModel.Realms[1].Id, Crafts = Skill(1) };
        WorldSnapshot early = WithPlayer(world, novice);
        IReadOnlyList<string> Wear(int tier, bool commissioned, int goal = 0, WorldSnapshot? w = null) => WearAdvice.For(w ?? early, catalog, sword, ProductAt(tier), commissioned, goal);
        Assert(Wear(1, false) is [var fits] && fits.Contains("现在就能穿") && !fits.Contains("委托"), "Gear of the player's own realm: one short line");
        foreach (int tier in new[] { 2, 3 })
        {
            var made = new ItemStack(ProductAt(tier), 1, EntryId: "x", EntryKind: "instance");
            OvertierVerdict verdict = OvertierGearRules.VerdictOf(novice, made, catalog.Items, catalog.CultivationModel);
            string expect = verdict switch { OvertierVerdict.NeedsRefining => "需先炼化 10 日", OvertierVerdict.Sealed => "穿不上", OvertierVerdict.ArraysShort => "阵法", _ => "?" };
            Assert(Wear(tier, true)[0].Contains("自制现在就能穿") && Wear(tier, true)[0].Contains("委托" + expect), $"Grade {tier}: {Wear(tier, true)[0]}, the game says {verdict}");
            Assert(Wear(tier, true).Count == 2 && Wear(1, false, tier).Count == 2 && Wear(tier, false).Count == 2, $"Grade {tier}: the upgrade route belongs to commissions and to grades above the player's real skill, also when All Catalog simulates more");
            Assert(Wear(tier, false, w: WithPlayer(world, novice with { Crafts = Skill(tier) })).Count == (service.RecipeCapOf(novice, sword) >= tier ? 1 : 2), $"Grade {tier}: no upgrade hint for what the player can make himself");
            Assert(Wear(tier, true)[1].Contains("最低档不再降") && Wear(tier, true)[1].Contains("天材地宝则不降"), $"Grade {tier}: the hint must state when quality is kept");
            Assert(Wear(tier, true)[1].Contains($"{Enumerable.Range(2, tier - 1).Sum(catalog.Engravings.FeeFor)} 灵石"), $"Grade {tier}: {Wear(tier, true)[1]}");
        }
        // The plain sword of this recipe needs no book; that does not help with the others.
        ItemDefinition swordTwo = catalog.Items.Find(ProductAt(2))!;
        WorldCharacter reader = novice with { Crafts = Skill(2), LearnedKnowledgeIds = Array.Empty<string>() };
        PlayerDifficulty.Set(novice.PersonId, DifficultyKnobs.Neutral with { RecipesRequired = true });
        Assert(service.RecipeCapOf(reader, sword) >= 2 && service.RecipeCapOf(reader, sword, swordTwo) < 2, "Suite must lack only this product's book");
        Assert(Wear(2, false, w: WithPlayer(world, reader)).Count == 2, "Without this product's book the upgrade hint must stay");
        PlayerDifficulty.Reset();
        Assert(Wear(2, true, w: WithPlayer(world, novice with { Realm = catalog.CultivationModel.Realms[3].Id })).Count == 1, "No upgrade hint once the realm covers the grade");
        Assert(WearAdvice.For(early, catalog, sword, catalog.Items.All.First(d => d.Category == "pill").Id, true).Count == 0, "Only gear is worn");

        // Spare owned filler goes in while it is cheap, and never at the price of a batch.
        // With shop goods in reach, the other plans buy, so this one is listed by itself.
        config.RevealUndiscoveredSources = true;
        int fuller = 0;
        foreach (CraftingRecipeDefinition r in catalog.CraftingRecipes.All.Where(r => r.CraftDiscipline == "炼器" && r.IsForge && r.ForgeClass.Length > 0))
        {
            ForgeModelDefinition forge = catalog.CraftModel.ForgeOf(r.CraftDiscipline)!;
            string[] cheap = catalog.Items.All.Where(d => d.CanDiscard && d.Tier == 1 && d.Rarity == "common" && ForgeRules.IsMaterial(d, forge)).OrderBy(d => d.BaseValueStones).ThenBy(d => d.Id, StringComparer.Ordinal).Take(4).Select(d => d.Id).ToArray();
            WorldSnapshot spare = With(1, cheap.Select(id => (id, 4)).ToArray());
            var request = new OptimizationRequest(World: spare, Owner: spare.PlayerCharacter, Content: catalog, Recipe: r, Placed: Array.Empty<(string, int)>(), MaxDistinctSlots: 6, Mode: OptimizeMode.Balanced, TargetTier: 1, ToolTier: 3);
            OptimizationPlan thrifty = CraftOptimizer.Optimize(request);
            PlannedRecipeEntry? ownedOnly = RecipePlannerService.Plan(spare, catalog, r, 6, targetTier: 1, toolTier: 3).Entries.FirstOrDefault(e => e.Label == "仅用现有库存");
            if (!thrifty.CanCraft || ownedOnly == null) continue;
            Assert(ownedOnly.TotalMissingCount == 0 && ownedOnly.Plan.ExpectedQuality >= thrifty.ExpectedQuality - 1e-6 && ownedOnly.Plan.MaxBatches >= 1, $"{r.Id}: Owned Only got worse or needs shopping");
            if (ownedOnly.Plan.ExpectedQuality > thrifty.ExpectedQuality + 0.1) fuller++;
        }
        Assert(fuller > 0, "Owned Only must use spare cheap filler");

        int wasteful = 0;
        foreach (string cls in new[] { "sword", "armor", "helm", "boots" })
        {
            if (catalog.CraftingRecipes.All.FirstOrDefault(r => r.ForgeClass == cls) is not { } recipe) continue;
            foreach (PlannedRecipeEntry e in RecipePlannerService.Plan(With(1, (ore, 30)), catalog, recipe, 6, targetTier: 1).Entries)
            {
                bool high = e.Batches.Max(b => b.Plan.WastePct) >= RecipePlannerService.HighWastePct;
                if (high) wasteful++;
                Assert(high == e.UnmetRequirements.Any(u => u.Contains("废品率")), $"{cls} {e.Label}: waste {e.Plan.WastePct:0}% and its warning disagree");
            }
        }
        Assert(wasteful > 0, "Suite must reach a wasteful tray");

        // Plans reserved one after another must fit one stock together, and the list must buy exactly the difference.
        PlanReservations.Clear();
        ShoppingBasket.Clear();
        WorldSnapshot stock = With(1, (ore, 10));
        var alone = RecipePlannerService.Plan(stock, catalog, sword, 6, targetTier: 1);
        int reserved = 0, overlaps = 0, missing = 0, cost = 0;
        for (int round = 0; round < 8; round++)
        {
            PlannedRecipeEntry? next = RecipePlannerService.Plan(stock, catalog, sword, 6, targetTier: 1).Entries.FirstOrDefault(e => e.IsObtainableNow);
            if (next == null) break;
            reserved++;
            missing += next.TotalMissingCount;
            cost += next.EstMissingStones;
            if (next.Ingredients.Any(i => PlanReservations.Taken().ContainsKey(i.ItemId))) overlaps++;
            PlanReservations.Add(stock, SavedPlan.Of(next, sword.DisplayName));
        }
        Dictionary<string, int> taken = PlanReservations.Taken();
        foreach (var (id, qty) in taken)
        {
            ItemAcquisitionSnapshot acq = MaterialSourcingService.InspectAcquisition(stock, catalog, id, true);
            int own = id == ore ? 10 : 0;
            Assert(qty <= own + acq.TotalShopStock + acq.OpenGatherStock, $"{reserved} reserved plans use {qty} {id}, only {own}+{acq.TotalShopStock}+{acq.OpenGatherStock} exist");
        }
        Assert(missing == taken.Sum(t => Math.Max(0, t.Value - (t.Key == ore ? 10 : 0))), "Reserved plans must buy the total need minus one owned stock");
        Assert(cost == taken.Sum(t => MaterialSourcingService.EstimateAcquisitionCost(stock, catalog, t.Key, t.Value - (t.Key == ore ? 10 : 0), true)), "Rising prices must carry over from plan to plan");
        Assert(ShoppingBasket.BuildSummary(stock, catalog).Items.Sum(i => i.Needed) == missing, "The shopping list must add up to the same");
        Assert(reserved > 1 && overlaps > 0, $"Suite must reserve plans that share a material ({reserved}, {overlaps})");
        foreach (SavedPlan plan in PlanReservations.Plans.ToArray()) PlanReservations.Release(plan);
        Assert(PlanReservations.Plans.Count == 0 && ShoppingBasket.Count == 0, "Releasing takes the plan off the list");
        string Trays(PlannerResult r) => string.Join(";", r.Entries.Select(e => e.Label + string.Join(",", e.Plan.Inputs) + e.TotalMissingCount));
        Assert(Trays(RecipePlannerService.Plan(stock, catalog, sword, 6, targetTier: 1)) == Trays(alone), "Releasing restores the first plans");

        VerifyReservationList(catalog, stock, sword, alone);
        VerifyReservationSupply(catalog, With, sword);
        VerifyOwnedRuns(catalog, With);
        config.RevealUndiscoveredSources = reveal;
        Console.WriteLine($"  PASS: untrained crafter, wear lines match the game, {fuller} trays filled with spare pieces, {wasteful} wasteful trays marked, {reserved} plans share one stock ({overlaps} overlapping).");
    }

    private static void VerifyReservationList(IContentCatalog catalog, WorldSnapshot stock, CraftingRecipeDefinition sword, PlannerResult alone)
    {
        int Need(string id) => ShoppingBasket.BuildSummary(stock, catalog, subtractOwned: false).Items.Where(i => i.ItemId == id).Sum(i => i.Needed);
        PlannedRecipeEntry entry = alone.Entries.First(e => e.TotalMissingCount > 0);
        SavedPlan plan = SavedPlan.Of(entry, sword.DisplayName);
        PlannedIngredient line = entry.Ingredients.First(i => i.MissingQty > 0);

        ShoppingBasket.Add(line.ItemId, 4, "by hand", stock);
        PlanReservations.Add(stock, plan);
        Assert(Need(line.ItemId) == line.TotalNeed + 4, "The list holds the reserved need and what was added by hand");
        PlanReservations.Release(plan);
        Assert(Need(line.ItemId) == 4, "Releasing a plan must keep what was added by hand");
        PlanReservations.Add(stock, plan);
        ShoppingBasket.Clear();
        Assert(Need(line.ItemId) == line.TotalNeed && ShoppingBasket.Count == plan.Needs.Count, "Clearing the list must not hide what reserved plans still need");
        PlanReservations.Clear();

        ShoppingBasket.AddPlan(stock, SavedPlan.Of(entry, sword.DisplayName, onlyShort: true));
        PlanReservations.Add(stock, plan);
        Assert(Need(line.ItemId) == line.TotalNeed, "Listing a plan and then reserving it must count it once");
        ShoppingBasket.Forget();

        // The same product and shortages from other owned pieces is another plan.
        string filler = catalog.Items.All.First(d => entry.Ingredients.All(i => i.ItemId != d.Id)).Id;
        PlannedRecipeEntry Filled(int qty) => entry with { Ingredients = entry.Ingredients.Append(line with { ItemId = filler, TotalNeed = qty, MissingQty = 0 }).ToArray() };
        ShoppingBasket.AddPlan(stock, SavedPlan.Of(Filled(1), sword.DisplayName, onlyShort: true));
        PlanReservations.Add(stock, SavedPlan.Of(Filled(2), sword.DisplayName));
        Assert(Need(line.ItemId) == 2 * line.TotalNeed, "Reserving a plan must not remove another listed plan");
        ShoppingBasket.Forget();

        // Source asks for both plans' shortage, but the list holds the reserved one already.
        PlanReservations.Add(stock, plan);
        PlannedIngredient behind = RecipePlannerService.Plan(stock, catalog, sword, 6, targetTier: 1).Entries.SelectMany(e => e.Ingredients).First(i => i.MissingQty > 0 && i.ReservedShort > 0);
        ItemSourcingReport card = MaterialSourcingService.BuildSingleItemSummary(stock, catalog, behind.ItemId, behind.MissingQty + behind.ReservedShort).Items[0];
        ShoppingBasket.AddShort(card.ItemId, card.Needed, card.Owned - card.Reserved, "test", stock, behind.ReservedShort);
        int listed = ShoppingBasket.BuildSummary(stock, catalog).Items.First(i => i.ItemId == behind.ItemId).Needed;
        Assert(listed == behind.MissingQty + behind.ReservedShort, $"Listing {behind.MissingQty} beside {behind.ReservedShort} reserved gives {listed}");
        ShoppingBasket.Forget();

        UiTextHelper.ForceEnglish = true;
        string english = plan.Name(catalog);
        UiTextHelper.ForceEnglish = false;
        Assert(english.StartsWith("Tier 1") && plan.Name(catalog).StartsWith("一品"), "A reserved plan's name must follow the language");

        void Fill()
        {
            ShoppingBasket.Forget();
            ShoppingBasket.Add(line.ItemId, 4, "by hand", stock);
            ShoppingBasket.AddPlan(stock, plan);
            PlanReservations.Add(stock, plan with { Units = 2 });
        }
        bool Gone() => PlanReservations.Plans.Count == 0 && ShoppingBasket.Count == 0;
        Fill();
        ShoppingBasket.EnsureWorld(stock);
        Assert(!Gone(), "The same player in the same world keeps the list");
        ShoppingBasket.EnsureWorld(stock with { PlayerPersonId = stock.Characters.First(c => c.PersonId != stock.PlayerPersonId).PersonId });
        Assert(Gone(), "An heir starts without the old plans");
        ShoppingBasket.EnsureWorld(stock);
        Fill();
        ShoppingBasket.EnsureWorld(stock with { WorldId = Guid.NewGuid() });
        Assert(Gone(), "Another world starts without the old plans");
        ShoppingBasket.EnsureWorld(stock);

        PlanReservations.WatchTimeline();
        object events = Xgame.Application.Modding.ModApi.Events;
        void Emit(string name, params object[] args) => events.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(events, args);
        Fill();
        Emit("EmitWorldLoaded", stock, true);
        Assert(Gone(), "Loading a save of the same world drops the plans");
        Fill();
        Emit("EmitWorldUnloaded", stock.WorldId);
        Assert(Gone(), "Leaving the world drops the plans");
        Emit("ClearForTests");
    }

    private static void VerifyReservationSupply(IContentCatalog catalog, Func<int, (string Id, int Qty)[], WorldSnapshot> with, CraftingRecipeDefinition sword)
    {
        const string ore = "item.black_sand_ore";
        WorldSnapshot rich = with(1, new[] { (ore, 90) });
        string nowhere = catalog.Items.All.First(d => MaterialSourcingService.InspectAcquisition(rich, catalog, d.Id, true) is { HasAnyKnownSource: false }).Id;
        int Batches() => RecipePlannerService.Plan(rich, catalog, sword, 6, targetTier: 1, batchCount: 5).Entries[0].BatchCount;
        int free = Batches();
        PlanReservations.Add(rich, new SavedPlan("", sword.DisplayName, 1, 1, new[] { (nowhere, 9) }));
        Assert(free == 5 && Batches() == 5, $"A reserved plan that nothing can supply must not stop another recipe ({Batches()} of {free} batches)");
        ShoppingBasket.Forget();

        // Once reserved plans have bought the cheap stock, other materials may be the better choice.
        WorldSnapshot bare = with(1, Array.Empty<(string, int)>());
        int sourced = 0;
        foreach (CraftingRecipeDefinition recipe in new[] { "forge.belt", "forge.array_plate" }.Select(id => catalog.CraftingRecipes.Find(id)!))
        {
            PlannedRecipeEntry Economy() => RecipePlannerService.Plan(bare, catalog, recipe, 6, targetTier: 1, toolTier: 3).Entries.First(e => e.Mode == OptimizeMode.Economy);
            PlannedRecipeEntry first = Economy();
            foreach (PlannedIngredient i in first.Ingredients)
            {
                ItemAcquisitionSnapshot acq = MaterialSourcingService.InspectAcquisition(bare, catalog, i.ItemId, true);
                int left = i.TotalNeed + 1;
                if (acq.TotalShopStock <= left) continue;
                PlanReservations.Add(bare, new SavedPlan("", recipe.DisplayName, 1, 1, new[] { (i.ItemId, acq.TotalShopStock - left) }));
                PlannedRecipeEntry next = Economy();
                int asBefore = first.Ingredients.Sum(x => MaterialSourcingService.EstimateAcquisitionCost(bare, catalog, x.ItemId, x.TotalNeed + PlanReservations.Taken().GetValueOrDefault(x.ItemId), true)
                    - MaterialSourcingService.EstimateAcquisitionCost(bare, catalog, x.ItemId, PlanReservations.Taken().GetValueOrDefault(x.ItemId), true));
                Assert(next.EstMissingStones < asBefore || (recipe.Id != "forge.belt" && next.EstMissingStones == asBefore), $"{recipe.Id}: a plan beside reserved {i.ItemId} costs {next.EstMissingStones}, the old tray {asBefore}");
                foreach (PlannedIngredient x in next.Ingredients.Where(x => x.ItemId == i.ItemId))
                {
                    sourced++;
                    Assert(x.ReservedShort == acq.TotalShopStock - left, $"{x.ItemId}: the route must cover the reserved pieces too");
                }
                ShoppingBasket.Forget();
            }
        }
        Assert(sourced > 0, "Suite must cover a plan that buys behind a reserved one");
    }

    private static void VerifyOwnedRuns(IContentCatalog catalog, Func<int, (string Id, int Qty)[], WorldSnapshot> with)
    {
        var rng = new Random(28);
        int runs = 0;
        foreach (CraftingRecipeDefinition r in catalog.CraftingRecipes.All.Where(r => r.CraftDiscipline == "炼器" && r.IsForge && r.ForgeClass.Length > 0))
        {
            ForgeModelDefinition forge = catalog.CraftModel.ForgeOf(r.CraftDiscipline)!;
            var mats = catalog.Items.All.Where(d => d.CanDiscard && d.Tier == 1 && d.Rarity == "common" && ForgeRules.IsMaterial(d, forge)).ToList();
            for (int round = 0; round < 6; round++)
            {
                WorldSnapshot spare = with(1, mats.OrderBy(_ => rng.Next()).Take(5).Select(d => (d.Id, rng.Next(2, 9))).ToArray());
                PlannedRecipeEntry? ownedOnly = RecipePlannerService.Plan(spare, catalog, r, 6, targetTier: 1, batchCount: 5, toolTier: 3).Entries.FirstOrDefault(e => e.Label == "仅用现有库存");
                if (ownedOnly == null) continue;
                // The plain Balanced run over the same stock, tray by tray.
                var left = spare.PlayerCharacter.Items.ToDictionary(i => i.ItemId, i => i.Quantity);
                int plain = 0;
                for (int trays = 0; plain < 5 && trays < 4; trays++)
                {
                    WorldCharacter owner = spare.PlayerCharacter with { Possessions = left.Where(x => x.Value > 0).Select(x => new ItemStack(x.Key, x.Value)).ToArray() };
                    OptimizationPlan tray = CraftOptimizer.Optimize(new OptimizationRequest(World: spare, Owner: owner, Content: catalog, Recipe: r, Placed: Array.Empty<(string, int)>(), MaxDistinctSlots: 6, Mode: OptimizeMode.Balanced, TargetTier: 1, ToolTier: 3));
                    if (!tray.CanCraft) break;
                    int fit = Math.Min(5 - plain, tray.Inputs.Min(i => left[i.ItemId] / i.Quantity));
                    plain += fit;
                    foreach (var (id, qty) in tray.Inputs) left[id] -= qty * fit;
                }
                runs++;
                Assert(ownedOnly.Mode == OptimizeMode.Balanced || ownedOnly.BatchCount >= plain, $"{r.Id}: Owned Only makes {ownedOnly.BatchCount} batches, Balanced {plain}");
            }
        }
        Assert(runs > 0, "Suite must plan several owned batches");
    }
}
