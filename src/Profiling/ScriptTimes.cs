using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;

namespace CRC3D_RenderOptimize.Profiling;

/// <summary>
/// Measures the methods that Unity calls in every frame, for each script that is in the scene, without a list of names:
/// what is slow is not known beforehand. Then what the slow ones call, and so on. They do the same as before.
/// </summary>
internal static class ScriptTimes
{
    private const double Budget = 5; // ms a frame, because a patch takes a few
    private const double Slow = 0.5; // ms a frame, from here on what a method calls is measured too
    private const int SmallestCode = 32; // bytes: smaller methods can be compiled into their callers, where a patch does nothing
    private const double TooShort = 0.001; // ms, about what measuring costs itself
    private const int TooOften = 500; // calls a frame, of a method that short
    private static readonly string[] messages = ["FixedUpdate", "Update", "LateUpdate"];

    private static readonly HashSet<Type> known = [];
    private static readonly HashSet<MethodBase> seen = [], opened = [];
    private static readonly Dictionary<MethodBase, int> clocks = []; // stays: Harmony builds a method again whenever anyone patches it
    private static readonly Queue<(MethodBase Method, CpuTimes.Kind Kind)> waiting = [];
    private static Harmony harmony;

    /// <summary>Methods that are not measured yet, so the times are incomplete, and these frames longer than they should be.</summary>
    public static int Waiting => waiting.Count;

    public static void Install(Harmony newHarmony) => harmony = newHarmony;

    /// <summary>Scripts that turn up later need another call.</summary>
    public static void Find(MonoBehaviour[] scripts)
    {
        foreach (MonoBehaviour script in scripts)
        {
            Type type = script.GetType();
            if (!known.Add(type) || !IsOfGame(type.Assembly))
                continue;
            foreach (string message in messages)
                // Methods of generic classes share their code, so one patch would hit others too.
                if (FindMessage(type, message) is { } method && method.DeclaringType?.IsGenericType == false && seen.Add(method))
                    waiting.Enqueue((method, CpuTimes.Kind.Script));
        }
    }

    /// <summary>
    /// Looks into the methods that were slow since the last Reset: those that they call are measured from now on. What
    /// they call of Unity can't be, and stays in their own time.
    /// </summary>
    public static void OpenSlow(int frames)
    {
        foreach ((MethodBase method, int clock) in clocks)
        {
            if (!seen.Contains(method)) // of Unity, see Profile
                continue;
            (string name, double ms, int calls) = CpuTimes.Of(clock);
            if (calls > TooOften * frames && ms < TooShort * calls)
            {
                CpuTimes.Ignore(clock);
                Feature.Log.LogInfo($"Profile: {name} is not measured any more: {calls / frames} short calls a frame, {ms / frames:0.00} ms");
            }
            else if (ms >= Slow * frames && opened.Add(method))
            {
                int before = waiting.Count;
                foreach (MethodInfo called in CallsOf(method).Distinct().SelectMany(WithOverrides))
                    // No code: abstract, or a part of Unity or Windows.
                    if (called.GetMethodBody()?.GetILAsByteArray().Length >= SmallestCode && seen.Add(called))
                        waiting.Enqueue((called, CpuTimes.Kind.Call));
                Feature.Log.LogInfo($"Profile: {name} is slow, measuring {waiting.Count - before} more methods that it calls");
            }
        }
    }

    private static IEnumerable<MethodInfo> CallsOf(MethodBase method)
    {
        foreach (KeyValuePair<OpCode, object> instruction in PatchProcessor.ReadMethodBody(method))
            if (instruction.Value is MethodInfo { ContainsGenericParameters: false, IsGenericMethod: false, DeclaringType: { IsGenericType: false } type } called && IsOfGame(type.Assembly))
                yield return called;
    }

    // The code only names the one of the base class, whichever runs.
    private static IEnumerable<MethodInfo> WithOverrides(MethodInfo method)
    {
        yield return method;
        if (!method.IsVirtual || method.IsFinal)
            yield break;
        foreach (Type type in AccessTools.GetTypesFromAssembly(method.DeclaringType.Assembly))
            if (type.IsSubclassOf(method.DeclaringType) && !type.ContainsGenericParameters)
                foreach (MethodInfo own in AccessTools.GetDeclaredMethods(type))
                    if (own.IsVirtual && own.Name == method.Name && own.GetBaseDefinition() == method.GetBaseDefinition())
                        yield return own;
    }

    /// <summary>Some of those that wait. Once per frame.</summary>
    public static void Work()
    {
        if (waiting.Count == 0)
            return;
        Stopwatch time = Stopwatch.StartNew();
        while (waiting.Count > 0 && time.Elapsed.TotalMilliseconds < Budget)
        {
            (MethodBase method, CpuTimes.Kind kind) = waiting.Dequeue();
            try
            {
                Measure(method, kind);
            }
            catch (Exception exception)
            {
                Feature.Log.LogWarning($"Profile: {method.DeclaringType?.Name}.{method.Name} is not measured: {exception.Message}");
            }
        }
        if (waiting.Count == 0)
            Feature.Log.LogInfo($"Profile: nothing waits to be measured now, {seen.Count} methods are");
    }

    public static void Measure(MethodBase method, CpuTimes.Kind kind)
    {
        clocks[method] = CpuTimes.Add($"{DebugTools.OwnerOf(method.DeclaringType)}{method.DeclaringType?.Name}.{method.Name}", kind);
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ScriptTimes), nameof(AddClock)));
    }

    // Unity's own are in the steps of the frame. Mods, also this one, are not what we want to know about the game. And
    // measuring uses the libraries of .NET itself, so a clock in those would call itself.
    private static readonly string[] others = ["Unity", "CRC3D_", "BepInEx", "0Harmony", "MonoMod", "Mono.", "System", "mscorlib", "netstandard"];

    private static bool IsOfGame(Assembly assembly)
    {
        string name = assembly.GetName().Name;
        return !others.Any(other => name.StartsWith(other, StringComparison.Ordinal));
    }

    // The one that Unity calls: the most derived, which can also be a private one of a base class.
    private static MethodInfo FindMessage(Type type, string message)
    {
        const BindingFlags Own = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (Type at = type; at != null && at != typeof(MonoBehaviour); at = at.BaseType)
            if (at.GetMethod(message, Own, null, Type.EmptyTypes, null) is { IsAbstract: false } method)
                return method;
        return null;
    }

    // Begin(clock); try { the method } finally { End(clock); }
    // Not a prefix and a finalizer: those would have to look up the clock in every call.
    private static IEnumerable<CodeInstruction> AddClock(IEnumerable<CodeInstruction> code, ILGenerator generator, MethodBase original)
    {
        int clock = clocks[original];
        Type returned = (original as MethodInfo)?.ReturnType ?? typeof(void);
        LocalBuilder result = returned != typeof(void) ? generator.DeclareLocal(returned) : null;
        Label end = generator.DefineLabel();

        yield return new CodeInstruction(OpCodes.Ldc_I4, clock);
        yield return CodeInstruction.Call(typeof(CpuTimes), nameof(CpuTimes.Begin));
        yield return new CodeInstruction(OpCodes.Nop) { blocks = [new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock)] };
        foreach (CodeInstruction instruction in code)
        {
            if (instruction.opcode != OpCodes.Ret)
            {
                yield return instruction;
                continue;
            }
            CodeInstruction leave = new(OpCodes.Leave, end);
            if (result == null)
                yield return leave.MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
            else
            {
                yield return new CodeInstruction(OpCodes.Stloc, result).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                yield return leave;
            }
        }
        yield return new CodeInstruction(OpCodes.Ldc_I4, clock) { blocks = [new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock)] };
        yield return CodeInstruction.Call(typeof(CpuTimes), nameof(CpuTimes.End));
        yield return new CodeInstruction(OpCodes.Endfinally) { blocks = [new ExceptionBlock(ExceptionBlockType.EndExceptionBlock)] };
        if (result != null)
            yield return new CodeInstruction(OpCodes.Ldloc, result).WithLabels(end);
        yield return result != null ? new CodeInstruction(OpCodes.Ret) : new CodeInstruction(OpCodes.Ret).WithLabels(end);
    }
}
