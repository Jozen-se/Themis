using System.Text.RegularExpressions;

namespace Themis.Kernel.Contracts.Messaging;

/// <summary>
/// Event naming (D-44): TYPE plus the command verb in past tense, upper snake case, schema version 1, for example
/// ITEM_CREATED or INVENTORY_ADJUSTMENT_DISCARDED. Where the document type registry gives a business name for a
/// transition (GOODS_ISSUED, INVENTORY_ADJUSTED), code reads it from the registry instead; master data commands
/// always use the generated name, but for the one literal <see cref="AttachmentBound"/>.
/// </summary>
public static partial class EventNames
{
    public const int DefaultSchemaVersion = 1;

    /// <summary>The one listed name that is no generated one (D-89): written by the command that binds an attachment to its owner.</summary>
    public const string AttachmentBound = "ATTACHMENT_BOUND";

    /// <summary>
    /// Every event type name the kernel publishes (D-44; RR-07): the generated names of the master data commands, listed
    /// here, and the names the document type registry gives the transitions of the kernel's own types. With the types of the
    /// modules it is <see cref="Documents.DocumentTypeCatalogue.EventTypeNames"/>. A command's catalogue entry
    /// (CommandEventsAttribute) names only events from this set; an architecture test holds the two together, so a new
    /// event is added here first.
    /// </summary>
    public static IReadOnlySet<string> Registered => RegisteredNames.Value;

    private static readonly Lazy<IReadOnlySet<string>> RegisteredNames = new(() => RegisteredWith(Documents.DocumentTypes.All));

    /// <summary>The names of the master data commands and those of every transition of the given document types (C-17).</summary>
    internal static IReadOnlySet<string> RegisteredWith(IEnumerable<Documents.DocumentTypeDefinition> documentTypes) =>
        MasterDataNames.Concat(documentTypes.SelectMany(type => type.Transitions).Select(transition => transition.EventName)).ToHashSet(StringComparer.Ordinal);

    internal static IEnumerable<string> MasterDataNames =>
        [
            Generated("ITEM", "CREATE"),
            Generated("ITEM_COMPANY", "CREATE"),
            Generated("SETTING", "CHANGE"),
            Generated("CHART_OF_ACCOUNTS", "CREATE"),
            Generated("CHART_OF_ACCOUNTS", "UPDATE"),
            Generated("COMPANY", "CREATE"),
            Generated("COMPANY", "UPDATE"),
            Generated("PARTY", "CREATE"),
            Generated("PARTY", "UPDATE"),
            Generated("SITE", "CREATE"),
            Generated("SITE", "UPDATE"),
            Generated("WAREHOUSE", "CREATE"),
            Generated("WAREHOUSE", "UPDATE"),
            Generated("ACCOUNT", "CREATE"),
            Generated("ACCOUNT", "UPDATE"),
            Generated("ACCOUNT", "BLOCK"),
            Generated("ACCOUNT", "UNBLOCK"),
            Generated("ACCOUNT", "DEACTIVATE"),
            Generated("ACCOUNT", "REACTIVATE"),
            // Milestone 2 step 5 (D-71, P5-15).
            Generated("ITEM_POSTING_GROUP", "CREATE"),
            Generated("ITEM_POSTING_GROUP", "UPDATE"),
            Generated("POSTING_PROFILE_RULE", "CREATE"),
            Generated("POSTING_PROFILE_RULE", "UPDATE"),
            Generated("POSTING_PROFILE_RULE", "END"),
            // Milestone 2 step 6 (D-44, P6-11): one event per changed row.
            Generated("FISCAL_YEAR", "CREATE"),
            Generated("FISCAL_PERIOD", "CREATE"),
            Generated("FISCAL_PERIOD", "SOFT_CLOSE"),
            Generated("FISCAL_PERIOD", "REOPEN"),
            Generated("FISCAL_PERIOD", "CLOSE"),
            Generated("NUMBER_SERIES", "CREATE"),
            Generated("NUMBER_SERIES", "UPDATE"),
            // Milestone 2 step 7a (D-44, P7-9): one event per changed row.
            Generated("ITEM_COMPANY", "BLOCK"),
            Generated("ITEM_COMPANY", "UNBLOCK"),
            Generated("ITEM_COMPANY", "DEACTIVATE"),
            Generated("ITEM_COMPANY", "REACTIVATE"),
            Generated("WAREHOUSE", "BLOCK"),
            Generated("WAREHOUSE", "UNBLOCK"),
            Generated("WAREHOUSE", "DEACTIVATE"),
            Generated("WAREHOUSE", "REACTIVATE"),
            Generated("COMPANY", "DEACTIVATE"),
            Generated("COMPANY", "REACTIVATE"),
            // Milestone 2 step 7b (D-44, P7-9): ITEM.UPDATE writes ITEM_UPDATED only; ITEM_COMPANY.CREATE reuses ITEM_COMPANY_CREATED.
            Generated("ITEM", "UPDATE"),
            Generated("ITEM_COMPANY", "UPDATE"),
            // Milestone 2 step 8b (D-44, P8-12): the party lifecycle and ANONYMISE; PARTY_CREATED and PARTY_UPDATED exist since step 3.
            Generated("PARTY", "BLOCK"),
            Generated("PARTY", "UNBLOCK"),
            Generated("PARTY", "DEACTIVATE"),
            Generated("PARTY", "REACTIVATE"),
            Generated("PARTY", "ANONYMISE"),
            // Milestone 2 step 12 (D-44, D-76, P12-2): LOT.BLOCK_LOT and LOT.RELEASE_LOT write LOT_BLOCKED and LOT_RELEASED; their events name the lot once.
            Generated("LOT", "CREATE"),
            Generated("LOT", "UPDATE"),
            Generated("LOT", "BLOCK"),
            Generated("LOT", "RELEASE"),
            // Milestone 3 step 2 (D-44, D-86, P32-2, P32-3).
            Generated("PAYMENT_TERMS", "CREATE"),
            Generated("PAYMENT_TERMS", "UPDATE"),
            Generated("EXCHANGE_RATE", "CREATE"),
            Generated("EXCHANGE_RATE", "UPDATE"),
            // Milestone 3 step 2, release 2-2 (P32-9).
            Generated("ITEM_UNIT", "CREATE"),
            Generated("ITEM_UNIT", "UPDATE"),
            // Milestone 3 step 3 (D-44, D-88).
            Generated("ADDRESS", "CREATE"),
            Generated("ADDRESS", "UPDATE"),
            Generated("ADDRESS", "ANONYMISE"),
            Generated("CONTACT", "CREATE"),
            Generated("CONTACT", "UPDATE"),
            Generated("CONTACT", "DEACTIVATE"),
            Generated("CONTACT", "REACTIVATE"),
            Generated("CONTACT", "ANONYMISE"),
            Generated("PARTY_ROLE", "CREATE"),
            Generated("PARTY_ROLE", "UPDATE"),
            Generated("PARTY_ROLE", "BLOCK"),
            Generated("PARTY_ROLE", "UNBLOCK"),
            Generated("PARTY_ROLE", "DEACTIVATE"),
            Generated("PARTY_ROLE", "REACTIVATE"),
            // Written by PARTY.ANONYMISE for a role whose incoterm place it empties; no command of its own.
            Generated("PARTY_ROLE", "ANONYMISE"),
            // Milestone 3 step 4 (D-44, D-89). The bind has no command of its own, and the generated past tense would be ATTACHMENT_BINDED.
            Generated("ATTACHMENT", "CREATE"),
            AttachmentBound,
            // Milestone 2 step 13 (D-44, D-78): users, roles and role assignments, and the installation of the operator tool.
            Generated("USER", "CREATE"),
            Generated("USER", "UPDATE"),
            Generated("USER", "DISABLE"),
            Generated("USER", "ENABLE"),
            Generated("USER", "ANONYMISE"),
            Generated("ROLE", "CREATE"),
            Generated("ROLE", "UPDATE"),
            Generated("ROLE_PERMISSIONS", "CHANGE"),
            Generated("SOD_CONFLICT", "CREATE"),
            Generated("MASTER_DATA_DOMAIN_OWNER", "CHANGE"),
            Generated("ROLE_ASSIGNMENT", "ASSIGN"),
            Generated("ROLE_ASSIGNMENT", "END"),
            Generated("INSTALLATION", "CREATE"),
            Generated("INSTALLATION", "SUSPEND"),
            Generated("INSTALLATION", "RESUME"),
            Generated("MASTER_DATA_DOMAIN", "CREATE"),
        ];

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,39}\\z")]
    private static partial Regex CodePattern();

    public static string Generated(string typeCode, string verb)
    {
        if (!CodePattern().IsMatch(typeCode) || !CodePattern().IsMatch(verb))
        {
            throw new ArgumentException("Type code and verb are upper snake case codes.");
        }

        return $"{typeCode}_{PastTense(verb)}";
    }

    /// <summary>Past tense of an upper snake case verb: the last word gets D after a final E, otherwise ED.</summary>
    public static string PastTense(string verb)
    {
        int lastWord = verb.LastIndexOf('_') + 1;
        string head = verb[..lastWord];
        string word = verb[lastWord..];
        return word.EndsWith('E') ? head + word + "D" : head + word + "ED";
    }
}
