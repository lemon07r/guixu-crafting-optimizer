using System;
using System.Reflection;
using Godot;
using HarmonyLib;

namespace CraftingOptimizer;

internal static class PatchUtil
{
    public static AccessTools.FieldRef<TInstance, TField>? SafeFieldRef<TInstance, TField>(string fieldName)
    {
        try
        {
            FieldInfo? f = AccessTools.Field(typeof(TInstance), fieldName);
            if (f == null)
            {
                Console.WriteLine($"GUIXU_CRAFTING_OPT_MISSING_FIELD: {typeof(TInstance).Name}.{fieldName}");
                return null;
            }
            return AccessTools.FieldRefAccess<TInstance, TField>(fieldName);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GUIXU_CRAFTING_OPT_FIELDREF_ERR ({typeof(TInstance).Name}.{fieldName}): {ex.Message}");
            return null;
        }
    }

    public static bool TryPatch(Harmony harmony, MethodBase? target, Type patchType, string? prefix = null, string? postfix = null, string? finalizer = null)
    {
        if (target == null)
        {
            Console.WriteLine($"GUIXU_CRAFTING_OPT_MISSING_METHOD: {patchType.Name}.{prefix ?? postfix ?? finalizer}");
            return false;
        }
        try
        {
            HarmonyMethod? pre = prefix != null ? new HarmonyMethod(AccessTools.Method(patchType, prefix)) : null;
            HarmonyMethod? post = postfix != null ? new HarmonyMethod(AccessTools.Method(patchType, postfix)) : null;
            HarmonyMethod? fin = finalizer != null ? new HarmonyMethod(AccessTools.Method(patchType, finalizer)) : null;
            harmony.Patch(target, prefix: pre, postfix: post, finalizer: fin);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GUIXU_CRAFTING_OPT_PATCH_ERR ({target.DeclaringType?.Name}.{target.Name}): {ex.Message}");
            return false;
        }
    }

    public static void SetTooltip(Control control, string title, string text)
    {
        if (!GodotObject.IsInstanceValid(control) || string.IsNullOrEmpty(text))
        {
            return;
        }
        control.TooltipText = text;
        if (!string.IsNullOrEmpty(title))
        {
            control.SetMeta("tooltip_title", title);
        }
    }

    public static T? FindByName<T>(Node root, string name) where T : Node
    {
        if (root is T match && root.Name == name)
        {
            return match;
        }
        foreach (Node child in root.GetChildren())
        {
            T? found = FindByName<T>(child, name);
            if (found != null)
            {
                return found;
            }
        }
        return null;
    }
}
