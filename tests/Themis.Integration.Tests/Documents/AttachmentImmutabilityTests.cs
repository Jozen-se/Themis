using Npgsql;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// What the database itself holds for attachments, also for the owner of the tables (milestone 3 step 4; R-ATT-01, D-60, D-89): the one-time
/// bind is the only change of the metadata, the bytes never change, nothing is deleted, and the two rows name one company.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AttachmentImmutabilityTests : IAsyncLifetime
{
    private static readonly string Bind = $"owner_id = gen_random_uuid(), bound_at = now(), bound_by = '{WellKnownUsers.System.Value}'";

    private readonly PostgresFixture _db;
    private NpgsqlConnection _connection = null!;
    private NpgsqlTransaction _transaction = null!;
    private Guid _bound;
    private Guid _unbound;

    public AttachmentImmutabilityTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A bound and an unbound attachment in a transaction of the table owner that is rolled back.</summary>
    public async ValueTask InitializeAsync()
    {
        _connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        _transaction = await _connection.BeginTransactionAsync(Ct);
        _bound = await AttachmentTestData.PlantAsync(_connection, null, Ct);
        _unbound = await AttachmentTestData.PlantAsync(_connection, null, Ct);
        Assert.Equal("1", await RunAsync($"UPDATE kernel.attachment SET {Bind} WHERE id = '{_bound}'"));
    }

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Theory]
    [InlineData("file_name = 'other.pdf'")]
    [InlineData("media_type = 'image/png'")]
    [InlineData("size_bytes = 6")]
    [InlineData("sha256 = repeat('0', 64)")]
    [InlineData("storage_key = 'elsewhere'")]
    [InlineData("classification = 'Customer'")]
    [InlineData("company_id = (SELECT id FROM kernel.company LIMIT 1)")]
    [InlineData("created_at = created_at + interval '1 second'")]
    [InlineData("created_by = gen_random_uuid()")]
    [InlineData("id = gen_random_uuid()")]
    public async Task R_ATT_01_D_60_no_metadata_column_changes_alone_or_together_with_the_bind(string change)
    {
        Assert.Equal("23514 ct_attachment_immutable", await RunAsync($"UPDATE kernel.attachment SET {change} WHERE id = '{_unbound}'"));
        Assert.Equal("23514 ct_attachment_immutable", await RunAsync($"UPDATE kernel.attachment SET {change}, {Bind} WHERE id = '{_unbound}'"));
        Assert.Equal("23514 ct_attachment_immutable", await RunAsync($"UPDATE kernel.attachment SET {change} WHERE id = '{_bound}'"));
    }

    [Fact]
    public async Task R_ATT_01_D_60_an_attachment_is_bound_whole_and_once_and_an_update_that_changes_no_column_passes_on_a_bound_and_an_unbound_one()
    {
        foreach (string partly in new[] { "owner_id = gen_random_uuid()", "bound_at = now()", "owner_id = gen_random_uuid(), bound_at = now()" })
        {
            Assert.Equal("23514 ct_attachment_immutable", await RunAsync($"UPDATE kernel.attachment SET {partly} WHERE id = '{_unbound}'"));
        }

        foreach (string change in new[] { Bind, "owner_id = NULL, bound_at = NULL, bound_by = NULL", "bound_at = now() + interval '1 second'", "bound_by = gen_random_uuid()" })
        {
            Assert.Equal("23514 ct_attachment_immutable", await RunAsync($"UPDATE kernel.attachment SET {change} WHERE id = '{_bound}'"));
        }

        foreach (Guid id in new[] { _bound, _unbound })
        {
            Assert.Equal("1", await RunAsync($"UPDATE kernel.attachment SET owner_id = owner_id, file_name = file_name WHERE id = '{id}'"));
        }

        Assert.Equal("1", await RunAsync($"UPDATE kernel.attachment SET {Bind} WHERE id = '{_unbound}'"));
    }

    [Fact]
    public async Task R_ATT_01_D_60_the_content_never_changes_not_even_by_an_update_that_changes_no_column_and_neither_table_is_deleted_from_or_truncated()
    {
        Assert.Equal("23514 ct_attachment_content_immutable", await RunAsync($"UPDATE kernel.attachment_content SET content = 'other'::bytea WHERE attachment_id = '{_unbound}'"));
        Assert.Equal("23514 ct_attachment_content_immutable", await RunAsync($"UPDATE kernel.attachment_content SET content = content WHERE attachment_id = '{_unbound}'"));
        Assert.Equal("23514 ct_attachment_content_immutable", await RunAsync($"DELETE FROM kernel.attachment_content WHERE attachment_id = '{_unbound}'"));
        Assert.Equal("23514 ct_attachment_immutable", await RunAsync($"DELETE FROM kernel.attachment WHERE id = '{_unbound}'"));
        Assert.Equal("23514 ct_attachment_content_immutable", await RunAsync("TRUNCATE kernel.attachment_content"));
        Assert.Equal("23514 ct_attachment_immutable", await RunAsync("TRUNCATE kernel.attachment CASCADE"));
    }

    [Fact]
    public async Task D_79_D_89_the_content_has_the_company_of_its_attachment_and_an_unknown_attachment_meets_the_foreign_key()
    {
        string company = $"'{Milestone1OrganisationFixture.CompanyId}'";
        Guid ofCompany = Guid.NewGuid();
        Guid ofNone = Guid.NewGuid();
        Assert.Equal("1", await RunAsync(MetadataSql(ofCompany, company: company)));
        Assert.Equal("1", await RunAsync(MetadataSql(ofNone)));

        Assert.Equal("23514 ct_attachment_content_company", await RunAsync(ContentSql(ofCompany, "NULL")));
        Assert.Equal("23514 ct_attachment_content_company", await RunAsync(ContentSql(ofNone, company)));
        Assert.StartsWith("23503", await RunAsync(ContentSql(Guid.NewGuid(), "NULL") + "; SET CONSTRAINTS ALL IMMEDIATE"), StringComparison.Ordinal);
        Assert.Equal("1", await RunAsync(ContentSql(ofCompany, company)));
        Assert.Equal("1", await RunAsync(ContentSql(ofNone, "NULL")));
    }

    [Theory]
    [InlineData("owner_type", "'Document'", "ck_attachment_owner_type")]
    [InlineData("media_type", "'text/html'", "ck_attachment_media_type")]
    [InlineData("classification", "'PersonalData'", "ck_attachment_classification")]
    [InlineData("size_bytes", "0", "ck_attachment_size_bytes")]
    [InlineData("sha256", "upper(repeat('a', 64))", "ck_attachment_sha256")]
    [InlineData("file_name", "'  '", "ck_attachment_file_name")]
    [InlineData("owner_id", "gen_random_uuid()", "ck_attachment_bound")]
    public async Task R_ATT_01_D_89_the_table_refuses_a_value_outside_the_lists_and_a_half_bound_row(string column, string value, string constraint) =>
        Assert.Equal($"23514 {constraint}", await RunAsync(MetadataSql(Guid.NewGuid(), column, value)));

    private static string MetadataSql(Guid id, string? column = null, string? value = null, string company = "NULL")
    {
        Dictionary<string, string> row = new(StringComparer.Ordinal)
        {
            ["id"] = $"'{id}'",
            ["owner_type"] = "'Lot'",
            ["company_id"] = company,
            ["file_name"] = $"'{AttachmentTestData.Name()}'",
            ["media_type"] = "'image/png'",
            ["size_bytes"] = "5",
            ["sha256"] = "repeat('a', 64)",
            ["storage_key"] = $"'{id}'",
            ["classification"] = "'Customer'",
            ["created_at"] = "now()",
            ["created_by"] = $"'{WellKnownUsers.System.Value}'",
        };
        if (column is not null)
        {
            row[column] = value!;
        }

        return $"INSERT INTO kernel.attachment ({string.Join(", ", row.Keys)}) VALUES ({string.Join(", ", row.Values)})";
    }

    private static string ContentSql(Guid attachment, string company) => $"INSERT INTO kernel.attachment_content (attachment_id, company_id, content) VALUES ('{attachment}', {company}, '%PDF-'::bytea)";

    /// <summary>The number of rows the statement changed, or its SQLSTATE and constraint; a refused statement leaves the transaction usable.</summary>
    private async Task<string> RunAsync(string sql)
    {
        await _transaction.SaveAsync("probe", Ct);
        try
        {
            await using NpgsqlCommand command = new(sql, _connection, _transaction);
            return (await command.ExecuteNonQueryAsync(Ct)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (PostgresException exception)
        {
            await _transaction.RollbackAsync("probe", Ct);
            return $"{exception.SqlState} {exception.ConstraintName}";
        }
    }
}
