using System.Data.Common;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>The company row as a posting profile command reads it under its lock: its code and its chart (D-69).</summary>
internal sealed record LockedCompany(Guid Id, Code Code, Guid ChartId);

/// <summary>An account as a rule command reads it FOR SHARE (D-69): status, control flag and chart come from this locked row.</summary>
internal sealed record LockedAccount(Guid Id, Guid ChartId, Code AccountNumber, MasterDataStatus Status, bool IsControl);

/// <summary>
/// Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the posting profile rule commands and queries and
/// the completeness check of milestone 2 step 5 (D-71): reads, the company row lock (class 1b, FOR UPDATE for a profile
/// change), the account read FOR SHARE (D-69), the versioned update of a rule row (class 1, a plain UPDATE of the version
/// and never a change to a uniquely indexed column), the referencing journal lines, the insert and the end. Nothing here
/// deletes a row (R-MD-03).
/// </summary>
internal static class PostingProfileRuleStore
{
    private const string Columns = "r.id, r.company_id, r.account_role, r.item_posting_group, r.party_posting_group, r.ship_to_scope, r.tax_code_id, r.reason_code, r.account_id, r.chart_id, r.valid_from, r.valid_to, r.version";

    /// <summary>
    /// Lock class 1b (R-LED-08, D-71, P5-19): the company row FOR UPDATE, taken by every command that changes the posting
    /// profile, so it runs alone per company: against postings and item activations, which hold the row FOR SHARE from
    /// before they resolve or check until they commit, and against each other. Null when the company does not exist.
    /// </summary>
    public static async Task<LockedCompany?> LockCompanyForUpdateAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<LockedCompany> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id, code, chart_of_accounts_id FROM kernel.company WHERE id = @id FOR UPDATE",
            new Dictionary<string, object?> { ["id"] = companyId },
            reader => new LockedCompany(reader.GetGuid(0), Code.From(reader.GetString(1)), reader.GetGuid(2)),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>The account FOR SHARE on the account table alone, after the company row (D-69): an ACCOUNT.BLOCK, DEACTIVATE or UPDATE of it waits, or this read waits for it.</summary>
    public static async Task<LockedAccount?> LockAccountAsync(IUnitOfWork unitOfWork, Guid accountId, CancellationToken cancellationToken)
    {
        IReadOnlyList<LockedAccount> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT id, chart_id, account_number, status, is_control FROM kernel.account WHERE id = @id FOR SHARE",
            new Dictionary<string, object?> { ["id"] = accountId },
            reader => new LockedAccount(reader.GetGuid(0), reader.GetGuid(1), Code.From(reader.GetString(2)), Enum.Parse<MasterDataStatus>(reader.GetString(3)), reader.GetBoolean(4)),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<bool> ItemPostingGroupExistsAsync(IUnitOfWork unitOfWork, Code code, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.item_posting_group WHERE code = @code)", new Dictionary<string, object?> { ["code"] = code.Value }, cancellationToken) is true;

    public static async Task<PostingProfileRuleView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<PostingProfileRuleView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.posting_profile_rule r WHERE r.id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>The company's rules, optionally of one role and valid on one date, by role, valid_from and id, at most <paramref name="limit"/> rows.</summary>
    public static Task<IReadOnlyList<PostingProfileRuleView>> ListAsync(IUnitOfWork unitOfWork, Guid companyId, string? accountRole, BusinessDate? date, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            SELECT {Columns} FROM kernel.posting_profile_rule r
            WHERE r.company_id = @company AND (@role::text IS NULL OR r.account_role = @role)
              AND (@date::date IS NULL OR (r.valid_from <= @date::date AND (r.valid_to IS NULL OR r.valid_to > @date::date)))
            ORDER BY r.account_role, r.valid_from, r.id
            LIMIT @limit
            """,
            new Dictionary<string, object?> { ["company"] = companyId, ["role"] = accountRole, ["date"] = date?.Value, ["limit"] = limit },
            Read,
            cancellationToken);

    /// <summary>
    /// R-MD-02: the rules of the company and role with exactly the same keys (an empty key equal only to an empty key, as the
    /// exclusion constraint compares them) whose validity overlaps [from, to).
    /// </summary>
    public static Task<IReadOnlyList<Guid>> OverlappingAsync(IUnitOfWork unitOfWork, Guid companyId, string accountRole, PostingKeys keys, BusinessDate from, BusinessDate? to, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT r.id FROM kernel.posting_profile_rule r
            WHERE r.company_id = @company AND r.account_role = @role
              AND r.item_posting_group IS NOT DISTINCT FROM @group AND r.party_posting_group IS NOT DISTINCT FROM @party
              AND r.ship_to_scope IS NOT DISTINCT FROM @scope AND r.tax_code_id IS NOT DISTINCT FROM @tax AND r.reason_code IS NOT DISTINCT FROM @reason
              AND daterange(r.valid_from, r.valid_to, '[)') && daterange(@from::date, @to::date, '[)')
            ORDER BY r.valid_from, r.id
            """,
            new Dictionary<string, object?>
            {
                ["company"] = companyId,
                ["role"] = accountRole,
                ["group"] = keys.ItemPostingGroup?.Value,
                ["party"] = keys.PartyPostingGroup?.ToString(),
                ["scope"] = keys.ShipToScope?.ToString(),
                ["tax"] = keys.TaxCodeId,
                ["reason"] = keys.ReasonCode?.ToString(),
                ["from"] = from.Value,
                ["to"] = to?.Value,
            },
            reader => reader.GetGuid(0),
            cancellationToken);

    /// <summary>
    /// The latest posting date of the journal lines that recorded one of the rules, or null when none did (R-MD-02, P5-8,
    /// P5-18). The lines of a reversing entry are left out (D-74, P9-10): they copy the original's rule and may be dated after its
    /// end, because a reversal never resolves again (R-PP-03). The one exception is a receipt reversal's difference line (C-21, D-91): it is
    /// resolved on the reversal's own date and never copied, so it counts like any resolved line. Read in its own statement after the company row lock, so postings in flight have committed (D-71).
    /// </summary>
    public static async Task<BusinessDate?> LatestPostingDateAsync(IUnitOfWork unitOfWork, IReadOnlyList<Guid> ruleIds, CancellationToken cancellationToken)
    {
        if (ruleIds.Count == 0)
        {
            return null;
        }

        object? value = await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            """
            SELECT max(e.posting_date)
            FROM kernel.journal_line l
            JOIN kernel.journal_entry e ON e.id = l.journal_entry_id
            WHERE l.posting_rule_id = ANY(@ids) AND (e.reversal_of_entry_id IS NULL OR l.account_role = @difference)
            """,
            new Dictionary<string, object?> { ["ids"] = ruleIds.ToArray(), ["difference"] = AccountRoles.ReceiptReversalDifference },
            cancellationToken);
        return value is DateOnly date ? new BusinessDate(date) : null;
    }

    /// <summary>Whether any journal line recorded the rule (P5-8: the in-place change is only for an unreferenced rule).</summary>
    public static async Task<bool> IsReferencedAsync(IUnitOfWork unitOfWork, Guid ruleId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.journal_line WHERE posting_rule_id = @id)", new Dictionary<string, object?> { ["id"] = ruleId }, cancellationToken) is true;

    public static Task InsertAsync(IUnitOfWork unitOfWork, PostingProfileRuleView rule, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.posting_profile_rule (id, company_id, account_role, item_posting_group, party_posting_group, ship_to_scope, tax_code_id, reason_code, account_id, chart_id, valid_from, valid_to, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @role, @group, @party, @scope, @tax, @reason, @account, @chart, @from, @to, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>
            {
                ["id"] = rule.Id,
                ["company"] = rule.CompanyId,
                ["role"] = rule.AccountRole,
                ["group"] = rule.ItemPostingGroup?.Value,
                ["party"] = rule.PartyPostingGroup?.ToString(),
                ["scope"] = rule.ShipToScope?.ToString(),
                ["tax"] = rule.TaxCodeId,
                ["reason"] = rule.ReasonCode?.ToString(),
                ["account"] = rule.AccountId,
                ["chart"] = rule.ChartId,
                ["from"] = rule.ValidFrom.Value,
                ["to"] = rule.ValidTo?.Value,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = rule.Version,
            },
            cancellationToken);

    /// <summary>
    /// Lock class 1 (R-LED-08, D-71): the versioned update of the rule row, a plain UPDATE of the version only, never SELECT
    /// ... FOR UPDATE and never a change to a uniquely indexed column, so a posting's foreign key check on posting_rule_id
    /// (FOR KEY SHARE) passes it; 0 rows means the version is stale (R-API-02).
    /// </summary>
    public static Task<int> LockVersionAsync(IUnitOfWork unitOfWork, Guid id, long version, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.posting_profile_rule SET version = @version, updated_at = @now, updated_by = @by WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = id, ["version"] = version, ["expected"] = expectedVersion, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>The new end of a rule whose row the versioned update locked (UPDATE's shortening, END).</summary>
    public static Task SetValidToAsync(IUnitOfWork unitOfWork, Guid id, BusinessDate validTo, CancellationToken cancellationToken) =>
        ExpectOneAsync(unitOfWork, "UPDATE kernel.posting_profile_rule SET valid_to = @to WHERE id = @id", new Dictionary<string, object?> { ["id"] = id, ["to"] = validTo.Value }, id, cancellationToken);

    /// <summary>The in-place account change of an unreferenced rule at its valid_from (P5-8), on the row the versioned update locked.</summary>
    public static Task SetAccountAsync(IUnitOfWork unitOfWork, Guid id, Guid accountId, CancellationToken cancellationToken) =>
        ExpectOneAsync(unitOfWork, "UPDATE kernel.posting_profile_rule SET account_id = @account WHERE id = @id", new Dictionary<string, object?> { ["id"] = id, ["account"] = accountId }, id, cancellationToken);

    /// <summary>The fiscal periods of the company with their status, for the completeness horizon (P5-5).</summary>
    public static Task<IReadOnlyList<HorizonPeriod>> PeriodsAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT start_date, end_date, status FROM kernel.fiscal_period WHERE company_id = @company ORDER BY start_date",
            new Dictionary<string, object?> { ["company"] = companyId },
            reader => new HorizonPeriod(new BusinessDate(reader.GetFieldValue<DateOnly>(0)), new BusinessDate(reader.GetFieldValue<DateOnly>(1)), string.Equals(reader.GetString(2), "Closed", StringComparison.Ordinal)),
            cancellationToken);

    /// <summary>The item posting groups an Active ItemCompany row of the company uses, with the types of those items (D-71, P5-4, P5-17).</summary>
    public static async Task<IReadOnlyList<ActiveGroup>> ActiveGroupsAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Group, ItemType Type)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT DISTINCT c.item_posting_group, i.item_type
            FROM kernel.item_company c JOIN kernel.item i ON i.id = c.item_id
            WHERE c.company_id = @company AND c.status = 'Active'
            ORDER BY c.item_posting_group, i.item_type
            """,
            new Dictionary<string, object?> { ["company"] = companyId },
            reader => (reader.GetString(0), Enum.Parse<ItemType>(reader.GetString(1))),
            cancellationToken);
        return [.. rows.GroupBy(row => row.Group, StringComparer.Ordinal).Select(group => new ActiveGroup(Code.From(group.Key), group.Select(row => row.Type).ToHashSet()))];
    }

    public static async Task<Code?> CompanyCodeAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT code FROM kernel.company WHERE id = @id", new Dictionary<string, object?> { ["id"] = companyId }, cancellationToken) is string code ? Code.From(code) : null;

    /// <summary>Every company, by code, for the migrator's report (S6-14), which runs as the owner of the tables.</summary>
    public static Task<IReadOnlyList<(Guid Id, Code Code)>> CompaniesAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id, code FROM kernel.company ORDER BY code", null, reader => (reader.GetGuid(0), Code.From(reader.GetString(1))), cancellationToken);

    private static async Task ExpectOneAsync(IUnitOfWork unitOfWork, string sql, Dictionary<string, object?> parameters, Guid id, CancellationToken cancellationToken)
    {
        if (await unitOfWork.ExecuteAsync(DatabaseRole.Kernel, sql, parameters, cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Posting profile rule {id} disappeared under its own row lock; rules are never deleted (R-MD-03).");
        }
    }

    private static PostingProfileRuleView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : Code.From(reader.GetString(3)),
        reader.IsDBNull(4) ? null : Enum.Parse<PartyPostingGroup>(reader.GetString(4)),
        reader.IsDBNull(5) ? null : Enum.Parse<ShipToScope>(reader.GetString(5)),
        reader.IsDBNull(6) ? null : reader.GetGuid(6),
        reader.IsDBNull(7) ? null : Enum.Parse<ReasonCode>(reader.GetString(7)),
        reader.GetGuid(8),
        reader.GetGuid(9),
        new BusinessDate(reader.GetFieldValue<DateOnly>(10)),
        reader.IsDBNull(11) ? null : new BusinessDate(reader.GetFieldValue<DateOnly>(11)),
        reader.GetInt64(12));
}
