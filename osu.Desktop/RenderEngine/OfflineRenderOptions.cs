using System;
using System.Globalization;
using System.Linq;

namespace osu.Desktop.RenderEngine
{
    internal sealed class OfflineRenderOptions
    {
        public string OutputPath { get; init; } = string.Empty;
        public int Fps { get; init; } = 60;
        public int Width { get; init; } = 1280;
        public int Height { get; init; } = 720;
        public string Encoder { get; init; } = "auto";
        public int Crf { get; init; } = 20;
        public int VideoBitrateKbps { get; init; } // 0 = CRF/CQ режим

        public static OfflineRenderOptions? TryParse(string[] args)
        {
            string? output = getArg(args, "--offline-output=");
            if (string.IsNullOrWhiteSpace(output))
                return null;

            return new OfflineRenderOptions
            {
                OutputPath = output,
                Fps = Math.Clamp(getInt(args, "--offline-fps=", 60), 24, 240),
                Width = Math.Clamp(getInt(args, "--offline-width=", 1280), 320, 3840) & ~1,
                Height = Math.Clamp(getInt(args, "--offline-height=", 720), 240, 2160) & ~1,
                Encoder = (getArg(args, "--offline-encoder=") ?? "auto").ToLowerInvariant(),
                Crf = Math.Clamp(getInt(args, "--offline-crf=", 20), 14, 35),
                VideoBitrateKbps = Math.Max(0, getInt(args, "--offline-vbitrate=", 0)),
            };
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
    }
}
