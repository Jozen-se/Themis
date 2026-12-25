using Themis.Kernel.Contracts.Security;

namespace Themis.Integration.Tests;

/// <summary>
/// Four-eyes posting switched off for a company, as setting rows of the test database (milestone 2 step 13; R-SEC-03, D-62, P13-8):
/// the tests of posting, reversal and costing let one user prepare and post. The product fixture is not changed, so its companies keep
/// the defaults, on for inventory adjustments and manual journals; FourEyesPostingTests proves the rule and the defaults.
/// </summary>
internal static class FourEyesTestSettings
{
    public const string InventoryAdjustment = "security.four_eyes_posting.inventory_adjustment";
    public const string ManualJournal = "security.four_eyes_posting.manual_journal";
    public const string StockStatusChange = "security.four_eyes_posting.stock_status_change";

    /// <summary>The two settings that default to on, as company values "false" at version 1, recorded by the system user; a company that has them keeps them.</summary>
    public static string OffSql(Guid company) =>
        "INSERT INTO kernel.setting_value (id, definition_key, level, company_id, kind, value, version, recorded_at, recorded_by, command_id) " +
        $"SELECT gen_random_uuid(), key, 'Company', '{company}', 'Set', 'false', 1, now(), '{WellKnownUsers.System.Value}', gen_random_uuid() FROM unnest(ARRAY['{InventoryAdjustment}', '{ManualJournal}']) AS key " +
        $"WHERE NOT EXISTS (SELECT 1 FROM kernel.setting_value v WHERE v.definition_key = key AND v.company_id = '{company}'); ";

    public static async Task SwitchOffAsync(PostgresFixture db, Guid company, CancellationToken cancellationToken) =>
        await db.ExecuteAsMigratorAsync(OffSql(company), cancellationToken);
}
