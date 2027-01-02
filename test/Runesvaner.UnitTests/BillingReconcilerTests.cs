using Runesvaner;

namespace Runesvaner.UnitTests;

public sealed class BillingReconcilerTests
{
    [Fact]
    public void Reconcile_ReportsDifferenceAndTolerance()
    {
        var records = new[]
        {
            CreateRecord("openai", "gpt-5", 0.010m, CostStatus.Known),
            CreateRecord("openai", "gpt-5", 0.004m, CostStatus.Partial),
            CreateRecord("anthropic", "claude-opus-5.5", 0.012m, CostStatus.Known)
        };

        var billing = new[]
        {
            new RunesvanerBillingLine("openai", "gpt-5", 0.014m),
            new RunesvanerBillingLine("anthropic", "claude-opus-5.5", 0.010m)
        };

        var report = RunesvanerBillingReconciler.Reconcile(records, billing);

        Assert.Equal(2, report.Rows.Count);
        Assert.Equal(0.026m, report.RecordedTotal);
        Assert.Equal(0.024m, report.BilledTotal);
        Assert.Equal(0.002m, report.DifferenceTotal);
        Assert.False(report.WithinTolerance(5));

        var openAi = Assert.Single(report.Rows, row => row.Provider == "openai");
        Assert.Equal(0.014m, openAi.Recorded);
        Assert.Equal(0m, openAi.Difference);

        var anthropic = Assert.Single(report.Rows, row => row.Provider == "anthropic");
        Assert.Equal(20d, anthropic.DifferencePercent, 3);
    }

    [Fact]
    public void ParseLines_HandlesHeaderQuotesAndComments()
    {
        var lines = new[]
        {
            "provider,model,amount,currency",
            "\"openai\",\"gpt-5\",1.25,USD",
            "# ignored",
            "anthropic,claude-opus-5.5,0.5"
        };

        var parsed = RunesvanerBillingCsv.ParseLines(lines);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("openai", parsed[0].Provider);
        Assert.Equal("gpt-5", parsed[0].Model);
        Assert.Equal(1.25m, parsed[0].Amount);
        Assert.Equal("USD", parsed[1].Currency);
    }

    private static RunesvanerRequestRecord CreateRecord(
        string provider,
        string model,
        decimal total,
        CostStatus status) => new(
        "runesvaner.request.v1",
        Guid.NewGuid().ToString("N"),
        "Chat",
        provider,
        model,
        model,
        DateTimeOffset.UtcNow,
        1_000,
        null,
        "Ok",
        null,
        [],
        null,
        new CostBreakdown("USD", null, null, null, null, total, status, "test-1"),
        null,
        null);

    [Fact]
    public void ReconcileSeparatesCurrenciesAndReportsRetriedAttempts()
    {
        var records = new[]
        {
            // One logical call that the provider answered twice, the second time successfully.
            Record("a-1", "openai", "gpt-5", 0.002m, "USD", attempt: 2, duplicate: true),
            Record("a-2", "openai", "gpt-5", 0.001m, "USD", attempt: 1, duplicate: false),

            // The same model billed in another currency must not be added into the USD row.
            Record("a-3", "openai", "gpt-5", 0.004m, "EUR", attempt: 1, duplicate: false),
        };

        var billing = new[]
        {
            new RunesvanerBillingLine("openai", "gpt-5", 0.003m, "USD"),
            new RunesvanerBillingLine("openai", "gpt-5", 0.005m, "EUR"),
        };

        var report = RunesvanerBillingReconciler.Reconcile(records, billing);

        var usd = Assert.Single(report.Rows, row => row.Currency == "USD");
        var eur = Assert.Single(report.Rows, row => row.Currency == "EUR");

        Assert.Equal(0.003m, usd.Recorded);
        Assert.Equal(0.000m, usd.Difference);
        Assert.Equal(2, usd.Requests);
        Assert.Equal(3, usd.Attempts);
        Assert.Equal(1, usd.DuplicateBillingRisk);
        // The EUR row carries only the EUR bill; summing the two currencies would be meaningless.
        Assert.Equal(0.004m, eur.Recorded);
        Assert.Equal(0.005m, eur.Billed);
        Assert.Equal(-0.001m, eur.Difference);
        Assert.Equal("USD", usd.Currency);

        Assert.Equal(4, report.AttemptsTotal);
        Assert.Equal(1, report.DuplicateBillingRiskTotal);
    }

    private static RunesvanerRequestRecord Record(
        string id,
        string provider,
        string model,
        decimal amount,
        string currency,
        int attempt,
        bool duplicate) => new(
        "runesvaner.request.v1",
        id,
        "Chat",
        provider,
        model,
        model,
        new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
        1_000,
        null,
        "Ok",
        new RunesvanerUsage(100, 50, null, null, UsageSource.Provider),
        [],
        null,
        new CostBreakdown(currency, amount, 0m, 0m, null, amount, CostStatus.Known, "v1", $"{provider}/{model}"),
        null,
        "session-reconcile",
        null,
        attempt,
        duplicate);
}
