using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xgame.Infrastructure.Modding;

namespace GuixuBench;

// Kept identical in all three mod repos. Loads the given mods through the game's own ModCode.Load.
internal static class LoaderCheck
{
    private static readonly Regex Trouble = new("^GUIXU_[A-Z_]*(DISABLED|SKIPPED|MISSING|ERR)", RegexOptions.CultureInvariant);

    public static bool Run(IReadOnlyList<string> modDirs, string gameDir, out AssemblyLoadContext context)
    {
        string gameBin = Environment.GetEnvironmentVariable("GUIXU_GAME_BIN") is { Length: > 0 } custom
            ? custom
            : Path.Combine(gameDir, "data_Xgame_windows_x86_64");
        context = new AssemblyLoadContext("ModVerify", isCollectible: true);

        var failures = new List<string>();
        string liveDll = Path.Combine(gameBin, "Xgame.Application.dll");
        string benchDll = Path.Combine(AppContext.BaseDirectory, "Xgame.Application.dll");
        if (!File.ReadAllBytes(liveDll).AsSpan().SequenceEqual(File.ReadAllBytes(benchDll)))
        {
            failures.Add($"bench was built against different game DLLs than {gameBin}; rebuild it");
        }

        var mods = modDirs.Select(dir => Path.GetFullPath(dir))
            .Select(dir => new InstalledMod(ModManifest.Parse(File.ReadAllText(Path.Combine(dir, "mod.json"))), dir))
            .ToList();
        TextWriter console = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        ModCode.Result result;
        try
        {
            result = ModCode.Load(mods, context, gameFolder: gameBin);
        }
        finally
        {
            Console.SetOut(console);
        }

        string log = captured.ToString();
        Console.Write(log);
        failures.AddRange(result.Problems.Select(p => $"[{p.Code}] {p.ModId} {p.File}: {p.Message}"));
        failures.AddRange(log.Split('\n').Where(line => Trouble.IsMatch(line)).Select(line => line.Trim()));
        foreach (var mod in mods)
        {
            if (!result.Loaded.Contains(mod.Id))
            {
                failures.Add($"{mod.Id} did not load");
            }
            if (!Regex.IsMatch(log, "_READY: " + Regex.Escape(mod.Id) + "\\s"))
            {
                failures.Add($"{mod.Id} did not report READY");
            }
        }

        foreach (string failure in failures)
        {
            Console.Error.WriteLine("FAIL: " + failure);
        }
        Console.WriteLine($"{(failures.Count == 0 ? "PASS" : "FAILED")}: loader on game {GameVersion(gameBin)}, " +
            $"mods=[{string.Join(", ", mods.Select(m => $"{m.Id} {m.Manifest.Version}"))}], failures={failures.Count}");
        return failures.Count == 0;
    }

    private static string GameVersion(string gameBin)
    {
        using var deps = JsonDocument.Parse(File.ReadAllText(Path.Combine(gameBin, "Xgame.deps.json")));
        return deps.RootElement.GetProperty("libraries").EnumerateObject()
            .Select(p => p.Name).First(name => name.StartsWith("Xgame/", StringComparison.Ordinal))["Xgame/".Length..];
    }
}
