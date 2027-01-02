# Billing reconciliation example

> **Illustrative data.** The two captures in `capture/` were produced by
> `samples/Runesvaner.Sample.RealProvider` against a local OpenAI-compatible mock, and `billing.csv` is a synthetic
> provider bill. Replace it with a real provider billing export to verify your own invoice; these numbers are not a
> price accuracy claim.

`reconcile` compares recorded cost with a provider billing CSV keyed by `provider`, `model`, `amount`, and
`currency`. A header row is optional, `#` starts a comment, and currency defaults to `USD` when omitted.

```bash
dotnet run --project src/Runesvaner.Cli -c Release -- reconcile \
  --path examples/reconcile/capture \
  --billing examples/reconcile/billing.csv
```

Captured output:

```text
Billing reconciliation: 2 provider/model pair(s)
Threshold: 5.0%

Provider          Model                 Currency    Recorded      Billed   Difference    Diff %  Calls  Attempts  AtRisk
anthropic         claude-opus-5.5       USD          0.023640    0.023640    0.000000     0.00      1         1       0
azure-openai      gpt-5                 USD          0.007422    0.007420    0.000002     0.03      1         1       0

Recorded: 0.031062 USD; Billed: 0.031060 USD; Difference: 0.000002 USD
Result: within tolerance
```

- `--threshold <percent>` changes the tolerance (default `5`).
- The command exits `0` when every row is within tolerance and `1` when it is not, so it can gate a release or a
  monthly check.
- `Attempts` / `AtRisk` surface retried calls that may have been billed twice (see the retry duplicate-billing
  evidence in [docs/06-observability-model.md](../../docs/06-observability-model.md) §7.3).

To build your own example from real traffic: run `samples/Runesvaner.Sample.RealProvider` (or your app) with a JSON
price table, export the provider's invoice as the same four columns, and run `reconcile` against the capture.
