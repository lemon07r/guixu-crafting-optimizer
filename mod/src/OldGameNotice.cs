using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Godot;
using HarmonyLib;
using Xgame.GodotPresentation.Bootstrap;

namespace GuixuModShared;

// Same file in all three mods. While the running game is older than this mod's gameVersion in mod.json, the main menu
// shows which mods want a newer game and how to switch branch. Once the game catches up it does nothing.
internal static class OldGameNotice
{
    private const string NodeName = "GuixuOldGameNotice";
    private static string _line = "";
    private static string _lineEn = "";
    private static string _game = "";

    public static void Install(Harmony harmony, string modFolder)
    {
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(modFolder, "mod.json")));
            string Field(string name) => manifest.RootElement.GetProperty(name).GetString() ?? "";
            Version? game = typeof(GameBootstrap).Assembly.GetName().Version;
            if (!IsOlder(game, Field("gameVersion")))
            {
                return;
            }
            _game = game!.ToString(3);
            _line = $"· {Field("name")}（{Field("gameVersion")}）";
            _lineEn = $"· {Field("nameEn")} ({Field("gameVersion")})";
            MethodInfo? ready = AccessTools.Method(
                typeof(GameBootstrap).Assembly.GetType("Xgame.GodotPresentation.Screens.MainMenuScreen"), "_Ready");
            harmony.Patch(ready, postfix: new HarmonyMethod(typeof(OldGameNotice), nameof(AfterMenuReady)));
            Console.WriteLine($"GUIXU_OLD_GAME: game {_game} {_lineEn}");
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_OLD_GAME_NOTICE_SKIPPED: " + ex.Message);
        }
    }

    // 1.0.0 is what .NET stamps on a build without a version, so it says nothing about the game.
    internal static bool IsOlder(Version? game, string modGameVersion) =>
        game is { Build: >= 0 } && game != new Version(1, 0, 0, 0)
        && Version.TryParse(modGameVersion, out Version? wanted) && wanted.Build >= 0
        && new Version(game.Major, game.Minor, game.Build) < new Version(wanted.Major, wanted.Minor, wanted.Build);

    private static void AfterMenuReady(Control __instance)
    {
        try
        {
            bool english = TranslationServer.GetLocale().StartsWith("en", StringComparison.OrdinalIgnoreCase);
            string line = english ? _lineEn : _line;
            // The mods share one note: the first creates it, the others add their line.
            if (__instance.GetNodeOrNull<Label>(NodeName) is { } existing)
            {
                int end = existing.Text.LastIndexOf('\n');
                existing.Text = existing.Text.Insert(end, "\n" + line);
                return;
            }
            var label = new Label
            {
                Name = NodeName,
                Text = english
                    ? $"Your game ({_game}) is older than these mods are made for:\n{line}\nIf something breaks: 1) copy your entire save folder, including hidden files, somewhere safe; 2) Steam Library → right-click the game → Properties → Betas → bugbeta. Once a save is written by 2.3.0 or later, older versions can't open it."
                    : $"当前游戏版本 {_game} 较旧，以下模组按更新的版本制作：\n{line}\n如遇异常：① 先把整个存档文件夹（含隐藏文件）复制到别处备份；② Steam 库 → 右键游戏 → 属性 → 测试版 → bugbeta。存档一旦由 2.3.0 或更新版本保存，旧版本就无法再打开。",
                MouseFilter = Control.MouseFilterEnum.Ignore,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                AnchorLeft = 0.32f,
                AnchorRight = 0.78f,
                AnchorTop = 0.97f,
                AnchorBottom = 0.97f,
                GrowVertical = Control.GrowDirection.Begin
            };
            // Sized from the screen because the game's canvas is larger than the window.
            float unit = __instance.GetViewportRect().Size.Y / 1080f;
            var back = new StyleBoxFlat { BgColor = new Color(0f, 0f, 0f, 0.75f) };
            back.SetContentMarginAll(12f * unit);
            label.AddThemeStyleboxOverride("normal", back);
            label.AddThemeFontSizeOverride("font_size", (int)(18f * unit));
            label.AddThemeColorOverride("font_color", new Color(1f, 0.82f, 0.45f));
            __instance.AddChild(label);
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_OLD_GAME_NOTICE_ERR: " + ex.Message);
        }
    }
}
