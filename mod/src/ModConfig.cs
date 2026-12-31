using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CraftingOptimizer;

public enum OptimizeMode
{
    Economy,
    Balanced,
    Quality,
    Profit,
    Vanilla
}

public sealed class ModConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static ModConfig Current { get; private set; } = new();
    public static string? ConfigPath { get; private set; }

    public bool Enabled { get; set; } = true;
    public string Hotkey { get; set; } = "F6";
    public OptimizeMode Mode { get; set; } = OptimizeMode.Balanced;
    public bool ReplaceVanillaFill { get; set; } = true;
    public bool ProtectWonders { get; set; } = true;
    public bool ProtectRareInEconomy { get; set; } = true;
    public bool AllowOptionalWondersInQuality { get; set; } = false;
    public int ReserveMinStock { get; set; } = 0;
    public List<string> ProtectedItemIds { get; set; } = new();
    public bool RevealUndiscoveredSources { get; set; } = false;
    public bool ShowPreviews { get; set; } = true;

    // v2.0.0 settings (backwards compatible)
    public int MinQualityTarget { get; set; } = 0; // 0 = any, 1=Low, 2=Mid, 3=High, 4=Top
    public int MinQualityChancePct { get; set; } = 100; // 1..100
    public bool FullTrayReoptimize { get; set; } = false;
    public bool StrictTargets { get; set; } = false;
    public string SourcingSortMode { get; set; } = "cheapest"; // cheapest, most_stock, closest, fastest, easiest
    public Dictionary<string, int> PerItemReserves { get; set; } = new(StringComparer.Ordinal);
    public bool ShowProfitEstimate { get; set; } = true;
    public bool ShowMaterialUses { get; set; } = true;
    public bool ShowPlacedPreviewCard { get; set; } = true;
    public bool EnableHoveredItemSourceHotkey { get; set; } = true;
    public string SourceHotkey { get; set; } = "F9";

    public static ModConfig Load(string modRoot)
    {
        ConfigPath = Path.Combine(modRoot, "config.json");
        _unreadable = false;
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                ModConfig? loaded = JsonSerializer.Deserialize<ModConfig>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.ProtectedItemIds ??= new List<string>();
                    loaded.PerItemReserves = loaded.PerItemReserves != null
                        ? new Dictionary<string, int>(loaded.PerItemReserves, StringComparer.Ordinal)
                        : new Dictionary<string, int>(StringComparer.Ordinal);
                    loaded.ReserveMinStock = Math.Clamp(loaded.ReserveMinStock, 0, 99);
                    loaded.MinQualityTarget = Math.Clamp(loaded.MinQualityTarget, 0, 4);
                    loaded.MinQualityChancePct = Math.Clamp(loaded.MinQualityChancePct, 1, 100);
                    loaded.SourcingSortMode = NormalizeSortMode(loaded.SourcingSortMode);
                    Current = loaded;
                    return Current;
                }
                throw new System.Text.Json.JsonException("config.json is empty");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_CONFIG_LOAD_ERR: " + ex.Message);
            _unreadable = true;
        }
        Current = new ModConfig();
        return Current;
    }

    private static bool _unreadable;

    // An unreadable config.json is never overwritten until a copy exists for the player to repair.
    private static bool KeepUnreadable()
    {
        if (!_unreadable) return true;
        try
        {
            File.Copy(ConfigPath!, ConfigPath + ".bad", overwrite: true);
            _unreadable = false;
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_CONFIG_BACKUP_ERR: " + ex.Message);
            return false;
        }
    }

    public static string NormalizeSortMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "most_stock" => "most_stock",
        "moststock" => "most_stock",
        "bulk" => "most_stock",
        "closest" => "closest",
        "fastest" => "fastest",
        "easiest" => "easiest",
        _ => "cheapest"
    };

    public int GetReserveFor(string itemId)
    {
        if (!string.IsNullOrEmpty(itemId) && PerItemReserves.TryGetValue(itemId, out int custom))
        {
            return Math.Clamp(custom, 0, 999);
        }
        return Math.Clamp(ReserveMinStock, 0, 999);
    }

    public void SetReserveFor(string itemId, int qty)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        qty = Math.Clamp(qty, 0, 999);
        if (qty == ReserveMinStock)
        {
            PerItemReserves.Remove(itemId);
        }
        else
        {
            PerItemReserves[itemId] = qty;
        }
        Save();
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(ConfigPath))
        {
            return;
        }
        try
        {
            if (!KeepUnreadable()) return;
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_CONFIG_SAVE_ERR: " + ex.Message);
        }
    }

    public bool IsProtected(string itemId) =>
        ProtectedItemIds.Contains(itemId, StringComparer.Ordinal);

    public void ToggleProtected(string itemId)
    {
        int idx = ProtectedItemIds.FindIndex(id => string.Equals(id, itemId, StringComparison.Ordinal));
        if (idx >= 0)
        {
            ProtectedItemIds.RemoveAt(idx);
        }
        else
        {
            ProtectedItemIds.Add(itemId);
        }
        Save();
    }
}
