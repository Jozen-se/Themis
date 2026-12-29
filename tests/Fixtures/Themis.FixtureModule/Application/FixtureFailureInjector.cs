using System.Collections.Concurrent;
using System.Data.Common;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.FixtureModule.Application;

/// <summary>
/// Raises the injected failures after the handler's business write. The first serialization failure fires once per
/// idempotency key, so the pipeline's retry (D-41) sees a clean second attempt; the other fires every time and is counted.
/// </summary>
internal sealed class FixtureFailureInjector
{
    private readonly ConcurrentDictionary<string, int> _everyAttempt = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _alreadyFailed = new(StringComparer.Ordinal);

    /// <summary>How often a command with this key ran into <see cref="Contracts.FixtureFailure.SerializationFailureOnEveryAttempt"/>.</summary>
    public int AttemptsOf(string idempotencyKey) => _everyAttempt.GetValueOrDefault(idempotencyKey);

    public async Task ApplyAsync(FixtureFailureContext context, CancellationToken cancellationToken)
    {
        switch (context.Failure)
        {
            case Contracts.FixtureFailure.ThrowAfterWrite:
                throw new InvalidOperationException("Injected failure after the business write (fixture).");
            case Contracts.FixtureFailure.SerializationFailureOnFirstAttempt:
                if (_alreadyFailed.TryAdd(context.IdempotencyKey, 0))
                {
                    throw new InjectedSerializationFailure();
                }

                break;
            case Contracts.FixtureFailure.SerializationFailureOnEveryAttempt:
                _everyAttempt.AddOrUpdate(context.IdempotencyKey, 1, (_, attempts) => attempts + 1);
                throw new InjectedSerializationFailure();
            case Contracts.FixtureFailure.WriteKernelTable:
                await context.WriteKernelTableAsync(cancellationToken);
                break;
            case Contracts.FixtureFailure.NumericOverflowAfterWrite when context.OverflowAsync is { } overflow:
                await overflow(cancellationToken);
                break;
            case Contracts.FixtureFailure.UndeclaredRoleAfterWrite when context.UndeclaredRoleAsync is { } undeclared:
                await undeclared(cancellationToken);
                break;
            case Contracts.FixtureFailure.UndeclaredRoleCaughtAfterWrite when context.UndeclaredRoleAsync is { } undeclared:
                try
                {
                    await undeclared(cancellationToken);
                }
                catch (DatabaseRoleRefusedException)
                {
                    // The point of the injection: the handler hides the refusal.
                }

                break;
            default:
                break;
        }
    }

    /// <summary>The database exception a serialization failure raises, with the SQLSTATE the pipeline retries on (D-41).</summary>
    internal sealed class InjectedSerializationFailure : DbException
    {
        public InjectedSerializationFailure()
            : base("40001: could not serialize access due to concurrent update (injected by the fixture module)")
        {
        }

        public override string SqlState => "40001";
    }
}

internal sealed record FixtureFailureContext(Contracts.FixtureFailure Failure, string IdempotencyKey, Func<CancellationToken, Task> WriteKernelTableAsync, Func<CancellationToken, Task>? OverflowAsync = null, Func<CancellationToken, Task>? UndeclaredRoleAsync = null);
