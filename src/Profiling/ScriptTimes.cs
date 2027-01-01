using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using CRC;
using CRC3D3_EngineTweaks.Common;
using CrcMove.Controller;
using HarmonyLib;
using RenderHeads.Media.AVProVideo;

namespace CRC3D3_EngineTweaks.Profiling;

/// <summary>
/// Measures the game's scripts that matter. In five recorded sessions these took 0.4 ms a frame for a while, or stopped the
/// game for a moment again and again. All others are only in the time of their step of the frame. They do the same as before.
/// </summary>
internal static class ScriptTimes
{
    private static readonly (Type Type, string Method)[] scripts =
    [
        (typeof(TBody), "Update"),
        (typeof(TBody), "LateUpdate"),
        // Inside the one above:
        (typeof(FullBodyIKMgr), nameof(FullBodyIKMgr.IKUpdate)),
        (typeof(TBody), nameof(TBody.DoAutoTwist)),
        (typeof(DynamicMuneBone), nameof(DynamicMuneBone.DynamicUpdate)),
        (typeof(DynamicMuneBone), nameof(DynamicMuneBone.EditApply)), // inside Update
        (typeof(FaceOverdrawController), nameof(FaceOverdrawController.Tick)),

        (typeof(Maid), "Update"), // loads clothes
        (typeof(GameMain), "Update"), // runs the story's scripts
        (typeof(InputManager), "Update"),
        (typeof(OcclusionCullingMgr), "LateUpdate"),
        (typeof(BGGroupDistanceDriver), "Update"),
        (typeof(BoidsBox), "Update"),
        (typeof(CharacterBakeryVolumeReceiver), "LateUpdate"),
        (typeof(BaseMoveController), "Update"),
        (typeof(MediaPlayer), "Update"),
    ];

    private static readonly Dictionary<MethodBase, int> clocks = []; // stays: Harmony builds a method again whenever anyone patches it

    public static void Install(Harmony harmony)
    {
        foreach ((Type type, string name) in scripts)
            Measure(harmony, Require.Method(type, name));
    }

    /// <summary>What a script does as soon as it is created. Many have it from the class they are based on.</summary>
    public static void MeasureWakeUp(Harmony harmony, Type script)
    {
        foreach (string name in new[] { "Awake", "OnEnable" })
        {
            // Many have neither. AccessTools.Method would log a warning for each.
            MethodInfo method = AccessTools.FindIncludingBaseTypes(script, type => type.GetMethod(name, AccessTools.allDeclared, null, Type.EmptyTypes, null));
            // Mono has one body of a generic class for several types.
            if (method != null && !method.IsAbstract && !method.DeclaringType.IsGenericType && !clocks.ContainsKey(method))
                Measure(harmony, method);
        }
    }

    private static void Measure(Harmony harmony, MethodInfo method)
    {
        clocks[method] = CpuTimes.Add($"{OwnerOf(method.DeclaringType)}{method.DeclaringType.Name}.{method.Name}", CpuTimes.Kind.Script);
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ScriptTimes), nameof(AddClock)));
    }

    private static string OwnerOf(Type type) => type.Assembly.GetName().Name.StartsWith("Unity", StringComparison.Ordinal) ? "Unity." : "CRC3D3.";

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
