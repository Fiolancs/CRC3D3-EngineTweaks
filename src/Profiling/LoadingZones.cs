using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using CRC;
using CRC3D3_EngineTweaks.Common;
using CrcMove;
using HarmonyLib;
using UnityEngine;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace CRC3D3_EngineTweaks.Profiling;

/// <summary>
/// Shows in Tracy how long the game loads: when it starts, a scene, the map, and another time of the day. That takes many frames, and
/// what begins in a frame has to end in it, so these are in a row of their own: a thread that does nothing else.
/// </summary>
internal static class LoadingZones
{
    private const string Startup = "CRC3D3.Loading.Startup";
    private static Row row;

    public static void Install(Harmony harmony)
    {
        if (!DebugTools.HasTracy)
            return;
        row = new Row("Loading");
        row.Begin(Startup);
        Patch(typeof(SceneFirst), "OnSetUpCheck", postfix: nameof(AfterStartup));
        Patch(typeof(SceneNavigator), nameof(SceneNavigator.LoadSceneAsync), prefix: nameof(BeforeScene), finalizer: nameof(AfterScene));
        Patch(typeof(MoveBGManager), "NewSetupBG", postfix: nameof(AfterMap));
        Patch(typeof(WorldManager), "OnLoadTimeOfDay", postfix: nameof(AfterTimeOfDay));
        // Inside the one above:
        Patch(typeof(WorldManager), "CallLoadTimeOfDaySetupScript", postfix: nameof(AfterSetupScript));
        Patch(typeof(WorkManagementManager), nameof(WorkManagementManager.SetupWorkMaids), postfix: nameof(AfterWorkMaids));
        Patch(typeof(FreeManagementManager), nameof(FreeManagementManager.SetupFreeTimeMaids), postfix: nameof(AfterFreeTimeMaids));

        void Patch(Type type, string name, string prefix = null, string postfix = null, string finalizer = null) =>
            harmony.Patch(Require.Method(type, name), Ours(prefix), Ours(postfix), finalizer: Ours(finalizer));
        static HarmonyMethod Ours(string name) => name == null ? null : new HarmonyMethod(typeof(LoadingZones), name);
    }

    // ---- The patches. These methods of the game only create their coroutine, which runs afterwards ----

    // It waits for everything, and then shows the logo.
    private static void AfterStartup(ref IEnumerator __result) => __result = EndStartup(__result);

    private static void AfterMap(ref IEnumerator __result) => __result = Measure(__result, "CRC3D3.Loading.Map");

    private static void AfterTimeOfDay(TimeOfDay.TimeOfDaySection timeOfDay, ref IEnumerator __result) => __result = Measure(__result, $"CRC3D3.Loading.TimeOfDay, {timeOfDay}");

    private static void AfterSetupScript(ref IEnumerator __result) => __result = Measure(__result, "CRC3D3.Loading.SetupScript");

    private static void AfterWorkMaids(ref IEnumerator __result) => __result = Measure(__result, "CRC3D3.Loading.WorkingCharacters");

    private static void AfterFreeTimeMaids(ref IEnumerator __result) => __result = Measure(__result, "CRC3D3.Loading.FreeTimeCharacters");

    private static void BeforeScene(string sceneName, out string __state) => row.Begin(__state = $"CRC3D3.Loading.Scene, {sceneName.ToLowerInvariant()}");

    // The game refuses to load two at a time, and throws if there is no such scene.
    private static void AfterScene(AsyncOperation __result, string __state)
    {
        if (__result == null)
            row.End(__state);
        else
            __result.completed += _ => row.End(__state); // after the game's own, which sets up the scene
    }

    // ---- The coroutines ----

    private static IEnumerator EndStartup(IEnumerator coroutine)
    {
        while (coroutine.MoveNext())
            yield return coroutine.Current;
        row.End(Startup);
    }

    private static IEnumerator Measure(IEnumerator coroutine, string name)
    {
        row.Begin(name);
        try
        {
            while (coroutine.MoveNext())
                yield return coroutine.Current;
        }
        finally
        {
            (coroutine as IDisposable)?.Dispose();
            row.End(name);
        }
    }

    // ---- The thread ----

    private sealed class Row
    {
        private readonly BlockingCollection<(string Zone, bool Begins)> changes = [];
        private readonly string name;

        public Row(string name)
        {
            this.name = name;
            new Thread(Run) { IsBackground = true }.Start();
        }

        public void Begin(string zone) => changes.Add((zone, true));

        public void End(string zone) => changes.Add((zone, false));

        private void Run()
        {
            // Where Tracy looks for the name. Mono doesn't put its own there.
            int result = SetThreadDescription(GetCurrentThread(), name);
            if (result < 0)
                Feature.Log.LogWarning($"Profiling: no name for the thread '{name}': {new Win32Exception(result).Message}");
            Stack<string> open = new();
            foreach ((string zone, bool begins) in changes.GetConsumingEnumerable())
            {
                if (begins)
                {
                    open.Push(zone);
                    DebugTools.BeginZone(zone);
                }
                // The game can drop a coroutine, which then never ends its zone. The one around it ends it too.
                else if (open.Contains(zone))
                {
                    do
                        DebugTools.EndZone();
                    while (open.Pop() != zone);
                }
            }
        }
    }

    [DllImport("kernel32")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern int SetThreadDescription(IntPtr thread, string description);
}
