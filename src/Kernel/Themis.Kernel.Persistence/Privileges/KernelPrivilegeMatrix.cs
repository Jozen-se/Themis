namespace Themis.Kernel.Persistence.Privileges;

/// <summary>
/// The declared privilege matrix for the kernel and reporting schemas: one entry per table and role. Each migration
/// that creates a table adds its entry here and emits <see cref="GrantSql.Statements"/> for it; the I-14 integration
/// test fails on any privilege in the database that is not declared here, and on any declared one that is missing.
/// The rules the entries follow: ledger and audit tables are append-only (R-LED-06, R-AUD-01); DELETE exists only on
/// kernel.idempotency_record (table-level; the expiry condition belongs to the purge code) and, since milestone 2 step 13, on
/// kernel.role_permission, whose rows ROLE.SET_PERMISSIONS replaces (D-78); UPDATE on
/// kernel.outbox_event covers published_at and attempts only, and on kernel.personal_data_value value and erased_at only (D-73), and on kernel.attachment the columns of the bind only (R-ATT-01); themis_reporting holds SELECT on reporting views and
/// nothing in kernel; themis_invariant holds what <see cref="InvariantCheck"/> lists (D-80).
/// </summary>
internal static class KernelPrivilegeMatrix
{
    private const string Kernel = "kernel";
    private const string KernelRole = "themis_kernel";
    private const string Reporting = "reporting";
    private const string ReportingRole = "themis_reporting";
    private const string InvariantRole = "themis_invariant";

    public static IReadOnlyList<TableGrant> Declared { get; } =
    [
        new(Kernel, "idempotency_record", KernelRole, new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Delete }),
        TableGrant.AppendOnly(Kernel, "audit_event", KernelRole),
        new(Kernel, "outbox_event", KernelRole, new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update }, ["published_at", "attempts"]),

        // Organisation master data (milestone 1 step 3): SELECT, INSERT, UPDATE; never DELETE (R-MD-03).
        TableGrant.Mutable(Kernel, "installation", KernelRole),
        TableGrant.Mutable(Kernel, "party", KernelRole),
        TableGrant.Mutable(Kernel, "address", KernelRole),
        TableGrant.Mutable(Kernel, "contact", KernelRole),
        TableGrant.Mutable(Kernel, "party_role", KernelRole),
        TableGrant.Mutable(Kernel, "chart_of_accounts", KernelRole),
        TableGrant.Mutable(Kernel, "company", KernelRole),
        TableGrant.Mutable(Kernel, "site", KernelRole),
        TableGrant.Mutable(Kernel, "warehouse", KernelRole),
        TableGrant.Mutable(Kernel, "fiscal_year", KernelRole),
        TableGrant.Mutable(Kernel, "fiscal_period", KernelRole),

        // Security entities (milestone 1 step 4): SELECT, INSERT, UPDATE; never DELETE, but for the permission rows of a role, which
        // ROLE.SET_PERMISSIONS replaces and its audit event keeps before and after (milestone 2 step 13, P13-6). Users are Disabled and
        // assignments end by valid_to (step 4 brief; R-MD-03). The permission catalogue is a system
        // catalogue the migrator writes, read-only for the kernel (RR-64); SOD_CONFLICT.CREATE inserts pairs beside the shipped ones, and no
        // role changes or deletes one (release 13-2, P13-9).
        TableGrant.Mutable(Kernel, "user_account", KernelRole),
        TableGrant.ReadOnly(Kernel, "permission", KernelRole),
        TableGrant.Mutable(Kernel, "role", KernelRole),
        new(Kernel, "role_permission", KernelRole, new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update, TablePrivilege.Delete }),
        TableGrant.Mutable(Kernel, "role_assignment", KernelRole),
        TableGrant.AppendOnly(Kernel, "sod_conflict", KernelRole),
        // Milestone 2 step 13 (D-78): the bootstrap inserts the five rows; MASTER_DATA_DOMAIN.SET_OWNER changes the owner role and nothing else.
        new(Kernel, "master_data_domain", KernelRole, new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update }, ["owner_role_id", "version", "updated_at", "updated_by"]),

        // Master data (milestone 1 step 5): reference lists, posting groups, items and their company rows; never DELETE (R-MD-03).
        TableGrant.Mutable(Kernel, "unit_of_measure", KernelRole),
        TableGrant.Mutable(Kernel, "currency", KernelRole),
        TableGrant.Mutable(Kernel, "item_posting_group", KernelRole),
        TableGrant.Mutable(Kernel, "item", KernelRole),
        TableGrant.Mutable(Kernel, "item_company", KernelRole),

        // Lots (milestone 2 step 12, D-76, P12-1): never deleted or deactivated.
        TableGrant.Mutable(Kernel, "lot", KernelRole),

        // Payment terms and exchange rates (milestone 3 step 2, D-86, P32-6): never deleted.
        TableGrant.Mutable(Kernel, "payment_terms", KernelRole),
        TableGrant.Mutable(Kernel, "item_unit", KernelRole),
        TableGrant.Mutable(Kernel, "exchange_rate", KernelRole),

        // General ledger core (milestone 1 step 6): accounts and posting profile rules; never DELETE (R-MD-03).
        TableGrant.Mutable(Kernel, "account", KernelRole),
        TableGrant.Mutable(Kernel, "posting_profile_rule", KernelRole),

        // Document framework (milestone 1 step 7): the registry is system-owned and written by the migrator only, so
        // the kernel role reads it (D-40); documents, lines, extensions and series are never deleted (R-DOC-06, R-MD-03).
        TableGrant.ReadOnly(Kernel, "document_type", KernelRole),
        TableGrant.ReadOnly(Kernel, "document_transition", KernelRole),
        // Milestone 3 step 1 (C-17, P31-9): the statuses of each document type, part of the registry.
        TableGrant.ReadOnly(Kernel, "document_type_status", KernelRole),
        TableGrant.Mutable(Kernel, "document", KernelRole),
        TableGrant.Mutable(Kernel, "document_line", KernelRole),
        // Milestone 3 step 5 (D-90): the links between document lines; the contract creates and reads them, and no role deletes one.
        TableGrant.Mutable(Kernel, "document_link", KernelRole),
        TableGrant.Mutable(Kernel, "inventory_adjustment", KernelRole),
        TableGrant.Mutable(Kernel, "stock_status_change", KernelRole),
        TableGrant.Mutable(Kernel, "manual_journal", KernelRole),
        TableGrant.Mutable(Kernel, "number_series", KernelRole),

        // Attachments (milestone 3 step 4; D-89, R-ATT-01): the metadata and the bytes are inserted and read; UPDATE covers the three columns of
        // the one-time bind only, and the triggers refuse every other change.
        new(Kernel, "attachment", KernelRole, new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update }, ["owner_id", "bound_at", "bound_by"]),
        TableGrant.AppendOnly(Kernel, "attachment_content", KernelRole),

        // Ledgers and caches (milestone 1 step 8): the entries are append-only (R-LED-01, R-LED-06, I-11); the caches
        // are rebuilt from them and updated in place, never deleted.
        TableGrant.AppendOnly(Kernel, "journal_entry", KernelRole),
        TableGrant.AppendOnly(Kernel, "journal_line", KernelRole),
        TableGrant.AppendOnly(Kernel, "inventory_entry", KernelRole),
        TableGrant.Mutable(Kernel, "item_cost_state", KernelRole),
        TableGrant.Mutable(Kernel, "stock_balance", KernelRole),

        // Reporting (milestone 1 step 10): the view runs with its owner's rights; the BI role reads it and nothing else (D-54, I-14).
        TableGrant.ReadOnly(Reporting, "stock_by_warehouse", ReportingRole),
        // Milestone 2 step 12 (D-76, P12-13): on hand per lot, granted as the view above.
        TableGrant.ReadOnly(Reporting, "stock_by_lot", ReportingRole),

        // Settings (milestone 2 step 2, D-58): the definition catalogue is written by the migrator only; values are
        // insert-only, with no UPDATE or DELETE for any role (R-SET-01).
        TableGrant.ReadOnly(Kernel, "setting_definition", KernelRole),
        TableGrant.AppendOnly(Kernel, "setting_value", KernelRole),

        // Personal data values (milestone 2 step 8a; D-66, D-73, P8-4): inserted and read by the kernel; UPDATE of value and
        // erased_at only, for erasure by ANONYMISE (step 8b); no role holds DELETE, and the trigger refuses any other change.
        new(Kernel, "personal_data_value", KernelRole, new HashSet<TablePrivilege> { TablePrivilege.Select, TablePrivilege.Insert, TablePrivilege.Update }, ["value", "erased_at"]),

        // Invariant check results (milestone 2 step 14; D-80, P14-5): the kernel role reads what the program stored, and writes nothing there.
        TableGrant.ReadOnly(Kernel, "invariant_run", KernelRole),
        TableGrant.ReadOnly(Kernel, "invariant_finding", KernelRole),
    ];

    /// <summary>
    /// What themis_invariant holds, the login role of Themis.InvariantCheck (milestone 2 step 14; D-80, P14-3, RR-88): SELECT on exactly the
    /// tables and the view the queries of db/invariants read, SELECT and INSERT on its two result tables. A list of its own, because
    /// <see cref="GrantsFor"/> picks from <see cref="Declared"/> by table name and would change the SQL of merged migrations (RR-39);
    /// the I-14 test compares the database with both lists. document_link is there ahead of its query, which checks I-10 (D-91, S6-1).
    /// </summary>
    public static IReadOnlyList<TableGrant> InvariantCheck { get; } =
    [
        TableGrant.ReadOnly(Kernel, "account", InvariantRole),
        TableGrant.ReadOnly(Kernel, "company", InvariantRole),
        TableGrant.ReadOnly(Kernel, "document", InvariantRole),
        TableGrant.ReadOnly(Kernel, "document_line", InvariantRole),
        TableGrant.ReadOnly(Kernel, "document_link", InvariantRole),
        TableGrant.ReadOnly(Kernel, "document_type", InvariantRole),
        TableGrant.ReadOnly(Kernel, "fiscal_period", InvariantRole),
        TableGrant.ReadOnly(Kernel, "inventory_entry", InvariantRole),
        TableGrant.ReadOnly(Kernel, "item", InvariantRole),
        TableGrant.ReadOnly(Kernel, "item_cost_state", InvariantRole),
        TableGrant.ReadOnly(Kernel, "journal_entry", InvariantRole),
        TableGrant.ReadOnly(Kernel, "journal_line", InvariantRole),
        TableGrant.ReadOnly(Kernel, "number_series", InvariantRole),
        TableGrant.ReadOnly(Kernel, "stock_balance", InvariantRole),
        TableGrant.ReadOnly(Reporting, "stock_by_warehouse", InvariantRole),
        TableGrant.AppendOnly(Kernel, "invariant_run", InvariantRole),
        TableGrant.AppendOnly(Kernel, "invariant_finding", InvariantRole),
    ];

    /// <summary>The tables the settings migration creates, in dependency order.</summary>
    public static IReadOnlyList<string> SettingsTables { get; } = ["setting_definition", "setting_value"];

    /// <summary>The tables the organisation migration creates, in dependency order.</summary>
    public static IReadOnlyList<string> OrganisationTables { get; } =
        ["installation", "party", "chart_of_accounts", "company", "site", "warehouse", "fiscal_year", "fiscal_period"];

    /// <summary>The tables the identity migration creates, in dependency order.</summary>
    public static IReadOnlyList<string> IdentityTables { get; } =
        ["user_account", "permission", "role", "role_permission", "role_assignment", "sod_conflict"];

    /// <summary>The tables the master data migration creates, in dependency order.</summary>
    public static IReadOnlyList<string> MasterDataTables { get; } =
        ["unit_of_measure", "currency", "item_posting_group", "item", "item_company"];

    /// <summary>The tables the general ledger migration creates, in dependency order.</summary>
    public static IReadOnlyList<string> GeneralLedgerTables { get; } = ["account", "posting_profile_rule"];

    /// <summary>The tables the document framework migration creates, in dependency order.</summary>
    public static IReadOnlyList<string> DocumentTables { get; } =
        ["document_type", "document_transition", "document", "document_line", "document_link", "inventory_adjustment", "stock_status_change", "number_series"];

    /// <summary>The views the reporting migration creates.</summary>
    public static IReadOnlyList<string> ReportingViews { get; } = ["stock_by_warehouse"];

    /// <summary>The tables the posting migration creates, in dependency order.</summary>
    public static IReadOnlyList<string> LedgerTables { get; } = ["journal_entry", "journal_line", "inventory_entry", "item_cost_state", "stock_balance"];

    /// <summary>The grant statements a migration emits for the tables it creates.</summary>
    public static IEnumerable<string> GrantsFor(params string[] tables) =>
        Declared.Where(grant => tables.Contains(grant.Table, StringComparer.Ordinal)).SelectMany(GrantSql.Statements);
}
