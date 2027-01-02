using System.Text.RegularExpressions;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Settings;

namespace Themis.Architecture.Tests;

/// <summary>
/// D-58: every configurable default of the Foundation's classification list is in the settings catalogue at least
/// once, as a Setting, a Column-backed, a Data-backed or a Planned definition, and the catalogue holds nothing that is
/// not in that list or in the specification's milestone 2 definitions. Read from the snapshots under docs/design, in
/// the shape of <see cref="DesignReferenceTests"/>.
/// </summary>
[Trait("Category", "Architecture")]
public sealed partial class SettingCatalogCoverageTests
{
    [GeneratedRegex(@"^\| (R-[A-Z0-9]{2,4}-\d{2}) \|", RegexOptions.Multiline)]
    private static partial Regex ListRow();

    [GeneratedRegex(@"^\| ([a-z][a-z0-9_]*(?:\.[a-z][a-z0-9_]*)+) \|.*\| ((?:R-[A-Z0-9]{2,4}-\d{2}|RR-\d{2})(?:, [^|]*)?) \|$", RegexOptions.Multiline)]
    private static partial Regex SpecificationRow();

    [GeneratedRegex(@"(R-[A-Z0-9]{2,4}-\d{2}|RR-\d{2})")]
    private static partial Regex RuleToken();

    [GeneratedRegex(@"security\.four_eyes_posting\.[a-z_]+")]
    private static partial Regex FourEyesKey();

    /// <summary>
    /// RR-97: the definition keys of this build. A rule ID check alone lets an extra key under a listed rule through
    /// (a third R-MON-02 definition, say), so the keys are compared as well; a change to the catalogue changes this list.
    /// </summary>
    private static readonly string[] ExpectedKeys =
    [
        "attachment.max_size_mb", "company.rounding_mode", "company.tax_rounding_level", "document.discarded_draft_retention_days", "document.exchange_rate_max_age_days", "document.max_lines",
        "document.over_delivery_tolerance_percent", "document.retention_years", "document.user_states", "fiscal_period.invariant_check_max_age_hours", "fiscal_period.reopen_closed_allowed",
        "idempotency.retention_days", "inventory.availability_components", "inventory.costing_method",
        "inventory.negative_stock_allowed", "inventory.retroactive_cost_adjustment", "master_data.duplicate_check_fields",
        "master_data.domains", "payments.difference_tolerance", "sales.allocation_priority", "sales.credit_check_mode",
        "sales.goods_issue_posting_point", "sales.invoice_grouping", "sales.partial_delivery_allowed", "sales.price_sources",
        "sales.return_valuation", "security.four_eyes_posting.goods_receipt", "security.four_eyes_posting.inventory_adjustment", "security.four_eyes_posting.manual_journal",
        "security.four_eyes_posting.stock_status_change", "security.sod_conflicts", "tax.determination",
    ];

    [Fact]
    public void RR_97_the_catalogue_holds_exactly_the_expected_definition_keys()
    {
        (string[] missing, string[] extra) = CompareKeys(ExpectedKeys, SettingCatalog.Definitions.Select(definition => definition.Key));
        Assert.True(missing.Length == 0 && extra.Length == 0, $"Catalogue keys differ from the expected list. Missing: {string.Join(", ", missing)}. Extra: {string.Join(", ", extra)} (RR-97).");
    }

    [Fact]
    public void RR_97_the_key_comparison_reports_a_missing_and_an_extra_definition_key()
    {
        string[] catalogue = [.. ExpectedKeys.Where(key => key != "document.max_lines"), "sales.invented_default"];

        (string[] missing, string[] extra) = CompareKeys(ExpectedKeys, catalogue);

        Assert.Equal(["document.max_lines"], missing);
        Assert.Equal(["sales.invented_default"], extra);
    }

    [Fact]
    public void D_63_the_shape_check_refuses_a_Planned_definition_with_a_type_a_Data_definition_with_a_default_and_a_Setting_definition_without_a_type()
    {
        IReadOnlySet<SettingLevel> company = new HashSet<SettingLevel> { SettingLevel.Company };
        SettingDefinition planned = new("test.planned", null, null, company, SettingBacking.Planned, "R-O2C-01", "A planned test definition.", Phase: "Phase 1");

        Assert.True(planned.HasShapeOfItsBacking);
        Assert.False((planned with { ValueType = SettingValueType.Code }).HasShapeOfItsBacking);
        Assert.False((planned with { AllowedValues = ["Block"] }).HasShapeOfItsBacking);
        Assert.False((planned with { Backing = SettingBacking.Data, DefaultValue = "A|B" }).HasShapeOfItsBacking);
        Assert.False((planned with { Backing = SettingBacking.Setting, Phase = null }).HasShapeOfItsBacking);
        Assert.True((planned with { Backing = SettingBacking.Setting, Phase = null, ValueType = SettingValueType.Integer }).HasShapeOfItsBacking);
    }

    [Theory]
    [InlineData(SettingKeys.FourEyesInventoryAdjustment, "true")]
    [InlineData(SettingKeys.FourEyesManualJournal, "true")]
    [InlineData(SettingKeys.FourEyesStockStatusChange, "false")]
    [InlineData(SettingKeys.FourEyesGoodsReceipt, "false")]
    public void R_SEC_03_D_62_four_eyes_posting_is_one_boolean_company_setting_per_document_type_on_for_adjustments_and_manual_journals(string key, string defaultValue)
    {
        SettingDefinition definition = SettingCatalog.Find(key) ?? throw new InvalidOperationException($"{key} is missing.");

        Assert.Equal((SettingBacking.Setting, SettingValueType.Boolean, defaultValue), (definition.Backing, definition.ValueType, definition.DefaultValue));
        Assert.Equal(("R-SEC-03", "D-62"), (definition.RuleId, definition.DecisionId));
        Assert.Equal([SettingLevel.Company], definition.Levels);
        Assert.Null(definition.LockedReason);
        Assert.False(string.IsNullOrWhiteSpace(definition.Description));
    }

    [Fact]
    public void R_MD_04_D_78_the_owner_roles_of_the_master_data_domains_are_a_Data_definition_of_the_installation()
    {
        SettingDefinition definition = SettingCatalog.Find("master_data.domains") ?? throw new InvalidOperationException("master_data.domains is missing.");

        Assert.Equal((SettingBacking.Data, "R-MD-04"), (definition.Backing, definition.RuleId));
        Assert.Equal([SettingLevel.Installation], definition.Levels);
    }

    [Fact]
    public void D_58_every_configurable_default_of_the_Foundation_list_is_in_the_catalogue_at_least_once_and_the_catalogue_holds_nothing_else()
    {
        string root = RepositoryRoot();
        string foundation = File.ReadAllText(Path.Combine(root, "docs", "design", "themis-foundation-design.md"));
        string specification = File.ReadAllText(Path.Combine(root, "docs", "design", "themis-phase-0-specification.md"));

        string list = Section(foundation, "**Configurable defaults**");
        HashSet<string> listed = ListRow().Matches(list).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        Assert.True(listed.Count >= 20, $"The Foundation's configurable defaults list looks short: {listed.Count} rules.");

        string milestone2 = Section(specification, "**Definitions in milestone 2**");
        Dictionary<string, string> specified = SpecificationRow().Matches(milestone2).ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value, StringComparer.Ordinal);
        Assert.True(specified.Count >= 5, $"The specification's milestone 2 definitions look short: {specified.Count} keys.");

        HashSet<string> catalogued = SettingCatalog.Definitions.Select(definition => definition.RuleId).ToHashSet(StringComparer.Ordinal);
        string[] missing = [.. listed.Where(rule => !catalogued.Contains(rule)).Order(StringComparer.Ordinal)];
        Assert.True(missing.Length == 0, $"Configurable defaults of the Foundation's list with no definition in the catalogue: {string.Join(", ", missing)}");

        HashSet<string> specifiedRules = specified.Values.SelectMany(cell => RuleToken().Matches(cell).Select(match => match.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        string[] extra = [.. SettingCatalog.Definitions.Where(definition => !listed.Contains(definition.RuleId) && !specifiedRules.Contains(definition.RuleId)).Select(definition => $"{definition.Key} ({definition.RuleId})").Order(StringComparer.Ordinal)];
        Assert.True(extra.Length == 0, $"Catalogue definitions whose rule is neither in the Foundation's list nor in the specification's milestone 2 definitions: {string.Join(", ", extra)}");

        // The specification's milestone 2 keys exist with the specification's rule, and no key is defined twice.
        foreach ((string key, string ruleCell) in specified)
        {
            Assert.All(KeysOfRow(milestone2, key), one =>
            {
                SettingDefinition? definition = SettingCatalog.Find(one);
                Assert.True(definition is not null, $"The specification's milestone 2 definition {one} is not in the catalogue.");
                Assert.Contains(definition!.RuleId, ruleCell, StringComparison.Ordinal);
            });
        }

        Assert.Equal(SettingCatalog.Definitions.Count, SettingCatalog.Definitions.Select(definition => definition.Key).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void R_MD_01_D_73_P8_7_master_data_duplicate_check_fields_follows_the_specification_row_type_allowed_values_default_level_and_backing()
    {
        string specification = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "design", "themis-phase-0-specification.md"));
        string row = Section(specification, "**Definitions in milestone 2**").Split('\n').Single(line => line.StartsWith("| master_data.duplicate_check_fields |", StringComparison.Ordinal));
        // The cells, with the escaped bars of the values read back as bars.
        string[] cells = [.. row.Replace("\\|", "\u0001", StringComparison.Ordinal).Split('|').Select(cell => cell.Trim().Replace('\u0001', '|'))];
        string typeCell = cells[2];
        Assert.StartsWith("Code; one of ", typeCell, StringComparison.Ordinal);
        string[] allowed = typeCell["Code; one of ".Length..].Split(", ");

        SettingDefinition definition = SettingCatalog.Find(SettingKeys.MasterDataDuplicateCheckFields) ?? throw new InvalidOperationException("master_data.duplicate_check_fields is missing.");

        Assert.Equal(SettingValueType.Code, definition.ValueType);
        Assert.Equal(allowed, definition.AllowedValues);
        Assert.Equal(7, allowed.Length);
        Assert.Equal(cells[3], definition.DefaultValue);
        Assert.Equal("Installation", cells[4]);
        Assert.Equal([SettingLevel.Installation], definition.Levels);
        Assert.StartsWith("Setting", cells[5], StringComparison.Ordinal);
        Assert.Equal(SettingBacking.Setting, definition.Backing);
        Assert.Equal(("R-MD-01", "D-73"), (definition.RuleId, definition.DecisionId));
        Assert.Equal(DuplicateCheckFields.AllowedValues, definition.AllowedValues);
    }

    /// <summary>The rows whose cells are not one plain type, default and level list of one key, each with the reason.</summary>
    private static readonly Dictionary<string, string> RowsReadElsewhere = new(StringComparer.Ordinal)
    {
        ["security.four_eyes_posting"] = "one row for four keys, with the four defaults in one cell; R_SEC_03_D_62_... holds them",
        ["master_data.duplicate_check_fields"] = "its values contain bars; R_MD_01_D_73_P8_7_... reads the row",
        ["company.tax_rounding_level"] = "it has no default until D-10 is decided; type and level are held below",
    };

    [Fact]
    public void RR_97_D_58_R_MON_03_every_row_of_the_specifications_settings_table_has_the_type_range_default_and_levels_of_the_catalogue()
    {
        string specification = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "design", "themis-phase-0-specification.md"));
        string table = Section(specification, "**Definitions in milestone 2**");
        string[] keys = [.. SpecificationRow().Matches(table).Select(match => match.Groups[1].Value)];
        Assert.Contains(SettingKeys.DocumentExchangeRateMaxAgeDays, keys);
        Assert.All(RowsReadElsewhere.Keys, key => Assert.Contains(key, keys));

        string[] problems = [.. keys.Where(key => !RowsReadElsewhere.ContainsKey(key)).SelectMany(key => RowDifferences(RowOf(table, key), SettingCatalog.Find(key)!))];
        Assert.True(problems.Length == 0, string.Join(Environment.NewLine, problems));

        SettingDefinition taxRounding = SettingCatalog.Find(SettingKeys.CompanyTaxRoundingLevel)!;
        string taxRow = RowOf(table, SettingKeys.CompanyTaxRoundingLevel);
        Assert.Null(taxRounding.DefaultValue);
        Assert.StartsWith("Set by D-10 (open)", Cells(taxRow)[3], StringComparison.Ordinal);
        Assert.Empty(RowDifferences(taxRow.Replace(Cells(taxRow)[3], string.Empty, StringComparison.Ordinal), taxRounding));
    }

    [Theory]
    [InlineData("Integer, 0 to 31", "0", "Installation, Company")]
    [InlineData("Integer, 1 to 7", "0", "Installation, Company")]
    [InlineData("Integer", "0", "Installation, Company")]
    [InlineData("Boolean", "0", "Installation, Company")]
    [InlineData("Integer, 0 to 7", "1", "Installation, Company")]
    [InlineData("Integer, 0 to 7", "0", "Installation")]
    [InlineData("Integer, 0 to 7", "0", "Installation, Company, Site")]
    public void RR_97_the_row_comparison_reports_another_type_range_default_or_level_list(string type, string defaultValue, string levels)
    {
        SettingDefinition definition = SettingCatalog.Find(SettingKeys.DocumentExchangeRateMaxAgeDays)!;

        Assert.Empty(RowDifferences("| document.exchange_rate_max_age_days | Integer, 0 to 7 | 0 | Installation, Company | Setting | R-MON-03 |", definition));
        Assert.Single(RowDifferences($"| document.exchange_rate_max_age_days | {type} | {defaultValue} | {levels} | Setting | R-MON-03 |", definition));
    }

    private static string RowOf(string table, string key) => table.Split('\n').Single(line => line.StartsWith($"| {key} |", StringComparison.Ordinal));

    private static string[] Cells(string row) => [.. row.Split('|').Select(cell => cell.Trim())];

    /// <summary>What differs between a row (type and range, default, levels) and its definition; a thousands separator of the text is not a difference.</summary>
    private static IEnumerable<string> RowDifferences(string row, SettingDefinition definition)
    {
        string[] cells = Cells(row);
        string range = definition.Min is null && definition.Max is null ? string.Empty : $", {definition.Min} to {definition.Max}";
        foreach ((string what, string expected, string actual) in new[]
        {
            ("type and range", ThousandsSeparator().Replace(cells[2], string.Empty), $"{definition.ValueType}{range}"),
            ("default", ThousandsSeparator().Replace(cells[3], string.Empty), definition.DefaultValue ?? string.Empty),
            ("levels", string.Join(", ", cells[4].Split(", ").Order(StringComparer.Ordinal)), string.Join(", ", definition.Levels.Select(level => level.ToString()).Order(StringComparer.Ordinal))),
        })
        {
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                yield return $"{definition.Key}: {what} is '{expected}' in the specification and '{actual}' in the catalogue.";
            }
        }
    }

    [GeneratedRegex(@"(?<=\d),(?=\d{3})")]
    private static partial Regex ThousandsSeparator();

    [Fact]
    public void D_63_every_definition_has_the_shape_of_its_backing_a_Planned_one_names_its_phase_and_a_Column_backed_one_its_column()
    {
        foreach (SettingDefinition definition in SettingCatalog.Definitions)
        {
            Assert.True(SettingKeys.IsValid(definition.Key), $"{definition.Key} is not a valid key.");
            Assert.NotEmpty(definition.Levels);
            Assert.False(string.IsNullOrWhiteSpace(definition.Description), $"{definition.Key} has no description.");
            Assert.Equal(definition.Backing == SettingBacking.Planned, definition.Phase is not null);
            Assert.Equal(definition.Backing == SettingBacking.Column, definition.ColumnName is not null);
            Assert.True(definition.PlannedLevels is null || definition.Backing == SettingBacking.Planned, $"{definition.Key} names planned levels without being Planned.");
            Assert.True(definition.LockedReason is null || definition.Backing == SettingBacking.Setting, $"{definition.Key} is locked but not a Setting.");
            // D-63, RR-98, RR-99: Setting and Column carry a value type; Data and Planned carry no type, default or validation.
            Assert.True(definition.HasShapeOfItsBacking, $"{definition.Key} ({definition.Backing}) does not have the shape of its backing (D-63).");
            // The default, where there is one, is a valid value of its own definition (a definition with an open decision has none, D-10).
            Assert.True(definition.DefaultValue is null || SettingValueFormat.IsValid(definition, definition.DefaultValue), $"{definition.Key}'s default '{definition.DefaultValue}' fails its own validation.");
        }
    }

    /// <summary>The keys of a row of the specification's table: the row's own key, or for security.four_eyes_posting the four keys its type cell names (milestone 2 step 13; the fourth from milestone 3 step 6, D-91).</summary>
    private static string[] KeysOfRow(string table, string key)
    {
        if (key != "security.four_eyes_posting")
        {
            return [key];
        }

        string typeCell = table.Split('\n').Single(line => line.StartsWith($"| {key} |", StringComparison.Ordinal)).Split('|')[2];
        string[] keys = [.. FourEyesKey().Matches(typeCell).Select(match => match.Value)];
        Assert.Equal(4, keys.Length);
        return keys;
    }

    private static (string[] Missing, string[] Extra) CompareKeys(IEnumerable<string> expected, IEnumerable<string> actual)
    {
        HashSet<string> expectedSet = expected.ToHashSet(StringComparer.Ordinal);
        HashSet<string> actualSet = actual.ToHashSet(StringComparer.Ordinal);
        return ([.. expectedSet.Except(actualSet).Order(StringComparer.Ordinal)], [.. actualSet.Except(expectedSet).Order(StringComparer.Ordinal)]);
    }

    private static string Section(string markdown, string heading)
    {
        int start = markdown.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{heading}' not found in the snapshot.");
        int end = markdown.IndexOf("\n\n", markdown.IndexOf("\n|", start, StringComparison.Ordinal), StringComparison.Ordinal);
        return end < 0 ? markdown[start..] : markdown[start..end];
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Themis.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Themis.sln not found above the test output directory.");
    }
}
