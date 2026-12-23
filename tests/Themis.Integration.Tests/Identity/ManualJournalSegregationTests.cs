using Npgsql;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;
using Themis.Kernel.Persistence.Seeding;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// The five conflict pairs of MANUAL_JOURNAL.POST take effect with milestone 2 step 11 (P11-2; R-SEC-02, D-70, D-75): the fixture seeder,
/// which checks through SegregationOfDuties, refuses a user whose two roles combine one and writes nothing. An account command is
/// installation scope, so its pair is refused across companies too; FISCAL_PERIOD.REOPEN is company scope.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ManualJournalSegregationTests
{
    private readonly PostgresFixture _db;

    public ManualJournalSegregationTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("ACCOUNT.CREATE", true)]
    [InlineData("ACCOUNT.UPDATE", true)]
    [InlineData("ACCOUNT.UNBLOCK", true)]
    [InlineData("ACCOUNT.REACTIVATE", true)]
    [InlineData("FISCAL_PERIOD.REOPEN", false)]
    public async Task R_SEC_02_D_70_P11_2_a_user_may_not_hold_MANUAL_JOURNAL_POST_with_its_conflicting_permission_in_one_company_nor_an_account_command_in_any(string permission, bool acrossCompanies)
    {
        Guid company = Guid.NewGuid();
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        long rolesBefore = await RolesAsync(connection);

        Result<int> same = await IdentitySeeder.ApplyFixtureAsync(_db.ConnectionStringFor("themis_migrator"), Fixture(permission, company, company),
            definition => SegregationOfDuties.CheckFixture(definition, PermissionCatalog.Definition), TimeProvider.System.GetUtcNow(), WellKnownUsers.System, Ct);

        Assert.True(same.IsFailure);
        Assert.Equal("R-SEC-02", same.Primary!.RuleId);
        Assert.Contains($"{permission} with MANUAL_JOURNAL.POST", same.Primary.Message, StringComparison.Ordinal);
        Assert.Equal(rolesBefore, await RolesAsync(connection));
        Assert.Equal(acrossCompanies, SegregationOfDuties.CheckFixture(Fixture(permission, company, Guid.NewGuid()), PermissionCatalog.Definition).IsFailure);
    }

    private static IdentityFixtureDefinition Fixture(string permission, Guid permissionCompany, Guid postCompany)
    {
        UserDefinition user = new(Guid.NewGuid(), "mj-sod", "Segregation test", null, false, UserStatus.Active);
        RoleDefinition other = new(Guid.NewGuid(), Code.From("MJ_SOD_OTHER"), "Other side", [permission]);
        RoleDefinition post = new(Guid.NewGuid(), Code.From("MJ_SOD_POST"), "Posts journals", [PermissionCatalog.ManualJournalPost]);
        BusinessDate from = BusinessDate.Parse("2026-01-01");
        return new IdentityFixtureDefinition([user], [other, post],
        [
            new RoleAssignmentDefinition(Guid.NewGuid(), user.Id, other.Id, permissionCompany, null, from, null),
            new RoleAssignmentDefinition(Guid.NewGuid(), user.Id, post.Id, postCompany, null, from, null),
        ]);
    }

    private static async Task<long> RolesAsync(NpgsqlConnection connection)
    {
        await using NpgsqlCommand command = new("SELECT count(*) FROM kernel.role", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
