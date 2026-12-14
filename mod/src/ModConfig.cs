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

    public static ModConfig Load(string modRoot)
    {
        ConfigPath = Path.Combine(modRoot, "config.json");
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                ModConfig? loaded = JsonSerializer.Deserialize<ModConfig>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.ProtectedItemIds ??= new List<string>();
                    loaded.ReserveMinStock = Math.Clamp(loaded.ReserveMinStock, 0, 99);
                    Current = loaded;
                    return Current;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_CONFIG_LOAD_ERR: " + ex.Message);
        }
        Current = new ModConfig();
        return Current;
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(ConfigPath))
        {
            return;
        }
        try
        {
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
