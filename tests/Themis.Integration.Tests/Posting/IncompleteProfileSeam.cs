namespace Themis.Integration.Tests.Posting;

/// <summary>
/// The incomplete-profile test seam of milestone 2 step 5 (P5-13; docs/development/test-seams.md). Since step 5 the
/// milestone 1 fixture's posting profile is complete for TRADE_GOODS, and ITEM.CREATE and POSTING_PROFILE_RULE.END refuse to
/// leave a gap (R-PP-05, D-71), so no command can produce the incomplete profile the R-PP-02 tests need to prove the
/// resolver's last defence. This seam removes fixture rules directly as the test server's superuser, through the shared
/// cleanup seam, and puts the fixture's rules back when disposed. It lives in the integration test project only: no
/// production assembly can reach it, which IncompleteProfileSeamTests proves.
/// </summary>
internal sealed class IncompleteProfileSeam : IAsyncDisposable
{
    private readonly PostgresFixture _db;
    private readonly CancellationToken _cancellationToken;

    private IncompleteProfileSeam(PostgresFixture db, CancellationToken cancellationToken)
    {
        _db = db;
        _cancellationToken = cancellationToken;
    }

    /// <summary>Removes the rules, so resolution finds no rule for what they mapped (R-PP-02); dispose to restore the fixture's rules.</summary>
    public static async Task<IncompleteProfileSeam> WithoutRulesAsync(PostgresFixture db, CancellationToken cancellationToken, params Guid[] ruleIds)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ruleIds);
        string ids = string.Join(", ", ruleIds.Select(id => $"'{id}'"));
        await db.CleanupAsync($"DELETE FROM kernel.posting_profile_rule WHERE id IN ({ids})", cancellationToken);
        return new IncompleteProfileSeam(db, cancellationToken);
    }

    public async ValueTask DisposeAsync() => await _db.RestoreGeneralLedgerFixtureAsync(_cancellationToken);
}
