using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// Renderer.forceRenderingOff is one switch with three users: the culling, the mirrors, which cover things for a
/// single view, and the game's BgRenderGate, which also hides by distance and for minigames. A renderer is only
/// switched on when none of them wants it off.
/// </summary>
internal static class HiddenRenderers
{
    public delegate void RevealHandler(int mask, Vector4[] planes, bool onlyShadows);

    private static readonly HashSet<Renderer> hidden = [], covered = [];
    private static IDictionary gateSlots;
    private static FieldInfo slotRenderer, slotHidden;

    /// <summary>Set by whoever hides objects that only the main camera cannot see.</summary>
    public static RevealHandler Revealing;

    public static void Install(Harmony harmony)
    {
        Type slot = AccessTools.Inner(typeof(BgRenderGate), "Slot") ?? throw new MissingMemberException("BgRenderGate.Slot");
        FieldInfo Field(Type type, string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);
        slotRenderer = Field(slot, "renderer");
        slotHidden = Field(slot, "appliedHidden");
        gateSlots = (IDictionary)Field(typeof(BgRenderGate), "s_slots").GetValue(null);
        MethodInfo apply = AccessTools.DeclaredMethod(typeof(BgRenderGate), "ApplyHidden") ?? throw new MissingMethodException("BgRenderGate.ApplyHidden");
        harmony.Patch(apply, postfix: new HarmonyMethod(typeof(HiddenRenderers), nameof(GateApplied)));
    }

    // ---- For the culling ----

    public static void Hide(Renderer renderer)
    {
        hidden.Add(renderer);
        renderer.forceRenderingOff = true;
    }

    public static void Show(Renderer renderer)
    {
        hidden.Remove(renderer);
        if (renderer != null)
            renderer.forceRenderingOff = IsHiddenByGate(renderer) || (covered.Count > 0 && covered.Contains(renderer));
    }

    // ---- For the mirrors ----

    /// <summary>Keeps a renderer off until Uncover. wasOff: something unknown had it off already.</summary>
    public static bool Cover(Renderer renderer, out bool wasOff)
    {
        wasOff = false;
        if (!covered.Add(renderer))
            return false;
        wasOff = renderer.forceRenderingOff && !ShouldBeOff(renderer);
        renderer.forceRenderingOff = true;
        return true;
    }

    public static void Uncover(Renderer renderer, bool wasOff)
    {
        covered.Remove(renderer);
        if (renderer != null)
            renderer.forceRenderingOff = wasOff || ShouldBeOff(renderer);
    }

    /// <summary>
    /// Switches on what is hidden but reaches into a view, until the main camera renders again. With onlyShadows
    /// just the shadows appear. Does nothing while nobody hides objects.
    /// </summary>
    public static void Reveal(int mask, Vector4[] planes, bool onlyShadows = false) => Revealing?.Invoke(mask, planes, onlyShadows);

    // ---- The game's gate ----

    private static bool ShouldBeOff(Renderer renderer) => hidden.Contains(renderer) || IsHiddenByGate(renderer);

    private static bool IsHiddenByGate(Renderer renderer) => gateSlots[renderer] is { } slot && (bool)slotHidden.GetValue(slot);

    private static void GateApplied(object slot)
    {
        if (hidden.Count > 0 && slotRenderer.GetValue(slot) is Renderer renderer && hidden.Contains(renderer) && renderer != null)
            renderer.forceRenderingOff = true;
    }
}
