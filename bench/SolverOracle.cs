using CraftingOptimizer;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Cultivation;
using Xgame.Application.World;
using Xgame.Domain.Content;
using Xgame.Domain.Cultivation;
using Xgame.Domain.World;

namespace CraftingOptimizerBench;

/// <summary>
/// Lists every tray the game itself would accept from a small random inventory and compares the best one with the solver.
/// Legality, outcome, sale price, fee and objective come from the game's rules, never from the mod's helpers. Only the value
/// of a material (MarketValuationContext) is the mod's own, because the game has no such number.
/// </summary>
internal static class SolverOracle
{
    private const int CraftCap = 4;

    public sealed record Result(int Cases, int Illegal, int Missed, int Suboptimal, int Wasteful, int WrongOutcome)
    {
        public int ExitCode => Illegal + Missed + Suboptimal + Wasteful + WrongOutcome == 0 ? 0 : 1;
    }

    /// <summary>What the game would hand out for a tray (CraftingService.ResolveForge, ForgeHand and the quality draw).</summary>
    private sealed record Outcome(ItemDefinition Item, IReadOnlyDictionary<int, double> Odds, int Units, int Potency, double Sale, int Fee);

    private sealed class FixedRandom(int value) : Random
    {
        public override int Next(int minValue, int maxValue) => value;
    }

    public static Result Run(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter, int seed, int cases, Action<string> log,
        Func<OptimizationRequest, OptimizationPlan>? solver = null)
    {
        solver ??= CraftOptimizer.Optimize;
        var gear = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var recipes = catalog.CraftingRecipes.All.Where(r => r.IsForge && r.ForgeClass.Length > 0).ToList();
        var rng = new Random(seed);
        int ran = 0, illegal = 0, missed = 0, suboptimal = 0, wasteful = 0, wrong = 0, extras = 0, lifted = 0;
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
                if (solver(req).TargetWarning.Length == 0) { illegal++; log($"NO BOOK WARNING {recipe.Id}"); }
                continue;
            }
            int reach = commission != null ? Enumerable.Range(1, toolTier + 1).Last(t => catalog.CraftModel.Commissioning.FeeFor(t) != null)
                : CraftingService.ToolReach(owner, toolTier, recipe.CraftDiscipline, catalog) + 1;
            int aim = Math.Min(Math.Min(target, craftCap), reach);
            int want = MadeAt(aim) is > 0 and int direct ? direct : Enumerable.Range(aim + 1, 9).Select(MadeAt).FirstOrDefault(t => t > 0);
            var market = new MarketValuationContext(null, catalog);
            var service = new CraftingService(catalog);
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

            int OutputTier(IReadOnlyList<(string ItemId, int Quantity)> tray) => Product(tray)?.Tier ?? 0;

            ItemDefinition? Product(IReadOnlyList<(string ItemId, int Quantity)> tray) =>
                ItemAt(ForgeRules.Capped(Math.Max(1, ForgeRules.TierOf(tray, catalog.Items, forge, recipe.ForgeClass)), craftCap));

            int MadeAt(int trayTier) => ItemAt(trayTier)?.Tier ?? 0;

            // CraftingService.ResolveForge: pick the product first, then fall back inside its book family.
            ItemDefinition? ItemAt(int trayTier)
            {
                ItemDefinition? pick = ForgeRules.Candidates(recipe.ForgeClass, trayTier, catalog.Items, gear, forge).FirstOrDefault();
                if (pick == null || commission != null) return pick;
                int book = RecipeBooks.CapOf(owner, pick, catalog);
                if (pick.Tier <= book) return pick;
                string key = RecipeBookCatalog.KeyOf(pick);
                return Enumerable.Range(1, Math.Max(0, book)).Reverse()
                    .Select(t => ForgeRules.Candidates(recipe.ForgeClass, t, catalog.Items, gear, forge).FirstOrDefault(d => RecipeBookCatalog.KeyOf(d) == key))
                    .FirstOrDefault(d => d != null);
            }

            Outcome Make(IReadOnlyList<(string ItemId, int Quantity)> tray)
            {
                ItemDefinition item = Product(tray)!;
                string discipline = recipe.CraftDiscipline;
                // CraftingService.ForgeHand: a workshop without a known maker works with hand 10/0/0.
                WorldCharacter? maker = commission == null ? owner : commission.Maker;
                var (affinity, aid) = maker == null ? (0, 0) : CraftHandPoints.Of(maker, catalog, discipline);
                int aptitude = maker?.Profile.CraftAptitudes.GetValueOrDefault(discipline) ?? 10;
                int hand = commission == null ? CraftCap : Math.Max(item.Tier, maker?.TierOf(discipline) ?? 0);

                int pieces = ForgeRules.Pieces(tray);
                int units = Math.Max(service.ForgeUnits(recipe, tray), ForgeRules.FurnaceYield(forge, kind, item.Tier, toolTier, hand, pieces, catalog.Items, gear));
                var odds = new Dictionary<int, double>();
                double unitSale = 0;
                if (ItemQualityRules.Bears(item, gear))
                {
                    int score = ForgeRules.Score(tray, item.Tier, hand, aptitude, catalog.Items, forge, recipe.ForgeClass, affinity, aid).Total;
                    double share = 1.0 / (2 * forge.RandomSpan + 1);
                    for (int roll = -forge.RandomSpan; roll <= forge.RandomSpan; roll++)
                    {
                        int quality = new ForgeDraw(score, ForgeRules.Final(score, forge, new FixedRandom(roll)), false, forge).Quality;
                        odds[quality] = odds.GetValueOrDefault(quality) + share;
                        if (quality > 0) unitSale += share * MarketRules.SellPrice(item, catalog.EconomyModel, stack: new ItemStack(item.Id, 1, Quality: quality));
                    }
                }
                else
                {
                    unitSale = MarketRules.SellPrice(item, catalog.EconomyModel);
                }
                int fee = commission == null ? 0 : catalog.CraftModel.Commissioning.FeeFor(item.Tier) ?? 0;
                return new Outcome(item, odds, units, forge.PotencyOf(recipe.ForgeClass, pieces), unitSale * units, fee);
            }

            string? OutcomeProblem(OptimizationPlan got)
            {
                Outcome real = Make(got.Inputs);
                bool Differs(double a, double b) => Math.Abs(a - b) > 1e-6 * Math.Max(1.0, Math.Abs(b));
                if (got.OutputItemId != real.Item.Id || got.ResolvedTier != real.Item.Tier) return $"product {got.OutputItemId} T{got.ResolvedTier}, the game makes {real.Item.Id} T{real.Item.Tier}";
                if (got.Units != real.Units || got.PotencyPct != real.Potency) return $"units/potency {got.Units}/{got.PotencyPct}, the game gives {real.Units}/{real.Potency}";
                if (Enumerable.Range(-1, 6).Any(q => Differs(got.QualityOdds.GetValueOrDefault(q) / 100.0, real.Odds.GetValueOrDefault(q)))) return "quality odds differ";
                if (Differs(got.ExpectedSaleStones, real.Sale)) return $"sale {got.ExpectedSaleStones:F2}, the game pays {real.Sale:F2}";
                double fee = got.ExpectedSaleStones - got.TotalEffectiveCost - got.ExpectedNetProfit;
                return Differs(fee, real.Fee) ? $"fee {fee:F2}, the game charges {real.Fee}" : null;
            }

            OptimizationPlan plan = solver(req);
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
                    // Save Mats: fewest pieces first, then the best of those.
                    int size = ForgeRules.Pieces(tray);
                    if (frugal && size > fewest) return;
                    if (frugal && size < fewest) best = double.NegativeInfinity;
                    fewest = Math.Min(fewest, size);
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
            // The promise of each mode, written out a second time on purpose.
            double Value(IReadOnlyList<(string ItemId, int Quantity)> tray)
            {
                Outcome o = Make(tray);
                int size = ForgeRules.Pieces(tray);
                double cost = o.Fee + tray.Sum(x => x.Quantity * market.GetUnitCost(catalog.Items.Find(x.ItemId)!, stacks.First(s => s.ItemId == x.ItemId).Quantity, null, mode));
                if (mode == OptimizeMode.Profit) return (o.Sale - cost) * 100 - size * 0.02;
                if (o.Odds.Count == 0) return -cost / o.Units * 1000 - size * 0.01;
                double waste = 100 * o.Odds.GetValueOrDefault(-1), top = 100 * o.Odds.GetValueOrDefault(4);
                double quality = o.Odds.Where(x => x.Key > 0).Sum(x => x.Key * x.Value);
                double perGoodUnit = cost / Math.Max(0.05, o.Units * Math.Max(0.05, 1 - waste / 100));
                return mode switch
                {
                    OptimizeMode.Economy => -perGoodUnit * 1000 + quality * 2 - waste - size * 0.01,
                    OptimizeMode.Quality => top * 1000 + quality * 500 + o.Potency * 20 + o.Units * 50 - waste * 200 - perGoodUnit * 0.15 - size * 0.05,
                    _ => o.Sale + quality * 12 * o.Item.Tier + o.Potency * 0.8 + o.Units * 8 - waste * 1.5 - cost - size * 0.02
                };
            }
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
            if (OutcomeProblem(plan) is { } problem)
            {
                wrong++;
                log($"OUTCOME {label} got {Show(plan.Inputs)}: {problem}");
                continue;
            }
            int planPieces = ForgeRules.Pieces(plan.Inputs);
            if (frugal && planPieces > fewest)
            {
                wasteful++;
                log($"WASTEFUL {label} got {Show(plan.Inputs)}, {fewest} piece(s) are enough");
                continue;
            }
            if (planPieces > ForgeRules.BandFor(forge, recipe.ForgeClass, plan.Inputs, catalog.Items).Max) extras++;
            if (ForgeRules.BandFor(forge, recipe.ForgeClass, plan.Inputs, catalog.Items) != forge.BandOf(recipe.ForgeClass)) lifted++;
            double got = Value(plan.Inputs);
            double gap = (best - got) / Math.Max(1.0, Math.Abs(best));
            if (gap > 1e-9)
            {
                suboptimal++;
                gaps.Add(gap);
                log($"GAP {gap:P2} {label} got {Show(plan.Inputs)}={got:F2} best {Show(bestTray)}={best:F2}");
            }
        }
        PlayerDifficulty.Reset();
        log($"oracle seed {seed}: {ran} cases, illegal {illegal}, missed {missed}, frugal with spare pieces {wasteful}, wrong outcome {wrong}, suboptimal {suboptimal} (worst {(gaps.Count > 0 ? gaps.Max() : 0):P2}), extra-piece plans {extras}, lifted-band plans {lifted}");
        return new Result(ran, illegal, missed, suboptimal, wasteful, wrong);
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
