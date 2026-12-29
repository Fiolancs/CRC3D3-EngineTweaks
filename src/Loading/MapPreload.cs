using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using CRC3D3_EngineTweaks.Common;
using CrcMove;
using HarmonyLib;
using UnityEngine;
using UnityEngine.ResourceManagement.AsyncOperations;
using WfSystem.Serialization;

namespace CRC3D3_EngineTweaks.Loading;

/// <summary>
/// The game loads the over 300 prefabs of its map one after another in a single frame, each time it creates the map. This loads
/// them once, in the background from the logo on, and never lets go of them. The game finds them in memory then, and still
/// loads by itself what is not there yet.
/// </summary>
internal static class MapPreload
{
    private const string Map = "field_main_world";
    // Each load takes at least a frame, so one after another would take too long. But when the game loads something itself, it may have to wait for all of these.
    private const int LoadsAtOnce = 8;

    // Kept until the game exits, even when the scene changes.
    private static readonly List<GameObject> held = [];

    public static void Install(Feature owner)
    {
        owner.Harmony.Patch(Require.Method(typeof(SceneFirst), "OnSetUpCheck"), postfix: new HarmonyMethod(typeof(MapPreload), nameof(AfterStartup)));
        // Before MapSetup, which does more in the same step.
        owner.Harmony.Patch(Require.Method(typeof(MoveBGManager), "NewSetupBG"), postfix: new HarmonyMethod(typeof(MapPreload), nameof(AfterMap)) { priority = Priority.First + 1 });
    }

    // ---- The patches. These methods of the game only create their coroutine, which runs afterwards ----

    private static void AfterStartup(ref IEnumerator __result) => __result = StartAfter(__result);

    private static void AfterMap(ref IEnumerator __result) => __result = Measure(__result);

    // ---- The coroutines ----

    // It waits until the game is ready, and then shows the logo.
    private static IEnumerator StartAfter(IEnumerator game)
    {
        while (game.MoveNext())
            yield return game.Current;
        ModObject.Root.AddComponent<Runner>().StartCoroutine(Load());
    }

    // Its first step creates the map.
    private static IEnumerator Measure(IEnumerator game)
    {
        int ready = held.Count;
        Stopwatch time = Stopwatch.StartNew();
        bool more = game.MoveNext();
        Feature.Log.LogInfo($"Map created in {time.Elapsed.TotalSeconds:0.0} s, {ready} prefabs were preloaded");
        while (more)
        {
            yield return game.Current;
            more = game.MoveNext();
        }
    }

    private static IEnumerator Load()
    {
        // The rest of this frame is the game's startup.
        yield return null;
        Queue<string> waiting = new([Map]);
        HashSet<string> seen = new(waiting, StringComparer.OrdinalIgnoreCase);
        List<(string Name, AsyncOperationHandle<GameObject> Load)> loading = [];
        Stopwatch time = Stopwatch.StartNew();
        float longestFrame = 0;
        while (waiting.Count > 0 || loading.Count > 0)
        {
            while (loading.Count < LoadsAtOnce && waiting.TryDequeue(out string name))
                loading.Add((name, GameResource.LoadAssetAsync<GameObject>(name)));
            yield return null;
            longestFrame = Math.Max(longestFrame, Time.unscaledDeltaTime);
            for (int i = loading.Count - 1; i >= 0; i--)
            {
                (string name, AsyncOperationHandle<GameObject> load) = loading[i];
                if (!load.IsDone)
                    continue;
                loading.RemoveAt(i);
                // The handle is no longer needed. The game counted a reference for us when the load was done.
                GameObject prefab = GameResource.GetResultAndReleaseHandle(ref load);
                if (prefab == null)
                {
                    Feature.Log.LogError($"Map preload: {name} could not be loaded");
                    continue;
                }
                held.Add(prefab);
                foreach (string nested in NestedPrefabs(prefab))
                {
                    if (seen.Add(nested))
                        waiting.Enqueue(nested);
                }
            }
        }
        Feature.Log.LogInfo($"Map preload: {held.Count} prefabs in {time.Elapsed.TotalSeconds:0.0} s, longest frame {longestFrame * 1000:0} ms");
    }

    // The prefabs in a prefab are only names, which the game loads when it creates the outer one.
    private static IEnumerable<string> NestedPrefabs(GameObject prefab)
    {
        foreach (PrefabSerializer serializer in prefab.GetComponentsInChildren<PrefabSerializer>(true))
        {
            foreach (string name in Names(serializer.prefabObjectSerializList))
                yield return name;
        }

        static IEnumerable<string> Names(IReadOnlyList<PrefabSerializer.PrefabObjectData> objects)
        {
            // As the game does it.
            if (objects == null)
                yield break;
            foreach (PrefabSerializer.PrefabObjectData data in objects)
            {
                data.OnAfterDeserialize();
                if (data.isPrefab)
                    yield return data.loadAssetName;
                foreach (string name in Names(data.childs))
                    yield return name;
            }
        }
    }

    /// <summary>Coroutines need a component. That of the logo is gone when the title screen loads.</summary>
    private sealed class Runner : MonoBehaviour;
}
