using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using CraftingOptimizer;
using HarmonyLib;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.World;
using Xgame.Application.Items;
using Xgame.Application.NewGame;
using Xgame.Domain.Content;
using Xgame.Domain.Cultivation;
using Xgame.Domain.World;
using Xgame.Infrastructure.Content;
using Xgame.Infrastructure.Modding;

namespace CraftingOptimizerBench;

internal static class Program
{
    private static int _failures;

    private static int Main(string[] args)
    {
        UiTextHelper.DisableGodotIcalls = true;

        if (args.Contains("--verify-loader", StringComparer.Ordinal))
        {
            return VerifyLoader(args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray());
        }

        string gameDir = Environment.GetEnvironmentVariable("GUIXU_GAME_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local/share/Steam/steamapps/common/GuixuMortalRealm");
        string pckPath = Path.Combine(gameDir, "GuixuMortalRealm.pck");
        if (!File.Exists(pckPath))
        {
            Console.Error.WriteLine($"PCK not found: {pckPath}");
            return 2;
        }

        var sw = Stopwatch.StartNew();
        using var pck = new PckContentFileSystem(pckPath);
        var problems = new List<ContentProblem>();
        var catalog = new JsonContentCatalog("content", pck, problems: problems);
        Console.WriteLine($"Loaded content v{catalog.ContentVersion} in {sw.Elapsed.TotalSeconds:F2}s (problems: {problems.Count}).");
        if (GuixuBench.ConfigCheck.Run() is { } configProblem)
        {
            Console.Error.WriteLine("FAIL: " + configProblem);
            return 1;
        }
        Console.WriteLine("PASS: a damaged config.json is backed up, or left in place if the backup fails.");
        Assert(problems.Count == 0, $"Content load had {problems.Count} problem(s)");

        var roll = new CharacterRollService(catalog);
        var profile = roll.Roll("测试", "男", 54321);
        var country = catalog.Countries.First(c => c.Playable);
        var county = catalog.Counties.First(c => c.Playable && c.CountryId == country.Id);
        WorldSnapshot world = new WorldCreationService(catalog).Create(
            new NewGameDraft("old_cave_heir", country.Id, county.Id, profile), worldSeed: 77777);

        // Give player Tier 5 craft skill across all 4 disciplines for full testing
        WorldCharacter crafter = world.PlayerCharacter with
        {
            Crafts = new CraftState(
                new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    ["炼丹"] = 5, ["炼器"] = 5, ["符箓"] = 5, ["阵法"] = 5
                },
                new Dictionary<string, int>(StringComparer.Ordinal))
        };

        int oracleArg = Array.IndexOf(args, "--oracle");
        if (oracleArg >= 0)
        {
            int cases = oracleArg + 1 < args.Length ? int.Parse(args[oracleArg + 1]) : 300;
            int seed = oracleArg + 2 < args.Length ? int.Parse(args[oracleArg + 2]) : 1;
            var (_, illegal, missed, suboptimal) = SolverOracle.Run(catalog, world, crafter, seed, cases, Console.WriteLine);
            return illegal + missed + suboptimal == 0 ? 0 : 1;
        }

        VerifyMixedGradeAlchemy(catalog, world, crafter);
        VerifyTalismanPotencyAndSaturation(catalog, world, crafter);
        VerifyUnslottedArtificingModes(catalog, world, crafter);
        VerifyAffixAndRegionalPrefixTargeting(catalog, world, crafter);
        VerifyProtectionAndRefine(catalog, crafter);
        VerifyPreviewAndCraftInsight(catalog, world, crafter);
        VerifyMaterialSourcing(catalog, world);
        VerifyCorrectnessRegressions(catalog, world, crafter);
        VerifyQualityTargetsAndModes(catalog, world, crafter);
        VerifyRichPreviewAndCompare(catalog, world, crafter);
        VerifyRecipePlanner(catalog, world, crafter);
        VerifyEnhancedSourcingAndBasket(catalog, world);
        VerifyFullCatalogLegalitySweep(catalog, world, crafter);
        VerifyExactBruteForceOracle(catalog, world, crafter);
        VerifySolverAgainstGameRules(catalog, world, crafter);
        VerifyToolReachAndPieceLimits(catalog, world, crafter);
        VerifyLatencyAndLateGameBenchmark(catalog, world, crafter);
        VerifySourcingAndHotkeyRegressions(catalog, world);
        VerifyTierDependentMainGates(catalog, world, crafter);

        if (_failures > 0)
        {
            Console.Error.WriteLine($"\nFAILED: {_failures} assertion(s) failed.");
            return 1;
        }
        Console.WriteLine("\nALL CRAFTING OPTIMIZER SUITES PASSED (0 failures).");
        return 0;
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond)
        {
            _failures++;
            Console.Error.WriteLine("FAIL: " + msg);
        }
    }

    private static void VerifyMixedGradeAlchemy(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [1] Mixed-Grade Grade 2 Alchemy (Grade 1 + Grade 4 herbs) ===");
        var pillRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼丹");
        var forge = catalog.CraftModel.ForgeOf("炼丹")!;
        var kind = forge.KindOf(pillRecipe.ForgeClass)!;
        var fillSlot = kind.SlotList.First(s => ForgeSlotDefinition.Fills(kind, s));

        var t1Herb = catalog.Items.All.AsEnumerable().Where(i => fillSlot.Accepts(i) && i.Tier == 1 && !ItemTaxonomy.IsWonderMaterial(i))
            .OrderBy(i => i.BaseValueStones).First();
        var t4Herb = catalog.Items.All.AsEnumerable().Where(i => fillSlot.Accepts(i) && i.Tier == 4 && !ItemTaxonomy.IsWonderMaterial(i))
            .OrderBy(i => i.BaseValueStones).First();

        WorldCharacter inv = ItemOperations.Grant(crafter with { Possessions = Array.Empty<ItemStack>() }, t1Herb.Id, 12);
        inv = ItemOperations.Grant(inv, t4Herb.Id, 12);

        // Ensure fixed slots (if any) are also stocked
        foreach (var s in kind.SlotList.Where(sl => !ForgeSlotDefinition.Fills(kind, sl)))
        {
            var mat = catalog.Items.All.AsEnumerable().First(i => s.Accepts(i));
            inv = ItemOperations.Grant(inv, mat.Id, 4);
        }

        var plan = CraftOptimizer.Optimize(new OptimizationRequest(
            world, inv, catalog, pillRecipe, Array.Empty<(string, int)>(), 6,
            OptimizeMode.Economy, TargetTier: 2, ComputeVanillaSavings: false));

        int allT4Cost = t4Herb.BaseValueStones * ForgeRules.BandAt(forge, pillRecipe.ForgeClass, 2, catalog.Items).Min
            + fixedCost(kind, catalog, inv);
        Assert(plan.CanCraft, "Mixed-grade Grade 2 plan should be feasible");
        Assert(plan.ResolvedTier == 2, $"Expected ResolvedTier=2, got {plan.ResolvedTier}");
        int t1Used = plan.Inputs.Where(x => x.ItemId == t1Herb.Id).Sum(x => x.Quantity);
        Assert(t1Used > 0 && plan.TotalBaseCost < allT4Cost,
            $"Mixed-grade should use T1 ({t1Used}) and cost ({plan.TotalBaseCost}) < all-T4 ({allT4Cost})");
        Console.WriteLine($"  PASS: Mixed G1+G4 hit Tier {plan.ResolvedTier} (T1×{t1Used}) at cost {plan.TotalBaseCost} (vs all-T4 {allT4Cost}).");
    }

    private static int fixedCost(ForgeKindDefinition kind, IContentCatalog catalog, WorldCharacter inv)
    {
        int sum = 0;
        foreach (var s in kind.SlotList.Where(sl => !ForgeSlotDefinition.Fills(kind, sl)))
        {
            var mat = catalog.Items.All.AsEnumerable().First(i => s.Accepts(i));
            sum += mat.BaseValueStones * Math.Max(1, s.Min);
        }
        return sum;
    }

    private static void VerifyTalismanPotencyAndSaturation(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [2] Talisman ExtraPieces Potency & Quality Saturation ===");
        var talRecipe = catalog.CraftingRecipes.All.AsEnumerable().FirstOrDefault(r => r.IsForge && r.CraftDiscipline == "符箓");
        var forge = catalog.CraftModel.ForgeOf("符箓");
        if (talRecipe == null || forge == null)
        {
            Console.WriteLine("  SKIP: No Talisman forge recipe found.");
            return;
        }
        var kind = forge.KindOf(talRecipe.ForgeClass)!;
        WorldCharacter inv = crafter;
        foreach (var s in kind.SlotList)
        {
            var mat = catalog.Items.All.AsEnumerable().Where(i => s.Accepts(i) && !ItemTaxonomy.IsWonderMaterial(i))
                .OrderBy(i => i.Tier).FirstOrDefault();
            if (mat != null) inv = ItemOperations.Grant(inv, mat.Id, 20);
        }

        var econ = CraftOptimizer.Optimize(new OptimizationRequest(world, inv, catalog, talRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Economy, TargetTier: 1, ComputeVanillaSavings: false));
        var qual = CraftOptimizer.Optimize(new OptimizationRequest(world, inv, catalog, talRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Quality, TargetTier: 1, ComputeVanillaSavings: false));
        Assert(econ.CanCraft && qual.CanCraft, "Talisman Economy & Quality should both succeed");
        Assert(qual.ExpectedQuality >= econ.ExpectedQuality - 1e-6, "Quality mode should achieve >= Economy quality");
        Console.WriteLine($"  PASS: Talisman Econ cost={econ.TotalBaseCost} Qual={qual.ExpectedQuality:F2} Potency=+{qual.PotencyPct}%.");
    }

    private static void VerifyUnslottedArtificingModes(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [3] Unslotted Artificing Modes (Economy / Balanced / Quality) ===");
        var forge = catalog.CraftModel.ForgeOf("炼器")!;
        var gearRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼器" && (forge.KindOf(r.ForgeClass)?.SlotList.Count ?? 0) == 0);
        var gearLines = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var mains = forge.MainClassesOf(gearRecipe.ForgeClass, gearLines);

        var t2Main = catalog.Items.All.AsEnumerable().First(i => i.Tier == 2 && mains.Contains(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i));
        var t2Filler = catalog.Items.All.AsEnumerable().First(i => i.Tier == 2 && forge.Bias.ContainsKey(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i));
        var t3Filler = catalog.Items.All.AsEnumerable().First(i => i.Tier == 3 && forge.Bias.ContainsKey(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i));
        var t2Wonder = catalog.Items.All.AsEnumerable().FirstOrDefault(i => i.Tier == 2 && ItemTaxonomy.IsWonderMaterial(i) && i.CraftClass.Length > 0);

        WorldCharacter inv = ItemOperations.Grant(crafter with { Possessions = Array.Empty<ItemStack>() }, t2Main.Id, 12);
        inv = ItemOperations.Grant(inv, t2Filler.Id, 12);
        inv = ItemOperations.Grant(inv, t3Filler.Id, 12);
        if (t2Wonder != null) inv = ItemOperations.Grant(inv, t2Wonder.Id, 2);

        var econ = CraftOptimizer.Optimize(new OptimizationRequest(world, inv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Economy, TargetTier: 2));
        var bal = CraftOptimizer.Optimize(new OptimizationRequest(world, inv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Balanced, TargetTier: 2));
        var qual = CraftOptimizer.Optimize(new OptimizationRequest(world, inv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Quality, TargetTier: 2));

        Assert(econ.CanCraft && bal.CanCraft && qual.CanCraft, "All 3 modes should succeed for Artificing T2");
        Assert(econ.TotalBaseCost <= qual.TotalBaseCost, $"Economy cost ({econ.TotalBaseCost}) <= Quality cost ({qual.TotalBaseCost})");
        Assert(qual.ExpectedQuality >= econ.ExpectedQuality - 1e-6, "Quality expected quality >= Economy");
        Console.WriteLine($"  PASS: Econ={econ.TotalBaseCost}v (Top {econ.TopPct:0}%), Bal={bal.TotalBaseCost}v (Top {bal.TopPct:0}%), Qual={qual.TotalBaseCost}v (Top {qual.TopPct:0}%).");
    }

    private static void VerifyAffixAndRegionalPrefixTargeting(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [4] Affix (>50% SecondLine) & Regional Prefix (>50% Specialty) Targeting ===");
        var gearRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼器");
        var forge = catalog.CraftModel.ForgeOf("炼器")!;
        var gearLines = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var mains = forge.MainClassesOf(gearRecipe.ForgeClass, gearLines);
        var spec = gearLines.SpecialtyList.First();
        string specMatId = spec.Materials.First();
        var specMat = catalog.Items.Find(specMatId)!;
        var mainMat = catalog.Items.All.AsEnumerable().First(i => i.Tier == Math.Max(1, specMat.Tier) && mains.Contains(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i));

        // Pick a bias stat distinct from specMat's bias if possible
        string targetStat = forge.Bias.Values.First(s => !string.IsNullOrEmpty(s));
        string targetCc = forge.Bias.First(kv => kv.Value == targetStat).Key;
        var statMat = catalog.Items.All.AsEnumerable().First(i => i.Tier == Math.Max(1, specMat.Tier) && i.CraftClass == targetCc && !ItemTaxonomy.IsWonderMaterial(i));

        WorldCharacter inv = ItemOperations.Grant(crafter with { Possessions = Array.Empty<ItemStack>() }, mainMat.Id, 12);
        inv = ItemOperations.Grant(inv, specMat.Id, 12);
        inv = ItemOperations.Grant(inv, statMat.Id, 12);
        var specWonder = catalog.Items.All.AsEnumerable().FirstOrDefault(i => i.Tier >= Math.Max(1, specMat.Tier) && ItemTaxonomy.IsWonderMaterial(i) && i.CraftClass.Length > 0);
        if (specWonder != null) inv = ItemOperations.Grant(inv, specWonder.Id, 2);

        var specPlan = CraftOptimizer.Optimize(new OptimizationRequest(
            world, inv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6,
            OptimizeMode.Balanced, TargetTier: Math.Max(1, specMat.Tier),
            TargetSpecialtyItemId: specMat.Id, ComputeVanillaSavings: false));
        Assert(specPlan.CanCraft && specPlan.GuaranteedSpecialty?.Id == spec.Id,
            $"Expected GuaranteedSpecialty={spec.Id}, got {specPlan.GuaranteedSpecialty?.Id}");

        var statPlan = CraftOptimizer.Optimize(new OptimizationRequest(
            world, inv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6,
            OptimizeMode.Balanced, TargetTier: Math.Max(1, statMat.Tier),
            TargetStatBias: targetStat, ComputeVanillaSavings: false));
        Assert(statPlan.CanCraft && statPlan.GuaranteedSecondLine == targetStat,
            $"Expected GuaranteedSecondLine={targetStat}, got {statPlan.GuaranteedSecondLine}");

        Console.WriteLine($"  PASS: Regional prefix '{spec.Name}' & Line 2 '{targetStat}' guaranteed (>50%).");
    }

    private static void VerifyProtectionAndRefine(IContentCatalog catalog, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [5] Material Protection, Tray Floor & GearRefine Preservation ===");
        var gearRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼器");
        var forge = catalog.CraftModel.ForgeOf("炼器")!;
        var gearLines = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var mains = forge.MainClassesOf(gearRecipe.ForgeClass, gearLines);
        var mainMats = catalog.Items.All.AsEnumerable().Where(i => i.Tier == 1 && mains.Contains(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i))
            .OrderBy(i => i.BaseValueStones).Take(2).ToList();
        Assert(mainMats.Count == 2, "Expected 2 T1 main mats");

        var protectedMat = mainMats[0];
        var allowedMat = mainMats[1];
        ModConfig.Current.ProtectedItemIds = new List<string> { protectedMat.Id };
        ModConfig.Current.ReserveMinStock = 2;

        WorldCharacter inv = ItemOperations.Grant(crafter with { Possessions = Array.Empty<ItemStack>() }, protectedMat.Id, 10);
        inv = ItemOperations.Grant(inv, allowedMat.Id, 12);

        var plan = CraftOptimizer.Optimize(new OptimizationRequest(
            null, inv, catalog, gearRecipe, new[] { (protectedMat.Id, 1) }, 6,
            OptimizeMode.Economy, TargetTier: 1, ComputeVanillaSavings: false));

        int usedProt = plan.Inputs.Where(x => x.ItemId == protectedMat.Id).Sum(x => x.Quantity);
        int usedAllow = plan.Inputs.Where(x => x.ItemId == allowedMat.Id).Sum(x => x.Quantity);
        Assert(plan.CanCraft && usedProt == 1 && usedAllow <= 10,
            $"Expected protected floor=1 and allowed<=10 (ReserveMinStock=2), got prot={usedProt}, allow={usedAllow}");

        var refinePicks = CraftOptimizer.FilterRefineMaterials(inv, catalog, 1, 6, Array.Empty<(string, int)>());
        Assert(refinePicks.All(p => p.ItemId != protectedMat.Id), "GearRefine must skip protected item");

        ModConfig.Current.ProtectedItemIds.Clear();
        ModConfig.Current.ReserveMinStock = 0;
        Console.WriteLine("  PASS: Protected items skipped, ReserveMinStock & manual tray floor preserved.");
    }

    private static void VerifyPreviewAndCraftInsight(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [6] Preview Probability Sum & Nascent Soul Craft Insight ===");
        var pillRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼丹");
        var forge = catalog.CraftModel.ForgeOf("炼丹")!;
        var kind = forge.KindOf(pillRecipe.ForgeClass)!;
        WorldCharacter inv = crafter with
        {
            Realm = "元婴",
            Crafts = new CraftState(
                new Dictionary<string, int>(StringComparer.Ordinal) { ["炼丹"] = 5 },
                new Dictionary<string, int>(StringComparer.Ordinal))
        };
        foreach (var s in kind.SlotList)
        {
            var mat = catalog.Items.All.AsEnumerable().First(i => s.Accepts(i) && !ItemTaxonomy.IsWonderMaterial(i));
            inv = ItemOperations.Grant(inv, mat.Id, 12);
        }

        var plan = CraftOptimizer.Optimize(new OptimizationRequest(world, inv, catalog, pillRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Balanced));
        double sum = plan.QualityOdds.Values.Sum();
        Assert(Math.Abs(sum - 100.0) < 0.1, $"Quality odds sum should be 100%, got {sum:0.##}%");
        string tip = CraftPreviewBuilder.BuildTooltip(plan, OptimizeMode.Balanced, catalog, forge, pillRecipe);
        Assert(tip.Contains("筹算方案") && tip.Contains("成色概率"), "Tooltip must clearly separate Proposed Plan vs Quality Odds");
        Console.WriteLine($"  PASS: Odds sum={sum:0.#}%, Guaranteed/Random sections present.");
    }

    private static void VerifyMaterialSourcing(IContentCatalog catalog, WorldSnapshot world)
    {
        Console.WriteLine("\n=== [7] Material Sourcing & Fog Respect ===");
        var shopItemId = catalog.LocationInteriors
            .SelectMany(i => i.Slots)
            .SelectMany(s => s.ShopStock)
            .Select(e => e.ItemId)
            .First();

        ModConfig.Current.RevealUndiscoveredSources = false;
        var fogSummary = MaterialSourcingService.BuildSummary(world, catalog,
            new[] { new MissingRequirement("主料", 1, 3, new[] { shopItemId }, false) });

        ModConfig.Current.RevealUndiscoveredSources = true;
        var revealSummary = MaterialSourcingService.BuildSummary(world, catalog,
            new[] { new MissingRequirement("主料", 1, 3, new[] { shopItemId }, false) });
        ModConfig.Current.RevealUndiscoveredSources = false;

        Assert(revealSummary.Items.Count == 1 && revealSummary.Items[0].Shops.Count >= fogSummary.Items[0].Shops.Count,
            "Reveal mode should expose >= fog-filtered shops");
        Assert(revealSummary.Items[0].Shops.Count > 0 && revealSummary.ShoppingList.Count > 0,
            "Sourcing should find live shop offers and build shopping list");
        Console.WriteLine($"  PASS: Fog shops={fogSummary.Items[0].Shops.Count}, Reveal shops={revealSummary.Items[0].Shops.Count}, Est={revealSummary.EstimatedTotalStones} stones.");
    }

    private static void VerifyCorrectnessRegressions(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [8] Correctness Regressions (Protection, Strict Tier, Fragmented Pruning, Compat, No Alt Double-Count) ===");
        var gearRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼器");
        var forge = catalog.CraftModel.ForgeOf("炼器")!;
        var gearLines = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var mains = forge.MainClassesOf(gearRecipe.ForgeClass, gearLines);

        // 1. Fragmented stock across >2 items in same bucket (pruning must keep enough cumulative stock)
        var t1Mains = catalog.Items.All.AsEnumerable()
            .Where(i => i.Tier == 1 && mains.Contains(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i))
            .OrderBy(i => i.BaseValueStones)
            .Take(4)
            .ToList();
        Assert(t1Mains.Count >= 4, "Need >=4 T1 main mats for pruning test");
        WorldCharacter fragInv = crafter with { Possessions = Array.Empty<ItemStack>() };
        foreach (var m in t1Mains) fragInv = ItemOperations.Grant(fragInv, m.Id, 2); // 4 items x 2 = 8 pieces (bandMin=6)
        var fragPlan = CraftOptimizer.Optimize(new OptimizationRequest(
            world, fragInv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Economy, TargetTier: 1, ComputeVanillaSavings: false));
        Assert(fragPlan.CanCraft, "Candidate pruning must retain >2 items per bucket when cumulative stock is needed");

        // 2. Strict output tier when TargetTier < CraftTier (must not bump to T2)
        var t2Mat = catalog.Items.All.AsEnumerable().First(i => i.Tier == 2 && mains.Contains(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i));
        WorldCharacter tierInv = ItemOperations.Grant(crafter with { Possessions = Array.Empty<ItemStack>() }, t1Mains[0].Id, 12);
        tierInv = ItemOperations.Grant(tierInv, t2Mat.Id, 12);
        var strictT1Plan = CraftOptimizer.Optimize(new OptimizationRequest(
            world, tierInv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Quality, TargetTier: 1, ComputeVanillaSavings: false));
        Assert(strictT1Plan.CanCraft && strictT1Plan.ResolvedTier == 1,
            $"TargetTier=1 must not jump to T2 even in Quality mode (got T{strictT1Plan.ResolvedTier})");

        // 3. Target compatibility check (Incompatible vs AutoSynergy)
        var spec = gearLines.SpecialtyList.First();
        string specMatId = spec.Materials.First();
        string? specBias = forge.BiasOf(catalog.Items.Find(specMatId)!.CraftClass);
        string otherBias = forge.Bias.Values.First(v => v != specBias);
        var incompat = CraftOptimizer.CheckTargetCompatibility(catalog, gearRecipe, otherBias, specMatId);
        Assert(incompat.Kind == TargetCompatKind.Incompatible, $"Expected Incompatible for {spec.Name}+{otherBias}, got {incompat.Kind}");
        if (!string.IsNullOrEmpty(specBias))
        {
            var syn = CraftOptimizer.CheckTargetCompatibility(catalog, gearRecipe, specBias, specMatId);
            Assert(syn.Kind == TargetCompatKind.AutoSynergy, $"Expected AutoSynergy for {spec.Name}+{specBias}, got {syn.Kind}");
        }

        // 4. FilterRefineMaterials must return empty (not fallback) when protected blocks fulfillment
        ModConfig.Current.ProtectedItemIds = new List<string> { t1Mains[0].Id };
        var refineEmpty = CraftOptimizer.FilterRefineMaterials(
            ItemOperations.Grant(crafter with { Possessions = Array.Empty<ItemStack>() }, t1Mains[0].Id, 10),
            catalog, 1, 6, new[] { (t1Mains[0].Id, 6) });
        Assert(refineEmpty.Count == 0, "FilterRefineMaterials must return empty instead of protected fallback");
        ModConfig.Current.ProtectedItemIds.Clear();

        // 5. Shopping list must NOT double-count alternative accepted items for a single MissingRequirement
        ModConfig.Current.RevealUndiscoveredSources = true;
        var shopItems = catalog.LocationInteriors.SelectMany(i => i.Slots).SelectMany(s => s.ShopStock).Select(e => e.ItemId).Distinct().Take(3).ToList();
        var altSum = MaterialSourcingService.BuildSummary(world, catalog,
            new[] { new MissingRequirement("Test", 1, 2, shopItems, false) });
        int totalShopQty = altSum.ShoppingList.Sum(x => x.Qty);
        Assert(totalShopQty <= 2, $"Single MissingRequirement(ShortQty=2) with {shopItems.Count} alts must buy <=2 total, got {totalShopQty}");
        ModConfig.Current.RevealUndiscoveredSources = false;

        // 6. CountsById: engraved/filled stacks must not be counted as available crafting stock
        WorldCharacter engInv = crafter with { Possessions = new[] { new ItemStack(t1Mains[0].Id, 12, EngravedPatternId: "engraving.test") } };
        var engPlan = CraftOptimizer.Optimize(new OptimizationRequest(
            world, engInv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Economy, TargetTier: 1, ComputeVanillaSavings: false));
        Assert(!engPlan.CanCraft, "Engraved stacks must be excluded by CountsById");

        // 7. CraftPreviewBuilder.EvaluatePlaced must report ForgeUnits for Batch recipes
        var batchRecipe = catalog.CraftingRecipes.All.AsEnumerable().FirstOrDefault(r => r.IsForge && catalog.CraftModel.ForgeOf(r.CraftDiscipline)?.KindOf(r.ForgeClass)?.Batch == true);
        if (batchRecipe != null)
        {
            var bForge = catalog.CraftModel.ForgeOf(batchRecipe.CraftDiscipline)!;
            var bInv = crafter with { Possessions = Array.Empty<ItemStack>() };
            foreach (var mat in catalog.Items.All.AsEnumerable().Where(i => ForgeRules.IsMaterial(i, bForge) && !ItemTaxonomy.IsWonderMaterial(i)))
                bInv = ItemOperations.Grant(bInv, mat.Id, 20);
            var bOpt = CraftOptimizer.Optimize(new OptimizationRequest(
                world, bInv, catalog, batchRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Economy, ComputeVanillaSavings: false));
            Assert(bOpt.CanCraft && bOpt.Units > 0, $"Batch Optimize failed: {bOpt.CanCraft} units={bOpt.Units}");
            var bEval = CraftPreviewBuilder.EvaluatePlaced(new OptimizationRequest(
                world, bInv, catalog, batchRecipe, bOpt.Inputs, 6, OptimizeMode.Economy, ComputeVanillaSavings: false));
            Assert(bEval.Units == bOpt.Units, $"Batch EvaluatePlaced units={bEval.Units}, expected={bOpt.Units}");
        }

        Console.WriteLine("  PASS: All 7 regression checks passed.");
    }

    private static void VerifyQualityTargetsAndModes(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [9] Quality Targets, Orthogonal Frugal, FullTrayReopt, Profit & Batches ===");
        var gearRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼器");
        var forge = catalog.CraftModel.ForgeOf("炼器")!;
        var gearLines = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var mains = forge.MainClassesOf(gearRecipe.ForgeClass, gearLines);
        var mainMat = catalog.Items.All.AsEnumerable().First(i => i.Tier == 1 && mains.Contains(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i));
        var rareMat = catalog.Items.All.AsEnumerable().FirstOrDefault(i => i.Tier == 1 && i.Rarity == "rare" && ForgeRules.IsMaterial(i, forge)) ?? mainMat;

        WorldCharacter inv = ItemOperations.Grant(crafter with { Possessions = Array.Empty<ItemStack>() }, mainMat.Id, 24);
        if (rareMat.Id != mainMat.Id) inv = ItemOperations.Grant(inv, rareMat.Id, 12);

        // Orthogonal frugal caps pieces to bandMin even in Quality mode
        var (bandMin, _) = forge.BandOf(gearRecipe.ForgeClass);
        var frugalQual = CraftOptimizer.Optimize(new OptimizationRequest(
            world, inv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Quality,
            TargetTier: 1, Frugal: true, ComputeVanillaSavings: false));
        Assert(frugalQual.CanCraft && ForgeRules.Pieces(frugalQual.Inputs) == bandMin,
            $"Frugal=true in Quality mode must cap pieces at bandMin={bandMin}");

        // Quality target: Top >= 90% in Balanced
        var qtPlan = CraftOptimizer.Optimize(new OptimizationRequest(
            world, inv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Balanced,
            TargetTier: 1, ComputeVanillaSavings: false, MinQualityTarget: 4, MinQualityChancePct: 90));
        Assert(qtPlan.CanCraft && (qtPlan.TopPct >= 90.0 - 1e-6 || !qtPlan.TargetQualitySatisfied),
            "Quality target must either achieve >=90% Top or flag TargetQualitySatisfied=false");

        // CompareModes & Profit & MaxBatches
        var cmp = CraftOptimizer.CompareModes(new OptimizationRequest(
            world, inv, catalog, gearRecipe, Array.Empty<(string, int)>(), 6, OptimizeMode.Balanced, TargetTier: 1));
        Assert(cmp.ContainsKey(OptimizeMode.Profit) && cmp[OptimizeMode.Profit].CanCraft, "CompareModes must include Profit mode");
        Assert(cmp[OptimizeMode.Economy].MaxBatches >= 2, $"Expected >=2 batches with 24 mats, got {cmp[OptimizeMode.Economy].MaxBatches}");

        Console.WriteLine($"  PASS: FrugalQual={ForgeRules.Pieces(frugalQual.Inputs)}p, ProfitNet={cmp[OptimizeMode.Profit].ExpectedNetProfit:0}, Batches={cmp[OptimizeMode.Economy].MaxBatches}.");
    }

    private static void VerifyRichPreviewAndCompare(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [10] Rich Outcome Preview & Equipped Gear Comparison ===");
        var gearRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼器");
        var forge = catalog.CraftModel.ForgeOf("炼器")!;
        var gearLines = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var mains = forge.MainClassesOf(gearRecipe.ForgeClass, gearLines);
        var mainMat = catalog.Items.All.AsEnumerable().First(i => i.Tier == 1 && mains.Contains(i.CraftClass) && !ItemTaxonomy.IsWonderMaterial(i));

        WorldCharacter inv = ItemOperations.Grant(crafter with { Possessions = Array.Empty<ItemStack>() }, mainMat.Id, 12);
        var req = new OptimizationRequest(world, inv, catalog, gearRecipe, new[] { (mainMat.Id, 6) }, 6, OptimizeMode.Balanced, TargetTier: 1);
        var placedPlan = CraftPreviewBuilder.EvaluatePlaced(req);
        Assert(placedPlan.CanCraft && !string.IsNullOrEmpty(placedPlan.OutputItemId), "EvaluatePlaced must evaluate placed tray");

        var rich = CraftPreviewBuilder.BuildRichPreview(placedPlan, req);
        Assert(rich.IsValid && rich.IsGear && rich.GuaranteedStats.Count > 0, "RichPreview must include guaranteed primary stat range");
        Assert(rich.QualityOdds.Values.Sum() > 99.9, "RichPreview quality odds must sum to 100%");

        Console.WriteLine($"  PASS: RichPreview '{rich.OutputName}', Primary={rich.GuaranteedStats[0].Label} {rich.GuaranteedStats[0].ValueRange}.");
    }

    private static void VerifyRecipePlanner(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [11] Inventory-Independent Recipe Planner ===");
        var gearRecipe = catalog.CraftingRecipes.All.AsEnumerable().First(r => r.IsForge && r.CraftDiscipline == "炼器");
        // Empty inventory! Planner must still recommend recipes using catalog / obtainable sources
        WorldSnapshot emptyWorld = world with { Characters = world.Characters.Select(c => c.PersonId == world.PlayerPersonId ? crafter with { Possessions = Array.Empty<ItemStack>() } : c).ToArray() };
        var res = RecipePlannerService.Plan(emptyWorld, catalog, gearRecipe, 6, targetTier: 1, batchCount: 2, scope: PlannerScope.TheoreticalAll);
        Assert(res.Entries.Count >= 2, $"Planner must generate multiple plans even with empty inventory (got {res.Entries.Count})");
        Assert(res.Entries.All(e => e.BatchCount == 2 && e.TotalMissingCount > 0 && !e.CanApplyDirectly),
            "Empty inventory batch=2 plans must report missing counts and CanApplyDirectly=false");
        var specs = RecipePlannerService.ListExplorableSpecialties(catalog, gearRecipe, null);
        Assert(specs.Count > 0, "Planner must list explorable regional specialties even when unowned");
        Console.WriteLine($"  PASS: Generated {res.Entries.Count} plans (batch=2), {specs.Count} explorable regional specialties.");
    }

    private static void VerifyEnhancedSourcingAndBasket(IContentCatalog catalog, WorldSnapshot world)
    {
        Console.WriteLine("\n=== [12] Enhanced Sourcing, Grouped Route, Uses & ShoppingBasket ===");
        var shopItemId = catalog.LocationInteriors.SelectMany(i => i.Slots).SelectMany(s => s.ShopStock).Select(e => e.ItemId).First();
        ModConfig.Current.RevealUndiscoveredSources = true;
        var single = MaterialSourcingService.BuildSingleItemSummary(world, catalog, shopItemId, 3, "cheapest");
        Assert(single.Items.Count == 1 && !string.IsNullOrEmpty(single.Items[0].Shops[0].LocationName),
            "Single-item sourcing must include full LocationName");
        Assert(single.GroupedShopping.Count > 0 && single.GroupedShopping[0].Stops.Count > 0,
            "GroupedShopping must group by county -> location -> stop");

        ShoppingBasket.Clear();
        ShoppingBasket.Add(shopItemId, 4, "TestRecipe");
        var basketSum = ShoppingBasket.BuildSummary(world, catalog, "closest");
        string checklist = MaterialSourcingService.ExportChecklist(basketSum);
        Assert(checklist.Contains(UiTextHelper.ItemName(catalog, shopItemId)), "ExportChecklist must include basket item");
        ShoppingBasket.Clear();
        ModConfig.Current.RevealUndiscoveredSources = false;

        var uses = MaterialValuer.UsesOf(catalog, shopItemId);
        Assert(uses != null, "UsesOf must return a MaterialUseSummary");
        Console.WriteLine($"  PASS: Grouped counties={single.GroupedShopping.Count}, Checklist len={checklist.Length}, Uses={uses!.TotalUses}.");
    }

    private static void VerifyFullCatalogLegalitySweep(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [13] Game-Rule Legality Sweep Across ALL PCK Forge Recipes ===");
        var allMatStacks = catalog.Items.All
            .Where(d => d.CanDiscard && d.CraftClass.Length > 0)
            .Select(d => new ItemStack(d.Id, 20))
            .ToList();
        WorldCharacter richCrafter = crafter with { Possessions = allMatStacks };

        int testedPlans = 0;
        var recipes = catalog.CraftingRecipes.All.Where(r => !string.IsNullOrEmpty(r.ForgeClass)).ToList();
        foreach (CraftingRecipeDefinition recipe in recipes)
        {
            ForgeModelDefinition forge = catalog.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? catalog.CraftModel.ForgeRules;
            ForgeKindDefinition? kind = forge.KindOf(recipe.ForgeClass);
            if (kind == null) continue;

            foreach (int tier in new[] { 0, 2 })
            {
                foreach (OptimizeMode mode in new[] { OptimizeMode.Economy, OptimizeMode.Profit })
                {
                    var req = new OptimizationRequest(
                        world, richCrafter, catalog, recipe, Array.Empty<(string, int)>(),
                        MaxDistinctSlots: 6, Mode: mode, TargetTier: tier, ToolTier: 5, CraftTier: 5,
                        Commissioned: tier == 3, ComputeVanillaSavings: false, IgnoreProtection: true);
                    OptimizationPlan plan = CraftOptimizer.Optimize(req);
                    if (!plan.CanCraft) continue;
                    testedPlans++;

                    int rawTier = ForgeRules.TierOf(plan.Inputs, catalog.Items, forge, recipe.ForgeClass);
                    Assert(rawTier == plan.RawTier, $"{recipe.Id}: RawTier mismatch {plan.RawTier} vs {rawTier}");
                    var (bMin, bMax) = ForgeRules.BandFor(forge, recipe.ForgeClass, plan.Inputs, catalog.Items);
                    int pieces = ForgeRules.Pieces(plan.Inputs);
                    Assert(pieces >= bMin && pieces <= bMax, $"{recipe.Id}: Pieces {pieces} out of band [{bMin}..{bMax}]");
                    Assert(plan.Inputs.Count <= 6, $"{recipe.Id}: DistinctCount {plan.Inputs.Count} > 6");

                    if (kind.SlotList.Count > 0)
                    {
                        var fit = ForgeRules.Fit(kind, plan.Inputs, catalog.Items);
                        Assert(fit.Ok, $"{recipe.Id} T{tier} {mode}: ForgeRules.Fit failed");
                    }
                    else
                    {
                        var gearLines = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
                        bool gateOk = ForgeRules.PassesGate(forge, recipe.ForgeClass, plan.Inputs, catalog.Items, gearLines);
                        Assert(gateOk, $"{recipe.Id} T{tier} {mode}: ForgeRules.PassesGate failed");
                    }

                    if (!string.IsNullOrEmpty(plan.OutputItemId))
                    {
                        ItemDefinition? outItem = catalog.Items.Find(plan.OutputItemId);
                        if (outItem != null && plan.Score != null)
                        {
                            double estSale = CraftOptimizer.EstimateExpectedSaleStones(outItem, catalog, plan.Score.Total, plan.HasCraftInsightPromotion, plan.Units, forge);
                            double exactSale = 0.0;
                            foreach (var kv in plan.QualityOdds)
                            {
                                if (kv.Key >= 1 && kv.Key <= 4)
                                {
                                    int qSell = MarketRules.SellPrice(outItem, catalog.EconomyModel, stack: new ItemStack(outItem.Id, 1, Quality: kv.Key));
                                    exactSale += qSell * (kv.Value / 100.0) * plan.Units;
                                }
                            }
                            Assert(Math.Abs(estSale - exactSale) < 1e-6, $"{recipe.Id}: Sale mismatch {estSale} vs {exactSale}");
                        }
                    }
                }
            }
        }
        Assert(testedPlans >= 150, $"Expected >= 150 valid plans in sweep, got {testedPlans}");
        Console.WriteLine($"  PASS: {testedPlans} plans across {recipes.Count} real PCK recipes verified against ForgeRules & MarketRules.");
    }

    private static void VerifyExactBruteForceOracle(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [14] Exact Brute-Force Oracle (Mixed-Grade, Multi-Slot Talismans, Profit & Modes) ===");
        ForgeModelDefinition forge = catalog.CraftModel.ForgeRules;

        // Case A: Unslotted T2 sword with cheap G4 + G1 vs expensive G2
        CraftingRecipeDefinition swordRecipe = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "sword");
        var gearLines = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var swordMains = forge.MainClassesOf("sword", gearLines);
        var g1 = catalog.Items.All.Where(d => d.CanDiscard && d.Tier == 1 && swordMains.Contains(d.CraftClass, StringComparer.Ordinal) && d.Rarity != "wonder").OrderBy(d => d.BaseValueStones).First();
        var g2 = catalog.Items.All.Where(d => d.CanDiscard && d.Tier == 2 && swordMains.Contains(d.CraftClass, StringComparer.Ordinal) && d.Rarity != "wonder").OrderByDescending(d => d.BaseValueStones).First();
        var g4 = catalog.Items.All.Where(d => d.CanDiscard && d.Tier == 4 && swordMains.Contains(d.CraftClass, StringComparer.Ordinal) && d.Rarity != "wonder").OrderBy(d => d.BaseValueStones).First();
        var wood1 = catalog.Items.All.Where(d => d.CanDiscard && d.Tier == 1 && ForgeRules.IsMaterial(d, forge) && !swordMains.Contains(d.CraftClass, StringComparer.Ordinal) && d.Rarity != "wonder").OrderBy(d => d.BaseValueStones).First();

        var smallPool = new[] { g1, g2, g4, wood1 }.DistinctBy(d => d.Id).ToList();
        var stacksA = smallPool.Select(d => new ItemStack(d.Id, 8)).ToList();
        WorldCharacter ownerA = crafter with { Possessions = stacksA };

        var marketA = new MarketValuationContext(world, catalog);
        var reqA = new OptimizationRequest(world, ownerA, catalog, swordRecipe, Array.Empty<(string, int)>(),
            MaxDistinctSlots: 4, Mode: OptimizeMode.Economy, TargetTier: 2, ToolTier: 5, CraftTier: 5,
            ComputeVanillaSavings: false, IgnoreProtection: true, MarketContext: marketA);
        OptimizationPlan planA = CraftOptimizer.Optimize(reqA);
        Assert(planA.CanCraft && planA.ResolvedTier == 2, "Case A must craft T2 sword");

        // Brute-force enumerate all valid 6..12 piece multisets over smallPool
        double bestBfCost = double.PositiveInfinity;
        var (bMin, bMax) = forge.BandOf("sword");
        void EnumerateA(int idx, int[] counts, int sumPieces)
        {
            if (sumPieces > bMax) return;
            if (idx == smallPool.Count)
            {
                if (sumPieces < bMin) return;
                var list = new List<(string, int)>();
                for (int i = 0; i < counts.Length; i++) if (counts[i] > 0) list.Add((smallPool[i].Id, counts[i]));
                if (list.Count > 4) return;
                int rt = ForgeRules.TierOf(list, catalog.Items, forge, "sword");
                if (rt != 2) return;
                if (!ForgeRules.PassesGate(forge, "sword", list, catalog.Items, gearLines)) return;
                double c = MaterialValuer.TotalEffectiveCost(list, stacksA.ToDictionary(s => s.ItemId, s => s.Quantity), catalog, null, marketA, OptimizeMode.Economy);
                var sc = ForgeRules.Score(list, 2, 5, 0, catalog.Items, forge, "sword", 0, 0);
                CraftOptimizer.ComputeQualityStats(forge, catalog.ItemQuality, sc.Total, false, out _, out double wPct, out _, out _, out _);
                double cpu = c / Math.Max(0.05, 1.0 - wPct / 100.0);
                if (cpu < bestBfCost) bestBfCost = cpu;
                return;
            }
            for (int c = 0; c <= Math.Min(8, bMax - sumPieces); c++)
            {
                counts[idx] = c;
                EnumerateA(idx + 1, counts, sumPieces + c);
            }
        }
        EnumerateA(0, new int[smallPool.Count], 0);
        Assert(planA.CostPerSuccessUnit <= bestBfCost + 1e-4,
            $"Unslotted G1+G4 T2 oracle mismatch: solverCostPerUnit={planA.CostPerSuccessUnit:F2} vs bruteForce={bestBfCost:F2}");

        // Case B: Multi-tier=true slot Talisman targeting T2 (must NOT produce T1!)
        CraftingRecipeDefinition? talRecipe = catalog.CraftingRecipes.All.FirstOrDefault(r =>
        {
            if (r.CraftDiscipline != "符箓") return false;
            var fk = catalog.CraftModel.TalismanForge?.KindOf(r.ForgeClass);
            return fk != null && !fk.FixedTier && !fk.Batch && fk.SlotList.Count(s => s.Tier) >= 3;
        });
        Assert(talRecipe != null, "Need a multi-tier-slot talisman recipe");
        var talForge = catalog.CraftModel.TalismanForge!;
        var talKind = talForge.KindOf(talRecipe!.ForgeClass)!;
        var talStacks = new List<ItemStack>();
        foreach (var sl in talKind.SlotList)
        {
            foreach (int t in new[] { 1, 2, 3, 4 })
            {
                var mat = catalog.Items.All.FirstOrDefault(d => d.CanDiscard && d.Tier == t && sl.Accepts(d) && d.Rarity == "common");
                if (mat != null && talStacks.All(s => s.ItemId != mat.Id))
                {
                    talStacks.Add(new ItemStack(mat.Id, 10));
                }
            }
        }
        WorldCharacter ownerB = crafter with { Possessions = talStacks };
        OptimizationPlan planB = CraftOptimizer.Optimize(new OptimizationRequest(
            world, ownerB, catalog, talRecipe, Array.Empty<(string, int)>(),
            MaxDistinctSlots: 6, Mode: OptimizeMode.Economy, TargetTier: 2, ToolTier: 5, CraftTier: 5,
            ComputeVanillaSavings: false, IgnoreProtection: true));
        Assert(planB.CanCraft && planB.ResolvedTier == 2,
            $"Multi-slot T2 Talisman must resolve to Tier 2, got T{planB.ResolvedTier}");

        // Case C: Batch Talisman (talisman.ink) targeting T2
        CraftingRecipeDefinition? batchTal = catalog.CraftingRecipes.All.FirstOrDefault(r =>
            r.CraftDiscipline == "符箓" && (talForge.KindOf(r.ForgeClass)?.Batch ?? false) && !(talForge.KindOf(r.ForgeClass)?.FixedTier ?? false));
        if (batchTal != null)
        {
            var bKind = talForge.KindOf(batchTal.ForgeClass)!;
            var bStacks = new List<ItemStack>();
            foreach (var sl in bKind.SlotList)
            {
                foreach (int t in new[] { 1, 2, 3 })
                {
                    var mat = catalog.Items.All.FirstOrDefault(d => d.CanDiscard && d.Tier == t && sl.Accepts(d));
                    if (mat != null && bStacks.All(s => s.ItemId != mat.Id)) bStacks.Add(new ItemStack(mat.Id, 10));
                }
            }
            OptimizationPlan planC = CraftOptimizer.Optimize(new OptimizationRequest(
                world, crafter with { Possessions = bStacks }, catalog, batchTal, Array.Empty<(string, int)>(),
                MaxDistinctSlots: 6, Mode: OptimizeMode.Economy, TargetTier: 2, ToolTier: 5, CraftTier: 5,
                ComputeVanillaSavings: false, IgnoreProtection: true));
            Assert(planC.CanCraft && planC.ResolvedTier == 2, $"Batch Talisman T2 must resolve to T2, got T{planC.ResolvedTier}");
        }

        Console.WriteLine($"  PASS: Brute-force oracle matched (G1+G4 T2 cost={planA.TotalEffectiveCost:F1}), Multi-slot T2 Talisman=T{planB.ResolvedTier}.");
    }

    private static void VerifySolverAgainstGameRules(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [14b] Exhaustive Oracle: every tray the game accepts, random small inventories ===");
        var (ran, illegal, missed, suboptimal) = SolverOracle.Run(catalog, world, crafter, seed: 1, cases: 1500, Console.WriteLine);
        Assert(illegal == 0, $"{illegal} plan(s) the game would refuse");
        Assert(missed == 0, $"{missed} craftable case(s) not found");
        Assert(suboptimal * 1000 <= ran * 2, $"{suboptimal} of {ran} plans beaten by exhaustive search");
    }

    private static void VerifyToolReachAndPieceLimits(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [14c] Tool Reach & Hand-Placed Piece Limits ===");
        CraftingRecipeDefinition sword = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "sword");
        var stacks = catalog.Items.All.Where(d => d.CanDiscard && d.CraftClass.Length > 0 && d.Tier is >= 1 and <= 5 && d.Rarity != "wonder")
            .Select(d => new ItemStack(d.Id, 20)).ToList();
        var req = new OptimizationRequest(world, crafter with { Possessions = stacks }, catalog, sword, Array.Empty<(string, int)>(), 6,
            OptimizeMode.Economy, TargetTier: 5, ToolTier: 1, CraftTier: 5, ComputeVanillaSavings: false, IgnoreProtection: true);
        var svc = new CraftingService(catalog);
        CraftingRecipeDefinition bound = catalog.CraftingRecipes.All.First(r => r.IsForge && svc.RecipeCapOf(req.Owner, r) < 5);
        int bookCap = svc.RecipeCapOf(req.Owner, bound);
        OptimizationPlan byBook = CraftOptimizer.Optimize(req with { Recipe = bound, ToolTier = 5 });
        Assert(byBook.TargetWarning.Length > 0, $"{bound.Id}: a recipe book limit (cap {bookCap}) must be reported");
        OptimizationPlan weakTool = CraftOptimizer.Optimize(req with { Owner = req.Owner with { PersonId = "npc.bench" } });
        Assert(weakTool.CanCraft && weakTool.ResolvedTier == 2 && weakTool.TargetWarning.Length > 0, $"Tier 1 tool must stop at Tier 2 with a warning, got T{weakTool.ResolvedTier}");
        OptimizationPlan hired = CraftOptimizer.Optimize(req with { Commissioned = true, Commission = new CommissionTerms(2, CommissionTerms.MaxTierFor(catalog, 2), null) });
        Assert(hired.CanCraft && hired.ResolvedTier == 3 && hired.TargetWarning.Length > 0, $"A workshop with a Tier 2 tool stops at Tier 3, got T{hired.ResolvedTier}");
        foreach (OptimizationRequest closed in new[] { req, req with { TargetTier = 0 }, req with { TargetTier = 0, Frugal = true } })
        {
            OptimizationPlan refused = CraftOptimizer.Optimize(closed with { Commissioned = true, Commission = new CommissionTerms(0, 0, null) });
            Assert(!refused.CanCraft && refused.TargetWarning.Length > 0, "A workshop without a tool must refuse the commission with a note");
        }
        PlannerResult hiredPlan = RecipePlannerService.Plan(world, catalog, sword, 6, scope: PlannerScope.TheoreticalAll, toolTier: 5, commission: new CommissionTerms(0, 0, null));
        Assert(hiredPlan.Entries.Count == 0, "The planner must not offer plans a workshop cannot take");
        ForgeModelDefinition swordForge = catalog.CraftModel.ForgeOf(sword.CraftDiscipline) ?? catalog.CraftModel.ForgeRules;
        Assert(hired.Score!.Total == ForgeRules.Score(hired.Inputs, 3, 3, 10, catalog.Items, swordForge, sword.ForgeClass, 0, 0).Total,
            "With no artisan present the game scores a commission as skill = item tier, aptitude 10");

        PlannerResult planned = RecipePlannerService.Plan(world, catalog, sword, 6, targetTier: 5, scope: PlannerScope.TheoreticalAll, toolTier: 1);
        Assert(planned.Entries.Count > 0 && planned.Entries.All(e => !e.CanApplyDirectly || e.Plan.ResolvedTier <= 2), "Planner must not offer a plan above the tool's reach as ready");

        ForgeModelDefinition food = catalog.CraftModel.ForgeModels.First(f => f.KindOf("food.body_meal") != null);
        CraftingRecipeDefinition meal = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "food.body_meal");
        var slots = food.KindOf("food.body_meal")!.SlotList;
        string main = catalog.Items.All.First(slots[0].Accepts).Id, meat = catalog.Items.All.First(d => slots[1].Accepts(d) && !slots[0].Accepts(d)).Id;
        int max = food.CapOf("food.body_meal");
        OptimizationPlan Placed(int meatCount) => CraftPreviewBuilder.EvaluatePlaced(req with { Recipe = meal, Placed = new[] { (main, 1), (meat, meatCount) } });
        Assert(Placed(max - 1).CanCraft && !Placed(max).CanCraft && !Placed(2).CanCraft, "Hand-placed slotted trays must follow the piece band");
        Console.WriteLine("  Checked tool reach, recipe book cap, commissions and slotted piece bands.");
    }

    private static void VerifyLatencyAndLateGameBenchmark(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [15] Late-Game Inventory Latency & Savings Benchmark ===");
        var lateGameMats = catalog.Items.All
            .Where(d => d.CanDiscard && d.CraftClass.Length > 0 && d.Tier <= 5)
            .Take(100)
            .Select((d, i) => new ItemStack(d.Id, 5 + (i % 15)))
            .ToList();
        WorldCharacter richOwner = crafter with { Possessions = lateGameMats };
        var recipes = catalog.CraftingRecipes.All.Where(r => !string.IsNullOrEmpty(r.ForgeClass)).Take(20).ToList();

        // Warmup
        CraftOptimizer.Optimize(new OptimizationRequest(world, richOwner, catalog, recipes[0], Array.Empty<(string, int)>(), 6, OptimizeMode.Balanced, 2, 5, 5));

        var timesMs = new List<double>();
        int savingsCount = 0;
        double totalPctSaved = 0;
        foreach (CraftingRecipeDefinition r in recipes)
        {
            var req = new OptimizationRequest(world, richOwner, catalog, r, Array.Empty<(string, int)>(), 6, OptimizeMode.Economy, 2, 5, 5, ComputeVanillaSavings: true);
            var sw = Stopwatch.StartNew();
            OptimizationPlan plan = CraftOptimizer.Optimize(req);
            sw.Stop();
            timesMs.Add(sw.Elapsed.TotalMilliseconds);
            if (plan.CanCraft && plan.VanillaBaseCost > 0 && plan.TotalBaseCost <= plan.VanillaBaseCost)
            {
                savingsCount++;
                totalPctSaved += (plan.VanillaBaseCost - plan.TotalBaseCost) * 100.0 / plan.VanillaBaseCost;
            }
        }
        foreach (OptimizeMode mode in new[] { OptimizeMode.Economy, OptimizeMode.Balanced, OptimizeMode.Quality, OptimizeMode.Profit })
        {
            var perMode = new List<double>();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            foreach (CraftingRecipeDefinition r in recipes)
            {
                var req = new OptimizationRequest(world, richOwner, catalog, r, Array.Empty<(string, int)>(), 6, mode, 2, 5, 5, ComputeVanillaSavings: false);
                var sw = Stopwatch.StartNew();
                CraftOptimizer.Optimize(req);
                perMode.Add(sw.Elapsed.TotalMilliseconds);
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            perMode.Sort();
            Console.WriteLine($"  {mode}: p50={perMode[perMode.Count / 2]:F2}ms, max={perMode[^1]:F2}ms, {allocated / 1024.0 / recipes.Count:F0} KB per solve");
        }
        timesMs.Sort();
        double p50 = timesMs[timesMs.Count / 2];
        double p95 = timesMs[(int)(timesMs.Count * 0.95)];
        double max = timesMs[^1];
        Assert(p50 < 10.0 && p95 < 60.0, $"Late-game Optimize latency too high: p50={p50:F2}ms, p95={p95:F2}ms");
        Console.WriteLine($"  PASS: 100-item inventory x {recipes.Count} recipes: p50={p50:F2}ms, p95={p95:F2}ms, max={max:F2}ms; avg base savings={(savingsCount > 0 ? totalPctSaved / savingsCount : 0):F1}%.");
    }

    private static void VerifySourcingAndHotkeyRegressions(IContentCatalog catalog, WorldSnapshot world)
    {
        Console.WriteLine("\n=== [16] Sourcing & Hotkey Regressions (Full Gather Nodes, Closest Local, Most Stock, Chord Parser) ===");
        ModConfig.Current.RevealUndiscoveredSources = true;

        // 1. Verify full gather nodes report Stock == StockCapacity (NOT 0 when GatherStocks lacks the key)
        var gatherSlot = catalog.LocationInteriors
            .Where(i => world.CountyIds.Contains(CountyRef.Of(i.LocationId) ?? "", StringComparer.Ordinal))
            .SelectMany(i => i.Slots.Select(s => (Loc: i.LocationId, Slot: s)))
            .FirstOrDefault(x => x.Slot.ActionList.Contains("facility.gather")
                && !string.IsNullOrEmpty(x.Slot.YieldItemId)
                && x.Slot.StockMax > 0
                && GatherAccessRules.Of(catalog, world, world.PlayerCharacter, x.Slot, x.Loc).Kind == GatherAccessKind.Open
                && (!GatherRules.UsesTimedGathering(x.Slot, catalog.Items)
                    || GatherRules.DailyRate(x.Slot, x.Slot.YieldItemId!, 0, world.PlayerCharacter, catalog.Items, 0, catalog.CraftModel) > 0));
        if (gatherSlot.Slot != null)
        {
            var gSum = MaterialSourcingService.BuildSingleItemSummary(world, catalog, gatherSlot.Slot.YieldItemId!, 5, "most_stock");
            Assert(gSum.Items.Count == 1 && gSum.Items[0].Gathers.Any(g => g.Stock > 0),
                "Full gather node with absent GatherStocks key must report Stock > 0");
        }

        // 2. Verify local 0-day shop beats remote 0-day teleport shop in 'closest' mode
        string playerLoc = world.PlayerCharacter.LocationId;
        var localShopSlot = catalog.LocationInteriors
            .Where(i => i.LocationId == playerLoc)
            .SelectMany(i => i.Slots)
            .FirstOrDefault(s => s.ActionList.Contains("trade.buy") && s.ShopStock.Count > 0);
        if (localShopSlot != null)
        {
            string localItem = localShopSlot.ShopStock[0].ItemId;
            var closestSum = MaterialSourcingService.BuildSingleItemSummary(world, catalog, localItem, 1, "closest");
            if (closestSum.Items.Count == 1 && closestSum.Items[0].Shops.Count > 0)
            {
                ShopOffer top = closestSum.Items[0].Shops[0];
                Assert(top.BestTotalDays == 0 && !top.TeleportAvailable,
                    "Closest mode must rank free 0-day local shop ahead of paid teleport shops");
            }
        }

        // 3. Verify Most Stock mode ranks highest-stock (and sufficient-stock) shop first
        string bulkItem = catalog.LocationInteriors
            .SelectMany(i => i.Slots)
            .Where(s => s.ActionList.Contains("trade.buy"))
            .SelectMany(s => s.ShopStock)
            .Select(e => e.ItemId)
            .First();
        var bulkSum = MaterialSourcingService.BuildSingleItemSummary(world, catalog, bulkItem, 3, "most_stock");
        if (bulkSum.Items.Count == 1 && bulkSum.Items[0].Shops.Count >= 2)
        {
            var s0 = bulkSum.Items[0].Shops[0];
            var s1 = bulkSum.Items[0].Shops[1];
            Assert(s0.Stock >= 3 || s0.Stock >= s1.Stock, "most_stock must prioritize sufficient / highest stock");
        }

        // 4. Verify Hotkey chord parser & non-F8 default for SourceHotkey
        var hk = CraftingOptimizerMod.ParseHotkey("Shift+F6", new CraftingOptimizerMod.HotkeyBinding(Godot.Key.F6, false, false, false, "F6"));
        Assert(hk.Shift && !hk.Ctrl && hk.Key == Godot.Key.F6 && hk.Label == "Shift+F6", "Chord parser must support Shift+F6");
        Assert(ModConfig.Current.SourceHotkey == "F9", "Default SourceHotkey must be F9 (no F8 collision)");
        Assert(ModConfig.NormalizeSortMode("bulk") == "most_stock", "NormalizeSortMode must map bulk -> most_stock");

        // 5. Verify v1.0.2 EngravingRules.PatternLocked & RecipeBooks.IsAlwaysRequired / RecipeCapOf
        Assert(EngravingRules.PatternLocked(new ItemStack("item.rootless_blunt_sword", 1)),
            "v1.0.2 PatternLocked must lock item.rootless_blunt_sword");
        Assert(!EngravingRules.PatternLocked(new ItemStack("item.iron_sword", 1)),
            "Normal items must not be PatternLocked");
        Assert(catalog.CraftModel.RecipeBooks != null, "RecipeBooksDefinition must exist in catalog");

        // 6. Verify v1.1.0 sunken_gate_iron_bank sourcing (County 02, Grade 2 node) & free player-clan gather access
        var ironCountyId = "human.country.playable_01.county.02";
        var skilledPlayer = world.PlayerCharacter with
        {
            Realm = "筑基",
            Crafts = new CraftState(
                new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    ["灵矿"] = 5,
                    ["灵植"] = 5,
                    ["炼器"] = 5
                },
                new Dictionary<string, int>(StringComparer.Ordinal))
        };
        var county2World = world with
        {
            CountyIds = world.CountyIds.Contains(ironCountyId, StringComparer.Ordinal)
                ? world.CountyIds
                : world.CountyIds.Concat(new[] { ironCountyId }).ToArray(),
            Characters = world.Characters.Select(c => c.PersonId == skilledPlayer.PersonId ? skilledPlayer : c).ToArray()
        };
        var ironSum = MaterialSourcingService.BuildSingleItemSummary(county2World, catalog, "item.sunken_gate_iron", 1, "cheapest");
        Assert(ironSum.Items.Count == 1 && ironSum.Items[0].Gathers.Any(g => g.SlotId.Contains("sunken_gate_iron_bank", StringComparison.Ordinal)),
            "v1.1.0 Sourcing must discover sunken_gate_iron_bank for item.sunken_gate_iron");

        var authority = new LocationAuthority(catalog);
        var sectFieldSlot = catalog.LocationInteriors
            .Where(i => county2World.CountyIds.Contains(CountyRef.Of(i.LocationId) ?? "", StringComparer.Ordinal)
                && authority.OwnerOf(county2World, i.LocationId).Kind != LocationOwnerKind.Organization)
            .SelectMany(i => i.Slots.Select(s => (Loc: i.LocationId, Slot: s)))
            .FirstOrDefault(x => GatherAccessRules.IsSectField(x.Slot) && !string.IsNullOrEmpty(x.Slot.YieldItemId));
        if (sectFieldSlot.Slot == null)
        {
            // Fallback: pick any sect field in county2World and replace its owning org with org.clan
            sectFieldSlot = catalog.LocationInteriors
                .Where(i => county2World.CountyIds.Contains(CountyRef.Of(i.LocationId) ?? "", StringComparer.Ordinal))
                .SelectMany(i => i.Slots.Select(s => (Loc: i.LocationId, Slot: s)))
                .First(x => GatherAccessRules.IsSectField(x.Slot) && !string.IsNullOrEmpty(x.Slot.YieldItemId));
        }
        var clanOrg = new OrganizationState("org.clan", "clan", "TestClan", sectFieldSlot.Loc, skilledPlayer.GroupId,
            ExtraMembers: new[] { new OrganizationExtraMember(skilledPlayer.PersonId, "族长") },
            HoldingLocations: new[] { sectFieldSlot.Loc });
        var clanWorld = county2World with
        {
            Organizations = (county2World.Organizations ?? Array.Empty<OrganizationState>())
                .Where(o => o.Id != "org.clan" && !(o.HoldingLocations?.Contains(sectFieldSlot.Loc, StringComparer.Ordinal) ?? false))
                .Concat(new[] { clanOrg })
                .ToArray()
        };
        var clanAccess = GatherAccessRules.Of(catalog, clanWorld, skilledPlayer, sectFieldSlot.Slot, sectFieldSlot.Loc);
        Assert(clanAccess.Kind == GatherAccessKind.Member && clanAccess.ContributionCost == 0,
            $"Expected GatherAccessKind.Member with ContributionCost==0 for player-clan field, got {clanAccess}");
        var clanSum = MaterialSourcingService.BuildSingleItemSummary(clanWorld, catalog, sectFieldSlot.Slot.YieldItemId!, 1, "cheapest");
        Assert(clanSum.Items.Count == 1 && clanSum.Items[0].Gathers.Any(g => g.AccessTier == 0 && (g.AccessNote.Contains("免费") || g.AccessNote.Contains("Free"))),
            "Free player-clan managed field must report AccessTier == 0 and Clan (Free)");

        ModConfig.Current.RevealUndiscoveredSources = false;
        Console.WriteLine("  PASS: Full gather stock, Closest local priority, Most Stock bulk, Hotkey chord parser, and v1.1.0 checks verified.");
    }

    private static void VerifyTierDependentMainGates(IContentCatalog catalog, WorldSnapshot world, WorldCharacter crafter)
    {
        Console.WriteLine("\n=== [17] v1.1.1 Tier-Dependent Main Gates (mainMinByClassTier / mainMinPiecesByTier) & Planner CountsById ===");
        var gear = catalog.CombatModel.Gear ?? GearLinesDefinition.Empty;
        var forge = catalog.CraftModel.ForgeOf("炼器")!;
        var arrayForge = catalog.CraftModel.ForgeOf("阵法")!;

        ItemDefinition Pick(ForgeModelDefinition f, IReadOnlyList<string> mains, int tier, bool main) =>
            catalog.Items.All.First(i => i.Tier == tier && !ItemTaxonomy.IsWonderMaterial(i) && ForgeRules.IsMaterial(i, f)
                && mains.Contains(i.CraftClass, StringComparer.Ordinal) == main);
        // IgnoreProtection: high-tier picks are often rare (protected by default); gating is what is under test.
        OptimizationPlan Run(CraftingRecipeDefinition recipe, int tier, params ItemStack[] stacks) =>
            CraftOptimizer.Optimize(new OptimizationRequest(
                world, crafter with { Possessions = stacks }, catalog, recipe, Array.Empty<(string, int)>(), 4, OptimizeMode.Economy,
                TargetTier: tier, ToolTier: 5, CraftTier: 5, ComputeVanillaSavings: false, IgnoreProtection: true));
        bool Legal(ForgeModelDefinition f, CraftingRecipeDefinition recipe, OptimizationPlan plan) =>
            plan.CanCraft && ForgeRules.PassesGate(f, recipe.ForgeClass, plan.Inputs, catalog.Items, gear)
            && ForgeRules.Pieces(plan.Inputs) >= f.BandOf(recipe.ForgeClass).Min;
        int Mains(ForgeModelDefinition f, CraftingRecipeDefinition recipe, OptimizationPlan plan) =>
            ForgeRules.MainPieces(plan.Inputs, catalog.Items, f.MainClassesOf(recipe.ForgeClass, gear));
        string Why(OptimizationPlan plan) =>
            $" [canCraft={plan.CanCraft}, tier={plan.RawTier}->{plan.ResolvedTier}, inputs={string.Join(",", plan.Inputs.Select(x => $"{x.ItemId}x{x.Quantity}"))}, missing={string.Join("; ", plan.Missing.Select(m => $"{m.Role}:{m.ShortQty} {m.Reason}"))}, warn={plan.TargetWarning}]";

        // Content expectations (craft_model.json v1.1.1)
        Assert(forge.MainMinOf("armor", 3) == 3 && forge.MainMinOf("armor", 4) == 1 && forge.MainMinOf("armor", 5) == 1,
            "armor main minimum must be 3/1/1 at T3/T4/T5");
        Assert(forge.MainMinOf("material_bag", 4) == 6 && forge.MainMinOf("material_bag", 5) == 2,
            "material_bag main minimum must be 6 at T4 and 2 at T5");
        Assert(arrayForge.MainMinOf("battle_mountain", 4) == 3 && arrayForge.MainMinOf("battle_mountain", 5) == 1,
            "battle_mountain main minimum must be 3 at T4 and 1 at T5");

        // Armor: single-tier T4 (1 main OK) vs T3 (needs 3)
        var armor = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "armor");
        var armorMains = forge.MainClassesOf("armor", gear);
        var t5Main = Pick(forge, armorMains, 5, true);
        var t4Main = Pick(forge, armorMains, 4, true);
        var t3Main = Pick(forge, armorMains, 3, true);
        var t5Fill = Pick(forge, armorMains, 5, false);
        var t4Fill = Pick(forge, armorMains, 4, false);
        var t3Fill = Pick(forge, armorMains, 3, false);

        var a4 = Run(armor, 4, new ItemStack(t4Main.Id, 1), new ItemStack(t4Fill.Id, 12));
        Assert(Legal(forge, armor, a4) && Mains(forge, armor, a4) == 1, "T4 armor must craft legally with exactly 1 T4 main piece" + Why(a4));
        var a3 = Run(armor, 3, new ItemStack(t3Main.Id, 1), new ItemStack(t3Fill.Id, 12));
        Assert(!a3.CanCraft && a3.Missing.Any(m => m.Role == ForgeNeed.MainRole), "T3 armor with 1 main must fail with a main-material shortfall (needs 3)" + Why(a3));

        // Armor mixed tiers: 1 T5 main + T5/T3 fillers averaging to T4 is legal (gate uses resolved T4 => 1 main)
        var mixedStacks = new[] { new ItemStack(t5Main.Id, 1), new ItemStack(t5Fill.Id, 12), new ItemStack(t3Fill.Id, 12) };
        var aMix4 = Run(armor, 4, mixedStacks);
        Assert(Legal(forge, armor, aMix4) && ForgeRules.TierOf(aMix4.Inputs, catalog.Items, forge, "armor") == 4
            && aMix4.Inputs.Any(x => catalog.Items.Find(x.ItemId)?.Tier == 3) && aMix4.Inputs.Any(x => catalog.Items.Find(x.ItemId)?.Tier == 5),
            "Mixed T5+T3 armor averaging T4 must craft legally with 1 main" + Why(aMix4));
        // Same stock forced down to T3 must fail: T3 still needs 3 mains even though the main piece is T5
        var aMix3 = Run(armor, 3, mixedStacks);
        Assert(!aMix3.CanCraft, "Mixed-tier armor resolving to T3 with only 1 main must fail (T3 needs 3)" + Why(aMix3));

        // Material bag: T5 needs 2 mains (base 6)
        var bag = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "material_bag");
        var bagMains = forge.MainClassesOf("material_bag", gear);
        var bag5 = Run(bag, 5, new ItemStack(Pick(forge, bagMains, 5, true).Id, 2), new ItemStack(Pick(forge, bagMains, 5, false).Id, 24));
        Assert(Legal(forge, bag, bag5) && Mains(forge, bag, bag5) == 2, "T5 material bag must craft legally with exactly 2 main pieces" + Why(bag5));
        var bag4 = Run(bag, 4, new ItemStack(Pick(forge, bagMains, 4, true).Id, 2), new ItemStack(Pick(forge, bagMains, 4, false).Id, 24));
        Assert(!bag4.CanCraft, "T4 material bag with 2 mains must fail (still requires 6)" + Why(bag4));

        // Mountain array: T5 needs 1 main (base 3)
        var mountain = catalog.CraftingRecipes.All.First(r => r.ForgeClass == "battle_mountain");
        var mountainMains = arrayForge.MainClassesOf("battle_mountain", gear);
        var m5 = Run(mountain, 5, new ItemStack(Pick(arrayForge, mountainMains, 5, true).Id, 1), new ItemStack(Pick(arrayForge, mountainMains, 5, false).Id, 12));
        Assert(Legal(arrayForge, mountain, m5) && Mains(arrayForge, mountain, m5) == 1, "T5 battle_mountain must craft legally with exactly 1 main piece" + Why(m5));
        var m4 = Run(mountain, 4, new ItemStack(Pick(arrayForge, mountainMains, 4, true).Id, 1), new ItemStack(Pick(arrayForge, mountainMains, 4, false).Id, 12));
        Assert(!m4.CanCraft, "T4 battle_mountain with 1 main must fail (still requires 3)" + Why(m4));

        // Planner: engraved stacks must not count as owned usable stock (ItemOperations.CountsById)
        WorldSnapshot WithStacks(params ItemStack[] stacks) => world with
        {
            Characters = world.Characters.Select(c => c.PersonId == world.PlayerPersonId ? crafter with { Possessions = stacks } : c).ToArray()
        };
        int OwnedUsable(PlannerResult res, string id) =>
            res.Entries.SelectMany(e => e.Ingredients).Where(i => i.ItemId == id).Select(i => i.OwnedUsable).DefaultIfEmpty(0).Max();
        var plainPlan = RecipePlannerService.Plan(WithStacks(new ItemStack(t4Main.Id, 1), new ItemStack(t4Fill.Id, 12)), catalog, armor, 4, targetTier: 4, toolTier: 5);
        var engPlan = RecipePlannerService.Plan(WithStacks(new ItemStack(t4Main.Id, 1), new ItemStack(t4Fill.Id, 12, EngravedPatternId: "engraving.test")), catalog, armor, 4, targetTier: 4, toolTier: 5);
        Assert(OwnedUsable(plainPlan, t4Fill.Id) > 0, "Planner control: plain owned filler must be reported as owned usable");
        Assert(OwnedUsable(engPlan, t4Fill.Id) == 0, "Planner must exclude engraved stacks from owned usable counts");

        Console.WriteLine($"  PASS: armor T4/T3, mixed T5+T3=>T4 ({ForgeRules.Pieces(aMix4.Inputs)}p), material bag T5=2/T4=6, mountain T5=1/T4=3, planner CountsById.");
    }

    private static int VerifyLoader(string[] modDirs)
    {
        string gameDir = Environment.GetEnvironmentVariable("GUIXU_GAME_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local/share/Steam/steamapps/common/GuixuMortalRealm");
        if (modDirs.Length == 0)
        {
            modDirs = new[] { Path.Combine(AppContext.BaseDirectory, "../../../../mod") };
        }
        bool loaderOk = GuixuBench.LoaderCheck.Run(modDirs, gameDir, out AssemblyLoadContext alc);

        var optAsm = alc.Assemblies.FirstOrDefault(a => a.GetName().Name == "crafting.optimizer");
        var uiPatchesType = optAsm?.GetType("CraftingOptimizer.CraftingUiPatches");
        Assert(uiPatchesType != null, "CraftingUiPatches type must be loaded in crafting.optimizer");
        if (uiPatchesType == null)
        {
            return 1;
        }
        int checkedRefs = 0;
        foreach (var f in uiPatchesType.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
        {
            string fType = f.FieldType.FullName ?? "";
            if (fType.StartsWith("HarmonyLib.AccessTools+FieldRef", StringComparison.Ordinal)
                || f.FieldType == typeof(System.Reflection.MethodInfo)
                || f.FieldType == typeof(System.Reflection.PropertyInfo))
            {
                object? val = f.GetValue(null);
                Assert(val != null, $"CraftingUiPatches.{f.Name} must resolve to non-null");
                checkedRefs++;
            }
        }
        Assert(checkedRefs > 0, "No CraftingUiPatches reflection refs were checked");
        Console.WriteLine($"CraftingUiPatches: {checkedRefs} reflection refs checked, {_failures} failure(s).");
        return loaderOk && _failures == 0 ? 0 : 1;
    }
}
