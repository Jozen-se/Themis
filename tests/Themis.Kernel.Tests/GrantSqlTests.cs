using Themis.Kernel.Persistence.Privileges;

namespace Themis.Kernel.Tests;

/// <summary>The grant helper renders exactly the privileges a migration declares (brief, Grant hygiene; R-LED-06).</summary>
[Trait("Category", "Unit")]
public sealed class GrantSqlTests
{
    [Fact]
    public void R_LED_06_append_only_grant_renders_select_and_insert_only()
    {
        TableGrant grant = TableGrant.AppendOnly("kernel", "journal_entry", "themis_kernel");

        Assert.Equal(["GRANT SELECT, INSERT ON \"kernel\".\"journal_entry\" TO \"themis_kernel\";"], GrantSql.Statements(grant));
    }

    [Fact]
    public void Mutable_grant_never_includes_delete()
    {
        TableGrant grant = TableGrant.Mutable("kernel", "item", "themis_kernel");

        Assert.Equal(["GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"item\" TO \"themis_kernel\";"], GrantSql.Statements(grant));
    }

    [Fact]
    public void Column_level_update_is_rendered_for_the_named_columns_only()
    {
        TableGrant grant = new("kernel", "outbox_event", "themis_kernel",
            new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update },
            UpdateColumns: ["published_at", "attempts"]);

        Assert.Equal(
            [
                "GRANT SELECT, INSERT ON \"kernel\".\"outbox_event\" TO \"themis_kernel\";",
                "GRANT UPDATE (\"published_at\", \"attempts\") ON \"kernel\".\"outbox_event\" TO \"themis_kernel\";",
            ],
            GrantSql.Statements(grant));
    }

    [Fact]
    public void Delete_is_rendered_only_when_declared()
    {
        TableGrant grant = new("kernel", "idempotency_record", "themis_kernel",
            new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Delete });

        Assert.Equal(["GRANT SELECT, INSERT, DELETE ON \"kernel\".\"idempotency_record\" TO \"themis_kernel\";"], GrantSql.Statements(grant));
    }

    [Theory]
    [InlineData("Kernel")]
    [InlineData("journal entry")]
    [InlineData("x; DROP TABLE y")]
    [InlineData("")]
    public void Identifiers_outside_snake_case_are_rejected(string identifier)
    {
        Assert.Throws<ArgumentException>(() => TableGrant.AppendOnly("kernel", identifier, "themis_kernel"));
    }

    [Fact]
    public void R_LED_06_the_declared_matrix_grants_delete_only_on_idempotency_records_and_D_78_role_permissions_and_update_only_on_outbox_delivery_columns_and_D_73_personal_data_erasure_columns()
    {
        // Since milestone 2 step 13 role_permission too: ROLE.SET_PERMISSIONS replaces a role's rows (D-78, P13-6).
        TableGrant[] withDelete = [.. KernelPrivilegeMatrix.Declared.Where(grant => grant.Privileges.Contains(TablePrivilege.Delete)).OrderBy(grant => grant.Table, StringComparer.Ordinal)];
        Assert.Equal(["idempotency_record", "role_permission"], withDelete.Select(grant => grant.Table));
        Assert.All(withDelete, grant => Assert.Null(grant.UpdateColumns));

        // Column-level UPDATE: the outbox delivery columns, and since milestone 2 step 8a the erasure columns of the personal data values (D-73, P8-4).
        Assert.Equal(
            // and since step 13 the owner role of a master data domain (D-78, P13-11).
            // and since milestone 3 step 4 the bind of an attachment (R-ATT-01, D-60).
            [("attachment", "owner_id,bound_at,bound_by"), ("master_data_domain", "owner_role_id,version,updated_at,updated_by"), ("outbox_event", "published_at,attempts"), ("personal_data_value", "value,erased_at")],
            KernelPrivilegeMatrix.Declared.Where(grant => grant.UpdateColumns is not null).Select(grant => (grant.Table, string.Join(',', grant.UpdateColumns!))).OrderBy(pair => pair.Table, StringComparer.Ordinal));

        TableGrant audit = Assert.Single(KernelPrivilegeMatrix.Declared, grant => grant.Table == "audit_event");
        Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert], audit.Privileges.Order());

        // R-MD-03: master data is updated, never deleted.
        foreach (string table in KernelPrivilegeMatrix.OrganisationTables)
        {
            TableGrant grant = Assert.Single(KernelPrivilegeMatrix.Declared, g => g.Table == table);
            Assert.Equal([TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update], grant.Privileges.Order());
        }
    }

    [Fact]
    public void GrantsFor_renders_only_the_named_tables()
    {
        Assert.Equal(
            [
                "GRANT SELECT, INSERT ON \"kernel\".\"outbox_event\" TO \"themis_kernel\";",
                "GRANT UPDATE (\"published_at\", \"attempts\") ON \"kernel\".\"outbox_event\" TO \"themis_kernel\";",
            ],
            KernelPrivilegeMatrix.GrantsFor("outbox_event"));
        Assert.Empty(KernelPrivilegeMatrix.GrantsFor("no_such_table"));
    }
}
