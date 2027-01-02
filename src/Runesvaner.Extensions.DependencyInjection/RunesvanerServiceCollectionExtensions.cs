using Microsoft.Extensions.DependencyInjection;
using Runesvaner.Storage.Jsonl;
using Runesvaner.Storage.Sqlite;

namespace Runesvaner;

/// <summary>Dependency injection registration for Runesvaner.</summary>
public static class RunesvanerServiceCollectionExtensions
{
    /// <summary>The SQLite database file name under StoragePath.</summary>
    public const string SqliteFileName = "runesvaner.db";

    /// <summary>Registers options, the selected store, a recorder, and a query store.</summary>
    public static IServiceCollection AddRunesvaner(
        this IServiceCollection services,
        Action<RunesvanerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new RunesvanerOptions();
        configure?.Invoke(options);
        Validate(options);

        services.AddSingleton(options);
        services.AddSingleton(provider => new RunesvanerStoreHolder(CreateStore(provider, options)));
        services.AddSingleton<RunesvanerSelfMonitor>();
        services.AddSingleton(provider => new RunesvanerBudgetTracker(options.Budget));
        services.AddSingleton<IRunesvanerStore>(provider =>
        {
            var raw = provider.GetRequiredService<RunesvanerStoreHolder>().Store;

            return options.EnableBackgroundWriter
                ? new RunesvanerBackgroundStore(
                    raw,
                    options,
                    provider.GetRequiredService<RunesvanerSelfMonitor>())
                : raw;
        });
        services.AddSingleton<IRunesvanerRecorder>(provider =>
            new RunesvanerRecorder(
                provider.GetRequiredService<IRunesvanerStore>(),
                options,
                budget: provider.GetRequiredService<RunesvanerBudgetTracker>(),
                monitor: provider.GetRequiredService<RunesvanerSelfMonitor>()));

        services.AddSingleton<IRunesvanerQueryStore>(provider =>
        {
            if (options.QueryStoreFactory is { } queryFactory)
            {
                return queryFactory(provider)
                    ?? throw new InvalidDataException("RunesvanerOptions.QueryStoreFactory returned null.");
            }

            var raw = provider.GetRequiredService<RunesvanerStoreHolder>().Store;

            if (options.StoreFactory is not null)
            {
                // A custom store acts as the query side when it can. Otherwise the operator has to say how
                // reads work: quietly falling back to a file reader would read a different capture than the
                // one being written.
                return raw as IRunesvanerQueryStore
                    ?? throw new InvalidDataException(
                        "RunesvanerOptions.StoreFactory returned a store that is not a query store. "
                        + "Set QueryStoreFactory too, or have the store implement IRunesvanerQueryStore.");
            }

            if (options.StorageMode == StorageMode.Jsonl)
            {
                return new JsonlRunesvanerQueryStore(options.StoragePath);
            }

            return raw as IRunesvanerQueryStore
                ?? throw new InvalidOperationException(
                    $"Storage mode '{options.StorageMode}' does not provide a query store.");
        });

        return services;
    }

    private static IRunesvanerStore CreateStore(IServiceProvider provider, RunesvanerOptions options)
    {
        if (options.StoreFactory is { } factory)
        {
            // A factory-supplied store still sits behind the background writer unless the caller disabled
            // it: durability isolation belongs to the pipeline, not to a particular backend.
            return factory(provider)
                ?? throw new InvalidDataException("RunesvanerOptions.StoreFactory returned null.");
        }

        return options.StorageMode switch
        {
            StorageMode.Jsonl => new JsonlRunesvanerStore(options.StoragePath, null, options),
            StorageMode.Sqlite => new SqliteRunesvanerStore(
                Path.Combine(options.StoragePath, SqliteFileName),
                options),
            // Retention settings are honoured in every mode, including this one. The in-memory store used to be
            // constructed without options, so the window and budget documented for a capture simply did not apply
            // for as long as the process ran - which for Memory mode is the whole capture.
            StorageMode.Memory => new InMemoryRunesvanerStore(options),
            _ => throw new ArgumentOutOfRangeException(
                nameof(options),
                options.StorageMode,
                "Unsupported storage mode.")
        };
    }

    private static void Validate(RunesvanerOptions options)
    {
        if (options.StorageMode != StorageMode.Memory
            && options.StoreFactory is null
            && string.IsNullOrWhiteSpace(options.StoragePath))
        {
            throw new InvalidOperationException(
                "RunesvanerOptions.StoragePath is required unless StorageMode is Memory.");
        }

        if (options.BackgroundDrainTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "RunesvanerOptions.BackgroundDrainTimeout must be positive.");
        }

        if (options.BackgroundQueueCapacity < 1)
        {
            throw new InvalidOperationException(
                "RunesvanerOptions.BackgroundQueueCapacity must be at least 1.");
        }

        if (options.MaxCapturedCharacters < 1)
        {
            throw new InvalidOperationException(
                "RunesvanerOptions.MaxCapturedCharacters must be at least 1.");
        }

        if (options.MaxCapturedHeaders < 1)
        {
            throw new InvalidOperationException(
                "RunesvanerOptions.MaxCapturedHeaders must be at least 1.");
        }

        if (options.MaxHeaderValueLength < 1)
        {
            throw new InvalidOperationException(
                "RunesvanerOptions.MaxHeaderValueLength must be at least 1.");
        }

        var forbidden = options.BuildHeaderPolicy().FindForbidden();

        if (forbidden.Count > 0)
        {
            // Refusing loudly at startup beats quietly dropping the header: an operator who allowlisted
            // Authorization wants to know the capture refused it, not to discover weeks later that the column
            // they are diagnosing with is empty. docs/09-security-privacy.md §3.3 keeps the denylist absolute for
            // exactly this reason - these names carry credentials, and a capture file is shared.
            throw new InvalidOperationException(
                $"RunesvanerOptions.CollectRequestHeaders or CollectResponseHeaders names headers on the fixed " +
                $"denylist, which cannot be collected: {string.Join(", ", forbidden)}. " +
                "Remove them, or see docs/09-security-privacy.md §3.3 for why they are refused.");
        }

        if (options.ContentCapture == ContentCaptureMode.Full && options.ContentRedactor is null)
        {
            // Full capture stores user-authored text. docs/09-security-privacy.md §3.4 forbids keys and
            // cookies in anything Runesvaner writes, so capturing verbatim without a redactor must be a
            // deliberate act with a named redactor, not the accidental result of a field left null.
            throw new InvalidOperationException(
                "ContentCapture.Full requires a ContentRedactor.");
        }
    }
}

internal sealed class RunesvanerStoreHolder(IRunesvanerStore store) : IDisposable
{
    public IRunesvanerStore Store { get; } = store;

    public void Dispose() => (Store as IDisposable)?.Dispose();
}