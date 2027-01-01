using System.Globalization;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Identity;

/// <summary>R-SEC-02 on the pure check and on the milestone 1 fixture (step 4 brief, acceptance 6).</summary>
[Trait("Category", "Unit")]
public sealed class SegregationOfDutiesTests
{
    private static readonly IReadOnlyList<SodConflictDefinition> Conflicts = PermissionCatalog.Definition.Conflicts;

    [Fact]
    public void R_SEC_02_a_role_that_combines_a_conflict_pair_is_refused_with_the_pair_named()
    {
        Result refused = SegregationOfDuties.Check("Role TEST", ["ACCOUNT.CREATE", "MANUAL_JOURNAL.POST", "ITEM.CREATE"], Conflicts);
        Result allowed = SegregationOfDuties.Check("Role TEST", ["ACCOUNT.CREATE", "ITEM.CREATE"], Conflicts);

        Assert.True(refused.IsFailure);
        Assert.Equal("R-SEC-02", refused.Primary!.RuleId);
        Assert.Equal("segregation_of_duties_conflict", refused.Primary.Code);
        Assert.Contains("ACCOUNT.CREATE with MANUAL_JOURNAL.POST", refused.Primary.Message, StringComparison.Ordinal);
        Assert.True(allowed.IsSuccess);
    }

    [Fact]
    public void R_SEC_02_two_roles_assigned_to_one_user_in_one_company_may_not_combine_a_pair_but_may_across_companies()
    {
        Guid user = Guid.NewGuid();
        Guid companyA = Guid.NewGuid();
        Guid companyB = Guid.NewGuid();
        RoleDefinition reopen = new(Guid.NewGuid(), Code.From("REOPEN"), "Reopens periods", ["FISCAL_PERIOD.REOPEN"]);
        RoleDefinition post = new(Guid.NewGuid(), Code.From("POST"), "Posts journals", ["MANUAL_JOURNAL.POST"]);
        UserDefinition userDefinition = new(user, "subject", "Test", null, false, UserStatus.Active);
        BusinessDate from = BusinessDate.Parse("2026-01-01");

        IdentityFixtureDefinition sameCompany = new([userDefinition], [reopen, post],
        [
            new RoleAssignmentDefinition(Guid.NewGuid(), user, reopen.Id, companyA, null, from, null),
            new RoleAssignmentDefinition(Guid.NewGuid(), user, post.Id, companyA, null, from, null),
        ]);
        IdentityFixtureDefinition acrossCompanies = sameCompany with
        {
            Assignments = [sameCompany.Assignments[0], sameCompany.Assignments[1] with { CompanyId = companyB }],
        };

        Assert.True(SegregationOfDuties.CheckFixture(sameCompany, PermissionCatalog.Definition).IsFailure);
        Assert.True(SegregationOfDuties.CheckFixture(acrossCompanies, PermissionCatalog.Definition).IsSuccess);
    }

    [Fact]
    public void R_SEC_02_D_70_a_pair_with_an_installation_scope_permission_is_refused_across_companies_while_two_company_scope_permissions_in_different_companies_stay_allowed()
    {
        Guid user = Guid.NewGuid();
        Guid companyA = Guid.NewGuid();
        Guid companyB = Guid.NewGuid();
        RoleDefinition accounts = new(Guid.NewGuid(), Code.From("ACCOUNTS"), "Creates accounts", ["ACCOUNT.CREATE"]);
        RoleDefinition post = new(Guid.NewGuid(), Code.From("POST"), "Posts journals", ["MANUAL_JOURNAL.POST"]);
        RoleDefinition reopen = new(Guid.NewGuid(), Code.From("REOPEN"), "Reopens periods", ["FISCAL_PERIOD.REOPEN"]);
        UserDefinition userDefinition = new(user, "subject", "Test", null, false, UserStatus.Active);
        BusinessDate from = BusinessDate.Parse("2026-01-01");

        IdentityFixtureDefinition installationPair = new([userDefinition], [accounts, post],
        [
            new RoleAssignmentDefinition(Guid.NewGuid(), user, accounts.Id, companyA, null, from, null),
            new RoleAssignmentDefinition(Guid.NewGuid(), user, post.Id, companyB, null, from, null),
        ]);
        IdentityFixtureDefinition companyPair = new([userDefinition], [reopen, post],
        [
            new RoleAssignmentDefinition(Guid.NewGuid(), user, reopen.Id, companyA, null, from, null),
            new RoleAssignmentDefinition(Guid.NewGuid(), user, post.Id, companyB, null, from, null),
        ]);

        Result refused = SegregationOfDuties.CheckFixture(installationPair, PermissionCatalog.Definition);
        Assert.True(refused.IsFailure);
        Assert.Equal("R-SEC-02", refused.Primary!.RuleId);
        Assert.Contains("ACCOUNT.CREATE with MANUAL_JOURNAL.POST", refused.Primary.Message, StringComparison.Ordinal);
        Assert.True(SegregationOfDuties.CheckFixture(companyPair, PermissionCatalog.Definition).IsSuccess);
    }

    [Theory]
    [InlineData("ACCOUNT.CREATE")]
    [InlineData("ACCOUNT.UPDATE")]
    [InlineData("ACCOUNT.UNBLOCK")]
    [InlineData("ACCOUNT.REACTIVATE")]
    public void R_SEC_02_D_69_a_fixture_role_holding_a_new_account_pair_is_refused(string accountPermission)
    {
        RoleDefinition role = new(Guid.NewGuid(), Code.From("BOTH"), "Both sides", [accountPermission, "MANUAL_JOURNAL.POST"]);
        IdentityFixtureDefinition fixture = new([], [role], []);

        Result refused = SegregationOfDuties.CheckFixture(fixture, PermissionCatalog.Definition);

        Assert.True(refused.IsFailure);
        Assert.Contains($"{accountPermission} with MANUAL_JOURNAL.POST", refused.Primary!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void R_SEC_02_RR_101_the_milestone_1_fixture_passes_the_check_gives_the_clerk_POST_and_ITEM_CREATE_and_the_preparer_neither_and_only_the_settings_administrator_the_settings()
    {
        IdentityFixtureDefinition fixture = Milestone1IdentityFixture.For(Milestone1OrganisationFixture.CompanyId);

        Assert.True(SegregationOfDuties.CheckFixture(fixture, PermissionCatalog.Definition).IsSuccess);
        // The clerk, the preparer, the settings administrator (RR-101) and, since milestone 2 step 3, the organisation administrator.
        Assert.Equal(4, fixture.Users.Count);
        Dictionary<Guid, RoleDefinition> roles = fixture.Roles.ToDictionary(role => role.Id);
        HashSet<string> clerk = [.. fixture.Assignments.Where(a => a.UserId == Milestone1IdentityFixture.ClerkId).SelectMany(a => roles[a.RoleId].Permissions)];
        HashSet<string> preparer = [.. fixture.Assignments.Where(a => a.UserId == Milestone1IdentityFixture.PreparerId).SelectMany(a => roles[a.RoleId].Permissions)];
        HashSet<string> settingsAdministrator = [.. fixture.Assignments.Where(a => a.UserId == Milestone1IdentityFixture.SettingsAdministratorId).SelectMany(a => roles[a.RoleId].Permissions)];

        Assert.Superset(new HashSet<string> { "ITEM.CREATE", "INVENTORY_ADJUSTMENT.CREATE", "INVENTORY_ADJUSTMENT.UPDATE", "INVENTORY_ADJUSTMENT.POST", "INVENTORY_ADJUSTMENT.REVERSE", "INVENTORY_ADJUSTMENT.DISCARD" }, clerk);
        Assert.DoesNotContain("INVENTORY_ADJUSTMENT.POST", preparer);
        // P9-9 (D-74): REVERSE goes with POST, to the role that holds it, and never to the preparer.
        Assert.DoesNotContain("INVENTORY_ADJUSTMENT.REVERSE", preparer);
        // P10-2 (D-75): the stock status change is split between the same two roles.
        Assert.Superset(new HashSet<string> { "STOCK_STATUS_CHANGE.POST", "STOCK_STATUS_CHANGE.REVERSE" }, clerk);
        Assert.DoesNotContain("STOCK_STATUS_CHANGE.POST", preparer);
        Assert.DoesNotContain("STOCK_STATUS_CHANGE.REVERSE", preparer);
        // P11-1 (D-75): the manual journal is split between two roles of its own, held by the same two users.
        Assert.Superset(new HashSet<string> { "MANUAL_JOURNAL.CREATE", "MANUAL_JOURNAL.UPDATE", "MANUAL_JOURNAL.DISCARD", "MANUAL_JOURNAL.READ", "MANUAL_JOURNAL.POST", "MANUAL_JOURNAL.REVERSE" }, clerk);
        Assert.DoesNotContain("MANUAL_JOURNAL.POST", preparer);
        Assert.DoesNotContain("MANUAL_JOURNAL.REVERSE", preparer);
        Assert.DoesNotContain("ITEM.CREATE", preparer);
        Assert.Contains("ITEM.READ", preparer);
        // RR-101: the settings administrator holds the settings permissions and nothing else; the clerk is back to milestone 1.
        Assert.Equal(["SETTING.CLEAR", "SETTING.READ", "SETTING.SET"], settingsAdministrator.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(clerk, p => p.StartsWith("SETTING.", StringComparison.Ordinal));
        Assert.DoesNotContain(preparer, p => p.StartsWith("SETTING.", StringComparison.Ordinal));
        // Milestone 2 step 3: the organisation administrator holds the organisation commands and reads and nothing else (since step 5 the
        // item posting group and posting profile rule commands too, D-71, and since step 6 the fiscal year, period and number series
        // commands, and since step 7a the warehouse, company and ITEM_COMPANY lifecycle commands and ITEM_COMPANY.READ, P7-10, and since step 7b
        // ITEM.UPDATE, ITEM_COMPANY.CREATE and ITEM_COMPANY.UPDATE, and since step 8b the eight party permissions without PARTY.OVERRIDE_DUPLICATE, and since step 12 the five lot permissions, P12-2, and since milestone 3 step 2 the six payment terms and exchange rate permissions, P32-7, and the three item unit permissions, P32-16, and since step 3 the ten address and contact permissions and the seven party role permissions, D-88, and since step 4 the three attachment permissions, D-89); the
        // clerk holds none of them.
        HashSet<string> organisationAdministrator = [.. fixture.Assignments.Where(a => a.UserId == Milestone1IdentityFixture.OrganisationAdministratorId).SelectMany(a => roles[a.RoleId].Permissions)];
        Assert.Equal(
            ["ACCOUNT.BLOCK", "ACCOUNT.CREATE", "ACCOUNT.DEACTIVATE", "ACCOUNT.REACTIVATE", "ACCOUNT.READ", "ACCOUNT.UNBLOCK", "ACCOUNT.UPDATE", "ADDRESS.ANONYMISE", "ADDRESS.CREATE", "ADDRESS.READ", "ADDRESS.UPDATE", "ATTACHMENT.CREATE", "ATTACHMENT.READ", "ATTACHMENT_CONTENT.READ", "CHART_OF_ACCOUNTS.CREATE", "CHART_OF_ACCOUNTS.READ", "CHART_OF_ACCOUNTS.UPDATE", "COMPANY.CREATE", "COMPANY.DEACTIVATE", "COMPANY.REACTIVATE", "COMPANY.READ", "COMPANY.UPDATE",
                "CONTACT.ANONYMISE", "CONTACT.CREATE", "CONTACT.DEACTIVATE", "CONTACT.REACTIVATE", "CONTACT.READ", "CONTACT.UPDATE",
                "EXCHANGE_RATE.CREATE", "EXCHANGE_RATE.READ", "EXCHANGE_RATE.UPDATE", "FISCAL_PERIOD.CLOSE", "FISCAL_PERIOD.REOPEN", "FISCAL_PERIOD.SOFT_CLOSE", "FISCAL_YEAR.CREATE", "FISCAL_YEAR.READ", "INSTALLATION_NUMBER_SERIES.READ", "INSTALLATION_NUMBER_SERIES.UPDATE",
                "ITEM.UPDATE", "ITEM_COMPANY.BLOCK", "ITEM_COMPANY.CREATE", "ITEM_COMPANY.DEACTIVATE", "ITEM_COMPANY.REACTIVATE", "ITEM_COMPANY.READ", "ITEM_COMPANY.UNBLOCK", "ITEM_COMPANY.UPDATE",
                "ITEM_POSTING_GROUP.CREATE", "ITEM_POSTING_GROUP.READ", "ITEM_POSTING_GROUP.UPDATE", "ITEM_UNIT.CREATE", "ITEM_UNIT.READ", "ITEM_UNIT.UPDATE", "LOT.BLOCK_LOT", "LOT.CREATE", "LOT.READ", "LOT.RELEASE_LOT", "LOT.UPDATE", "NUMBER_SERIES.CREATE", "NUMBER_SERIES.READ", "NUMBER_SERIES.UPDATE",
                "PARTY.ANONYMISE", "PARTY.BLOCK", "PARTY.CREATE", "PARTY.DEACTIVATE", "PARTY.REACTIVATE", "PARTY.READ", "PARTY.UNBLOCK", "PARTY.UPDATE", "PARTY_ROLE.BLOCK", "PARTY_ROLE.CREATE", "PARTY_ROLE.DEACTIVATE", "PARTY_ROLE.REACTIVATE", "PARTY_ROLE.READ", "PARTY_ROLE.UNBLOCK", "PARTY_ROLE.UPDATE", "PAYMENT_TERMS.CREATE", "PAYMENT_TERMS.READ", "PAYMENT_TERMS.UPDATE",
                "POSTING_PROFILE_RULE.CREATE", "POSTING_PROFILE_RULE.END", "POSTING_PROFILE_RULE.READ", "POSTING_PROFILE_RULE.UPDATE",
                "SITE.CREATE", "SITE.READ", "SITE.UPDATE", "WAREHOUSE.BLOCK", "WAREHOUSE.CREATE", "WAREHOUSE.DEACTIVATE", "WAREHOUSE.REACTIVATE", "WAREHOUSE.READ", "WAREHOUSE.UNBLOCK", "WAREHOUSE.UPDATE"],
            organisationAdministrator.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(clerk, p => p.StartsWith("COMPANY.", StringComparison.Ordinal) && p != "COMPANY.READ");
        Assert.DoesNotContain(clerk, p => p.StartsWith("SITE.", StringComparison.Ordinal) || p.StartsWith("WAREHOUSE.", StringComparison.Ordinal) || p.StartsWith("CHART_OF_ACCOUNTS.", StringComparison.Ordinal) || p.StartsWith("ACCOUNT.", StringComparison.Ordinal));
        Assert.Equal(clerk.Where(p => p is not "INVENTORY_ADJUSTMENT.POST" and not "INVENTORY_ADJUSTMENT.REVERSE" and not "STOCK_STATUS_CHANGE.POST" and not "STOCK_STATUS_CHANGE.REVERSE" and not "MANUAL_JOURNAL.POST" and not "MANUAL_JOURNAL.REVERSE" and not "ITEM.CREATE").Order(), preparer.Order());
        Assert.All(fixture.Assignments, assignment => Assert.Null(assignment.SiteId));
        Assert.All(fixture.Assignments, assignment => Assert.Equal(Milestone1OrganisationFixture.CompanyId, assignment.CompanyId));
        Assert.All(fixture.Roles.SelectMany(role => role.Permissions), permission => Assert.True(InstalledPermissions.Catalogue.Contains(permission)));
    }

    private static readonly IReadOnlySet<string> InstallationScope = SegregationOfDuties.InstallationScope(PermissionCatalog.Definition);

    private static HeldPermissions Held(Guid user, Guid company, string permission, string from, string? to = null) =>
        new(user, company, [permission], BusinessDate.Parse(from), to is null ? null : BusinessDate.Parse(to));

    [Theory]
    [InlineData("2026-01-01", "2026-06-01", "2026-06-01", null, true)] // one after the other: valid_to is exclusive
    [InlineData("2026-01-01", "2026-06-02", "2026-06-01", null, false)] // one shared day
    [InlineData("2026-06-01", null, "2026-01-01", "2026-06-01", true)] // the same, in the other order
    [InlineData("2026-06-01", null, "2026-01-01", "2026-06-02", false)]
    [InlineData("2026-01-01", null, "2027-01-01", "2027-02-01", false)] // an overlap that starts later
    [InlineData("2026-01-01", null, "2026-06-01", "2026-06-01", true)] // an assignment ended on its first day holds nothing
    public void R_SEC_02_D_78_a_pair_is_a_conflict_only_on_a_day_both_assignments_are_valid(string reopenFrom, string? reopenTo, string postFrom, string? postTo, bool allowed)
    {
        Guid user = Guid.NewGuid();
        Guid company = Guid.NewGuid();

        Result result = SegregationOfDuties.CheckAssignments([Held(user, company, "FISCAL_PERIOD.REOPEN", reopenFrom, reopenTo), Held(user, company, "MANUAL_JOURNAL.POST", postFrom, postTo)], Conflicts, InstallationScope);

        Assert.Equal(allowed, result.IsSuccess);
    }

    [Theory]
    [InlineData("2026-12-26", "2026-12-26", true)] // Kiritimati starts the day 13 hours before Stockholm ends the day before
    [InlineData("2026-12-26", "2026-12-27", false)]
    [InlineData("2026-12-25", "2026-12-25", true)]
    [InlineData("2026-12-24", "2026-12-25", false)] // an empty period holds nothing in any zone
    public void R_SEC_02_D_70_R_TIME_01_across_time_zones_the_periods_are_compared_as_moments(string postTo, string createFrom, bool conflict)
    {
        Guid user = Guid.NewGuid();
        HeldPermissions post = Held(user, Guid.NewGuid(), "MANUAL_JOURNAL.POST", postTo == "2026-12-24" ? postTo : "2026-12-01", postTo) with { TimeZone = "Europe/Stockholm" };
        HeldPermissions create = Held(user, Guid.NewGuid(), "ACCOUNT.CREATE", createFrom) with { TimeZone = "Pacific/Kiritimati" };

        Assert.Equal(conflict, SegregationOfDuties.CheckAssignments([post, create], Conflicts, InstallationScope).IsFailure);
        Assert.Equal(conflict, SegregationOfDuties.CheckAssignments([create, post], Conflicts, InstallationScope).IsFailure);
    }

    [Theory]
    // Santiago skips midnight on 2025-09-07 (the day starts at 03:00Z or 04:00Z); in Havana it comes twice on 2025-11-02 (04:00Z and 05:00Z).
    [InlineData("2025-09-07", "America/New_York", "2025-09-07", "America/Santiago", true)] // the first ends at 04:00Z, the second starts from 03:00Z
    [InlineData("2025-11-02", "America/Chicago", "2025-11-02", "America/Havana", true)] // ends at 05:00Z, starts from 04:00Z
    [InlineData("2025-09-07", "America/Santiago", "2025-09-07", "America/Sao_Paulo", true)] // ends up to 04:00Z, starts at 03:00Z
    [InlineData("2025-11-02", "America/Havana", "2025-11-02", "America/New_York", true)] // ends up to 05:00Z, starts at 04:00Z
    [InlineData("2025-11-02", "America/New_York", "2025-11-02", "America/Havana", false)] // ends at 04:00Z, starts from 04:00Z
    [InlineData("2025-11-02", "America/Havana", "2025-11-02", "America/Chicago", false)] // ends up to 05:00Z, starts at 05:00Z
    public void R_SEC_02_R_TIME_01_across_time_zones_a_clock_change_at_midnight_counts_as_overlap_on_either_side(string postTo, string postZone, string createFrom, string createZone, bool conflict)
    {
        Guid user = Guid.NewGuid();
        HeldPermissions post = Held(user, Guid.NewGuid(), "MANUAL_JOURNAL.POST", "2025-01-01", postTo) with { TimeZone = postZone };
        HeldPermissions create = Held(user, Guid.NewGuid(), "ACCOUNT.CREATE", createFrom) with { TimeZone = createZone };

        Assert.Equal(conflict, SegregationOfDuties.CheckAssignments([post, create], Conflicts, InstallationScope).IsFailure);
        Assert.Equal(conflict, SegregationOfDuties.CheckAssignments([create, post], Conflicts, InstallationScope).IsFailure);
    }

    [Theory]
    [InlineData("2026-12-25", "Europe/Stockholm", "2026-12-24T23:00:00Z", "2026-12-24T23:00:00Z")]
    [InlineData("2026-07-01", "Europe/Stockholm", "2026-06-30T22:00:00Z", "2026-06-30T22:00:00Z")]
    [InlineData("2025-09-07", "America/Santiago", "2025-09-07T03:00:00Z", "2025-09-07T04:00:00Z")] // midnight is skipped
    [InlineData("2025-11-02", "America/Havana", "2025-11-02T04:00:00Z", "2025-11-02T05:00:00Z")] // midnight comes twice
    public void R_SEC_02_R_TIME_01_a_day_starts_at_midnight_in_its_zone_and_a_clock_change_at_midnight_widens_the_period(string date, string zone, string earliest, string latest)
    {
        Assert.Equal(DateTimeOffset.Parse(earliest, CultureInfo.InvariantCulture), DayStart.Earliest(BusinessDate.Parse(date), zone));
        Assert.Equal(DateTimeOffset.Parse(latest, CultureInfo.InvariantCulture), DayStart.Latest(BusinessDate.Parse(date), zone));
    }

    [Fact]
    public void R_SEC_02_D_70_D_78_the_errors_name_each_pair_once_with_its_users_ids_and_leave_out_a_user_without_a_conflict()
    {
        Guid[] users = [.. new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.Order()];
        Guid company = Guid.NewGuid();
        Guid other = Guid.NewGuid();

        Result result = SegregationOfDuties.CheckAssignments(
            [
                Held(users[1], company, "FISCAL_PERIOD.REOPEN", "2026-01-01"), Held(users[1], company, "MANUAL_JOURNAL.POST", "2026-01-01"), Held(users[1], other, "ACCOUNT.CREATE", "2026-01-01"),
                Held(users[0], company, "FISCAL_PERIOD.REOPEN", "2026-01-01"), Held(users[0], company, "MANUAL_JOURNAL.POST", "2026-01-01"),
                Held(users[2], company, "FISCAL_PERIOD.REOPEN", "2026-01-01"), Held(users[2], other, "MANUAL_JOURNAL.POST", "2026-01-01"),
            ],
            Conflicts, InstallationScope);

        Assert.Equal(2, result.Errors.Count);
        Assert.All(result.Errors, error => Assert.Equal(("R-SEC-02", "segregation_of_duties_conflict"), (error.RuleId, error.Code)));
        Error reopen = Assert.Single(result.Errors, error => error.Details!["permissionA"] == "FISCAL_PERIOD.REOPEN");
        Assert.Equal("MANUAL_JOURNAL.POST", reopen.Details!["permissionB"]);
        Assert.Equal($"{users[0]},{users[1]}", reopen.Details["userIds"]);
        Error account = Assert.Single(result.Errors, error => error.Details!["permissionA"] == "ACCOUNT.CREATE");
        Assert.Equal(users[1].ToString(), account.Details!["userIds"]);
    }
}
