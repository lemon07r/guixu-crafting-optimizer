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
            return VerifyAllThreeModsLoader();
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

        Console.WriteLine("  PASS: All 5 regression checks passed.");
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

    private static int VerifyAllThreeModsLoader()
    {
        string gameDir = Environment.GetEnvironmentVariable("GUIXU_GAME_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local/share/Steam/steamapps/common/GuixuMortalRealm");
        string linuxBin = Path.Combine(gameDir, "data_Xgame_linuxbsd_x86_64");
        string winBin = Path.Combine(gameDir, "data_Xgame_windows_x86_64");
        string gameBin = File.Exists(Path.Combine(linuxBin, "Xgame.dll")) ? linuxBin : winBin;

        string baseDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var mods = new List<InstalledMod>();
        foreach (string modFolder in new[] { "better-auto/mod", "clear-choices/mod", "crafting-optimizer/mod" })
        {
            string dir = Path.GetFullPath(Path.Combine(baseDir, modFolder));
            string jsonPath = Path.Combine(dir, "mod.json");
            var m = System.Text.Json.JsonSerializer.Deserialize<ModManifest>(
                File.ReadAllText(jsonPath),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            mods.Add(new InstalledMod(m, dir));
        }

        var alc = new AssemblyLoadContext("AllModsVerify", isCollectible: true);
        var loaded = ModCode.Load(mods, alc, gameFolder: gameBin);
        Console.WriteLine($"ModCode.Load OK: loaded=[{string.Join(", ", loaded.Loaded)}], problems={loaded.Problems.Count}");
        foreach (var p in loaded.Problems)
        {
            Console.Error.WriteLine($"  PROBLEM [{p.Code}] {p.File}: {p.Message}");
        }
        return loaded.Problems.Count == 0 && loaded.Loaded.Count == 3 ? 0 : 1;
    }
}
