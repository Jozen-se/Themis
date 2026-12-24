using System.Reflection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;

namespace Themis.Kernel.Tests.Identity;

/// <summary>
/// The command catalogue and the permission catalogue hold each other in both directions (step 4 brief, acceptance 2):
/// every command and query type of the production assemblies names a permission in the catalogue, and every
/// permission in the catalogue has its type, or is listed as awaiting the milestone step that builds it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PermissionCatalogTests
{
    private static IEnumerable<Type> ProductionRequestTypes()
    {
        // The host references every kernel capability; loading its references brings the production assemblies in,
        // whichever test class ran first.
        foreach (AssemblyName reference in typeof(Themis.Host.Program).Assembly.GetReferencedAssemblies().Where(name => name.Name is { } n && n.StartsWith("Themis.", StringComparison.Ordinal)))
        {
            Assembly.Load(reference);
        }

        return AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => assembly.GetName().Name is { } name && name.StartsWith("Themis.", StringComparison.Ordinal) && !name.Contains("Tests", StringComparison.Ordinal) && !name.Contains("FixtureModule", StringComparison.Ordinal))
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.GetCustomAttribute<CommandAttribute>(inherit: false) is not null || type.GetCustomAttribute<QueryAttribute>(inherit: false) is not null);
    }

    private static string PermissionOf(Type type) =>
        type.GetCustomAttribute<CommandAttribute>(inherit: false)?.PermissionCode ?? type.GetCustomAttribute<QueryAttribute>(inherit: false)!.PermissionCode;

    [Fact]
    public void Every_registered_command_and_query_names_a_permission_in_the_catalogue()
    {
        List<Type> types = [.. ProductionRequestTypes()];

        Assert.NotEmpty(types);
        Assert.All(types, type => Assert.True(PermissionCatalog.Contains(PermissionOf(type)), $"{type.FullName} names {PermissionOf(type)}, which the permission catalogue lacks."));
    }

    [Fact]
    public void Every_permission_in_the_catalogue_has_its_command_or_query_or_awaits_a_named_step_or_P6_8_P8_14_is_checked_by_the_handlers_of_existing_commands()
    {
        HashSet<string> registered = [.. ProductionRequestTypes().Select(PermissionOf)];

        foreach (PermissionDefinition permission in PermissionCatalog.Definition.Permissions)
        {
            bool hasType = registered.Contains(permission.Code);
            bool awaiting = PermissionCatalog.AwaitingCommands.ContainsKey(permission.Code);
            // Milestone 2 step 6 (P6-8): a handler-checked permission has no command of its own; every command that checks it must exist.
            // Since milestone 2 step 8b (P8-14) one permission may be checked by several commands.
            bool handlerChecked = PermissionCatalog.HandlerChecked.TryGetValue(permission.Code, out IReadOnlyList<string>? checkedBy);
            Assert.True(hasType || awaiting || handlerChecked, $"{permission.Code} has no command or query, is not checked by a handler and is not listed as awaiting a step.");
            Assert.False(hasType && awaiting, $"{permission.Code} has its command or query now; remove it from the awaiting list.");
            Assert.False(handlerChecked && (hasType || awaiting), $"{permission.Code} is handler-checked and must have no command or query of its own.");
            Assert.True(!handlerChecked || checkedBy!.Count > 0, $"{permission.Code} is handler-checked but names no command.");
            Assert.All(checkedBy ?? [], checker => Assert.True(registered.Contains(checker), $"{permission.Code} is checked by {checker}, which has no command."));
        }
    }

    [Fact]
    public void The_catalogue_is_well_formed_and_D_69_D_71_R_SEC_02_the_v1_conflict_pairs_are_the_specification_examples_and_P6_12_FISCAL_PERIOD_REOPEN_keeps_its_pair()
    {
        Assert.All(PermissionCatalog.Definition.Permissions, permission => Assert.True(PermissionCodes.IsValid(permission.Code)));
        Assert.Equal(PermissionCatalog.Definition.Permissions.Count, PermissionCatalog.Definition.Permissions.Select(p => p.Code).Distinct(StringComparer.Ordinal).Count());
        // Step 4 brief: INVENTORY_ADJUSTMENT.POST is Sensitive; milestone 2 step 2: SETTING.SET and SETTING.CLEAR are too; milestone 2
        // step 3: COMPANY.CREATE, COMPANY.UPDATE and the chart of accounts header commands; milestone 2 step 4: the six account
        // commands (D-69); milestone 2 step 5: the three posting profile rule commands (P5-8); the rest Normal.
        string[] sensitive =
        [
            "INVENTORY_ADJUSTMENT.POST", "SETTING.SET", "SETTING.CLEAR", "COMPANY.CREATE", "COMPANY.UPDATE", "CHART_OF_ACCOUNTS.CREATE", "CHART_OF_ACCOUNTS.UPDATE",
            "ACCOUNT.CREATE", "ACCOUNT.UPDATE", "ACCOUNT.BLOCK", "ACCOUNT.UNBLOCK", "ACCOUNT.DEACTIVATE", "ACCOUNT.REACTIVATE",
            "POSTING_PROFILE_RULE.CREATE", "POSTING_PROFILE_RULE.UPDATE", "POSTING_PROFILE_RULE.END",
            // Milestone 2 step 6 (Build item 8): the fiscal year, period and number series change commands and FISCAL_PERIOD.POST_SOFT_CLOSED.
            "FISCAL_YEAR.CREATE", "FISCAL_PERIOD.SOFT_CLOSE", "FISCAL_PERIOD.REOPEN", "FISCAL_PERIOD.CLOSE", "FISCAL_PERIOD.POST_SOFT_CLOSED",
            "NUMBER_SERIES.CREATE", "NUMBER_SERIES.UPDATE", "INSTALLATION_NUMBER_SERIES.UPDATE",
            // Milestone 2 step 7a (P7-10): COMPANY.DEACTIVATE and COMPANY.REACTIVATE; the other lifecycle commands are Normal.
            "COMPANY.DEACTIVATE", "COMPANY.REACTIVATE",
            // Milestone 2 step 8a (D-73, P8-14): AUDIT.READ_PERSONAL_DATA, awaiting the step 13 audit trail query.
            "AUDIT.READ_PERSONAL_DATA",
            // Milestone 2 step 8b (P8-12, P8-14): PARTY.ANONYMISE and the handler-checked PARTY.OVERRIDE_DUPLICATE.
            "PARTY.ANONYMISE", "PARTY.OVERRIDE_DUPLICATE",
            // Milestone 2 step 9 (P9-9, D-74): INVENTORY_ADJUSTMENT.REVERSE, company scope and in no conflict pair.
            "INVENTORY_ADJUSTMENT.REVERSE",
            // Milestone 2 step 11 (P11-2, D-75): MANUAL_JOURNAL.POST and REVERSE; POST is in five conflict pairs since milestone 2 step 4.
            "MANUAL_JOURNAL.POST", "MANUAL_JOURNAL.REVERSE",
        ];
        Assert.All(PermissionCatalog.Definition.Permissions, p => Assert.Equal(sensitive.Contains(p.Code) ? PermissionRiskLevel.Sensitive : PermissionRiskLevel.Normal, p.RiskLevel));

        // D-70: the permissions one of whose requests declares installation scope (RR-52), marked beside the risk level.
        string[] installationScope =
        [
            "SETTING.SET", "SETTING.CLEAR", "SETTING.READ", "COMPANY.CREATE", "CHART_OF_ACCOUNTS.CREATE", "CHART_OF_ACCOUNTS.UPDATE", "CHART_OF_ACCOUNTS.READ",
            "ACCOUNT.CREATE", "ACCOUNT.UPDATE", "ACCOUNT.BLOCK", "ACCOUNT.UNBLOCK", "ACCOUNT.DEACTIVATE", "ACCOUNT.REACTIVATE", "ACCOUNT.READ",
            "ITEM_POSTING_GROUP.CREATE", "ITEM_POSTING_GROUP.UPDATE", "ITEM_POSTING_GROUP.READ",
            "INSTALLATION_NUMBER_SERIES.UPDATE", "INSTALLATION_NUMBER_SERIES.READ",
            // Milestone 2 step 7b (P7-3, D-43): ITEM.UPDATE.
            "ITEM.UPDATE",
            // Milestone 2 step 8a (D-73, P8-14): AUDIT.READ_PERSONAL_DATA, checked by the resolver at installation scope.
            "AUDIT.READ_PERSONAL_DATA",
            // Milestone 2 step 8b (P8-12, P8-14): PARTY is installation scope, PARTY.OVERRIDE_DUPLICATE too.
            "PARTY.CREATE", "PARTY.UPDATE", "PARTY.BLOCK", "PARTY.UNBLOCK", "PARTY.DEACTIVATE", "PARTY.REACTIVATE", "PARTY.ANONYMISE", "PARTY.READ", "PARTY.OVERRIDE_DUPLICATE",
            // Milestone 2 step 12 (P12-2, D-76): a lot is installation-wide, like its item.
            "LOT.CREATE", "LOT.UPDATE", "LOT.BLOCK_LOT", "LOT.RELEASE_LOT", "LOT.READ",
        ];
        Assert.Equal(installationScope.Order(StringComparer.Ordinal), PermissionCatalog.Definition.Permissions.Where(p => p.InstallationScope).Select(p => p.Code).Order(StringComparer.Ordinal));

        // D-69: ACCOUNT.MAINTAIN with MANUAL_JOURNAL.POST is replaced by four pairs; D-71 (P5-12): the three rule commands, each with INVENTORY_ADJUSTMENT.POST.
        Assert.Equal(
            [
                ("ACCOUNT.CREATE", "MANUAL_JOURNAL.POST"), ("ACCOUNT.REACTIVATE", "MANUAL_JOURNAL.POST"), ("ACCOUNT.UNBLOCK", "MANUAL_JOURNAL.POST"), ("ACCOUNT.UPDATE", "MANUAL_JOURNAL.POST"),
                ("CUSTOMER.SET_CREDIT_LIMIT", "SALES_ORDER.APPROVE_CREDIT"), ("FISCAL_PERIOD.REOPEN", "MANUAL_JOURNAL.POST"),
                ("INVENTORY_ADJUSTMENT.POST", "POSTING_PROFILE_RULE.CREATE"), ("INVENTORY_ADJUSTMENT.POST", "POSTING_PROFILE_RULE.END"), ("INVENTORY_ADJUSTMENT.POST", "POSTING_PROFILE_RULE.UPDATE"),
            ],
            PermissionCatalog.Definition.Conflicts.Select(pair => (pair.PermissionA, pair.PermissionB)).Order());
        // P9-9, P10-2, P11-2: POST_SOFT_CLOSED is checked by the handlers of POST and REVERSE of all three document types.
        Assert.Equal(["INVENTORY_ADJUSTMENT.POST", "INVENTORY_ADJUSTMENT.REVERSE", "STOCK_STATUS_CHANGE.POST", "STOCK_STATUS_CHANGE.REVERSE", "MANUAL_JOURNAL.POST", "MANUAL_JOURNAL.REVERSE"], PermissionCatalog.HandlerChecked["FISCAL_PERIOD.POST_SOFT_CLOSED"]);
        Assert.Equal(PermissionCatalog.Pair("B.X", "A.Y"), PermissionCatalog.Pair("A.Y", "B.X"));
        Assert.Throws<ArgumentException>(() => PermissionCatalog.Pair("A.Y", "A.Y"));
    }

    [Fact]
    public void Permission_codes_are_TYPE_VERB_and_a_query_permission_is_TYPE_READ()
    {
        Assert.True(PermissionCodes.IsValid("ITEM.CREATE"));
        Assert.False(PermissionCodes.IsValid("item.create"));
        Assert.False(PermissionCodes.IsValid("ITEM"));
        Assert.Equal("COMPANY.READ", PermissionCodes.Read("COMPANY"));
        Assert.Equal(("INVENTORY_ADJUSTMENT", "POST"), PermissionCodes.Split("INVENTORY_ADJUSTMENT.POST"));
    }
}
