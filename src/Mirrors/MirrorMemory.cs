using System;
using System.Collections.Generic;

namespace CRC3D3_EngineTweaks.Mirrors;

/// <summary>
/// Remembers for each mirror whether it could be seen when it was last counted. Counts are a few frames old, so a mirror is
/// only hidden once it has not been seen for a while, and one that nothing is known about counts as visible.
///
/// Also counts how often that while is too short: mirrors go off and are back soon after. No Unity in here, see test/.
/// </summary>
internal sealed class MirrorMemory
{
    /// <summary>Seconds. Without a count for this long, for example because it was out of the view, a mirror is new again.</summary>
    public const float Fresh = 0.3f;
    private const float Soon = 1; // seconds after going off
    private const int MaxKnown = 1024;

    private sealed class Entry
    {
        public float Counted = float.NegativeInfinity, UnseenSince = -1; // -1: it was seen
        public float MinPixels; // fewer do not count as seen
        public bool Off;
    }

    private readonly Dictionary<long, Entry> known = [];
    private readonly List<long> old = [];
    private int wentOff, backSoon;

    /// <summary>Seconds that a mirror stays on after it was last seen.</summary>
    public float Delay;
    /// <summary>With the key, and for how long it was not seen.</summary>
    public Action<long, float> WentOff, CameBack;

    /// <summary>Once per frame for each mirror in view. MinPixels: with fewer it counts as hidden.</summary>
    public bool IsHidden(long key, float minPixels, float now)
    {
        if (!known.TryGetValue(key, out Entry entry))
            known[key] = entry = new Entry();
        entry.MinPixels = minPixels;
        if (now - entry.Counted > Fresh || entry.UnseenSince < 0)
            return false;
        float unseen = now - entry.UnseenSince;
        if (unseen < Delay)
            return false;
        if (!entry.Off)
        {
            entry.Off = true;
            wentOff++;
            WentOff?.Invoke(key, unseen);
        }
        return true;
    }

    /// <summary>Whether it is known that it can be seen.</summary>
    public bool IsSeen(long key, float now) => known.TryGetValue(key, out Entry entry) && now - entry.Counted <= Fresh && entry.UnseenSince < 0;

    /// <summary>What was counted a few frames ago. Ignores what IsHidden was never asked about.</summary>
    public void SetCount(long key, int pixels, float now)
    {
        if (!known.TryGetValue(key, out Entry entry))
            return;
        if (now - entry.Counted > Fresh)
        {
            entry.UnseenSince = -1;
            entry.Off = false;
        }
        entry.Counted = now;
        if (pixels < entry.MinPixels)
        {
            if (entry.UnseenSince < 0)
                entry.UnseenSince = now;
            return;
        }
        if (entry.Off)
            CameOn(key, now - entry.UnseenSince);
        entry.UnseenSince = -1;
        entry.Off = false;
    }

    private void CameOn(long key, float unseen)
    {
        if (unseen < Delay + Soon)
            backSoon++;
        CameBack?.Invoke(key, unseen);
    }

    /// <summary>The camera is somewhere else.</summary>
    public void Forget() => known.Clear();

    /// <summary>Forgets those that are not in view any more, if there are many.</summary>
    public void Trim(float now)
    {
        if (known.Count <= MaxKnown)
            return;
        foreach (KeyValuePair<long, Entry> entry in known)
            if (now - entry.Value.Counted > Fresh)
                old.Add(entry.Key);
        foreach (long key in old)
            known.Remove(key);
        old.Clear();
    }

    public string Describe() => $"{wentOff} went off, {backSoon} of them back within {Soon:0} s";

    public void ResetCounts() => wentOff = backSoon = 0;
}
