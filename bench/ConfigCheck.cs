using System;
using System.IO;
using CraftingOptimizer;

namespace GuixuBench;

internal static class ConfigCheck
{
    // A damaged config.json must survive the next save, either as config.json.bad or, if that copy fails, in place.
    public static string? Run()
    {
        string dir = Directory.CreateTempSubdirectory("guixu-config-").FullName;
        string file = Path.Combine(dir, "config.json"), bad = file + ".bad";
        try
        {
            foreach (string damaged in new[] { "{ broken", "null" })
            {
                File.WriteAllText(file, damaged);
                ModConfig.Load(dir);
                ModConfig.Current.Save();
                if (!File.Exists(bad) || File.ReadAllText(bad) != damaged) return $"'{damaged}' was not kept as config.json.bad";
                if (File.ReadAllText(file) == damaged) return $"settings could not be saved after '{damaged}'";
                File.Delete(bad);
            }
            Directory.CreateDirectory(bad);
            File.WriteAllText(file, "{ broken");
            ModConfig.Load(dir);
            ModConfig.Current.Save();
            return File.ReadAllText(file) == "{ broken" ? null : "damaged config.json was overwritten without a backup";
        }
        finally
        {
            ModConfig.Load(Directory.CreateDirectory(Path.Combine(dir, "none")).FullName);
            Directory.Delete(dir, recursive: true);
        }
    }
}
