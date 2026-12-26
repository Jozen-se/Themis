namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// The company context for a test that runs SQL as themis_kernel on a connection of its own (D-79, milestone 2 step 13a,
/// P13a-8): the same transaction-local setting the unit of work sets. Without it the row-level security policies show no
/// guarded row and accept no write, so a merged test that plants or reads rows that way gains it in its set-up.
/// </summary>
internal static class TestCompanyContext
{
    /// <summary>The installation context: every company visible and writable.</summary>
    public const string InstallationSql = "SELECT pg_catalog.set_config('themis.company', 'installation', true)";

    /// <summary>The context of one company.</summary>
    public static string CompanySql(Guid companyId) => $"SELECT pg_catalog.set_config('themis.company', '{companyId}', true)";
}
