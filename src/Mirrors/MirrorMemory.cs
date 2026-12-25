using System;
using System.Collections.Generic;

namespace CRC3D_RenderOptimize.Mirrors;

/// <summary>
/// Remembers for each mirror whether it could be seen when it was last counted. Counts are a few frames old, so a mirror is
/// only hidden once it has not been seen for a while, and one that nothing is known about counts as visible.
///
/// Also measures how good that while is. Too short: mirrors go off and are back soon after. Too long: mirrors that cannot
/// be seen are drawn for longer. No Unity in here, see test/.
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
        public bool Off, EverSeen; // since it was new
    }

    private readonly Dictionary<long, Entry> known = [];
    private readonly List<long> old = [];
    private int wentOff, backSoon, keptOn, drawnUnseen, drawnNew;
    private float longestKept, shortestOff = float.PositiveInfinity;

    /// <summary>Seconds that a mirror stays on after it was last seen.</summary>
    public float Delay;
    /// <summary>With the key, and for how long it was not seen.</summary>
    public Action<long, float> WentOff, CameBack;

    /// <summary>Once per frame for each mirror in view.</summary>
    public bool IsHidden(long key, float now)
    {
        if (!known.TryGetValue(key, out Entry entry))
            known[key] = entry = new Entry();
        if (now - entry.Counted > Fresh || entry.UnseenSince < 0)
            return false;
        float unseen = now - entry.UnseenSince;
        if (unseen < Delay)
        {
            drawnUnseen++;
            if (!entry.EverSeen)
                drawnNew++;
            return false;
        }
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
    public void SetCount(long key, bool seen, float now)
    {
        if (!known.TryGetValue(key, out Entry entry))
            return;
        if (now - entry.Counted > Fresh)
        {
            entry.UnseenSince = -1;
            entry.Off = entry.EverSeen = false;
        }
        entry.Counted = now;
        if (!seen)
        {
            if (entry.UnseenSince < 0)
                entry.UnseenSince = now;
            return;
        }
        if (entry.UnseenSince >= 0)
            SeenAgain(key, entry, now - entry.UnseenSince);
        entry.UnseenSince = -1;
        entry.Off = false;
        entry.EverSeen = true;
    }

    private void SeenAgain(long key, Entry entry, float unseen)
    {
        if (entry.Off)
        {
            shortestOff = Math.Min(shortestOff, unseen);
            if (unseen < Delay + Soon)
                backSoon++;
            CameBack?.Invoke(key, unseen);
        }
        else if (entry.EverSeen)
        {
            keptOn++;
            longestKept = Math.Max(longestKept, unseen);
        }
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

    public string DescribeAndReset(int frames)
    {
        string text = $"hide delay {Delay:0.00} s: {wentOff} went off, {backSoon} of them back within {Soon:0} s{(float.IsInfinity(shortestOff) ? "" : $" (after {shortestOff:0.00} s at least)")}, " +
            $"{keptOn} times it kept one on that came back{(keptOn == 0 ? "" : $" (after {longestKept:0.00} s at most)")}, {(float)drawnUnseen / frames:0.00} unseen drawn/frame, {(float)drawnNew / frames:0.00} of them never seen";
        ResetCounts();
        return text;
    }

    public void ResetCounts()
    {
        wentOff = backSoon = keptOn = drawnUnseen = drawnNew = 0;
        longestKept = 0;
        shortestOff = float.PositiveInfinity;
    }
}
