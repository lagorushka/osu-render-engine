// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Runtime.Versioning;
using osu.Desktop.LegacyIpc;
using osu.Desktop.RenderEngine;
using osu.Desktop.Windows;
using osu.Framework;
using osu.Framework.Development;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game;
using osu.Game.IPC;
using osu.Game.Tournament;
using SDL;
using Velopack;

namespace osu.Desktop
{
    public static class Program
    {
#if DEBUG
        private const string base_game_name = @"osu-development";
#else
        private const string base_game_name = @"osu";
#endif

        private static LegacyTcpIpcProvider? legacyIpc;

        private static bool isFirstRun;

        [STAThread]
        public static void Main(string[] args)
        {
            if (DifficultyProbe.TryRun(args))
                return;

            // IMPORTANT DON'T IGNORE: For general sanity, velopack's setup needs to run before anything else.
            // This has bitten us in the rear before (bricked updater), and although the underlying issue from
            // last time has been fixed, let's not tempt fate.
            setupVelopack(args);

            if (OperatingSystem.IsWindows())
            {
                var windowsVersion = Environment.OSVersion.Version;

                // While .NET 8 only supports Windows 10 and above, running on Windows 7/8.1 may still work. We are limited by realm currently, as they choose to only support 8.1 and higher.
                // See https://www.mongodb.com/docs/realm/sdk/dotnet/compatibility/
                if (windowsVersion.Major < 6 || (windowsVersion.Major == 6 && windowsVersion.Minor <= 2))
                {
                    unsafe
                    {
                        // If users running in compatibility mode becomes more of a common thing, we may want to provide better guidance or even consider
                        // disabling it ourselves.
                        // We could also better detect compatibility mode if required:
                        // https://stackoverflow.com/questions/10744651/how-i-can-detect-if-my-application-is-running-under-compatibility-mode#comment58183249_10744730
                        SDL3.SDL_ShowSimpleMessageBox(SDL_MessageBoxFlags.SDL_MESSAGEBOX_ERROR,
                            "Your operating system is too old to run osu!"u8,
                            "This version of osu! requires at least Windows 8.1 to run.\n"u8
                            + "Please upgrade your operating system or consider using an older version of osu!.\n\n"u8
                            + "If you are running a newer version of windows, please check you don't have \"Compatibility mode\" turned on for osu!"u8, null);
                        return;
                    }
                }
            }

            // NVIDIA profiles are based on the executable name of a process.
            // Lazer and stable share the same executable name.
            // Stable sets this setting to "Off", which may not be what we want, so let's force it back to the default "Auto" on startup.
            if (OperatingSystem.IsWindows())
                NVAPI.ThreadedOptimisations = NvThreadControlSetting.OGL_THREAD_CONTROL_DEFAULT;

            // This is a safe default. Localised usages should specify lower values as required.
            AppDomain.CurrentDomain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", TimeSpan.FromMilliseconds(1000));

            // Back up the cwd before DesktopGameHost changes it
            string cwd = Environment.CurrentDirectory;

            string gameName = base_game_name;
            bool tournamentClient = false;
            bool renderClient = false;
            string? profileName = null;

            foreach (string arg in args)
            {
                int eqIndex = arg.IndexOf('=');
                string key = eqIndex >= 0 ? arg.Substring(0, eqIndex) : arg;
                string val = eqIndex >= 0 ? arg.Substring(eqIndex + 1).Trim('"') : string.Empty;

                switch (key)
                {
                    case "--tournament":
                        tournamentClient = true;
                        break;

                    case "--render-client":
                    case "--auto-replay":
                        renderClient = true;
                        break;

                    case "--profile-name":
                        if (!string.IsNullOrWhiteSpace(val))
                            profileName = val;
                        break;

                    case "--debug-client-id":
                        if (!DebugUtils.IsDebugBuild)
                            throw new InvalidOperationException("Cannot use this argument in a non-debug build.");

                        if (!int.TryParse(val, out int clientID))
                            throw new ArgumentException("Provided client ID must be an integer.");

                        gameName = $"{base_game_name}-{clientID}";
                        break;
                }
            }

            OfflineRenderOptions? offlineOptions = OfflineRenderOptions.TryParse(args);
            if (offlineOptions != null)
                renderClient = true;

            if (renderClient)
            {
                gameName = !string.IsNullOrWhiteSpace(profileName) ? profileName : $"{base_game_name}-bot-render";
                bool autoReplay = Array.Exists(args, a => a.StartsWith("--auto-replay=", StringComparison.Ordinal));
                int targetW = offlineOptions?.Width ?? 1280;
                int targetH = offlineOptions?.Height ?? 720;
                ensureRenderClientConfig(gameName, autoReplay, targetW, targetH);
            }

            var hostOptions = new HostOptions
            {
                IPCPipeName = (!tournamentClient && !renderClient) ? OsuGame.IPC_PIPE_NAME : null,
                FriendlyGameName = renderClient ? $"{OsuGameBase.GAME_NAME} (Render Client)" : OsuGameBase.GAME_NAME,
            };

            using (DesktopGameHost host = offlineOptions != null && OperatingSystem.IsWindows()
                       ? new OfflineRenderGameHost(gameName, hostOptions, offlineOptions)
                       : Host.GetSuitableDesktopHost(gameName, hostOptions))
            {
                if (!host.IsPrimaryInstance)
                {
                    if (!renderClient && trySendIPCMessage(host, cwd, args))
                        return;

                    // we want to allow multiple instances to be started when in debug or isolated render client mode.
                    if (!DebugUtils.IsDebugBuild && !renderClient)
                    {
                        Logger.Log(@"osu! does not support multiple running instances.", LoggingTarget.Runtime, LogLevel.Error);
                        return;
                    }
                }

                if (host.IsPrimaryInstance && !renderClient && !tournamentClient)
                {
                    try
                    {
                        Logger.Log("Starting legacy IPC provider...");
                        legacyIpc = new LegacyTcpIpcProvider();
                        legacyIpc.Bind();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "Failed to start legacy IPC provider");
                    }
                }

                if (tournamentClient)
                    host.Run(new TournamentGame());
                else
                {
                    host.Run(new OsuGameDesktop(args)
                    {
                        IsFirstRun = isFirstRun,
                        EnableWebSocketServer = Environment.GetEnvironmentVariable("OSU_WEBSOCKET_SERVER") == "1",
                    });
                }
            }
        }

        private static void ensureRenderClientConfig(string gameName, bool forceWindowed, int width, int height)
        {
            if (!OperatingSystem.IsWindows())
                return;

            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), gameName);
                Directory.CreateDirectory(dir);
                string configPath = Path.Combine(dir, "framework.ini");

                var desired = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Renderer"] = "OpenGL",
                };

                if (forceWindowed)
                {
                    desired["WindowMode"] = "Windowed";
                    desired["WindowedSize"] = $"{width}x{height}";
                }

                var lines = File.Exists(configPath)
                    ? new System.Collections.Generic.List<string>(File.ReadAllLines(configPath))
                    : new System.Collections.Generic.List<string>();

                var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool changed = !File.Exists(configPath);

                for (int i = 0; i < lines.Count; i++)
                {
                    int eq = lines[i].IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = lines[i].Substring(0, eq).Trim();
                    if (desired.TryGetValue(key, out string? wantedVal))
                    {
                        seen.Add(key);
                        string currentVal = lines[i].Substring(eq + 1).Trim();
                        if (!string.Equals(currentVal, wantedVal, StringComparison.OrdinalIgnoreCase))
                        {
                            lines[i] = $"{key} = {wantedVal}";
                            changed = true;
                        }
                    }
                }

                foreach (var kv in desired)
                {
                    if (!seen.Contains(kv.Key))
                    {
                        lines.Add($"{kv.Key} = {kv.Value}");
                        changed = true;
                    }
                }

                if (changed)
                    File.WriteAllLines(configPath, lines);
            }
            catch
            {
            }
        }

        private static bool trySendIPCMessage(IIpcHost host, string cwd, string[] args)
        {
            if (args.Length == 1 && args[0].StartsWith(OsuGameBase.OSU_PROTOCOL, StringComparison.Ordinal))
            {
                var osuSchemeLinkHandler = new OsuSchemeLinkIPCChannel(host);
                if (!osuSchemeLinkHandler.HandleLinkAsync(args[0]).Wait(3000))
                    throw new IPCTimeoutException(osuSchemeLinkHandler.GetType());

                return true;
            }

            if (args.Length > 0 && args[0].Contains('.')) // easy way to check for a file import in args
            {
                var importer = new ArchiveImportIPCChannel(host);

                foreach (string file in args)
                {
                    Console.WriteLine(@"Importing {0}", file);
                    if (!importer.ImportAsync(Path.GetFullPath(file, cwd)).Wait(3000))
                        throw new IPCTimeoutException(importer.GetType());
                }

                return true;
            }

            return false;
        }

        private static void setupVelopack(string[] args)
        {
            // Arguments being present indicate the user is either starting the game in a special (aka tournament) mode,
            // or is running with pending imports via file association or otherwise.
            //
            // In both these scenarios, we'd hope the game does not attempt to update.
            //
            // Special consideration for velopack startup arguments, which must be handled during update.
            // See https://docs.velopack.io/integrating/hooks#command-line-hooks.
            if (args.Length > 0 && !args[0].StartsWith("--velo", StringComparison.Ordinal))
            {
                Logger.Log("Handling arguments, skipping velopack setup.");
                return;
            }

            if (OsuGameDesktop.IsPackageManaged)
            {
                Logger.Log("Updates are being managed by an external provider. Skipping Velopack setup.");
                return;
            }

            var app = VelopackApp.Build();

            app.OnFirstRun(_ => isFirstRun = true);

            if (OperatingSystem.IsWindows())
                configureWindows(app);

            app.Run();
        }

        [SupportedOSPlatform("windows")]
        private static void configureWindows(VelopackApp app)
        {
            app.OnFirstRun(_ => WindowsAssociationManager.InstallAssociations());
            app.OnAfterUpdateFastCallback(_ => WindowsAssociationManager.UpdateAssociations());
            app.OnBeforeUninstallFastCallback(_ => WindowsAssociationManager.UninstallAssociations());
        }
    }
}
