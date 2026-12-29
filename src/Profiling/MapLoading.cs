using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CRC3D3_EngineTweaks.Common;
using CrcMove;
using HarmonyLib;
using UnityEngine;
using WfSystem.Serialization;

namespace CRC3D3_EngineTweaks.Profiling;

/// <summary>
/// The game creates its whole map in one call, which takes 8 seconds. This splits it by prefab, and each of those into
/// reading it from the disk, creating it, and what its scripts do when they wake up. What is left of the creating is Unity's
/// own native code: objects, and meshes that are prepared for collisions.
/// </summary>
internal static class MapLoading
{
    private static readonly MethodInfo instantiate = AccessTools.GetDeclaredMethods(typeof(GameResource))
        .Single(method => method.Name == nameof(GameResource.Instantiate) && method.GetParameters()[1].ParameterType == typeof(Transform)).MakeGenericMethod(typeof(GameObject));
    private static readonly HashSet<Type> seen = [];
    private static Harmony patches;
    private static int load, create;

    public static void Install(Harmony harmony)
    {
        patches = harmony;
        load = CpuTimes.Add("CRC3D3.GameResource.LoadAsset", CpuTimes.Kind.Script);
        create = CpuTimes.Add("Unity.Object.Instantiate", CpuTimes.Kind.Script);
        // The map itself, and its elevators.
        Patch(AccessTools.EnumeratorMoveNext(Require.Method(typeof(MoveBGManager), "NewSetupBG")));
        // The prefabs in it, and those in them.
        Patch(Require.Method(typeof(PrefabSerializer.PrefabObjectData), "Instantiate"));

        void Patch(MethodBase method) => harmony.Patch(method, transpiler: new HarmonyMethod(typeof(MapLoading), nameof(ReplaceCalls)));
    }

    // Not a patch of the method itself: it is generic, and Mono has one body for several types.
    private static IEnumerable<CodeInstruction> ReplaceCalls(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        int calls = 0;
        foreach (CodeInstruction instruction in code)
        {
            if (instruction.Calls(instantiate))
            {
                instruction.operand = AccessTools.DeclaredMethod(typeof(MapLoading), nameof(Instantiate));
                calls++;
            }
            yield return instruction;
        }
        if (calls == 0)
            throw new InvalidOperationException($"{original.DeclaringType}.{original.Name} does not call GameResource.Instantiate");
    }

    // The same as GameResource.Instantiate.
    private static GameObject Instantiate(string fileName, Transform parent, bool instantiateInWorldSpace, Action<GameObject> sourceLoadCallBack)
    {
        DebugTools.BeginZone($"CRC3D3.GameResource.Instantiate, {fileName}");
        try
        {
            GameObject prefab = Measure(load, () => GameResource.LoadAsset<GameObject>(fileName));
            if (prefab == null)
                return null;
            sourceLoadCallBack?.Invoke(prefab);
            MeasureScripts(prefab);
            GameObject created = Measure(create, () => UnityEngine.Object.Instantiate(prefab, parent, instantiateInWorldSpace));
            GameResource.Release(prefab);
            return created;
        }
        finally
        {
            DebugTools.EndZone();
        }
    }

    private static GameObject Measure(int clock, Func<GameObject> step)
    {
        CpuTimes.Begin(clock);
        try
        {
            return step();
        }
        finally
        {
            CpuTimes.End(clock);
        }
    }

    // These run inside Object.Instantiate. Which scripts a prefab has is only known once it is there.
    private static void MeasureScripts(GameObject prefab)
    {
        using DebugTools.Zone zone = new("EngineTweaks.Profiling.MeasureScripts");
        foreach (MonoBehaviour script in prefab.GetComponentsInChildren<MonoBehaviour>(true))
        {
            // Null: a script that the game does not have.
            if (script == null || !seen.Add(script.GetType()))
                continue;
            try
            {
                ScriptTimes.MeasureWakeUp(patches, script.GetType());
            }
            catch (Exception exception)
            {
                // The map has to load anyway.
                Feature.Log.LogError($"Profiling: {script.GetType().Name} is not measured: {exception}");
            }
        }
    }
}
