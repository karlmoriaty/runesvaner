namespace Runesvaner;

/// <summary>
/// The measured wall-clock picture of one request: how much of its duration the segments explain, where they
/// overlap, and which intervals nothing accounts for.
/// </summary>
/// <param name="CoveredUs">Length of the union of measured intervals.</param>
/// <param name="OverlapUs">Summed measured durations minus the union: time counted more than once because
/// segments ran in parallel.</param>
/// <param name="ResidualUs">Duration minus the union: measured time no segment explains.</param>
/// <param name="ExcessUs">Union beyond the recorded duration, which happens when the caller reports a shorter
/// total than the segments it recorded span. Kept separate from the residual so it is never hidden by clamping
/// the residual to zero (docs/14: the residual is reported honestly, and negative values are not folded into 0
/// or redistributed to other segments).</param>
/// <param name="Gaps">The uncovered intervals, in time order.</param>
/// <param name="Overlaps">The intervals where two or more segments were in flight at once, in time order.</param>
public readonly record struct RunesvanerSegmentTotals(
    long CoveredUs,
    long OverlapUs,
    long ResidualUs,
    long ExcessUs,
    IReadOnlyList<RunesvanerSegment> Gaps,
    IReadOnlyList<RunesvanerSegment> Overlaps);

/// <summary>
/// Derives the intervals that measured segments leave open.
/// </summary>
/// <remarks>
/// docs/06-observability-model.md §5.3 defines the arithmetic (<c>residual = total - Σ segments</c> with
/// <c>overlap</c> subtracted) and §5.4 requires the interface to surface it; docs/14-hidden-requirements.md
/// records why an unexplained second is worse than an empty field - it reads as "the provider was slow" when it
/// may equally mean "this process was starved". One implementation serves the record, Studio, and the CLI, so a
/// report and a screenshot of the same request cannot disagree about where the time went.
/// </remarks>
public static class RunesvanerSegmentDerivation
{
    /// <summary>
    /// Measures a segment list against the request's own duration.
    /// </summary>
    /// <param name="segments">Recorded segments, any order, any lanes.</param>
    /// <param name="durationUs">The request's total duration.</param>
    /// <returns>The union, the double-counted total, and the intervals that follow.</returns>
    public static RunesvanerSegmentTotals Measure(
        IReadOnlyList<RunesvanerSegment> segments,
        long durationUs)
    {
        ArgumentNullException.ThrowIfNull(segments);

        if (segments.Count == 0)
        {
            return new RunesvanerSegmentTotals(
                0,
                0,
                Math.Max(0, durationUs),
                0,
                durationUs > 0
                    ? [Gap(0, durationUs)]
                    : [],
                []);
        }

        var events = new List<(long At, bool Start, int Index)>(segments.Count * 2);
        var sumUs = 0L;

        for (var i = 0; i < segments.Count; i++)
        {
            var start = Math.Max(0, segments[i].StartOffsetUs);
            var end = start + Math.Max(0, segments[i].DurationUs);
            sumUs += end - start;

            events.Add((start, true, i));
            events.Add((end, false, i));
        }

        // Ordering by instant only, with a stable tie-break. Adjacency (one segment ending where the next
        // starts) is not counted as overlap because intervals are measured when the sweep advances - a zero-width
        // step between equal instants contributes nothing regardless of how the two events are ordered at that
        // instant. That was checked by flipping the tie-break, which changed no test result; the claim that this
        // comparison is what keeps adjacency honest would have been a comment the code does not support.
        events.Sort(static (left, right) => left.At != right.At
            ? left.At.CompareTo(right.At)
            : (left.Start ? 1 : 0).CompareTo(right.Start ? 1 : 0));

        var coveredUs = 0L;
        var overlapUs = 0L;
        var active = 0;
        var laneCount = 0;
        // Starting at zero, not at the first event: a request whose first segment begins 40ms in has 40ms the
        // measurements do not explain, and beginning the sweep at that event would hide exactly the gap this
        // derivation exists to surface.
        var cursor = 0L;
        var gaps = new List<RunesvanerSegment>();
        var overlaps = new List<RunesvanerSegment>();

        foreach (var (@event, isStart, _) in events)
        {
            if (@event > cursor)
            {
                var span = @event - cursor;

                if (active > 0)
                {
                    coveredUs += span;

                    if (active > 1)
                    {
                        // lane carries how many segments were in flight, which is what tells a reader how much
                        // of this bar is already counted by the rows around it.
                        overlapUs += span * (active - 1);
                        overlaps.Add(new RunesvanerSegment(
                            SegmentKind.Overlap,
                            cursor,
                            span,
                            false,
                            SegmentMeasurement.Derived,
                            active));
                    }
                }
                else if (cursor >= 0 && cursor < durationUs)
                {
                    gaps.Add(Gap(cursor, Math.Min(@event, durationUs) - cursor));
                }

                cursor = @event;
            }

            if (isStart)
            {
                active++;
                laneCount = Math.Max(laneCount, active);
            }
            else
            {
                active--;
            }
        }

        if (cursor < durationUs)
        {
            gaps.Add(Gap(cursor, durationUs - cursor));
        }

        var excessUs = Math.Max(0, coveredUs - durationUs);

        return new RunesvanerSegmentTotals(
            coveredUs,
            overlapUs,
            Math.Max(0, durationUs - coveredUs),
            excessUs,
            [.. gaps],
            [.. overlaps]);
    }

    /// <summary>
    /// Builds the segments a record gains from its own arithmetic: the unaccounted intervals, and the overlap
    /// intervals that tell a reader why the segment rows add up to more than the total.
    /// </summary>
    /// <param name="segments">Already-recorded segments.</param>
    /// <param name="durationUs">The request's total duration.</param>
    /// <returns>Derived segments to append, empty when the measurements already explain the request.</returns>
    public static IReadOnlyList<RunesvanerSegment> Derive(
        IReadOnlyList<RunesvanerSegment> segments,
        long durationUs)
    {
        if (IsFullyCovered(segments, durationUs))
        {
            // The common case for an instrumented call: contiguous rows that add up to the total. Nothing is
            // added, so nothing is allocated - which matters because this runs on every completed request and
            // docs/05 §6.1 puts the whole record path inside a 2 KB budget per operation.
            return [];
        }

        var totals = Measure(segments, durationUs);
        var derived = new List<RunesvanerSegment>(totals.Gaps.Count + totals.Overlaps.Count);

        derived.AddRange(totals.Gaps);
        derived.AddRange(totals.Overlaps);

        return derived;
    }

    /// <summary>
    /// Reports whether the rows already explain the whole duration: contiguous from zero, no gaps, no
    /// simultaneity. Deliberately conservative - it returns false for anything it cannot prove, including
    /// segments that arrive out of order, so no derivation is skipped on a guess.
    /// </summary>
    private static bool IsFullyCovered(IReadOnlyList<RunesvanerSegment> segments, long durationUs)
    {
        if (segments.Count == 0 || durationUs <= 0)
        {
            return false;
        }

        var cursor = 0L;

        for (var i = 0; i < segments.Count; i++)
        {
            var start = Math.Max(0, segments[i].StartOffsetUs);
            var length = Math.Max(0, segments[i].DurationUs);

            if (start != cursor)
            {
                return false;
            }

            cursor = start + length;
        }

        return cursor == durationUs;
    }

    private static RunesvanerSegment Gap(long startUs, long durationUs)
        => new(
            SegmentKind.Unaccounted,
            Math.Max(0, startUs),
            durationUs,
            true,
            SegmentMeasurement.Residual);
}
