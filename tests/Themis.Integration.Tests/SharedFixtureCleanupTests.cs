using System.Text.Json.Nodes;
using Npgsql;

namespace Themis.Integration.Tests;

/// <summary>
/// The shared cleanup restores what the fixture seeded (RR-149, RR-133): in each of the 11 tables listed below, every column a command can change is
/// changed in every fixture row, a row is added, and after <see cref="PostgresFixture.TruncateAsync"/> the tables hold what a freshly seeded
/// database holds. The columns the test does not change are named, so a new column fails here until someone decides whether the
/// cleanup must restore it; a new table does not, and must be added to the list. Left out are the identity tables with fixture rows
/// (<c>user_account</c>, <c>role</c>, <c>role_permission</c> and SE01's <c>role_assignment</c>): the cleanup does not restore them, and the
/// tests that send identity commands use a <see cref="SeededDatabase"/> of their own. Who wrote a row and when is not restored and not compared.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class SharedFixtureCleanupTests : IClassFixture<SeededDatabase>
{
    private readonly PostgresFixture _db;
    private readonly SeededDatabase _seeded;

    public SharedFixtureCleanupTests(PostgresFixture db, SeededDatabase seeded)
    {
        _db = db;
        _seeded = seeded;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The tables with fixture rows that commands change: the changes, the values of the added row that differ from the fixture row it
    /// is copied from, and the columns no command changes, which the test leaves alone.
    /// </summary>
    public static TheoryData<string, string, string, string> Tables => new()
    {
        {
            "company",
            "legal_name = 'X ZPD8', organisation_number = 'X', organisation_number_normalised = 'X', vat_number = 'X', country_code = 'NO', base_currency = 'EUR', time_zone = 'UTC', fiscal_year_start_month = 7, chart_of_accounts_id = gen_random_uuid(), rounding_mode = 'HalfEven', tax_rounding_level = 'Document', status = 'Inactive', version = 9",
            """{"code": "ADDED", "party_id": "01980000-0000-7000-8000-00000000c1ea", "organisation_number_normalised": "ADDED"}""",
            "code,extension,id,party_id,payment_tolerance"
        },
        {
            "party",
            "name = 'X ZPD8', organisation_number = 'X', vat_number = 'X', country_code = 'NO', language = 'nl', status = 'Blocked', anonymised_at = now(), duplicate_key_name = 'X', duplicate_key_organisation = 'X', duplicate_key_vat = 'X', duplicate_key_postal = 'X', is_sole_trader = true, version = 9",
            """{"party_number": "P-ADDED"}""",
            "extension,id,party_number,party_type"
        },
        { "site", "name = 'X', time_zone = 'UTC', address_id = gen_random_uuid(), version = 9", """{"code": "ADDED"}""", "code,company_id,extension,id" },
        { "warehouse", "name = 'X', is_default = false, status = 'Inactive', version = 9", """{"code": "ADDED"}""", "code,company_id,extension,id,site_id" },
        { "chart_of_accounts", "name = 'X', template = 'X', version = 9", """{"code": "ADDED"}""", "code,extension,id" },
        { "account", "chart_id = gen_random_uuid(), account_number = 'X' || account_number, name = 'X', account_type = 'Equity', is_control = NOT is_control, status = 'Blocked', version = 9", """{"account_number": "ADDED"}""", "extension,id" },
        {
            "posting_profile_rule",
            // COGS takes every key but the tax code and the reason; the reason goes from the four rules that have one.
            "account_role = 'COGS', item_posting_group = 'X' || right(id::text, 3), party_posting_group = NULL, ship_to_scope = 'EU', reason_code = NULL, account_id = gen_random_uuid(), chart_id = gen_random_uuid(), valid_from = '2026-05-01', valid_to = '2026-06-01', version = 9",
            """{"item_posting_group": "ADDED"}""",
            "company_id,extension,id,party_posting_group,tax_code_id"
        },
        { "item_posting_group", "name = 'X', version = 9", """{"code": "ADDED"}""", "code,extension,id" },
        {
            "number_series",
            "prefix = 'X', padding = 9, next_number = 77, prefix_template = CASE WHEN prefix_template IS NULL THEN NULL ELSE 'X{fiscal_year}' END, version = 9",
            """{"company_id": "00000000-0000-7000-8000-000000000104", "document_type": "CLEANUP_TEST", "scope": "Continuous", "fiscal_year_id": null, "prefix_template": null, "gapless": false, "type_requires_gapless": false}""",
            "company_id,document_type,extension,fiscal_year_id,gapless,id,scope,type_requires_gapless"
        },
        { "fiscal_year", "status = 'Closed', version = 9", """{"code": "ADDED", "start_date": "2031-01-01", "end_date": "2031-12-31"}""", "code,company_id,end_date,extension,id,start_date" },
        {
            "fiscal_period",
            "status = CASE WHEN period_number = 1 THEN 'Open' ELSE 'SoftClosed' END, version = 9",
            """{"fiscal_year_id": "01980000-0000-7000-8000-00000000c1eb", "start_date": "2031-01-01", "end_date": "2031-01-31"}""",
            "company_id,end_date,extension,fiscal_year_id,id,period_number,start_date"
        },
    };

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task RR_149_RR_133_the_shared_cleanup_restores_every_fixture_row_and_removes_the_others(string table, string changes, string added, string unchangedByCommands)
    {
        await _db.TruncateAsync(Ct);
        string[] seeded = await RowsAsync(_seeded.SuperuserConnectionString, table);
        Assert.NotEmpty(seeded);
        Assert.Equal(seeded, await RowsAsync(_db.SuperuserConnectionString, table));
        try
        {
            await _db.CleanupAsync($"UPDATE kernel.{table} SET {changes}", Ct);
            string[] changed = await RowsAsync(_db.SuperuserConnectionString, table);
            Assert.Equal(unchangedByCommands.Split(','), UnchangedColumns(seeded, changed));
            await _db.CleanupAsync($$"""
                DO $do$
                DECLARE
                    columns text := (SELECT string_agg(quote_ident(column_name), ', ') FROM information_schema.columns WHERE table_schema = 'kernel' AND table_name = '{{table}}' AND is_generated = 'NEVER');
                BEGIN
                    EXECUTE format('INSERT INTO kernel.{{table}} (%1$s) SELECT %1$s FROM jsonb_populate_record(NULL::kernel.{{table}}, (SELECT to_jsonb(t) FROM kernel.{{table}} t ORDER BY id LIMIT 1) || %2$L::jsonb || jsonb_build_object(''id'', gen_random_uuid()))', columns, '{{added}}');
                END
                $do$
                """, Ct);
            Assert.Equal(seeded.Length + 1, (await RowsAsync(_db.SuperuserConnectionString, table)).Length);
        }
        finally
        {
            await _db.TruncateAsync(CancellationToken.None);
        }

        Assert.Equal(seeded, await RowsAsync(_db.SuperuserConnectionString, table));
    }

    /// <summary>The names of the columns whose value is the same in every fixture row before and after the change.</summary>
    private static string[] UnchangedColumns(string[] before, string[] after)
    {
        Assert.Equal(before.Length, after.Length);
        (JsonObject Before, JsonObject After)[] rows = [.. before.Zip(after, (one, other) => (JsonNode.Parse(one)!.AsObject(), JsonNode.Parse(other)!.AsObject()))];
        return [.. rows[0].Before.Select(column => column.Key).Where(column => rows.All(row => JsonNode.DeepEquals(row.Before[column], row.After[column]))).Order(StringComparer.Ordinal)];
    }

    private static async Task<string[]> RowsAsync(string connectionString, string table)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new($"SELECT (to_jsonb(t) - '{{created_at,created_by,updated_at,updated_by}}'::text[])::text FROM kernel.{table} t ORDER BY id", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        List<string> rows = [];
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return [.. rows];
    }
}
