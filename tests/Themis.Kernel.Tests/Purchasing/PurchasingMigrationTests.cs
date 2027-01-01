using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Persistence.Privileges;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Infrastructure;
using PurchaseOrderMigration = Themis.Modules.Purchasing.Infrastructure.Migrations.PurchaseOrder;

namespace Themis.Kernel.Tests.Purchasing;

/// <summary>The literal SQL of the module's migration is the standard form of the kernel's helpers, which a merged migration does not call (RR-39; milestone 3 step 5, release 5-2, S5-5, D-90).</summary>
[Trait("Category", "Unit")]
public sealed class PurchasingMigrationTests
{
    private static readonly string[] Statements = [.. new PurchaseOrderMigration().UpOperations.OfType<SqlOperation>().Select(operation => operation.Sql)];

    [Fact]
    public void RR_39_D_79_S5_5_the_literal_row_level_security_and_grants_of_the_migration_are_the_standard_form_for_every_table_of_the_module()
    {
        string[] expected =
        [
            .. PurchasingPrivileges.MutableTables.SelectMany(table => RowLevelSecuritySql.Statements(PurchasingContracts.SchemaName, table, DatabaseRole.From(PurchasingContracts.RoleName))),
            .. PurchasingPrivileges.MutableTables.SelectMany(table => GrantSql.Statements(TableGrant.Mutable(PurchasingContracts.SchemaName, table, PurchasingContracts.RoleName))),
            "GRANT EXECUTE ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) TO themis_purchasing;",
        ];

        Assert.Equal(expected, Statements);
    }

    [Fact]
    public void D_90_S5_5_the_migration_creates_the_two_tables_of_the_module_and_changes_nothing_of_the_kernel()
    {
        PurchaseOrderMigration migration = new();
        Assert.Equal(PurchasingPrivileges.MutableTables, migration.UpOperations.OfType<CreateTableOperation>().Select(table => table.Name));
        Assert.DoesNotContain(migration.UpOperations, operation => operation switch
        {
            CreateTableOperation table => table.Schema != PurchasingContracts.SchemaName,
            CreateIndexOperation index => index.Schema != PurchasingContracts.SchemaName,
            EnsureSchemaOperation schema => schema.Name != PurchasingContracts.SchemaName,
            SqlOperation => false,
            _ => true,
        });
    }
}
