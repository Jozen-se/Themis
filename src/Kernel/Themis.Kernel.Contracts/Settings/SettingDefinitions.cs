using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Themis.Kernel.Contracts.Settings;

/// <summary>Phase 0 Specification, SettingDefinition.levels: the levels a value may be written at, most specific last (R-SET-01).</summary>
public enum SettingLevel
{
    Installation,
    Company,
    Site,
    Warehouse,
}

/// <summary>
/// Phase 0 Specification, SettingDefinition.backing: where a configurable default lives. Setting: a value row. Column: a
/// named column of an entity, changed only by that entity's command. Data: rows of an entity, such as the shipped
/// conflict pairs. Planned: the feature that reads it comes in a later phase (R-SET-01, D-58).
/// </summary>
public enum SettingBacking
{
    Setting,
    Column,
    Data,
    Planned,
}

/// <summary>Phase 0 Specification, SettingDefinition.value_type; decimals travel as strings (R-MON-01).</summary>
#pragma warning disable CA1720 // the specification names the value types; the stored text is the member name
public enum SettingValueType
{
    Integer,
    Decimal,
    Boolean,
    Code,
    Duration,
}
#pragma warning restore CA1720

/// <summary>
/// One definition of the settings catalogue (Phase 0 Specification, Settings entities; D-58): the key, its type and
/// validation, the documented default, the levels a value may be written at, whether the caller dates its values,
/// the lock, the backing, and the rule and decision that make it a configurable default (P-11, D-29). The catalogue
/// in code is the source; Themis.Migrator writes it to kernel.setting_definition on every run. A Planned definition
/// names its phase and, as text, the levels that phase adds (for example Customer or Item), which the level enum
/// does not hold yet. Setting and Column definitions have a value type; Data and Planned definitions have no value
/// type, default or validation (D-63): a Planned one gets them from the specification of the phase that builds it,
/// and a Data one is the rows of its entity.
/// </summary>
public sealed record SettingDefinition(
    string Key,
    SettingValueType? ValueType,
    string? DefaultValue,
    IReadOnlySet<SettingLevel> Levels,
    SettingBacking Backing,
    string RuleId,
    string Description,
    string? DecisionId = null,
    string? Min = null,
    string? Max = null,
    IReadOnlyList<string>? AllowedValues = null,
    bool HistoryBearing = false,
    string? LockedReason = null,
    string? ColumnName = null,
    string? Phase = null,
    string? PlannedLevels = null)
{
    public string Key { get; } = SettingKeys.Validated(Key);

    /// <summary>A value may be written only for a Setting backing that is not locked (R-SET-01).</summary>
    public bool IsWritable => Backing == SettingBacking.Setting && LockedReason is null;

    /// <summary>
    /// D-63: whether the definition has the shape its backing allows: Setting and Column carry a value type; Data and
    /// Planned carry none, and no default, minimum, maximum or allowed values. The database checks the same rule.
    /// </summary>
    public bool HasShapeOfItsBacking => Backing is SettingBacking.Setting or SettingBacking.Column
        ? ValueType is not null
        : ValueType is null && DefaultValue is null && Min is null && Max is null && AllowedValues is null;
}

/// <summary>The keys of the definitions milestone 2 reads in code (Phase 0 Specification, Definitions in milestone 2); the catalogue holds the rest.</summary>
public static partial class SettingKeys
{
    /// <summary>Days an idempotency record lives after it was written (R-API-01; the first setting, D-45 ends).</summary>
    public const string IdempotencyRetentionDays = "idempotency.retention_days";

    /// <summary>The most lines a document may hold (RR-54).</summary>
    public const string DocumentMaxLines = "document.max_lines";

    /// <summary>How many days older than the rate date a Daily exchange rate may be (R-MON-03, D-82, D-86); read by the exchange rate lookup (P32-5), which nothing calls yet.</summary>
    public const string DocumentExchangeRateMaxAgeDays = "document.exchange_rate_max_age_days";

    /// <summary>The largest content of one attachment in MB (R-ATT-01, D-89); nothing reads it before release 4-1 of milestone 3 step 4.</summary>
    public const string AttachmentMaxSizeMb = "attachment.max_size_mb";

    /// <summary>How many years a released or posted document keeps its party from PARTY.ANONYMISE (R-MD-03, D-82, D-90); nothing reads it before release 5-4 of milestone 3 step 5.</summary>
    public const string DocumentRetentionYears = "document.retention_years";

    /// <summary>Whether a warehouse may go below zero on hand (R-INV-03, D-09); locked until a costing rule for negative quantities exists.</summary>
    public const string InventoryNegativeStockAllowed = "inventory.negative_stock_allowed";

    /// <summary>Company.rounding_mode, a column-backed default (R-MON-02).</summary>
    public const string CompanyRoundingMode = "company.rounding_mode";

    /// <summary>Company.tax_rounding_level, a column-backed default set by D-10 (R-MON-02).</summary>
    public const string CompanyTaxRoundingLevel = "company.tax_rounding_level";

    /// <summary>The active keys of the party duplicate check (R-MD-01, D-73; milestone 2 step 8b, P8-7), an installation Code setting.</summary>
    public const string MasterDataDuplicateCheckFields = "master_data.duplicate_check_fields";

    /// <summary>Four-eyes posting of inventory adjustments, on by default (R-SEC-03, D-62, D-78); a Company level Boolean.</summary>
    public const string FourEyesInventoryAdjustment = "security.four_eyes_posting.inventory_adjustment";

    /// <summary>Four-eyes posting of manual journals, on by default (R-SEC-03, D-62, D-78); a Company level Boolean.</summary>
    public const string FourEyesManualJournal = "security.four_eyes_posting.manual_journal";

    /// <summary>Four-eyes posting of stock status changes, off by default (R-SEC-03, D-62, D-78); a Company level Boolean.</summary>
    public const string FourEyesStockStatusChange = "security.four_eyes_posting.stock_status_change";

    /// <summary>Four-eyes posting of goods receipts, off by default (R-SEC-03, D-62, D-91); a Company level Boolean. Nothing reads it before release 6-4 of milestone 3 step 6.</summary>
    public const string FourEyesGoodsReceipt = "security.four_eyes_posting.goods_receipt";

    /// <summary>Hours after which the latest invariant check run no longer lets a period close; 0 switches the limit off (R-DOC-01, D-80; milestone 2 step 14).</summary>
    public const string InvariantCheckMaxAgeHours = "fiscal_period.invariant_check_max_age_hours";

    public const int MaxLength = 100;

    [GeneratedRegex("^[a-z][a-z0-9_]*(?:\\.[a-z][a-z0-9_]*)+\\z")]
    private static partial Regex Pattern();

    /// <summary>Unique, dotted, lower case: an area, a dot, a name (Phase 0 Specification, SettingDefinition.key).</summary>
    public static bool IsValid([NotNullWhen(true)] string? key) => key is not null && key.Length <= MaxLength && Pattern().IsMatch(key);

    public static string Validated(string key) =>
        IsValid(key) ? key : throw new ArgumentException($"'{key}' is not a setting key: lower case words joined by '_' and at least one '.', at most {MaxLength} characters.", nameof(key));
}

/// <summary>
/// The values of master_data.duplicate_check_fields (R-MD-01, D-73; milestone 2 step 8b, P8-7): the seven non-empty
/// combinations of organisation_number, vat_number and name, in that order, joined with a bar. The default is all three.
/// </summary>
public static class DuplicateCheckFields
{
    public const string OrganisationNumber = "organisation_number";
    public const string VatNumber = "vat_number";
    public const string Name = "name";
    public const string All = "organisation_number|vat_number|name";

    public static IReadOnlyList<string> AllowedValues { get; } =
    [
        All,
        "organisation_number|vat_number",
        "organisation_number|name",
        "vat_number|name",
        OrganisationNumber,
        VatNumber,
        Name,
    ];

    /// <summary>The keys of an allowed value; an unknown value is the default's keys, so the check is never switched off.</summary>
    public static IReadOnlySet<string> Parse(string? value) =>
        new HashSet<string>((value is not null && AllowedValues.Contains(value, StringComparer.Ordinal) ? value : All).Split('|'), StringComparer.Ordinal);
}
