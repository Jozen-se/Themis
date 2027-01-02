using Themis.Kernel.Contracts.Settings;

namespace Themis.Kernel.Settings;

/// <summary>
/// The settings catalogue of this build (Phase 0 Specification, Settings entities; D-58), following the
/// PermissionCatalog pattern: every configurable default of the Foundation's classification list (P-11, D-29) is here
/// at least once, as a Setting, a Column-backed default, a Data-backed default or a Planned definition with its phase,
/// and nothing else is. Themis.Migrator writes the catalogue to kernel.setting_definition on every run and never removes
/// a row; a definition that leaves this list is reported and marked retired there. The architecture test
/// SettingCatalogCoverageTests holds the catalogue and the Foundation's list to each other in both directions.
/// </summary>
internal static class SettingCatalog
{
    private static readonly IReadOnlySet<SettingLevel> InstallationOnly = new HashSet<SettingLevel> { SettingLevel.Installation };
    private static readonly IReadOnlySet<SettingLevel> InstallationAndCompany = new HashSet<SettingLevel> { SettingLevel.Installation, SettingLevel.Company };
    private static readonly IReadOnlySet<SettingLevel> CompanyOnly = new HashSet<SettingLevel> { SettingLevel.Company };
    private static readonly IReadOnlySet<SettingLevel> CompanyAndWarehouse = new HashSet<SettingLevel> { SettingLevel.Company, SettingLevel.Warehouse };

    private const string Phase1 = "Phase 1 (purchasing and sales)";
    private const string Phase2 = "Phase 2 (finance)";

    public static IReadOnlyList<SettingDefinition> Definitions { get; } =
    [
        // Milestone 2 (Phase 0 Specification, Definitions in milestone 2).
        new(SettingKeys.IdempotencyRetentionDays, SettingValueType.Integer, "7", InstallationOnly, SettingBacking.Setting, "R-API-01",
            "Days an idempotency record lives after it was written. A change applies to records written after it; existing records keep their expires_at.",
            DecisionId: "D-45", Min: "1", Max: "90"),
        new(SettingKeys.InvariantCheckMaxAgeHours, SettingValueType.Integer, "36", InstallationOnly, SettingBacking.Setting, "R-DOC-01",
            "FISCAL_PERIOD.CLOSE is refused while the latest invariant check run finished longer ago than this many hours. 0 switches the limit off. No effect before the first run.",
            DecisionId: "D-80", Min: "0", Max: "8760"),
        new(SettingKeys.DocumentMaxLines, SettingValueType.Integer, "1000", InstallationAndCompany, SettingBacking.Setting, "RR-54",
            "The most lines a document may hold; a draft with more lines is rejected before anything is stored.",
            Min: "1", Max: "10000"),
        new(SettingKeys.DocumentExchangeRateMaxAgeDays, SettingValueType.Integer, "0", InstallationAndCompany, SettingBacking.Setting, "R-MON-03",
            "How many days older than the rate date a Daily exchange rate may be when a document takes its rate; 0 means only a rate of the rate date itself. The rule stays an invariant: no rate found, no posting.",
            DecisionId: "D-82", Min: "0", Max: "7"),
        new(SettingKeys.AttachmentMaxSizeMb, SettingValueType.Integer, "10", InstallationOnly, SettingBacking.Setting, "R-ATT-01",
            "The largest content of one attachment in MB, 1 MB being 2^20 bytes of the decoded content. A change does not touch stored files. Immutability, the media type list and the content check stay invariants.",
            DecisionId: "D-89", Min: "1", Max: "20"),
        new(SettingKeys.DocumentRetentionYears, SettingValueType.Integer, "7", CompanyOnly, SettingBacking.Setting, "R-MD-03",
            "How many years a document that was released or posted keeps its party from PARTY.ANONYMISE, counted from the end of the calendar year in which the document's fiscal year ended. Never below 7.",
            DecisionId: "D-90", Min: "7", Max: "50"),
        new(SettingKeys.InventoryNegativeStockAllowed, SettingValueType.Boolean, "false", CompanyAndWarehouse, SettingBacking.Setting, "R-INV-03",
            "Whether stock on hand may go below zero. Off, and locked until a costing rule for negative quantities exists.",
            DecisionId: "D-09", LockedReason: "Allowing negative stock first needs a costing rule for negative quantities (D-09)."),
        new(SettingKeys.CompanyRoundingMode, SettingValueType.Code, "HalfAwayFromZero", CompanyOnly, SettingBacking.Column, "R-MON-02",
            "The company's rounding mode for amounts; Company.rounding_mode, set by COMPANY.CREATE (this default when left out) and changed by COMPANY.UPDATE until the company's first posting (R-MD-06, D-65).",
            AllowedValues: ["HalfAwayFromZero", "HalfEven"], ColumnName: "company.rounding_mode"),
        new(SettingKeys.CompanyTaxRoundingLevel, SettingValueType.Code, null, CompanyOnly, SettingBacking.Column, "R-MON-02",
            "Whether VAT rounds per line or per document total; Company.tax_rounding_level, required at COMPANY.CREATE and changed by COMPANY.UPDATE until the company's first posted tax line (R-MD-06, D-65). The default waits for D-10; Line is the test value.",
            DecisionId: "D-10", AllowedValues: ["Line", "Document"], ColumnName: "company.tax_rounding_level"),
        // Milestone 2 step 8b (R-MD-01, D-73, P8-7): the active keys of the party duplicate check, installation-level, a Code with
        // the seven non-empty combinations as its allowed values, so the check cannot be switched off (R-MD-01 is an invariant).
        new(SettingKeys.MasterDataDuplicateCheckFields, SettingValueType.Code, DuplicateCheckFields.All, InstallationOnly, SettingBacking.Setting, "R-MD-01",
            "The keys the party duplicate check compares: organisation_number, vat_number and name, any non-empty combination in that order, joined with a bar.",
            DecisionId: "D-73", AllowedValues: DuplicateCheckFields.AllowedValues),

        // Milestone 2 step 13 (R-SEC-03, D-62, D-78): one Boolean per document type that posts, read by the POST of that type. The user
        // who posts is neither the user who created the document nor the user who last changed it or one of its lines.
        new(SettingKeys.FourEyesInventoryAdjustment, SettingValueType.Boolean, "true", CompanyOnly, SettingBacking.Setting, "R-SEC-03",
            "Four-eyes posting of inventory adjustments: the user who posts one is neither the user who created it nor the user who last changed it or one of its lines.", DecisionId: "D-62"),
        new(SettingKeys.FourEyesManualJournal, SettingValueType.Boolean, "true", CompanyOnly, SettingBacking.Setting, "R-SEC-03",
            "Four-eyes posting of manual journals: the user who posts one is neither the user who created it nor the user who last changed it or one of its lines.", DecisionId: "D-62"),
        new(SettingKeys.FourEyesStockStatusChange, SettingValueType.Boolean, "false", CompanyOnly, SettingBacking.Setting, "R-SEC-03",
            "Four-eyes posting of stock status changes: the user who posts one is neither the user who created it nor the user who last changed it or one of its lines.", DecisionId: "D-62"),
        new(SettingKeys.FourEyesGoodsReceipt, SettingValueType.Boolean, "false", CompanyOnly, SettingBacking.Setting, "R-SEC-03",
            "Four-eyes posting of goods receipts: the user who posts one is neither the user who created it nor the user who last changed it or one of its lines.", DecisionId: "D-62"),

        // Data-backed: the default is rows of an entity, changed by that entity's commands; the definition holds no copy
        // of them and no validation, and SETTING.READ reads the rows (D-63, RR-98).
        new("security.sod_conflicts", null, null, InstallationOnly, SettingBacking.Data, "R-SEC-02",
            "The permission pairs one user may not hold together. Rows of SodConflict, shipped by the migrator and added to by SOD_CONFLICT.CREATE."),
        new("master_data.domains", null, null, InstallationOnly, SettingBacking.Data, "R-MD-04",
            "Which role owns which master data domain. Rows of MasterDataDomain, created by INSTALLATION.BOOTSTRAP and changed by MASTER_DATA_DOMAIN.SET_OWNER.", DecisionId: "D-78"),

        // Planned: the feature that reads the default comes in the named phase (D-55 moves these out of Phase 0). A Planned
        // definition carries only its key, description, rule, decision where there is one, phase and levels; its value type,
        // default and validation come from the specification of that phase (D-63, RR-99).
        new("inventory.availability_components", null, null, CompanyOnly, SettingBacking.Planned, "R-INV-04",
            "Which stock statuses and future movements count as available; reservations arrive with Phase 1.", Phase: Phase1),
        new("inventory.costing_method", null, null, CompanyOnly, SettingBacking.Planned, "R-INV-05",
            "The costing method per company or item; FIFO later.", DecisionId: "D-08", Phase: Phase2, PlannedLevels: "Item"),
        new("inventory.retroactive_cost_adjustment", null, null, CompanyOnly, SettingBacking.Planned, "R-INV-09",
            "Retroactive cost adjustment (landed cost, price variances) through a batch cost-adjustment document, specified with Phase 2.", DecisionId: "D-33", Phase: Phase2),
        new("document.user_states", null, null, CompanyOnly, SettingBacking.Planned, "R-DOC-01",
            "Extra user states, transitions and approvals per document type; the system states stay fixed.", Phase: Phase1, PlannedLevels: "DocumentType"),
        new("document.over_delivery_tolerance_percent", null, null, CompanyOnly, SettingBacking.Planned, "R-DOC-03",
            "Over-delivery tolerance in percent, per customer; the limit itself is an invariant.", Phase: Phase1, PlannedLevels: "Customer"),
        new("document.discarded_draft_retention_days", null, null, CompanyOnly, SettingBacking.Planned, "R-DOC-06",
            "Days after which Discarded drafts that never received a number are purged; 0 keeps them. Cancelled documents are never purged.", Phase: Phase1),
        new("tax.determination", null, null, CompanyOnly, SettingBacking.Planned, "R-TAX-01",
            "Tax rules per company; a manual override needs a permission and is stored as an override record.", Phase: Phase2),
        new("fiscal_period.reopen_closed_allowed", null, null, CompanyOnly, SettingBacking.Planned, "R-PER-01",
            "Whether a Closed period may be reopened with permission, where law allows; final in v1.", Phase: Phase2),
        new("sales.credit_check_mode", null, null, CompanyOnly, SettingBacking.Planned, "R-O2C-01",
            "Block, warn or off, per customer group.", Phase: Phase1, PlannedLevels: "CustomerGroup"),
        new("sales.allocation_priority", null, null, CompanyOnly, SettingBacking.Planned, "R-O2C-02",
            "The order in which released orders are allocated stock.", Phase: Phase1),
        new("sales.partial_delivery_allowed", null, null, CompanyOnly, SettingBacking.Planned, "R-O2C-03",
            "Partial delivery allowed, or complete delivery only, per customer or order.", Phase: Phase1, PlannedLevels: "Customer, SalesOrder"),
        new("sales.goods_issue_posting_point", null, null, CompanyOnly, SettingBacking.Planned, "R-O2C-04",
            "When the goods issue posts.", Phase: Phase1),
        new("sales.invoice_grouping", null, null, CompanyOnly, SettingBacking.Planned, "R-O2C-05",
            "Invoice grouping: per delivery, collective per customer or periodic; the billing limit itself is an invariant.", Phase: Phase2),
        new("sales.price_sources", null, null, CompanyOnly, SettingBacking.Planned, "R-O2C-06",
            "Price sources and their search order.", Phase: Phase1),
        new("payments.difference_tolerance", null, null, CompanyOnly, SettingBacking.Planned, "R-O2C-07",
            "The payment difference written off without a dispute, in company currency, with its write-off account.", Phase: Phase2),
        new("sales.return_valuation", null, null, CompanyOnly, SettingBacking.Planned, "R-O2C-08",
            "Returns valued at the original issue cost or at the current average cost.", DecisionId: "D-11", Phase: Phase1),
    ];

    public static SettingDefinition? Find(string key) => Definitions.FirstOrDefault(definition => string.Equals(definition.Key, key, StringComparison.Ordinal));
}
