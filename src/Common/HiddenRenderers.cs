using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// Renderer.forceRenderingOff is one switch with two users: the mirrors, which cover things for a single view, and the
/// game's BgRenderGate, which hides by distance and for minigames. A renderer is only switched on when neither wants it off.
/// </summary>
internal static class HiddenRenderers
{
    private static readonly HashSet<Renderer> covered = [];
    private static IDictionary gateSlots;
    private static FieldInfo slotHidden;

    public static void Install()
    {
        Type slot = AccessTools.Inner(typeof(BgRenderGate), "Slot") ?? throw new MissingMemberException("BgRenderGate.Slot");
        slotHidden = AccessTools.Field(slot, "appliedHidden") ?? throw new MissingFieldException(slot.Name, "appliedHidden");
        FieldInfo slots = AccessTools.Field(typeof(BgRenderGate), "s_slots") ?? throw new MissingFieldException("BgRenderGate", "s_slots");
        gateSlots = (IDictionary)slots.GetValue(null);
    }

    /// <summary>Keeps a renderer off until Uncover. wasOff: something unknown had it off already.</summary>
    public static bool Cover(Renderer renderer, out bool wasOff)
    {
        wasOff = false;
        if (!covered.Add(renderer))
            return false;
        wasOff = renderer.forceRenderingOff && !IsHiddenByGate(renderer);
        renderer.forceRenderingOff = true;
        return true;
    }

    public static void Uncover(Renderer renderer, bool wasOff)
    {
        covered.Remove(renderer);
        if (renderer != null)
            renderer.forceRenderingOff = wasOff || IsHiddenByGate(renderer);
    }

    private static bool IsHiddenByGate(Renderer renderer) => gateSlots[renderer] is { } slot && (bool)slotHidden.GetValue(slot);
}
