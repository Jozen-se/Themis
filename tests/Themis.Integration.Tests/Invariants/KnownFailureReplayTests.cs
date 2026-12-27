namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// Replays every random sequence that once failed (MC-3, merge controls task), from its stored list of commands under
/// Invariants/known-failures, in every CI run, in the job "Build and test"; the new random sequences run beside it in the job
/// "Random sequences". A list holds the commands and not a seed, because a change to the generator changes what a seed produces. To store a new one, paste the stored form a failing
/// property run prints into a new file there, and add "Expect" (an HTTP status) to the commands whose answer proves the fix.
/// A failure of the concurrent variant cannot be stored: it is two lists whose outcome depends on timing, and has only its seed.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Replay")]
public sealed class KnownFailureReplayTests : IAsyncLifetime
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Invariants", "known-failures");

    private readonly InvariantPropertyTests _pipeline;

    public KnownFailureReplayTests(PostgresFixture db)
    {
        _pipeline = new InvariantPropertyTests(db);
    }

    public static TheoryData<string> StoredLists => [.. Directory.EnumerateFiles(Folder, "*.json").Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal)];

    public ValueTask InitializeAsync() => _pipeline.InitializeAsync();

    public ValueTask DisposeAsync() => _pipeline.DisposeAsync();

    [Theory]
    [MemberData(nameof(StoredLists))]
    public async Task I_01_I_02_I_03_I_04_I_06_I_08_I_09_I_15_I_16_I_17_I_18_and_I_19_hold_after_every_command_of_a_stored_known_failure(string file) =>
        await _pipeline.ReplayAsync(await File.ReadAllTextAsync(Path.Combine(Folder, file), TestContext.Current.CancellationToken));

    [Fact]
    public void MC_3_the_stored_form_of_a_random_sequence_reads_back_as_the_same_sequence() =>
        Assert.All(InvariantPropertyTests.StoredFormRoundTrips(500), trip =>
        {
            Assert.Equal(trip.Written, trip.Reread);
            Assert.Equal(trip.Readable, trip.ReadableReread);
        });
}
