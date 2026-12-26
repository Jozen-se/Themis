using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Identity;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// The races of the user, role and role assignment commands (milestone 2 step 13; R-LED-08 lock class 0b, R-SEC-02, RR-45). The
/// identity seam holds one command while the other runs (docs/development/test-seams.md); every race asserts zero retries, so a
/// deadlock the dispatcher retried cannot pass as a slow success.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AccessControlRaceTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private const string West = "Etc/GMT+12";
    private const string East = "Pacific/Kiritimati";

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public AccessControlRaceTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    /// <summary>Runs the first command into the hold, starts the second, proves that it waits on a lock, and lets both finish.</summary>
    private async Task<(CommandReply First, CommandReply Second)> RaceAsync(SeamHold hold, Func<Task<CommandReply>> first, Func<Task<CommandReply>> second)
    {
        Task<CommandReply> held = first();
        await hold.Paused.WaitAsync(SeamHold.Wait, Ct);
        Task<CommandReply> waiting = second();
        await _access.Host.WaitForLockWaiterAsync(Ct);
        Assert.False(waiting.IsCompleted);
        hold.Release();
        (CommandReply, CommandReply) replies = (await held, await waiting);
        Assert.Equal(0L, _access.Host.Retries);
        return replies;
    }

    private SeamHold HoldAfterLock(string command)
    {
        SeamHold hold = new();
        _access.Host.IdentitySeam.AfterAccessLock = (seen, cancellationToken) => seen == command ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
        return hold;
    }

    [Fact]
    public async Task R_SEC_02_R_LED_08_two_ASSIGN_that_together_make_a_conflict_pair_the_second_waits_for_the_access_lock_and_is_refused()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid reopener, _) = await _access.CreateRoleAsync("FISCAL_PERIOD.REOPEN");

        (CommandReply won, CommandReply lost) = await RaceAsync(HoldAfterLock("ROLE_ASSIGNMENT.ASSIGN"), () => _access.TryAssignAsync(user, poster), () => _access.TryAssignAsync(user, reopener));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (lost.Status, lost.RuleId, lost.Code));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_SEC_02_R_LED_08_ASSIGN_against_a_SET_PERMISSIONS_that_completes_the_pair_is_never_both_accepted(bool assignFirst)
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid poster, _) = await _access.CreateRoleAsync("MANUAL_JOURNAL.POST");
        (Guid other, _) = await _access.CreateRoleAsync("ITEM.READ");
        await _access.AssignAsync(user, poster);
        Task<CommandReply> Assign() => _access.TryAssignAsync(user, other);
        Task<CommandReply> Set() => _access.SetPermissionsAsync(other, 2, "FISCAL_PERIOD.REOPEN");

        (CommandReply won, CommandReply lost) = await RaceAsync(
            HoldAfterLock(assignFirst ? "ROLE_ASSIGNMENT.ASSIGN" : "ROLE.SET_PERMISSIONS"), assignFirst ? Assign : Set, assignFirst ? Set : Assign);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (lost.Status, lost.RuleId, lost.Code));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_SEC_02_R_LED_08_ASSIGN_against_a_SOD_CONFLICT_CREATE_of_the_pair_it_completes_is_never_both_accepted(bool assignFirst)
    {
        // A pair of its own for each case: the class shares one database, and no command deletes a pair.
        string permission = assignFirst ? "ITEM.READ" : "LOT.READ";
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid one, _) = await _access.CreateRoleAsync("AUDIT.READ_PERSONAL_DATA");
        (Guid other, _) = await _access.CreateRoleAsync(permission);
        await _access.AssignAsync(user, one);
        Task<CommandReply> Assign() => _access.TryAssignAsync(user, other);
        Task<CommandReply> Create() => _access.PostAsync(SodConflictRoutes.SodConflicts, new { permissionA = "AUDIT.READ_PERSONAL_DATA", permissionB = permission });

        (CommandReply won, CommandReply lost) = await RaceAsync(
            HoldAfterLock(assignFirst ? "ROLE_ASSIGNMENT.ASSIGN" : "SOD_CONFLICT.CREATE"), assignFirst ? Assign : Create, assignFirst ? Create : Assign);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal(assignFirst ? 0L : 1L, await _access.ScalarAsync("SELECT count(*) FROM kernel.sod_conflict WHERE permission_a = 'AUDIT.READ_PERSONAL_DATA' AND permission_b = @b", ("b", permission)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_SEC_02_R_LED_08_R_TIME_01_ASSIGN_against_a_COMPANY_UPDATE_of_the_time_zone_that_completes_the_pair_is_never_both_accepted(bool assignFirst)
    {
        // Until day 3 in Stockholm, and from day 3 in the other company: apart at UTC-12, overlapping at UTC+14.
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid assigner, _) = await _access.CreateRoleAsync("ROLE_ASSIGNMENT.ASSIGN");
        (Guid reader, _) = await _access.CreateRoleAsync("AUDIT.READ_PERSONAL_DATA");
        await _access.AssignAsync(user, assigner, to: AccessControlHarness.Days(3));
        Task<CommandReply> Assign() => _access.TryAssignAsync(user, reader, from: AccessControlHarness.Days(3), company: company);
        Task<CommandReply> Move() => _access.UpdateCompanyAsync(company, East);
        SeamHold hold = assignFirst ? HoldAfterLock("ROLE_ASSIGNMENT.ASSIGN") : new SeamHold();
        if (!assignFirst)
        {
            _access.Host.CompanyUpdateSeam.AfterVersionedUpdate = (_, cancellationToken) => hold.EnterAsync(cancellationToken);
        }

        (CommandReply won, CommandReply lost) = await RaceAsync(hold, assignFirst ? Assign : Move, assignFirst ? Move : Assign);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-SEC-02", "segregation_of_duties_conflict"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal((assignFirst ? West : East, assignFirst ? 1L : 0L), ((string)(await _access.ScalarAsync("SELECT time_zone FROM kernel.company WHERE id = @id", ("id", company)))!,
            (long)(await _access.ScalarAsync("SELECT count(*) FROM kernel.role_assignment WHERE user_id = @user AND company_id = @company", ("user", user), ("company", company)))!));
    }

    [Fact]
    public async Task R_LED_08_a_COMPANY_UPDATE_of_the_time_zone_and_a_key_field_waits_for_the_access_lock_after_class_0_and_before_any_row_lock()
    {
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid role, _) = await _access.CreateRoleAsync("ITEM.READ");
        SeamHold hold = HoldAfterLock("ROLE_ASSIGNMENT.ASSIGN");
        Task<CommandReply> assign = _access.TryAssignAsync(user, role);
        await hold.Paused.WaitAsync(SeamHold.Wait, Ct);

        Task<CommandReply> move = _access.UpdateCompanyAsync(company, East, TestPersonalData.Name("Moved company"));
        await _access.Host.WaitForLockWaiterAsync(Ct);
        const string waiter = "(SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND classid = 1414024531 AND objid = 2 AND objsubid = 2 AND NOT granted)";
        object? waiting = await _access.ScalarAsync($"SELECT count(*) FROM {waiter} w");
        object? classZero = await _access.ScalarAsync($"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND classid = 1414024531 AND objid = 1 AND objsubid = 2 AND granted AND pid IN {waiter}");
        object? rows = await _access.ScalarAsync($"SELECT count(*) FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE c.relname IN ('company', 'party', 'role_assignment', 'user_account', 'role') AND l.mode IN ('RowShareLock', 'RowExclusiveLock') AND l.pid IN {waiter}");
        hold.Release();

        Assert.Equal((200, 200), ((await assign).Status, (await move).Status));
        Assert.Equal((1L, 1L, 0L), ((long)waiting!, (long)classZero!, (long)rows!));
        Assert.Equal(0L, _access.Host.Retries);
    }

    [Fact]
    public async Task R_LED_08_a_COMPANY_UPDATE_takes_the_access_lock_only_when_the_time_zone_changes()
    {
        const string held = "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND classid = 1414024531 AND objid = 2 AND objsubid = 2 AND granted";
        Guid company = await _access.CreateUpdatableCompanyAsync(West);
        List<long> seen = [];
        _access.Host.CompanyUpdateSeam.AfterVersionedUpdate = async (_, _) => seen.Add((long)(await _access.ScalarAsync(held))!);

        CommandReply renamed = await _access.UpdateCompanyAsync(company, legalName: TestPersonalData.Name("Renamed company"));
        CommandReply moved = await _access.UpdateCompanyAsync(company, East);

        Assert.Equal((200, 200), (renamed.Status, moved.Status));
        Assert.Equal([0L, 1L], seen);
    }

    [Fact]
    public async Task R_SEC_02_R_LED_08_two_SOD_CONFLICT_CREATE_of_one_pair_the_second_waits_for_the_access_lock_and_finds_the_pair()
    {
        (CommandReply won, CommandReply lost) = await RaceAsync(HoldAfterLock("SOD_CONFLICT.CREATE"),
            () => _access.PostAsync(SodConflictRoutes.SodConflicts, new { permissionA = "AUDIT.READ_PERSONAL_DATA", permissionB = "SITE.READ" }),
            () => _access.PostAsync(SodConflictRoutes.SodConflicts, new { permissionA = "SITE.READ", permissionB = "AUDIT.READ_PERSONAL_DATA" }));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-SEC-02", "sod_conflict_exists"), (lost.Status, lost.RuleId, lost.Code));
    }

    [Fact]
    public async Task R_LED_08_the_access_lock_is_held_by_ASSIGN_and_SET_PERMISSIONS_before_any_row_of_the_security_tables_is_locked_and_by_no_other_command()
    {
        // The class 0b key pair as pg_locks shows it, and the row locks a backend holds show as RowShareLock or RowExclusiveLock on the table.
        const string advisory = "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND classid = 1414024531 AND objid = 2 AND objsubid = 2 AND granted";
        const string rows = "SELECT count(*) FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE c.relname IN ('role', 'role_permission', 'role_assignment', 'user_account', 'company') AND l.mode IN ('RowShareLock', 'RowExclusiveLock') AND l.pid IN (SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND objid = 2)";
        List<string> seen = [];
        _access.Host.IdentitySeam.AfterAccessLock = async (command, _) =>
        {
            Assert.Equal((1L, 0L), ((long)(await _access.ScalarAsync(advisory))!, (long)(await _access.ScalarAsync(rows))!));
            seen.Add(command);
        };
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid role, _) = await _access.CreateRoleAsync("ITEM.READ");
        Guid assignment = await _access.AssignAsync(user, role);
        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Assignments}/{assignment}/end", new { validTo = AccessControlHarness.Days(1).ToString() }, 1)).Status);

        Assert.Equal(["ROLE.SET_PERMISSIONS", "ROLE_ASSIGNMENT.ASSIGN"], seen);
    }

    [Fact]
    public async Task R_MD_03_R_LED_08_an_ASSIGN_that_meets_a_USER_ANONYMISE_waits_for_the_user_row_and_is_refused()
    {
        (Guid user, _) = await _access.CreateUserAsync();
        (Guid role, _) = await _access.CreateRoleAsync();
        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Users}/{user}/disable", new { reason = "x" }, 1)).Status);
        SeamHold hold = new();
        _access.Host.IdentitySeam.AfterVersionedUpdate = (_, _, cancellationToken) => hold.EnterAsync(cancellationToken);

        (CommandReply anonymised, CommandReply assigned) = await RaceAsync(hold,
            () => _access.PostAsync($"{AccessControlHarness.Users}/{user}/anonymise", new { reason = "x" }, 2), () => _access.TryAssignAsync(user, role));

        Assert.True(anonymised.Status == 200, anonymised.Body);
        Assert.Equal((422, "R-SEC-01", "user_not_active"), (assigned.Status, assigned.RuleId, assigned.Code));
        Assert.Equal(0L, await _access.ScalarAsync("SELECT count(*) FROM kernel.role_assignment WHERE user_id = @user", ("user", user)));
    }

    [Theory]
    [InlineData("USER.CREATE", "user_subject_taken")]
    [InlineData("ROLE.CREATE", "role_code_taken")]
    public async Task R_MD_05_RR_45_two_creations_of_one_key_that_both_pass_the_check_the_unique_index_refuses_the_second_with_the_same_code(string command, string code)
    {
        string key = AccessControlHarness.Unique("RACE").ToUpperInvariant();
        Task<CommandReply> Create() => command == "USER.CREATE"
            ? _access.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody(key))
            : _access.PostAsync(AccessControlHarness.Roles, new { code = key, name = "Race" });
        // Both pass the duplicate check before either inserts.
        using SemaphoreSlim arrived = new(0);
        TaskCompletionSource go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _access.Host.IdentitySeam.AfterDuplicateCheck = async (_, cancellationToken) =>
        {
            arrived.Release();
            await go.Task.WaitAsync(SeamHold.Wait, cancellationToken);
        };

        Task<CommandReply> first = Create();
        Task<CommandReply> second = Create();
        Assert.True(await arrived.WaitAsync(SeamHold.Wait, Ct));
        Assert.True(await arrived.WaitAsync(SeamHold.Wait, Ct));
        go.SetResult();
        CommandReply[] replies = [.. (await Task.WhenAll(first, second)).OrderBy(reply => reply.Status)];

        Assert.True(replies[0].Status == 200, replies[0].Body);
        Assert.Equal((422, "R-MD-05", code), (replies[1].Status, replies[1].RuleId, replies[1].Code));
    }
}
