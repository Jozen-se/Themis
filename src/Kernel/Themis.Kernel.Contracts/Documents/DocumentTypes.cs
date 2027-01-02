using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>Phase 0 Specification, DocumentType: when a document of the type receives its number, or that the row only names a number series.</summary>
public enum NumberAssignment
{
    OnCreate,
    OnPost,

    /// <summary>A registry row without documents, transitions, commands or events, so that number series can name it (JOURNAL_ENTRY).</summary>
    NumberingOnly,
}

/// <summary>The system states of a kernel document (Phase 0 Specification, State machines part 2; R-DOC-01).</summary>
// The states of the kernel's own document types, as their views publish them; the summary above is part of openapi/v1.json. The status of any
// document, a module's included, is a DocumentStatusCode its type declares (C-17).
public enum DocumentStatus
{
    Draft,
    Posted,
    Discarded,
    Reversed,
}

/// <summary>
/// One row of a document type's state machine (R-DOC-01): the command that moves a document from one status to
/// the next, and the name of the outbox event the transition writes (D-44): the generated TYPE plus the command in
/// past tense, or the business name the registry records for the transition (INVENTORY_ADJUSTED). <see cref="From"/> is
/// null for a command that creates the document, whatever its verb (C-17); the CREATE of the kernel's own types keeps the Draft it is
/// registered with.
/// </summary>
public sealed record DocumentTransition(string Command, DocumentStatusCode? From, DocumentStatusCode To, string EventName)
{
    public string Command { get; } = Command is { Length: > 0 } && PermissionCodes.IsValid($"X.{Command}") ? Command : throw new ArgumentException($"'{Command}' is not a command verb.", nameof(Command));
}

/// <summary>
/// One row of the document type registry (D-40): the Specification's DocumentType table with the statuses a document of the
/// type may have (C-17) and the type's state machine. A numbering-only row has no posting flags, no party role, no statuses and
/// no transitions.
/// </summary>
public sealed record DocumentTypeDefinition(
    string Code,
    NumberAssignment NumberAssigned,
    bool Gapless,
    bool PostsInventory,
    bool PostsGeneralLedger,
    string? PartyRole,
    IReadOnlyList<DocumentStatusCode> Statuses,
    IReadOnlyList<DocumentTransition> Transitions)
{
    /// <summary>
    /// The statuses in which a document of the type still has something to come (D-90, S5-9), stored as the flag open of its statuses. The
    /// guards that will read it, such as the DEACTIVATE guards, do not yet.
    /// </summary>
    public IReadOnlyList<DocumentStatusCode> OpenStatuses { get; init; } = [];

    /// <summary>
    /// The movement types a posting of the type may write (D-91, S6-3), stored with the type; the posting service refuses to post any other. A
    /// process module's type declares Receipt or none.
    /// </summary>
    public IReadOnlyList<MovementType> MovementTypes { get; init; } = [];

    /// <summary>Whether the type posts goods receipts (D-91): its documents follow E-14 and I-20, and its drafts may name a Blocked item or warehouse (C-28).</summary>
    public bool DeclaresReceipt => MovementTypes.Contains(MovementType.Receipt);

    public bool IsNumberingOnly => NumberAssigned == NumberAssignment.NumberingOnly;

    public DocumentTransition? FindTransition(string command, DocumentStatusCode? from) =>
        Transitions.FirstOrDefault(transition => string.Equals(transition.Command, command, StringComparison.Ordinal) && transition.From == from);
}

/// <summary>
/// The document type registry of milestone 1 as a catalogue in code (D-40, step 7 brief): system-owned, written
/// to kernel.document_type, kernel.document_type_status and kernel.document_transition by Themis.Migrator on every run; the state
/// machine engine reads the tables. These are the kernel's own types; <see cref="DocumentTypeCatalogue"/> adds those of the modules (C-17). INVENTORY_ADJUSTMENT has its five transitions (REVERSE since
/// milestone 2 step 9, D-74), and so has STOCK_STATUS_CHANGE (milestone 2 step 10, D-75), which posts inventory and never
/// the general ledger (R-INV-08), and MANUAL_JOURNAL (milestone 2 step 11, D-75), which posts the general ledger and never
/// inventory and takes a gapless number (R-DOC-07); JOURNAL_ENTRY is a numbering-only row so that journal entry series can name
/// it. The engine and every registry check skip numbering-only rows. PARTY (milestone 2 step 3, D-64) is the
/// second numbering-only row, so the installation-level party series can name it; its row is inserted by the
/// migration that seeds the series, because the migrator applies migrations before it writes the registry, and the
/// seeder aligns it afterwards like every other row.
/// </summary>
public static class DocumentTypes
{
    public const string InventoryAdjustment = "INVENTORY_ADJUSTMENT";
    public const string StockStatusChange = "STOCK_STATUS_CHANGE";
    public const string ManualJournal = "MANUAL_JOURNAL";
    public const string JournalEntry = "JOURNAL_ENTRY";
    public const string Party = "PARTY";

    public const string CreateVerb = "CREATE";
    public const string UpdateVerb = "UPDATE";
    public const string DiscardVerb = "DISCARD";
    public const string PostVerb = "POST";
    public const string ReverseVerb = "REVERSE";

    /// <summary>
    /// What a system verb starts with (P31-6): a transition the kernel makes on a document that another document's command locked, such as an
    /// order that a receipt moves. No command and no permission carries such a verb, so no request can ask for it.
    /// </summary>
    public const string SystemVerbPrefix = "SYSTEM_";

    /// <summary>The business event name of INVENTORY_ADJUSTMENT.POST (D-44); the other transitions use the generated name.</summary>
    public const string InventoryAdjustedEvent = "INVENTORY_ADJUSTED";

    /// <summary>The business event name of STOCK_STATUS_CHANGE.POST (D-44, D-75).</summary>
    public const string StockStatusChangedEvent = "STOCK_STATUS_CHANGED";

    /// <summary>The business event name of MANUAL_JOURNAL.POST (D-44, D-75).</summary>
    public const string JournalPostedEvent = "JOURNAL_POSTED";

    /// <summary>The statuses of the kernel's own document types: every value of <see cref="DocumentStatus"/>. Declared before <see cref="All"/>, which reads it.</summary>
    private static readonly IReadOnlyList<DocumentStatusCode> KernelStatuses = [.. Enum.GetValues<DocumentStatus>().Select(DocumentStatusCode.FromDocumentStatus)];

    /// <summary>
    /// The only types whose CREATE is registered from Draft to Draft, the form used before a creation could start from no status (C-17,
    /// P31-7). Every other type declares its creation from no status, and <see cref="Violations"/> refuses this form for it.
    /// </summary>
    public static IReadOnlyList<string> CreatedFromDraft { get; } = [InventoryAdjustment, StockStatusChange, ManualJournal];

    public static IReadOnlyList<DocumentTypeDefinition> All { get; } =
    [
        new(InventoryAdjustment, NumberAssignment.OnPost, Gapless: false, PostsInventory: true, PostsGeneralLedger: true, PartyRole: null, KernelStatuses,
        [
            new(CreateVerb, DocumentStatus.Draft, DocumentStatus.Draft, EventNames.Generated(InventoryAdjustment, CreateVerb)),
            new(UpdateVerb, DocumentStatus.Draft, DocumentStatus.Draft, EventNames.Generated(InventoryAdjustment, UpdateVerb)),
            new(DiscardVerb, DocumentStatus.Draft, DocumentStatus.Discarded, EventNames.Generated(InventoryAdjustment, DiscardVerb)),
            new(PostVerb, DocumentStatus.Draft, DocumentStatus.Posted, InventoryAdjustedEvent),
            new(ReverseVerb, DocumentStatus.Posted, DocumentStatus.Reversed, EventNames.Generated(InventoryAdjustment, ReverseVerb)),
        ]) { OpenStatuses = [DocumentStatus.Draft], MovementTypes = [MovementType.AdjustmentIn, MovementType.AdjustmentOut] },
        // D-75, R-INV-08: no journal entry, so I-08 leaves the type out (PostsGeneralLedger false).
        new(StockStatusChange, NumberAssignment.OnPost, Gapless: false, PostsInventory: true, PostsGeneralLedger: false, PartyRole: null, KernelStatuses,
        [
            new(CreateVerb, DocumentStatus.Draft, DocumentStatus.Draft, EventNames.Generated(StockStatusChange, CreateVerb)),
            new(UpdateVerb, DocumentStatus.Draft, DocumentStatus.Draft, EventNames.Generated(StockStatusChange, UpdateVerb)),
            new(DiscardVerb, DocumentStatus.Draft, DocumentStatus.Discarded, EventNames.Generated(StockStatusChange, DiscardVerb)),
            new(PostVerb, DocumentStatus.Draft, DocumentStatus.Posted, StockStatusChangedEvent),
            new(ReverseVerb, DocumentStatus.Posted, DocumentStatus.Reversed, EventNames.Generated(StockStatusChange, ReverseVerb)),
        ]) { OpenStatuses = [DocumentStatus.Draft], MovementTypes = [MovementType.StatusOut, MovementType.StatusIn] },
        // D-75 (P11-1): the lines name accounts and amounts themselves, so posting event E-09 has no account roles.
        new(ManualJournal, NumberAssignment.OnPost, Gapless: true, PostsInventory: false, PostsGeneralLedger: true, PartyRole: null, KernelStatuses,
        [
            new(CreateVerb, DocumentStatus.Draft, DocumentStatus.Draft, EventNames.Generated(ManualJournal, CreateVerb)),
            new(UpdateVerb, DocumentStatus.Draft, DocumentStatus.Draft, EventNames.Generated(ManualJournal, UpdateVerb)),
            new(DiscardVerb, DocumentStatus.Draft, DocumentStatus.Discarded, EventNames.Generated(ManualJournal, DiscardVerb)),
            new(PostVerb, DocumentStatus.Draft, DocumentStatus.Posted, JournalPostedEvent),
            new(ReverseVerb, DocumentStatus.Posted, DocumentStatus.Reversed, EventNames.Generated(ManualJournal, ReverseVerb)),
        ]) { OpenStatuses = [DocumentStatus.Draft] },
        new(JournalEntry, NumberAssignment.NumberingOnly, Gapless: true, PostsInventory: false, PostsGeneralLedger: false, PartyRole: null, [], []),
        // Specification, NumberSeries: party numbers are not legal document numbers, so the PARTY series is not gapless.
        new(Party, NumberAssignment.NumberingOnly, Gapless: false, PostsInventory: false, PostsGeneralLedger: false, PartyRole: null, [], []),
    ];

    public static bool IsSystemVerb(string verb)
    {
        ArgumentNullException.ThrowIfNull(verb);
        return verb.StartsWith(SystemVerbPrefix, StringComparison.Ordinal);
    }

    public static DocumentTypeDefinition? Find(string code) => All.FirstOrDefault(type => string.Equals(type.Code, code, StringComparison.Ordinal));

    public static DocumentTypeDefinition Get(string code) => Find(code) ?? throw new ArgumentException($"{code} is not a document type.", nameof(code));

    /// <summary>
    /// The registry rules every row must follow (Specification, DocumentType): codes are upper snake case and unique;
    /// a numbering-only row posts nothing, names no party role and has no statuses and no transitions; every other row has
    /// a transition that creates a document, from no status into Draft with any verb (C-17) or, for the types of
    /// <see cref="CreatedFromDraft"/> only, CREATE from Draft into Draft; each (command, from) pair once, every status listed once, every open status and both ends of a transition
    /// among the type's statuses; movement types only on a type that posts inventory, and Receipt only as D-91 has it; a system verb creates no document and has one target status, which has no other system verb (P31-6); and
    /// every event name a code that no other type and no master data command uses (D-85).
    /// </summary>
    public static IReadOnlyList<string> Violations(IEnumerable<DocumentTypeDefinition> registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        List<string> violations = [];
        HashSet<string> codes = new(StringComparer.Ordinal);
        foreach (DocumentTypeDefinition type in registry)
        {
            if (!PermissionCodes.IsValid($"{type.Code}.X"))
            {
                violations.Add($"{type.Code}: not an upper snake case code.");
            }

            if (!codes.Add(type.Code))
            {
                violations.Add($"{type.Code}: listed twice.");
            }

            if (type.IsNumberingOnly)
            {
                if (type.PostsInventory || type.PostsGeneralLedger || type.PartyRole is not null || type.Statuses.Count > 0 || type.OpenStatuses.Count > 0 || type.Transitions.Count > 0 || type.MovementTypes.Count > 0)
                {
                    violations.Add($"{type.Code}: a numbering-only row posts nothing, names no party role and has no statuses, transitions or movement types.");
                }

                continue;
            }

            bool createsFromDraft = CreatedFromDraft.Contains(type.Code);
            if (!type.Transitions.Any(t => t.To == DocumentStatus.Draft && (t.From is null || (createsFromDraft && t.Command == CreateVerb))))
            {
                violations.Add($"{type.Code}: a document type has a transition from no status into Draft.");
            }

            if (!createsFromDraft && type.Transitions.Any(t => t.Command == CreateVerb && t.From is not null))
            {
                violations.Add($"{type.Code}: CREATE starts from no status; only {string.Join(", ", CreatedFromDraft)} keep it from Draft.");
            }

            if (type.Transitions.Any(t => t.From is null && t.To != DocumentStatus.Draft))
            {
                violations.Add($"{type.Code}: a document is created as a Draft.");
            }

            if (type.Statuses.Distinct().Count() != type.Statuses.Count)
            {
                violations.Add($"{type.Code}: a status is listed once.");
            }

            // D-90 (S5-9): the flag is a column of the status rows, so an open status is one of them.
            if (type.OpenStatuses.Except(type.Statuses).Any() || type.OpenStatuses.Distinct().Count() != type.OpenStatuses.Count)
            {
                violations.Add($"{type.Code}: an open status is one of the type's statuses and is listed once.");
            }

            // D-91 (S6-3): what a posting of the type may write into the inventory.
            if (type.MovementTypes.Distinct().Count() != type.MovementTypes.Count || (type.MovementTypes.Count > 0 && !type.PostsInventory))
            {
                violations.Add($"{type.Code}: a movement type is listed once, and only on a type that posts inventory.");
            }

            if (Find(type.Code) is null && type.MovementTypes.Any(movement => movement != MovementType.Receipt))
            {
                violations.Add($"{type.Code}: a module's type declares no other movement type than {MovementType.Receipt}.");
            }

            // D-91, E-14: a receipt has a supplier and a journal entry, and is numbered when it is posted.
            if (type.DeclaresReceipt && (!type.PostsGeneralLedger || type.PartyRole != "Supplier" || type.NumberAssigned != NumberAssignment.OnPost))
            {
                violations.Add($"{type.Code}: a type that declares {MovementType.Receipt} posts the general ledger, has the party role Supplier and takes its number when it is posted.");
            }

            string[] undeclared = [.. type.Transitions.SelectMany(t => new[] { t.From, t.To }).OfType<DocumentStatusCode>().Distinct().Except(type.Statuses).Select(status => status.Value)];
            if (undeclared.Length > 0)
            {
                violations.Add($"{type.Code}: a transition names a status the type does not have ({string.Join(", ", undeclared)}).");
            }

            if (type.Transitions.Select(t => (t.Command, t.From)).Distinct().Count() != type.Transitions.Count)
            {
                violations.Add($"{type.Code}: a command and a from-status appear once.");
            }

            // P31-6: the system verb and its target name each other, so the registry has one row set per target status.
            DocumentTransition[] system = [.. type.Transitions.Where(t => IsSystemVerb(t.Command))];
            if (system.Any(t => t.From is null))
            {
                violations.Add($"{type.Code}: a system verb creates no document.");
            }

            (string Command, DocumentStatusCode To)[] targets = [.. system.Select(t => (t.Command, t.To)).Distinct()];
            if (targets.DistinctBy(t => t.Command).Count() != targets.Length || targets.DistinctBy(t => t.To).Count() != targets.Length)
            {
                violations.Add($"{type.Code}: a system verb has one target status and a target status one system verb.");
            }

            if (type.Transitions.Any(t => !PermissionCodes.IsValid($"{t.EventName}.X")))
            {
                violations.Add($"{type.Code}: every event name is an upper snake case code.");
            }
        }

        // D-85: an event name says whose event it is (D-44); within one type, two transitions may share it.
        foreach (IGrouping<string, string> name in registry
            .SelectMany(type => type.Transitions.Select(transition => transition.EventName).Distinct().Select(name => (Name: name, Owner: type.Code)))
            .Concat(EventNames.MasterDataNames.Select(name => (Name: name, Owner: "master data")))
            .GroupBy(pair => pair.Name, pair => pair.Owner, StringComparer.Ordinal))
        {
            string[] owners = [.. name.Distinct(StringComparer.Ordinal)];
            if (owners.Length > 1)
            {
                violations.Add($"{name.Key}: an event name belongs to one document type ({string.Join(", ", owners)}).");
            }
        }

        return violations;
    }
}
