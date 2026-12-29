using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Persistence.Migrations;
using Themis.Kernel.Persistence.Privileges;

namespace Themis.Kernel.Tests;

/// <summary>The row-level security helper renders the form the kernel's own tables have (D-79; milestone 3 step 1, P31-3).</summary>
[Trait("Category", "Unit")]
public sealed class RowLevelSecuritySqlTests
{
    [Fact]
    public void D_79_P31_3_for_a_kernel_table_the_helper_renders_word_for_word_what_the_merged_migration_runs()
    {
        string[] migration = [.. new RowLevelSecurity().UpOperations.OfType<SqlOperation>()
            .Select(operation => operation.Sql)
            .Where(sql => sql.Contains(" kernel.document ", StringComparison.Ordinal))];

        Assert.Equal(7, migration.Length);
        Assert.Equal(migration, RowLevelSecuritySql.Statements("kernel", "document", DatabaseRole.Kernel));
    }

    [Fact]
    public void D_79_P31_3_for_a_module_the_policies_carry_its_name_and_its_role()
    {
        IReadOnlyList<string> statements = RowLevelSecuritySql.Statements("fixture", "guarded_counter", DatabaseRole.From("themis_fixture"));

        Assert.Equal(7, statements.Count);
        Assert.Contains("CREATE POLICY rls_fixture_select ON fixture.guarded_counter AS PERMISSIVE FOR SELECT TO themis_fixture USING (kernel.company_visible(company_id));", statements);
        Assert.DoesNotContain(statements, statement => statement.Contains("themis_kernel", StringComparison.Ordinal));
    }
}
