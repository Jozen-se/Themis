using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>
/// The per-rule checks of a posting profile rule (milestone 2 step 5 brief, item 5; P5-9, D-71), used by
/// POSTING_PROFILE_RULE.CREATE and UPDATE and by the test and development fixture seeder, every violation returned
/// together, each a 422 with its rule: R-PP-07, a rule names only mapping keys whose reference data exists (no ship-to scope
/// until the EU country list exists, no tax code until TaxCode exists, D-55) and an account that is Active and in its
/// company's chart; R-PP-04, control roles map only to control accounts and other roles only to non-control accounts;
/// R-PP-06, a rule sets only the mapping keys of its role. The database constraints enforce chart, control flag and keys too
/// and are the second line of defence.
/// </summary>
internal static class PostingProfileValidator
{
    public const string ShipToScopeNotAvailable = "ship_to_scope_not_available";
    public const string TaxCodeNotAvailable = "tax_code_not_available";
    public const string AccountNotActive = "account_not_active";
    public const string AccountOtherChart = "account_other_chart";
    public const string AccountControlMismatch = "account_control_mismatch";
    public const string KeyNotInRole = "key_not_in_role";

    /// <summary>The checks of a new rule: its keys (R-PP-07, R-PP-06) and its account (R-PP-07, R-PP-04).</summary>
    public static IReadOnlyList<Error> CheckRule(AccountRoleDefinition role, PostingKeys keys, Guid accountChartId, Code accountNumber, MasterDataStatus accountStatus, bool accountIsControl, Guid companyChartId)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(keys);
        List<Error> errors = [];

        // R-PP-07 (D-55, D-71): no key whose reference data does not exist yet.
        if (keys.ShipToScope is { } scope)
        {
            errors.Add(Error.Rule("R-PP-07", ShipToScopeNotAvailable, $"A rule cannot name ship-to scope {scope} until the EU country list exists (Phase 1, D-55)."));
        }

        if (keys.TaxCodeId is { } tax)
        {
            errors.Add(Error.Rule("R-PP-07", TaxCodeNotAvailable, $"A rule cannot name tax code {tax} until TaxCode exists (Phase 2, D-55, D-71)."));
        }

        errors.AddRange(CheckAccount(role, accountChartId, accountNumber, accountStatus, accountIsControl, companyChartId));

        // R-PP-06: a rule sets only the mapping keys of its role.
        foreach (MappingKeys key in AccountRoles.RankingOrder)
        {
            if (keys.Has(key) && !role.Uses(key))
            {
                errors.Add(Error.Rule("R-PP-06", KeyNotInRole, $"{role.Code} does not use the {key} key; a rule for it leaves that key empty."));
            }
        }

        return errors;
    }

    /// <summary>The checks of a rule's account (R-PP-07, R-PP-04): Active, in the company's chart, and the control flag the role expects.</summary>
    public static IReadOnlyList<Error> CheckAccount(AccountRoleDefinition role, Guid accountChartId, Code accountNumber, MasterDataStatus accountStatus, bool accountIsControl, Guid companyChartId)
    {
        ArgumentNullException.ThrowIfNull(role);
        List<Error> errors = [];
        if (accountStatus != MasterDataStatus.Active)
        {
            errors.Add(Error.Rule("R-PP-07", AccountNotActive, $"Account {accountNumber} is {accountStatus}; a rule's account must be Active."));
        }

        if (accountChartId != companyChartId)
        {
            errors.Add(Error.Rule("R-PP-07", AccountOtherChart, $"Account {accountNumber} belongs to another chart than the company's (D-69)."));
        }

        // R-PP-04: control roles map only to control accounts and other roles only to non-control accounts.
        if (role.ExpectsControlAccount != accountIsControl)
        {
            errors.Add(Error.Rule("R-PP-04", AccountControlMismatch, role.ExpectsControlAccount
                ? $"{role.Code} maps only to a control account; {accountNumber} is not one."
                : $"{role.Code} maps only to a non-control account; {accountNumber} is a control account."));
        }

        return errors;
    }

    /// <summary>The fixture seeder's check of one rule against the account the fixture defines and its company's chart.</summary>
    public static Result Validate(PostingProfileRuleDefinition rule, AccountDefinition account, Guid companyChartId)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(account);
        if (account.Id != rule.AccountId)
        {
            throw new ArgumentException("The account is not the rule's account.", nameof(account));
        }

        if (AccountRoles.Find(rule.AccountRole) is not { } role)
        {
            return Result.Failure([Error.Validation("account_role_unknown", $"{rule.AccountRole} is not an account role.")]);
        }

        IReadOnlyList<Error> errors = CheckRule(role, rule.Keys, account.ChartId, account.AccountNumber, account.Status, account.IsControl, companyChartId);
        return errors.Count == 0 ? Result.Success() : Result.Failure(errors);
    }

    /// <summary>Checks every rule of a fixture against the accounts it defines, with the companies' charts supplied by the caller.</summary>
    public static Result CheckFixture(GeneralLedgerFixtureDefinition fixture, IReadOnlyDictionary<Guid, Guid> chartByCompany)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(chartByCompany);
        List<Error> errors = [];
        Dictionary<Guid, AccountDefinition> accounts = fixture.Accounts.ToDictionary(account => account.Id);

        foreach (PostingProfileRuleDefinition rule in fixture.Rules)
        {
            if (!accounts.TryGetValue(rule.AccountId, out AccountDefinition? account))
            {
                errors.Add(Error.Validation("account_unknown", $"Rule {rule.Id} names account {rule.AccountId}, which the fixture does not define."));
                continue;
            }

            if (!chartByCompany.TryGetValue(rule.CompanyId, out Guid chartId))
            {
                errors.Add(Error.Validation("company_unknown", $"Rule {rule.Id} names company {rule.CompanyId}, which has no chart."));
                continue;
            }

            Result result = Validate(rule, account, chartId);
            if (result.IsFailure)
            {
                errors.AddRange(result.Errors);
            }
        }

        return errors.Count == 0 ? Result.Success() : Result.Failure(errors);
    }
}
