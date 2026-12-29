using System;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>
/// One modification of the game that is switched on and off on its own. Off means that it has no patches and has
/// put back everything it changed. Features only know what is in Common, never each other.
/// </summary>
internal sealed class Feature(ConfigEntry<bool> setting, Action<Feature> install, Action uninstall)
{
    // Section and key as in the config file, so that a line in the log leads to its setting.
    private readonly ConfigDefinition name = setting.Definition;
    private bool wasWanted;

    public static string Id { get; private set; }
    public static ManualLogSource Log { get; private set; }

    public Harmony Harmony { get; } = new($"{Id}.{setting.Definition}");
    public bool On { get; private set; }
    /// <summary>Why it is off although it should be on. Switching it off and on tries again.</summary>
    public string Problem { get; private set; }
    public bool Works => On && Problem == null;

    public static void Configure(string id, ManualLogSource logger) => (Id, Log) = (id, logger);

    /// <summary>Follows the settings. Not while a frame is being rendered. Returns whether it was switched.</summary>
    public bool Update(bool allowed)
    {
        bool wasOn = On;
        bool want = allowed && setting.Value;
        if (want != wasWanted)
        {
            wasWanted = want;
            Problem = null;
            if (want)
                Start();
            else if (On)
                Stop();
        }
        else if (On && Problem != null)
            Stop();
        return On != wasOn;
    }

    /// <summary>Ends it from anywhere, and leaves all others alone. The patches go before the next frame.</summary>
    public void Fail(string reason)
    {
        if (Problem != null)
            return;
        Problem = reason;
        Log.LogError($"{name} failed and is off, the game does it itself: {reason}");
    }

    private void Start()
    {
        On = true;
        try
        {
            install(this);
            Log.LogInfo($"{name}: on");
        }
        catch (Exception exception)
        {
            Fail(exception.ToString());
            Stop();
        }
    }

    private void Stop()
    {
        On = false;
        try
        {
            uninstall();
        }
        catch (Exception exception)
        {
            Log.LogError(exception);
        }
        finally
        {
            Harmony.UnpatchSelf();
        }
        Log.LogInfo($"{name}: off");
    }
}
