using System;
using System.Globalization;
using System.IO;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Legacy;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Catch;
using osu.Game.Rulesets.Mania;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Taiko;

namespace osu.Desktop.RenderEngine
{
    /// <summary>
    /// Быстрый headless-режим расчёта официальной звёздности (Star Rating) из .osu с учётом модов и режима.
    /// Выполняется до создания окна, аудио и базы Realm.
    /// </summary>
    internal static class DifficultyProbe
    {
        public static bool TryRun(string[] args)
        {
            string? osuPath = getArg(args, "--calc-sr=");
            if (string.IsNullOrWhiteSpace(osuPath))
                return false;

            try
            {
                if (!File.Exists(osuPath))
                    return true;

                int mode = getInt(args, "--calc-mode=", 0);
                uint modsMask = getUInt(args, "--calc-mods=", 0);
                string? outPath = getArg(args, "--calc-sr-out=");

                var working = new FlatWorkingBeatmap(osuPath);
                Ruleset ruleset = mode switch
                {
                    1 => new TaikoRuleset(),
                    2 => new CatchRuleset(),
                    3 => new ManiaRuleset(),
                    _ => new OsuRuleset(),
                };

                Mod[] mods = ruleset.ConvertFromLegacyMods((LegacyMods)modsMask).ToArray();
                var calculator = ruleset.CreateDifficultyCalculator(working);
                var attributes = calculator.Calculate(mods);

                string srText = attributes.StarRating.ToString("F4", CultureInfo.InvariantCulture);

                if (!string.IsNullOrWhiteSpace(outPath))
                    File.WriteAllText(outPath, srText);

                Console.WriteLine(srText);
            }
            catch
            {
            }

            return true;
        }

        private static string? getArg(string[] args, string prefix)
            => args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))
                   ?.Substring(prefix.Length)
                   .Trim('"');

        private static int getInt(string[] args, string prefix, int fallback)
        {
            string? raw = getArg(args, prefix);
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
        }

        private static uint getUInt(string[] args, string prefix, uint fallback)
        {
            string? raw = getArg(args, prefix);
            return uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint v) ? v : fallback;
        }
    }
}
