using System.Reflection;
using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.Privileges;

namespace Themis.Integration.Tests;

/// <summary>
/// The fixture module's tables, created the way a module migration will create it: as themis_migrator, with the
/// grants of a declared privilege matrix rendered by the grant helper (I-14). The matrix is the one
/// <see cref="PrivilegeMatrixTests"/> adds to the kernel's declared set. The same script seeds the test-only
/// permission FIXTURE.TOUCH with its role and the clerk's assignment (owner's decision on step 7, point 3), and the
/// test-only FIXTURE.READ of the write-attempting query seam (RR-81) on the same role, so the
/// fixture's touch command needs no real permission; the rows are test scaffolding outside the production catalogue
/// and the seeders, idempotent and without audit events.
/// </summary>
internal static class FixtureSchema
{
    public static Guid TouchPermissionId { get; } = Guid.Parse("00000000-0000-7000-8000-0000000f0001");
    public static Guid TouchRoleId { get; } = Guid.Parse("00000000-0000-7000-8000-0000000f0002");
    public static Guid TouchRolePermissionId { get; } = Guid.Parse("00000000-0000-7000-8000-0000000f0003");
    public static Guid ClerkTouchAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-0000000f0004");
    public static Guid ReadPermissionId { get; } = Guid.Parse("00000000-0000-7000-8000-0000000f0005");
    public static Guid ReadRolePermissionId { get; } = Guid.Parse("00000000-0000-7000-8000-0000000f0006");

    /// <summary>A company-scoped table as a module will create it, with row-level security (D-79; milestone 3 step 1, P31-3).</summary>
    public const string GuardedTable = "guarded_counter";

    /// <summary>The extension rows of the fixture's receipts and orders (P31-8): the claims of a receipt, and what each order line has received.</summary>
    public const string ClaimTable = "receipt_claim";
    public const string OrderLineTable = "order_line_receipt";

    public static IReadOnlyList<TableGrant> Declared { get; } =
    [
        TableGrant.Mutable(FixtureContracts.SchemaName, "counter", FixtureContracts.RoleName),
        // P31-3: with DELETE, so that the test of its policies reaches all four statement kinds.
        TableGrant.Mutable(FixtureContracts.SchemaName, GuardedTable, FixtureContracts.RoleName) with
        {
            Privileges = new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update, TablePrivilege.Delete },
        },
        TableGrant.Mutable(FixtureContracts.SchemaName, ClaimTable, FixtureContracts.RoleName),
        TableGrant.Mutable(FixtureContracts.SchemaName, OrderLineTable, FixtureContracts.RoleName),
    ];

    public static string CreateSql =>
        $"""
        CREATE TABLE IF NOT EXISTS {FixtureContracts.SchemaName}.counter (
            id uuid PRIMARY KEY,
            company_id uuid NOT NULL,
            site_id uuid NULL,
            value bigint NOT NULL,
            version bigint NOT NULL,
            sample numeric(20, 4) NOT NULL,
            posted boolean NOT NULL DEFAULT false
        );
        CREATE TABLE {FixtureContracts.SchemaName}.{GuardedTable} (
            id uuid PRIMARY KEY,
            company_id uuid NOT NULL,
            value bigint NOT NULL
        );
        CREATE TABLE {FixtureContracts.SchemaName}.{ClaimTable} (
            receipt_line_id uuid PRIMARY KEY,
            company_id uuid NOT NULL,
            receipt_id uuid NOT NULL,
            order_id uuid NOT NULL,
            order_line_id uuid NOT NULL,
            quantity numeric(20, 6) NOT NULL
        );
        CREATE TABLE {FixtureContracts.SchemaName}.{OrderLineTable} (
            order_line_id uuid PRIMARY KEY,
            company_id uuid NOT NULL,
            order_id uuid NOT NULL,
            received numeric(20, 6) NOT NULL
        );
        {string.Join("\n", Declared.SelectMany(GrantSql.Statements))}
        {string.Join("\n", new[] { GuardedTable, ClaimTable, OrderLineTable }.SelectMany(table => RowLevelSecuritySql.Statements(FixtureContracts.SchemaName, table, DatabaseRole.From(FixtureContracts.RoleName))))}
        GRANT EXECUTE ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) TO {FixtureContracts.RoleName};
        {TouchPermissionSql}
        """;

    /// <summary>
    /// The permissions of the fixture's order and receipt commands on the clerk's test-only role (P31-8), for a database of its own only: the shared
    /// one holds neither these rows nor the document types, so no count over it changes.
    /// </summary>
    public static string DocumentPermissionSql
    {
        get
        {
            string system = WellKnownUsers.System.Value.ToString();
            string audit = $"now(), '{system}', now(), '{system}'";
            return string.Join("\n", typeof(FixtureContracts).Assembly.GetExportedTypes()
                .Select(type => type.GetCustomAttribute<CommandAttribute>()?.PermissionCode)
                .Where(code => code is not null && FixtureDocumentTypes.All.Any(type => code.StartsWith(type.Code + ".", StringComparison.Ordinal)))
                .Select(code => $"""
                    INSERT INTO kernel.permission (id, code, risk_level, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{code}', 'Normal', {audit});
                    INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{TouchRoleId}', '{code}', {audit});
                    """));
        }
    }

    /// <summary>The test-only permission, role and the clerk's company-wide assignment; every statement is idempotent.</summary>
    private static string TouchPermissionSql
    {
        get
        {
            string system = WellKnownUsers.System.Value.ToString();
            string audit = $"now(), '{system}', now(), '{system}'";
            return $"""
                INSERT INTO kernel.permission (id, code, risk_level, created_at, created_by, updated_at, updated_by)
                VALUES ('{TouchPermissionId}', '{FixtureContracts.TouchPermission}', 'Normal', {audit}) ON CONFLICT (code) DO NOTHING;
                INSERT INTO kernel.role (id, code, name, created_at, created_by, updated_at, updated_by)
                VALUES ('{TouchRoleId}', '{FixtureContracts.TouchRoleCode}', 'Fixture tester (test only)', {audit}) ON CONFLICT (code) DO NOTHING;
                INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by)
                VALUES ('{TouchRolePermissionId}', '{TouchRoleId}', '{FixtureContracts.TouchPermission}', {audit}) ON CONFLICT (role_id, permission_code) DO NOTHING;
                INSERT INTO kernel.permission (id, code, risk_level, created_at, created_by, updated_at, updated_by)
                VALUES ('{ReadPermissionId}', '{FixtureContracts.ReadPermission}', 'Normal', {audit}) ON CONFLICT (code) DO NOTHING;
                INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by)
                VALUES ('{ReadRolePermissionId}', '{TouchRoleId}', '{FixtureContracts.ReadPermission}', {audit}) ON CONFLICT (role_id, permission_code) DO NOTHING;
                INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by)
                VALUES ('{ClerkTouchAssignmentId}', '{Milestone1IdentityFixture.ClerkId}', '{TouchRoleId}', '{Milestone1OrganisationFixture.CompanyId}', NULL, '2026-01-01', NULL, '{system}', {audit}) ON CONFLICT (id) DO NOTHING;
                """;
        }
    }
}
