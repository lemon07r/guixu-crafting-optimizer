using CraftingOptimizer;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Cultivation;
using Xgame.Domain.Content;
using Xgame.Domain.Cultivation;
using Xgame.Domain.World;

namespace CraftingOptimizerBench;

/// <summary>
/// Lists every tray the game itself would accept from a small random inventory and compares the best one with the solver.
/// Legality uses only the game's rules, never the mod's helpers.
/// </summary>
internal static class SolverOracle
{
    private const int CraftCap = 4;

    public static (int Cases, int Illegal, int Missed, int Suboptimal) Run(
        IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter, int seed, int cases, Action<string> log)
    {
        var gear = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var recipes = catalog.CraftingRecipes.All.Where(r => r.IsForge && r.ForgeClass.Length > 0).ToList();
        var rng = new Random(seed);
        int ran = 0, illegal = 0, missed = 0, suboptimal = 0, wasteful = 0, extras = 0, lifted = 0;
        var gaps = new List<double>();

        while (ran < cases)
        {
            CraftingRecipeDefinition recipe = recipes[rng.Next(recipes.Count)];
            ForgeModelDefinition forge = catalog.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? catalog.CraftModel.ForgeRules;
            ForgeKindDefinition? kind = forge.KindOf(recipe.ForgeClass);
            bool slotted = kind is { SlotList.Count: > 0 };
            var pool = new List<ItemDefinition>();
            var usable = catalog.Items.All.Where(d => ForgeRules.IsMaterial(d, forge) && d.Tier <= 5
                && (!slotted || kind!.SlotList.Any(s => s.Accepts(d)))).ToList();
            if (usable.Count == 0) continue;
            if (slotted)
            {
                foreach (ForgeSlotDefinition slot in kind!.SlotList)
                {
                    foreach (string cls in slot.AllClasses ? slot.ClassList : new[] { "" })
                    {
                        var fits = usable.Where(d => slot.Accepts(d) && (cls.Length == 0 || d.CraftClass == cls)).ToList();
                        if (fits.Count > 0) pool.Add(fits[rng.Next(fits.Count)]);
                    }
                }
            }
            else
            {
                var mains = forge.MainClassesOf(recipe.ForgeClass, gear);
                var mainItems = usable.Where(d => mains.Contains(d.CraftClass, StringComparer.Ordinal)).ToList();
                for (int i = 0; i < 2 && mainItems.Count > 0; i++) pool.Add(mainItems[rng.Next(mainItems.Count)]);
            }
            while (pool.Count < 5) pool.Add(usable[rng.Next(usable.Count)]);
            pool = pool.DistinctBy(d => d.Id).Take(6).ToList();

            int slots = rng.Next(3, 7);
            var stacks = pool.Select(d => new ItemStack(d.Id, rng.Next(2, 9))).ToList();
            int toolTier = rng.Next(1, 5);
            PlayerDifficulty.Set(crafter.PersonId, DifficultyKnobs.Neutral with { RecipesRequired = rng.Next(2) == 0 });
            var books = new List<string>();
            foreach (RecipeBookFamily family in ForgeRules.Members(recipe.ForgeClass, catalog.Items, gear, forge).Select(RecipeBookCatalog.KeyOf).Distinct()
                .Select(key => RecipeBookCatalog.Of(catalog.Items, key)).OfType<RecipeBookFamily>())
            {
                string? known = rng.Next(3) switch { 0 => family.Earth.Knowledge?.KnowledgeId, 1 => family.Heaven.Knowledge?.KnowledgeId, _ => null };
                if (!string.IsNullOrEmpty(known)) books.Add(known);
            }
            WorldCharacter owner = crafter with { Possessions = stacks, LearnedKnowledgeIds = books };
            var mode = (OptimizeMode)rng.Next(Enum.GetValues<OptimizeMode>().Length);
            int target = rng.Next(1, CraftCap + 1);
            bool frugal = rng.Next(6) == 0;
            var placed = rng.Next(4) == 0
                ? stacks.OrderBy(_ => rng.Next()).Take(rng.Next(1, 3)).Select(s => (s.ItemId, Quantity: rng.Next(1, 3))).ToList()
                : new List<(string ItemId, int Quantity)>();
            var req = new OptimizationRequest(null, owner, catalog, recipe, placed, slots, mode,
                TargetTier: target, ToolTier: toolTier, CraftTier: CraftCap, ComputeVanillaSavings: false,
                AllowOptionalWondersOverride: true, IgnoreProtection: true, Frugal: frugal);
            CommissionTerms? commission = rng.Next(6) != 0 ? null
                : new CommissionTerms(toolTier, CommissionTerms.MaxTierFor(catalog, toolTier), rng.Next(2) == 0 ? null : crafter);
            if (commission != null) req = req with { Commissioned = true, Commission = commission };
            int craftCap = commission != null ? 9 : CraftCap;
            if (commission == null && new CraftingService(catalog).RecipeCapOf(owner, recipe) == 0)
            {
                // Nothing may be started; the solver only offers a gathering plan and has to say so.
                if (CraftOptimizer.Optimize(req).TargetWarning.Length == 0) { illegal++; log($"NO BOOK WARNING {recipe.Id}"); }
                continue;
            }
            int reach = commission != null ? Enumerable.Range(1, toolTier + 1).Last(t => catalog.CraftModel.Commissioning.FeeFor(t) != null)
                : CraftingService.ToolReach(owner, toolTier, recipe.CraftDiscipline, catalog) + 1;
            int aim = Math.Min(Math.Min(target, craftCap), reach);
            int want = MadeAt(aim) is > 0 and int direct ? direct : Enumerable.Range(aim + 1, 9).Select(MadeAt).FirstOrDefault(t => t > 0);
            var market = new MarketValuationContext(null, catalog);
            ran++;

            bool Legal(IReadOnlyList<(string ItemId, int Quantity)> tray)
            {
                if (tray.Count == 0 || tray.Count > slots) return false;
                int pieces = ForgeRules.Pieces(tray);
                var (min, max) = ForgeRules.BandFor(forge, recipe.ForgeClass, tray, catalog.Items);
                if (pieces < min || pieces > max + forge.CapOf(recipe.ForgeClass) - forge.BandOf(recipe.ForgeClass).Max) return false;
                if (slotted && !ForgeRules.Fit(kind!, tray, catalog.Items).Ok) return false;
                if (slotted && !HasPositions(ForgeRules.TrayRoles(kind, slots), tray.Select(x => catalog.Items.Find(x.ItemId)!).ToList())) return false;
                if (placed.Any(x => tray.FirstOrDefault(t => t.ItemId == x.ItemId).Quantity < x.Quantity)) return false;
                if (!ForgeRules.PassesGate(forge, recipe.ForgeClass, tray, catalog.Items, gear)) return false;
                int tier = OutputTier(tray);
                if (tier <= 0 || tier > reach) return false;
                return kind?.FixedTier == true || tier == want;
            }

            int OutputTier(IReadOnlyList<(string ItemId, int Quantity)> tray)
            {
                return MadeAt(ForgeRules.Capped(Math.Max(1, ForgeRules.TierOf(tray, catalog.Items, forge, recipe.ForgeClass)), craftCap));
            }

            // CraftingService.ResolveForge: pick the product first, then fall back inside its book family.
            int MadeAt(int trayTier)
            {
                ItemDefinition? pick = ForgeRules.Candidates(recipe.ForgeClass, trayTier, catalog.Items, gear, forge).FirstOrDefault();
                if (pick == null) return 0;
                if (commission != null) return pick.Tier;
                int book = RecipeBooks.CapOf(owner, pick, catalog);
                if (pick.Tier <= book) return pick.Tier;
                string key = RecipeBookCatalog.KeyOf(pick);
                return Enumerable.Range(1, Math.Max(0, book)).Reverse()
                    .Select(t => ForgeRules.Candidates(recipe.ForgeClass, t, catalog.Items, gear, forge).FirstOrDefault(d => RecipeBookCatalog.KeyOf(d) == key)?.Tier ?? 0)
                    .FirstOrDefault(t => t > 0);
            }

            OptimizationPlan plan = CraftOptimizer.Optimize(req);
            bool planLegal = plan.CanCraft && Legal(plan.Inputs)
                && plan.Inputs.All(i => stacks.First(s => s.ItemId == i.ItemId).Quantity >= i.Quantity);
            string label = $"{recipe.Id} {mode} T{target}{(frugal ? " frugal" : "")} placed[{Show(placed)}] tool{toolTier} slots{slots} [{string.Join(",", stacks.Select(s => $"{s.ItemId}(T{catalog.Items.Find(s.ItemId)!.Tier}):{s.Quantity}"))}]";

            int ceiling = (kind is { LiftToLowest: true } ? Math.Max(1, kind.LiftedPieceFactor) : 1) * forge.BandOf(recipe.ForgeClass).Max
                + forge.CapOf(recipe.ForgeClass) - forge.BandOf(recipe.ForgeClass).Max;
            double best = double.NegativeInfinity;
            List<(string ItemId, int Quantity)>? bestTray = null;
            int fewest = int.MaxValue;
            var counts = new int[stacks.Count];
            void Walk(int index, int pieces)
            {
                if (index == stacks.Count)
                {
                    var tray = new List<(string ItemId, int Quantity)>();
                    for (int i = 0; i < counts.Length; i++) if (counts[i] > 0) tray.Add((stacks[i].ItemId, counts[i]));
                    if (!Legal(tray)) return;
                    fewest = Math.Min(fewest, ForgeRules.Pieces(tray));
                    double value = Value(tray);
                    if (value > best) { best = value; bestTray = tray; }
                    return;
                }
                for (int n = 0; n <= Math.Min(stacks[index].Quantity, ceiling - pieces); n++)
                {
                    counts[index] = n;
                    Walk(index + 1, pieces + n);
                }
                counts[index] = 0;
            }
            double Value(IReadOnlyList<(string ItemId, int Quantity)> tray) =>
                CraftOptimizer.ObjectiveOf(req, CraftPreviewBuilder.EvaluatePlaced(req with { Placed = tray, MarketContext = market }));
            Walk(0, 0);

            if (plan.CanCraft && !planLegal)
            {
                illegal++;
                log($"ILLEGAL {label} -> {Show(plan.Inputs)}");
                continue;
            }
            if (bestTray == null) continue;
            if (!plan.CanCraft)
            {
                missed++;
                log($"MISSED {label} best {Show(bestTray)}");
                continue;
            }
            int planPieces = ForgeRules.Pieces(plan.Inputs);
            if (frugal)
            {
                // Frugal means fewest pieces, not best objective.
                if (planPieces > fewest)
                {
                    wasteful++;
                    log($"WASTEFUL {label} got {Show(plan.Inputs)}, {fewest} piece(s) are enough");
                }
                continue;
            }
            if (planPieces > ForgeRules.BandFor(forge, recipe.ForgeClass, plan.Inputs, catalog.Items).Max) extras++;
            if (ForgeRules.BandFor(forge, recipe.ForgeClass, plan.Inputs, catalog.Items) != forge.BandOf(recipe.ForgeClass)) lifted++;
            double got = Value(plan.Inputs);
            double gap = (best - got) / Math.Max(1.0, Math.Abs(best));
            if (gap > 1e-4)
            {
                suboptimal++;
                gaps.Add(gap);
                log($"GAP {gap:P2} {label} got {Show(plan.Inputs)}={got:F2} best {Show(bestTray)}={best:F2}");
            }
        }
        PlayerDifficulty.Reset();
        log($"oracle seed {seed}: {ran} cases, illegal {illegal}, missed {missed}, frugal with spare pieces {wasteful}, suboptimal {suboptimal} (worst {(gaps.Count > 0 ? gaps.Max() : 0):P2}), extra-piece plans {extras}, lifted-band plans {lifted}");
        return (ran, illegal, missed, suboptimal);
    }

    private static bool HasPositions(IReadOnlyList<ForgeSlotDefinition?> roles, IReadOnlyList<ItemDefinition> stacks)
    {
        var used = new bool[roles.Count];
        bool Seat(int index)
        {
            if (index == stacks.Count) return true;
            for (int i = 0; i < roles.Count; i++)
            {
                if (used[i] || !(roles[i]?.Accepts(stacks[index]) ?? true)) continue;
                used[i] = true;
                if (Seat(index + 1)) return true;
                used[i] = false;
            }
            return false;
        }
        return Seat(0);
    }

    private static string Show(IReadOnlyList<(string ItemId, int Quantity)> tray) =>
        string.Join("+", tray.Select(i => $"{i.ItemId}:{i.Quantity}"));
}
