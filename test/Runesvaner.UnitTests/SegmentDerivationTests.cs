using Runesvaner;

namespace Runesvaner.UnitTests;

/// <summary>
/// Covers the arithmetic that decides whether a request's time is explained. The failure mode being guarded is
/// subtle and one-sided: a bug here does not throw, it quietly reports an unaccounted second as if it belonged to
/// the provider, or hides a gap the operator needed to see (docs/06-observability-model.md §5.3,
/// docs/14-hidden-requirements.md on honest residuals).
/// </summary>
public sealed class SegmentDerivationTests
{
    [Fact]
    public void NoSegmentsLeavesTheWholeDurationUnaccounted()
    {
        var totals = RunesvanerSegmentDerivation.Measure([], 5_000);

        Assert.Equal(0, totals.CoveredUs);
        Assert.Equal(5_000, totals.ResidualUs);
        Assert.Equal(0, totals.OverlapUs);
        Assert.Equal(0, totals.ExcessUs);

        var gap = Assert.Single(totals.Gaps);

        Assert.Equal(SegmentKind.Unaccounted, gap.Kind);
        Assert.Equal(0, gap.StartOffsetUs);
        Assert.Equal(5_000, gap.DurationUs);
        Assert.Equal(SegmentMeasurement.Residual, gap.Measurement);
        Assert.True(gap.Estimated);
    }

    [Fact]
    public void ContiguousSegmentsLeaveNothingUnexplained()
    {
        var segments = new[]
        {
            Seg(SegmentKind.Connect, 0, 1_000),
            Seg(SegmentKind.Upload, 1_000, 500),
            Seg(SegmentKind.Generation, 1_500, 3_500),
        };

        var totals = RunesvanerSegmentDerivation.Measure(segments, 5_000);

        Assert.Equal(5_000, totals.CoveredUs);
        Assert.Equal(0, totals.ResidualUs);
        Assert.Empty(totals.Gaps);
        Assert.Empty(totals.Overlaps);
    }

    [Fact]
    public void TouchingSegmentsAreAdjacencyAndNotOverlap()
    {
        // Intervals are measured only when the sweep advances, so a boundary shared by two segments contributes
        // nothing: reporting it as double-counted time would put a phantom overlap on every sequential waterfall.
        var segments = new[]
        {
            Seg(SegmentKind.Connect, 0, 1_000),
            Seg(SegmentKind.Tls, 1_000, 1_000),
            Seg(SegmentKind.Upload, 2_000, 1_000),
        };

        var totals = RunesvanerSegmentDerivation.Measure(segments, 3_000);

        Assert.Equal(0, totals.OverlapUs);
        Assert.Empty(totals.Overlaps);
        Assert.Equal(3_000, totals.CoveredUs);
    }

    [Fact]
    public void GapsBetweenSegmentsAreReportedWhereTheyActuallyAre()
    {
        var segments = new[]
        {
            Seg(SegmentKind.Queue, 0, 1_000),
            Seg(SegmentKind.Generation, 2_000, 1_000),
        };

        var totals = RunesvanerSegmentDerivation.Measure(segments, 4_000);

        Assert.Equal(
            new[] { (1_000L, 1_000L), (3_000L, 1_000L) },
            totals.Gaps.Select(gap => (gap.StartOffsetUs, gap.DurationUs)).ToArray());

        Assert.Equal(2_000, totals.CoveredUs);
        Assert.Equal(2_000, totals.ResidualUs);
    }

    [Fact]
    public void LeadingSlackBeforeTheFirstSegmentIsNotLost()
    {
        var segments = new[] { Seg(SegmentKind.Connect, 400, 600) };

        var totals = RunesvanerSegmentDerivation.Measure(segments, 1_000);

        var gap = Assert.Single(totals.Gaps);

        Assert.Equal(0, gap.StartOffsetUs);
        Assert.Equal(400, gap.DurationUs);
    }

    [Fact]
    public void OverlappingSegmentsAreAccountedAndLocated()
    {
        // ttft covering the first part of generation is the real shape of a streaming record: the two overlap, and
        // adding them as if sequential would overstate the request.
        var segments = new[]
        {
            Seg(SegmentKind.Ttft, 0, 2_000),
            Seg(SegmentKind.Generation, 0, 5_000, lane: 0),
        };

        var totals = RunesvanerSegmentDerivation.Measure(segments, 5_000);

        Assert.Equal(5_000, totals.CoveredUs);
        Assert.Equal(2_000, totals.OverlapUs);
        Assert.Equal(0, totals.ResidualUs);

        var overlap = Assert.Single(totals.Overlaps);

        Assert.Equal(SegmentKind.Overlap, overlap.Kind);
        Assert.Equal(0, overlap.StartOffsetUs);
        Assert.Equal(2_000, overlap.DurationUs);
        Assert.Equal(2, overlap.Lane);
        Assert.Equal(SegmentMeasurement.Derived, overlap.Measurement);

        // The identity the whole scheme rests on.
        Assert.Equal(
            segments.Sum(segment => segment.DurationUs),
            totals.CoveredUs + totals.OverlapUs);
    }

    [Fact]
    public void ThreeConcurrentSegmentsCountTheExtraLanes()
    {
        var segments = new[]
        {
            Seg(SegmentKind.VectorSearch, 0, 1_000, lane: 1),
            Seg(SegmentKind.VectorSearch, 0, 1_000, lane: 2),
            Seg(SegmentKind.Tool, 0, 1_000, lane: 3),
        };

        var totals = RunesvanerSegmentDerivation.Measure(segments, 1_000);

        Assert.Equal(1_000, totals.CoveredUs);
        Assert.Equal(2_000, totals.OverlapUs);
        Assert.Equal(0, totals.ResidualUs);

        var overlap = Assert.Single(totals.Overlaps);

        // One bar for the interval, with the concurrency written where a reader can see it.
        Assert.Equal(3, overlap.Lane);
    }

    [Fact]
    public void SegmentsSpanningBeyondTheReportedDurationAreReportedNotHidden()
    {
        // A caller that reports a shorter total than its own segments span is a real situation (a stopwatch around
        // part of the work, a scope completed before a late segment arrived). Clamping the surplus into the
        // residual, or dropping it, would make the numbers add up while lying about the request.
        var segments = new[]
        {
            Seg(SegmentKind.Queue, 0, 1_000),
            Seg(SegmentKind.Generation, 1_000, 3_000),
        };

        var totals = RunesvanerSegmentDerivation.Measure(segments, 2_000);

        Assert.Equal(0, totals.ResidualUs);
        Assert.Equal(2_000, totals.ExcessUs);
        Assert.Empty(totals.Gaps);
    }

    [Fact]
    public void AZeroDurationRequestHasNoImaginaryGaps()
    {
        var segments = new[] { Seg(SegmentKind.Queue, 0, 0) };
        var totals = RunesvanerSegmentDerivation.Measure(segments, 0);

        Assert.Equal(0, totals.ResidualUs);
        Assert.Empty(totals.Gaps);
    }

    [Fact]
    public void InputOrderAndNegativeOffsetsDoNotChangeTheResult()
    {
        var forward = new[]
        {
            Seg(SegmentKind.Connect, 0, 1_000),
            Seg(SegmentKind.Generation, 1_000, 2_000),
        };

        var shuffled = new[]
        {
            Seg(SegmentKind.Generation, 1_000, 2_000),
            Seg(SegmentKind.Connect, -50, 1_050),
        };

        Assert.Equal(
            RunesvanerSegmentDerivation.Measure(forward, 3_000).CoveredUs,
            RunesvanerSegmentDerivation.Measure(shuffled, 3_000).CoveredUs);
    }

    [Fact]
    public void DeriveAppendsGapsThenOverlaps()
    {
        var segments = new[]
        {
            Seg(SegmentKind.Ttft, 0, 1_000),
            Seg(SegmentKind.Generation, 500, 1_000),
        };

        var derived = RunesvanerSegmentDerivation.Derive(segments, 3_000);

        // Positional, by contract: gaps first (they are intervals on the timeline, and a waterfall lays them out
        // by offset), then the overlap accounting bars.
        Assert.Equal(
            new[] { SegmentKind.Unaccounted, SegmentKind.Overlap },
            derived.Select(segment => segment.Kind).ToArray());

        // Nothing here pretends to be measured.
        Assert.All(
            derived,
            segment => Assert.DoesNotContain(
                segment.Measurement,
                new[] { SegmentMeasurement.HttpDiagnostic, SegmentMeasurement.Stopwatch }));
    }

    [Fact]
    public void AlreadyCoveredRequestsGainNothing()
    {
        var segments = new[] { Seg(SegmentKind.Generation, 0, 1_000) };

        Assert.Empty(RunesvanerSegmentDerivation.Derive(segments, 1_000));
    }

    [Fact]
    public void SumsMatchTheUnionPlusOverlapForAnArbitraryMix()
    {
        var random = new Random(20261231);
        var segments = new List<RunesvanerSegment>();

        for (var i = 0; i < 40; i++)
        {
            segments.Add(new RunesvanerSegment(
                SegmentKind.Generation,
                random.Next(0, 10_000),
                random.Next(1, 500),
                false,
                SegmentMeasurement.Stopwatch,
                random.Next(0, 3)));
        }

        var durationUs = 12_000L;
        var totals = RunesvanerSegmentDerivation.Measure(segments, durationUs);
        var sorted = segments
            .Select(segment => (Start: Math.Max(0, segment.StartOffsetUs), End: Math.Max(0, segment.StartOffsetUs) + segment.DurationUs))
            .OrderBy(pair => pair.Start)
            .ToArray();

        // Independent recomputation of the union by brute force over 1-microsecond buckets.
        var union = 0L;
        var sum = 0L;

        foreach (var (start, end) in sorted)
        {
            sum += end - start;
        }

        var cursor = long.MinValue;

        foreach (var (start, end) in sorted)
        {
            if (cursor < start)
            {
                cursor = start;
            }

            if (end > cursor)
            {
                union += end - cursor;
                cursor = end;
            }
        }

        Assert.Equal(union, totals.CoveredUs);
        Assert.Equal(sum - union, totals.OverlapUs);
    }


    [Fact]
    public void TheRecorderStoresTheResidualItComputed()
    {
        // Wiring, not arithmetic: derivation that no caller reaches is how docs/06 AC-037 stayed unmet while the
        // formulas above were all correct.
        var store = new RecordingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat, "test", "echo-1", null)))
        {
            request.RecordSegment(Seg(SegmentKind.Connect, 0, 1_000));
            request.RecordSegment(Seg(SegmentKind.Generation, 4_000, 2_000));
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 7_000, null));
        }

        var record = Assert.Single(store.Records);

        Assert.Contains(record.Segments, segment => segment.Kind == SegmentKind.Unaccounted);

        // The stored rows must reconstruct the total: 3s measured + 4s unexplained across two gaps.
        var covered = record.Segments
            .Where(segment => segment.Kind != SegmentKind.Unaccounted)
            .Sum(segment => segment.DurationUs);

        var residual = record.Segments
            .Where(segment => segment.Kind == SegmentKind.Unaccounted)
            .Sum(segment => segment.DurationUs);

        Assert.Equal(3_000, covered);
        Assert.Equal(4_000, residual);
        Assert.Equal(record.DurationUs, covered + residual);
    }

    [Fact]
    public void TheRecorderStoresOverlapForConcurrentSegments()
    {
        var store = new RecordingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat, "test", "echo-1", null)))
        {
            request.RecordSegment(Seg(SegmentKind.Ttft, 0, 3_000));
            request.RecordSegment(Seg(SegmentKind.Generation, 0, 5_000));
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 5_000, null));
        }

        var record = Assert.Single(store.Records);

        var overlap = Assert.Single(record.Segments, segment => segment.Kind == SegmentKind.Overlap);

        Assert.Equal(3_000, overlap.DurationUs);
        Assert.Equal(2, overlap.Lane);

        // Nothing is double-counted into the total: the overlap row explains why the durations add to more.
        Assert.Equal(8_000, record.Segments
            .Where(segment => segment.Kind != SegmentKind.Overlap)
            .Sum(segment => segment.DurationUs));
        Assert.Equal(5_000, record.DurationUs);
    }

    [Fact]
    public void AnUninstrumentedRecordGainsNoImaginarySegments()
    {
        // "Nothing captured" has to stay distinguishable from "everything unexplained": Studio shows the first as
        // an empty waterfall on purpose, and a full-width grey bar would claim a measurement that never happened.
        var store = new RecordingStore();
        var recorder = new RunesvanerRecorder(store, new RunesvanerOptions { Enabled = true });

        using (var request = recorder.StartRequest(new RunesvanerRequestInfo(
            RunesvanerOperation.Chat, "test", "echo-1", null)))
        {
            request.Complete(new RunesvanerRequestResult(RequestStatus.Ok, 9_000, null));
        }

        Assert.Empty(Assert.Single(store.Records).Segments);
    }

    private sealed class RecordingStore : IRunesvanerStore
    {
        public List<RunesvanerRequestRecord> Records { get; } = [];

        public ValueTask WriteAsync(
            RunesvanerRequestRecord record,
            CancellationToken cancellationToken = default)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private static RunesvanerSegment Seg(
        SegmentKind kind,
        long startUs,
        long durationUs,
        int lane = 0)
        => new(kind, startUs, durationUs, false, SegmentMeasurement.Stopwatch, lane);
}
