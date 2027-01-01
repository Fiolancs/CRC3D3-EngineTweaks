using System;
using System.Collections;
using System.Linq;
using System.Text.RegularExpressions;
using CRC3D3_EngineTweaks.Common;
using HarmonyLib;
using UnityEngine;

namespace CRC3D3_EngineTweaks.Dressing;

/// <summary>
/// For every part that a character puts on, the game looks for the bones that move by physics, and compares each name with
/// several regular expressions. This finds the same bones, but nearly always with plain text.
/// </summary>
internal static class BoneSearch
{
    // The same as the game's private DynamicBoneMgr.BoneType.
    private enum BoneType { None, Hair, Skirt, Sleeve, Other }

    private const string Physics = "_yure_", Hair = "_yure_hair_", Skirt = "_yure_skirt_", Sleeve = "_yure_sode";

    private static readonly (BoneType Type, string Pattern)[] expected =
        [(BoneType.Hair, Hair), (BoneType.Skirt, Skirt), (BoneType.Sleeve, Sleeve), (BoneType.Other, Physics)];

    public static void Install(Feature owner)
    {
        IDictionary patterns = (IDictionary)Require.Field(typeof(DynamicBoneMgr), "BoneTypeSearchNameDic").GetValue(null);
        (BoneType, string)[] found = [.. patterns.Cast<object>().Select(entry => Traverse.Create(entry)).Select(entry =>
            ((BoneType)Convert.ToInt32(entry.Property("Key").GetValue()), entry.Property("Value").GetValue<string>()))];
        if (!found.SequenceEqual(expected))
            throw new InvalidOperationException($"The game looks for other bones than we know: {string.Join(", ", found)}");
        owner.Harmony.Patch(Require.Method(typeof(DynamicBoneMgr), "IsBoneTypeNameMatch"), prefix: new HarmonyMethod(typeof(BoneSearch), nameof(BeforeMatch)));
    }

    private static bool BeforeMatch(Transform bone, string match_pattern, BoneType bone_type, out bool __result)
    {
        __result = Matches(bone.name, match_pattern, bone_type);
        return false;
    }

    private static bool Matches(string name, string pattern, BoneType type) =>
        TypeOf(name) == type && (pattern.Contains('\\') ? Regex.IsMatch(name, pattern) : name.Contains(pattern));

    private static BoneType TypeOf(string name)
    {
        int start = name.IndexOf(Physics, StringComparison.Ordinal);
        if (start < 0)
            return BoneType.None;
        // The others start with it too.
        ReadOnlySpan<char> rest = name.AsSpan(start);
        return (rest.Contains(Hair, StringComparison.Ordinal), rest.Contains(Skirt, StringComparison.Ordinal), rest.Contains(Sleeve, StringComparison.Ordinal)) switch
        {
            (true, false, false) => BoneType.Hair,
            (false, true, false) => BoneType.Skirt,
            (false, false, true) => BoneType.Sleeve,
            (false, false, false) => BoneType.Other,
            _ => BoneType.None, // more than one, the game wants none of them
        };
    }
}
