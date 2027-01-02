using System;
using System.Collections.Generic;
using Xgame.Application.Contracts;
using Xgame.Domain.Content;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

public static class UiTextHelper
{
    public static bool ForceEnglish { get; set; }
    public static bool DisableGodotIcalls { get; set; }

    /// <summary>Stands in for the game's translation table where Godot is not running.</summary>
    internal static Func<string, string>? HeadlessTable { get; set; }

    public static bool IsEnglish => ForceEnglish || (!DisableGodotIcalls && UiText.English);

    public static string L(string zh, string en) => IsEnglish ? en : zh;

    public static string T(string? zhText)
    {
        if (string.IsNullOrEmpty(zhText))
        {
            return string.Empty;
        }
        if (DisableGodotIcalls)
        {
            return HeadlessTable?.Invoke(zhText) ?? zhText;
        }
        try
        {
            return UiText.T(zhText);
        }
        catch
        {
            return zhText;
        }
    }

    public static string ItemName(IContentCatalog content, string itemId)
    {
        ItemDefinition? def = content.Items.Find(itemId);
        return def != null ? T(def.DisplayName) : itemId;
    }

    /// <summary>Hides the name of something the player carries but has not appraised, as the game's own bag does.</summary>
    public static string OwnedItemName(WorldSnapshot world, IContentCatalog content, ItemDefinition item) =>
        T(GameCompat.Knows(world, content, item.Id) ? item.DisplayName : GameCompat.UnknownName(item));

    /// <summary>Whether the game tells the player what a material is: it is appraised, or a shop the player knows sells it.</summary>
    public static bool IsNamed(WorldSnapshot world, IContentCatalog content, string itemId) =>
        GameCompat.Knows(world, content, itemId) || MaterialSourcingService.InspectAcquisition(world, content, itemId).TotalShopStock > 0;

    /// <summary>A material's name, or the game's name for an unappraised one.</summary>
    public static string MaterialName(WorldSnapshot world, IContentCatalog content, string itemId, bool disclosed = false) =>
        disclosed || content.Items.Find(itemId) is not { } item || IsNamed(world, content, itemId) ? ItemName(content, itemId) : T(GameCompat.UnknownName(item));

    public static string TierName(int tier) => tier switch
    {
        1 => L("一品", "Tier 1"),
        2 => L("二品", "Tier 2"),
        3 => L("三品", "Tier 3"),
        4 => L("四品", "Tier 4"),
        5 => L("五品", "Tier 5"),
        6 => L("六品", "Tier 6"),
        7 => L("七品", "Tier 7"),
        8 => L("八品", "Tier 8"),
        9 => L("九品", "Tier 9"),
        _ => L($"{tier}品", $"Tier {tier}")
    };

    public static string ModeName(OptimizeMode mode) => mode switch
    {
        OptimizeMode.Economy => L("省料", "Economy"),
        OptimizeMode.Balanced => L("均衡", "Balanced"),
        OptimizeMode.Quality => L("极品", "Quality"),
        OptimizeMode.Profit => L("收益", "Profit"),
        OptimizeMode.Vanilla => L("原版", "Vanilla"),
        _ => mode.ToString()
    };

    public static string ShortModeName(OptimizeMode mode) => mode switch
    {
        OptimizeMode.Economy => L("省", "Econ"),
        OptimizeMode.Balanced => L("衡", "Bal"),
        OptimizeMode.Quality => L("质", "Qual"),
        OptimizeMode.Profit => L("利", "Profit"),
        OptimizeMode.Vanilla => L("原", "Van"),
        _ => mode.ToString()
    };

    public static string SortModeName(string? sortMode) => ModConfig.NormalizeSortMode(sortMode) switch
    {
        "most_stock" => L("存货最多", "Most Stock"),
        "closest" => L("最近路程", "Closest"),
        "fastest" => L("最快到手", "Fastest"),
        "easiest" => L("最省心", "Easiest"),
        _ => L("最省灵石", "Cheapest")
    };

    public static string QualityName(IContentCatalog content, int quality)
    {
        if (quality == -1) return L("废品", "Waste");
        if (quality == 0) return L("不限", "Any");
        if (quality >= 1 && quality <= 4)
        {
            return T(content.ItemQuality.NameOf(quality));
        }
        return quality.ToString();
    }

    public static string StatName(string? stat)
    {
        if (string.IsNullOrEmpty(stat)) return string.Empty;
        return stat switch
        {
            "vitality" => L("气血", "Vitality"),
            "attack" => L("攻击", "Attack"),
            "spell" => L("道法", "Spell"),
            "spirit" => L("念力", "Spirit"),
            "focus" => L("专注", "Focus"),
            "swiftness" => L("身法", "Swiftness"),
            "crit" => L("会心", "Crit"),
            "crit_damage" => L("会伤", "Crit Dmg"),
            "lifesteal" => L("吸血", "Lifesteal"),
            "body_defense" => L("护体", "Body Def"),
            "spell_defense" => L("法抗", "Spell Def"),
            "status_resist" => L("抗性", "Resist"),
            _ => stat
        };
    }

    public sealed class LedgerBuilder
    {
        private readonly List<string> _lines = new();
        private readonly int _maxRows;
        private int _rowCount;
        private string? _tail;

        public LedgerBuilder(int maxRows = 16)
        {
            _maxRows = maxRows;
        }

        public bool HasRows => _rowCount > 0;

        public void Group(string title) => _lines.Add(TooltipLedger.Group(title));

        public void Row(TooltipLedger.Tone tone, string label, string value)
        {
            if (_rowCount >= _maxRows)
            {
                return;
            }
            _lines.Add(TooltipLedger.Row(tone, new[] { label, value }));
            _rowCount++;
        }

        public void Tail(string note) => _tail = note;

        public string Build()
        {
            if (_lines.Count == 0 && string.IsNullOrEmpty(_tail))
            {
                return string.Empty;
            }
            var parts = new List<string>();
            if (_lines.Count > 0)
            {
                parts.Add(string.Join("\n", _lines));
            }
            if (!string.IsNullOrEmpty(_tail))
            {
                parts.Add(_tail);
            }
            return string.Join("\n", parts);
        }
    }
}
