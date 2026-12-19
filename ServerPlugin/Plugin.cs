using System;
using System.Threading;
using HarmonyLib;
using Sandbox.Game;
using Shared.Logging;
using VRage.Plugins;
// Define assembly version when compiled by Magnetar
#if !LOCAL_BUILD
using System.Reflection;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

#endif

namespace ServerPlugin;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin
{
    private const string Name = "PlanetServerFixes";

    // Where server owners report problems
    private const string Issues = "https://github.com/lolimoddings/PlanetServerFixes/issues";

    private static readonly PluginLogger Log = new(Name);

    public void Init(object gameInstance)
    {
        Log.Info("Loading");
        try
        {
            new Harmony(Name).PatchAll(typeof(Plugin).Assembly);
        }
        catch (Exception e)
        {
            StopServer(e);
        }

        Log.Debug("Successfully loaded");
    }

    public void Update()
    {
    }

    public void Dispose()
    {
        // Do NOT call harmony.UnpatchAll() here! It may break other plugins.
    }

    // DO NOT REMOVE: the server must never load the world without the patches. Magnetar logs a failing Init, drops the
    // plugin and loads the world anyway, without the patches or with those PatchAll made before it failed, and large
    // planets of the world get damaged in its saves. An unhandled exception takes Magnetar's fatal path instead (logs
    // flushed, the failure reported), and Init never returns: should the process outlive the exception, the server hangs
    // before the world loads.
    private static void StopServer(Exception error)
    {
        // Not a game crash to report to Keen: without the report the summary stays the last error line of the log
        MyPerGameSettings.SendLogToKeen = false;
        new Thread(() => throw new StopException(StopText(error))).Start();
        Thread.Sleep(Timeout.Infinite);
    }

    // What server owners see. Quasar's status shows the last log line naming an error, so the text starts and ends with
    // the summary and holds the patching error inside: the game logs an inner exception after the outer one.
    private static string StopText(Exception error) => $"""
        PlanetServerFixes failed to patch the game and stopped the server on purpose, before loading the world.
        Usually a Space Engineers update or another plugin changed the game code it patches.

        The world was not loaded, nothing in it has been damaged. Restarting does not help: this happens again on every start until the cause is fixed.

        This world must not run without PlanetServerFixes. Without it, large planets get damaged while the world runs, and the damage goes into the saves:
        - Planets over 1049 km outer diameter (936 km for EarthLike) lose most of their terrain after a restart once dug into.
        - Planets over 524 km (468 km) lose all their digging, or break, after a ship crash or a voxel hand at one corner of their bounding box.

        Do NOT:
        - Remove or disable PlanetServerFixes to get the server running again: the world then runs without it, which is exactly what damages it.
        - Change PlanetServerFixes to skip this stop, for the same reason.
        - Load this world anywhere else without a working PlanetServerFixes, not on another server, not in single player.

        Do:
        - Report this right away, with this log, at {Issues}
        - Or fix the failing patch yourself, the source is in that repository.
        - If you added or updated another plugin just before this started, it may change the same game code: remove that plugin, not this one.

        The error, for the author:
        {error}

        PlanetServerFixes failed to patch the game and stopped the server. Do NOT remove or disable it, that damages large planets in the save: report it at {Issues} or fix it, see above.
        """;

    // Logged as its text alone: no stack trace after the summary
    private sealed class StopException(string message) : Exception(message)
    {
        public override string ToString() => Message;
    }
}
