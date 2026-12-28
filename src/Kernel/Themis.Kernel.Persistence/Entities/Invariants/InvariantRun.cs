namespace Themis.Kernel.Persistence.Entities.Invariants;

/// <summary>
/// One completed run of the invariant check program (milestone 2 step 14; D-80, P14-5): insert-only, written by Themis.InvariantCheck as
/// themis_invariant and read by the kernel role. Both times are the database's clock.
/// </summary>
internal sealed class InvariantRun
{
    public required Guid Id { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required DateTimeOffset FinishedAt { get; init; }

    public required string RunnerVersion { get; init; }

    /// <summary>SHA-256 over the names and contents of the query files, 64 lower case hexadecimal digits.</summary>
    public required string QueryHash { get; init; }
}

/// <summary>
/// The violating rows of one invariant in one company, or without a company, which counts for every company (D-80, P14-5). The company
/// has no foreign key, so that a row naming a company that does not exist is still recorded.
/// </summary>
internal sealed class InvariantFinding
{
    public required Guid Id { get; init; }

    public required Guid RunId { get; init; }

    public required string InvariantId { get; init; }

    public Guid? CompanyId { get; init; }

    public required long RowCount { get; init; }

    /// <summary>A JSON array of the first 20 rows, each an object of column name and value as text.</summary>
    public required string Sample { get; init; }
}
