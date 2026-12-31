namespace Runesvaner;

/// <summary>Aggregated cost for one provider/model pair.</summary>
public sealed record RunesvanerCostSummary(
    string Provider,
    string Model,
    int Requests,
    int Priced,
    int Partial,
    int Unknown,
    decimal Total);

/// <summary>Aggregates request records into provider/model cost summaries.</summary>
public static class RunesvanerCostAggregator
{
    /// <summary>Groups records by provider/model and sums known and partial costs.</summary>
    public static IReadOnlyList<RunesvanerCostSummary> Aggregate(
        IEnumerable<RunesvanerRequestRecord> records)
    {
        return records
            .GroupBy(record => new
            {
                Provider = record.Provider ?? "-",
                Model = record.RequestModel ?? record.ResponseModel ?? "-"
            })
            .Select(group => new RunesvanerCostSummary(
                group.Key.Provider,
                group.Key.Model,
                group.Count(),
                group.Count(record => record.Cost?.Status == CostStatus.Known),
                group.Count(record => record.Cost?.Status == CostStatus.Partial),
                group.Count(record => record.Cost?.Status == CostStatus.Unknown),
                group.Sum(record =>
                    record.Cost is { Status: CostStatus.Known or CostStatus.Partial, Total: { } total }
                        ? total * (decimal)record.SamplingWeight
                        : 0m)))
            .OrderByDescending(summary => summary.Total)
            .ThenBy(summary => summary.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(summary => summary.Model, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Aggregates a stream of records without materializing them. A cost summary needs the whole capture, but
    /// it does not need to hold the whole capture: fold each record as it arrives.
    /// </summary>
    /// <param name="records">The records to fold, in any order.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static async Task<IReadOnlyList<RunesvanerCostSummary>> AggregateAsync(
        IAsyncEnumerable<RunesvanerRequestRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        var accumulator = new Accumulator();

        await foreach (var record in records.ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            accumulator.Add(record);
        }

        return accumulator.Summarize();
    }

    /// <summary>Incremental accumulator behind <see cref="Aggregate"/> and <see cref="AggregateAsync"/>.</summary>
    public sealed class Accumulator
    {
        private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);

        /// <summary>Folds one record into its provider/model bucket.</summary>
        /// <param name="record">The record to fold.</param>
        public void Add(RunesvanerRequestRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);

            var provider = record.Provider ?? "-";
            var model = record.RequestModel ?? record.ResponseModel ?? "-";
            var key = $"{provider}\n{model}";

            if (!_buckets.TryGetValue(key, out var bucket))
            {
                bucket = new Bucket(provider, model);
                _buckets[key] = bucket;
            }

            bucket.Add(record);
        }

        /// <summary>Returns the summaries in the same order the batch overload produces.</summary>
        public IReadOnlyList<RunesvanerCostSummary> Summarize()
            => _buckets.Values
                .Select(bucket => bucket.Summarize())
                .OrderByDescending(summary => summary.Total)
                .ThenBy(summary => summary.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(summary => summary.Model, StringComparer.OrdinalIgnoreCase)
                .ToArray();

        private sealed class Bucket(string provider, string model)
        {
            private int _requests;
            private int _priced;
            private int _partial;
            private int _unknown;
            private decimal _total;

            public void Add(RunesvanerRequestRecord record)
            {
                _requests++;

                switch (record.Cost?.Status)
                {
                    case CostStatus.Known:
                        _priced++;
                        break;
                    case CostStatus.Partial:
                        _partial++;
                        break;
                    case CostStatus.Unknown:
                        _unknown++;
                        break;
                }

                if (record.Cost is { Status: CostStatus.Known or CostStatus.Partial, Total: { } total })
                {
                    _total += total * (decimal)record.SamplingWeight;
                }
            }

            public RunesvanerCostSummary Summarize()
                => new(provider, model, _requests, _priced, _partial, _unknown, _total);
        }
    }
}