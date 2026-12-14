using System;
using System.Collections.Generic;
using Xgame.Application.Contracts;
using Xgame.Domain.Content;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

public static class UiTextHelper
{
    public static bool ForceEnglish { get; set; }
    public static bool DisableGodotIcalls { get; set; }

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
            return zhText;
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
        OptimizeMode.Vanilla => L("原版", "Vanilla"),
        _ => mode.ToString()
    };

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
