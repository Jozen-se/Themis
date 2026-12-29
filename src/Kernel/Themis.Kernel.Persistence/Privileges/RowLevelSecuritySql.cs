using Themis.Kernel.Contracts.Persistence;

namespace Themis.Kernel.Persistence.Privileges;

/// <summary>
/// Renders the row-level security of a module's table with a <c>company_id</c> column (D-79; milestone 3 step 1, P31-3): the form
/// the kernel's own tables have since the migration RowLevelSecurity, for the role that owns the table's module. Beside
/// <see cref="GrantSql"/> and like it plain text for whoever creates the table. The role also needs EXECUTE on
/// kernel.company_visible and kernel.company_writable. Today only the test-only fixture table is created with it.
/// </summary>
internal static class RowLevelSecuritySql
{
    private const string RolePrefix = "themis_";

    public static IReadOnlyList<string> Statements(string schema, string table, DatabaseRole role)
    {
        string name = $"{schema}.{table}";
        string policy = $"rls_{role.Name[RolePrefix.Length..]}";
        const string Writable = "kernel.company_writable(company_id)";
        return
        [
            $"ALTER TABLE {name} ENABLE ROW LEVEL SECURITY;",
            $"ALTER TABLE {name} FORCE ROW LEVEL SECURITY;",
            $"CREATE POLICY rls_migrator_all ON {name} AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);",
            $"CREATE POLICY {policy}_select ON {name} AS PERMISSIVE FOR SELECT TO {role.Name} USING (kernel.company_visible(company_id));",
            $"CREATE POLICY {policy}_insert ON {name} AS PERMISSIVE FOR INSERT TO {role.Name} WITH CHECK ({Writable});",
            $"CREATE POLICY {policy}_update ON {name} AS PERMISSIVE FOR UPDATE TO {role.Name} USING ({Writable}) WITH CHECK ({Writable});",
            $"CREATE POLICY {policy}_delete ON {name} AS PERMISSIVE FOR DELETE TO {role.Name} USING ({Writable});",
        ];
    }
}
