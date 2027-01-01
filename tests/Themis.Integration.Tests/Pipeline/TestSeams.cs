using Themis.FixtureModule.Application;
using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Documents;
using Themis.Kernel.Identity;
using Themis.Kernel.MasterData;
using Themis.Kernel.Messaging;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;
using Themis.Kernel.Settings;

namespace Themis.Integration.Tests.Pipeline;

/// <summary>
/// The test implementations of the kernel's seams (Build Brief, Test seams; docs/development/test-seams.md). They
/// live in the test project, which sees the kernel's internals, and <see cref="PipelineTestHost"/> registers them
/// before the kernel's registrations, which keep them (TryAdd). The production host never references them.
/// </summary>
internal sealed class PostingFailureSwitch
{
    /// <summary>What the posting hook raises after the ledger writes; a test sets it before the command and resets it after.</summary>
    public FixtureFailure Failure { get; set; }

    /// <summary>Runs on the command's unit of work after the ledger writes, for the RR-47 test that plants an unbalanced journal line and lets the deferred trigger fail the commit.</summary>
    public Func<IUnitOfWork, Guid, CancellationToken, Task>? AfterLedgerWrites { get; set; }
}

/// <summary>
/// The posting hook of the step 8 tests: after the ledger writes and before the document update it raises the
/// failure the <see cref="PostingFailureSwitch"/> names, through the fixture module's injector, so the tests prove
/// that a failure after the inventory entries leaves nothing behind (R-LED-05, I-09) and that a serialization failure
/// on the first attempt is retried once (D-41). Only ThrowAfterWrite and SerializationFailureOnFirstAttempt apply.
/// </summary>
internal sealed class TestPostingHook : IPostingHook
{
    private readonly PostingFailureSwitch _switch;
    private readonly FixtureFailureInjector _failures;

    public TestPostingHook(PostingFailureSwitch failureSwitch, FixtureFailureInjector failures)
    {
        _switch = failureSwitch;
        _failures = failures;
    }

    public async Task AfterLedgerWritesAsync(IUnitOfWork unitOfWork, Guid documentId, ICommandContext context, CancellationToken cancellationToken)
    {
        if (_switch.AfterLedgerWrites is { } afterLedgerWrites)
        {
            await afterLedgerWrites(unitOfWork, documentId, cancellationToken);
        }

        FixtureFailure failure = _switch.Failure;
        if (failure is FixtureFailure.ThrowAfterWrite or FixtureFailure.SerializationFailureOnFirstAttempt)
        {
            await _failures.ApplyAsync(new FixtureFailureContext(failure, context.IdempotencyKey.Value, _ => Task.CompletedTask), cancellationToken);
        }
    }
}

/// <summary>
/// The relay seam of the step 9 tests: between the claim and the commit of a pass it runs whatever a test set, to
/// hold the pass while another runs or to make it fail after the claim (D-53). Nothing set means nothing happens.
/// </summary>
internal sealed class TestOutboxRelaySeam : IOutboxRelaySeam
{
    public Func<IReadOnlyList<Guid>, CancellationToken, Task>? AfterClaim { get; set; }

    public Task AfterClaimAsync(IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken) =>
        AfterClaim is { } afterClaim ? afterClaim(eventIds, cancellationToken) : Task.CompletedTask;
}

/// <summary>
/// The item create seam of the RR-45 test: holds the first ITEM.CREATE after its duplicate pre-check while a second
/// create with the same number commits, so the first meets the unique index. Nothing set means nothing happens.
/// </summary>
internal sealed class TestItemCreateSeam : IItemCreateSeam
{
    public Func<Code, CancellationToken, Task>? AfterDuplicateCheck { get; set; }

    public Task AfterDuplicateCheckAsync(Code itemNumber, CancellationToken cancellationToken) =>
        AfterDuplicateCheck is { } afterDuplicateCheck ? afterDuplicateCheck(itemNumber, cancellationToken) : Task.CompletedTask;

    /// <summary>Milestone 2 step 5: runs after ITEM.CREATE took the company row FOR SHARE and checked the profile (P5-19 race tests).</summary>
    public Func<Code, CancellationToken, Task>? AfterProfileCheck { get; set; }

    public Task AfterProfileCheckAsync(Code itemNumber, CancellationToken cancellationToken) =>
        AfterProfileCheck?.Invoke(itemNumber, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// The definitions beside the catalogue for the settings tests (milestone 2 step 2; docs/development/test-seams.md): a
/// history-bearing definition, since none of the milestone 2 definitions carries valid_from. A test adds its definition
/// here and writes the matching row to kernel.setting_definition as the migrator before the first command.
/// </summary>
internal sealed class TestSettingDefinitionSeam : ISettingDefinitionSeam
{
    private readonly List<SettingDefinition> _definitions = [];

    public IReadOnlyList<SettingDefinition> Definitions => _definitions;

    public void Add(SettingDefinition definition) => _definitions.Add(definition);
}

/// <summary>The pause point of the settings race test (milestone 2 step 2; R-API-02, RR-45): a test sets the delegate; nothing happens otherwise.</summary>
internal sealed class TestSettingWriteSeam : ISettingWriteSeam
{
    public Func<string, SettingLevel, CancellationToken, Task>? AfterVersionCheck { get; set; }

    public Task AfterVersionCheckAsync(string key, SettingLevel level, CancellationToken cancellationToken) =>
        AfterVersionCheck is { } hook ? hook(key, level, cancellationToken) : Task.CompletedTask;
}

/// <summary>
/// The organisation create seam of the step 3 race tests (RR-45): holds the first of two creates with the same code or
/// organisation number after its pre-checks while a second commits, so the first meets the unique index. Nothing set
/// means nothing happens.
/// </summary>
internal sealed class TestOrganisationCreateSeam : IOrganisationCreateSeam
{
    public Func<string, Code, CancellationToken, Task>? AfterDuplicateChecks { get; set; }

    public Task AfterDuplicateChecksAsync(string entityType, Code code, CancellationToken cancellationToken) =>
        AfterDuplicateChecks is { } hook ? hook(entityType, code, cancellationToken) : Task.CompletedTask;
}

/// <summary>
/// The company update seam of the D-65 concurrency tests (milestone 2 step 3): holds COMPANY.UPDATE after its versioned
/// UPDATE, with the company row locked, while a posting starts and waits on its FOR SHARE. Nothing set means nothing happens.
/// </summary>
internal sealed class TestCompanyUpdateSeam : ICompanyUpdateSeam
{
    public Func<Guid, CancellationToken, Task>? AfterVersionedUpdate { get; set; }

    public Task AfterVersionedUpdateAsync(Guid companyId, CancellationToken cancellationToken) =>
        AfterVersionedUpdate is { } hook ? hook(companyId, cancellationToken) : Task.CompletedTask;
}

/// <summary>
/// Milestone 2 step 5: the test implementation of the posting profile rule seam; runs whatever a test set at the point where each
/// rule command calls it while holding its locks (IPostingProfileRuleSeam says where) (RR-150, P5-16, P5-19).
/// </summary>
internal sealed class TestPostingProfileRuleSeam : IPostingProfileRuleSeam
{
    public Func<string, Guid, CancellationToken, Task>? AfterLocks { get; set; }

    public Task AfterLocksAsync(string verb, Guid companyId, CancellationToken cancellationToken) =>
        AfterLocks?.Invoke(verb, companyId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// The posting lock seam of the step 6 race tests (P6-1): runs whatever a test set after lock class 1 and before the company row
/// FOR SHARE (<see cref="BeforeCompanyLock"/>), or after the company row lock and before the period read (<see cref="AfterCompanyLock"/>).
/// Nothing set means nothing happens.
/// </summary>
internal sealed class TestPostingLockSeam : IPostingLockSeam
{
    public Func<Guid, Guid, CancellationToken, Task>? BeforeCompanyLock { get; set; }

    public Func<Guid, Guid, CancellationToken, Task>? AfterCompanyLock { get; set; }

    public Task BeforeCompanyLockAsync(Guid documentId, Guid companyId, CancellationToken cancellationToken) =>
        BeforeCompanyLock?.Invoke(documentId, companyId, cancellationToken) ?? Task.CompletedTask;

    public Task AfterCompanyLockAsync(Guid documentId, Guid companyId, CancellationToken cancellationToken) =>
        AfterCompanyLock?.Invoke(documentId, companyId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>The number series command seam of the step 6 race tests (RR-45, P6-2): runs whatever a test set while a CREATE or UPDATE holds its locks.</summary>
internal sealed class TestNumberSeriesCommandSeam : INumberSeriesCommandSeam
{
    public Func<string, Guid, CancellationToken, Task>? AfterLocks { get; set; }

    public Task AfterLocksAsync(string verb, Guid companyId, CancellationToken cancellationToken) =>
        AfterLocks?.Invoke(verb, companyId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>The fiscal year seam of the step 6 race tests (P6-1, P6-5): runs whatever a test set while FISCAL_YEAR.CREATE holds the company row.</summary>
internal sealed class TestFiscalYearSeam : IFiscalYearSeam
{
    public Func<Guid, CancellationToken, Task>? AfterCompanyLock { get; set; }

    public Task AfterCompanyLockAsync(Guid companyId, CancellationToken cancellationToken) =>
        AfterCompanyLock?.Invoke(companyId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>The fiscal period seam of the step 6 race tests (P6-1): runs whatever a test set between class 1 and class 1b, or after both locks.</summary>
internal sealed class TestFiscalPeriodSeam : IFiscalPeriodSeam
{
    public Func<string, Guid, CancellationToken, Task>? BetweenLocks { get; set; }

    public Func<string, Guid, CancellationToken, Task>? AfterLocks { get; set; }

    public Task BetweenLocksAsync(string verb, Guid periodId, CancellationToken cancellationToken) =>
        BetweenLocks?.Invoke(verb, periodId, cancellationToken) ?? Task.CompletedTask;

    public Task AfterLocksAsync(string verb, Guid periodId, CancellationToken cancellationToken) =>
        AfterLocks?.Invoke(verb, periodId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>The VALIDATE_POSTING_PROFILE seam of the P6-3 snapshot test: runs whatever a test set between the query's gap check and its rule read.</summary>
internal sealed class TestPostingProfileValidationSeam : IPostingProfileValidationSeam
{
    public Func<Guid, CancellationToken, Task>? AfterGaps { get; set; }

    public Task AfterGapsAsync(Guid companyId, CancellationToken cancellationToken) =>
        AfterGaps?.Invoke(companyId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// Milestone 2 step 7a: the organisation lifecycle seam of the race tests (P7-1, P7-13): runs whatever a test set while a warehouse or
/// company lifecycle command holds its locks, after its versioned update and, for a warehouse BLOCK or DEACTIVATE, the company row
/// FOR UPDATE. Nothing set means nothing happens.
/// </summary>
internal sealed class TestOrganisationLifecycleSeam : IOrganisationLifecycleSeam
{
    public Func<string, string, Guid, CancellationToken, Task>? AfterLocks { get; set; }

    public Task AfterLocksAsync(string typeCode, string verb, Guid id, CancellationToken cancellationToken) =>
        AfterLocks?.Invoke(typeCode, verb, id, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// Milestone 2 step 7a: the ItemCompany lifecycle seam of the race tests (P7-1, P7-2): runs whatever a test set while an ITEM_COMPANY
/// lifecycle command holds its versioned update and its company row lock. Nothing set means nothing happens.
/// </summary>
internal sealed class TestItemCompanyLifecycleSeam : IItemCompanyLifecycleSeam
{
    public Func<string, Guid, CancellationToken, Task>? AfterLocks { get; set; }

    public Task AfterLocksAsync(string verb, Guid itemCompanyId, CancellationToken cancellationToken) =>
        AfterLocks?.Invoke(verb, itemCompanyId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// Milestone 2 step 7b: the ITEM.UPDATE seam of the race tests (P7-3, D-72): runs whatever a test set while ITEM.UPDATE holds its
/// versioned update of the item and, when item_type, base_unit or lot_tracking changes, its companies' rows FOR UPDATE. Nothing set
/// means nothing happens.
/// </summary>
internal sealed class TestItemUpdateSeam : IItemUpdateSeam
{
    public Func<Guid, CancellationToken, Task>? AfterLocks { get; set; }

    public Task AfterLocksAsync(Guid itemId, CancellationToken cancellationToken) =>
        AfterLocks?.Invoke(itemId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// Milestone 2 step 12: the LOT.CREATE seam of the race tests (P12-4, D-76): runs whatever a test set while LOT.CREATE holds the item row
/// FOR SHARE, after its checks and before its insert. Nothing set means nothing happens.
/// </summary>
internal sealed class TestLotCreateSeam : ILotCreateSeam
{
    public Func<Code, CancellationToken, Task>? AfterChecks { get; set; }

    public Task AfterChecksAsync(Code lotNumber, CancellationToken cancellationToken) =>
        AfterChecks?.Invoke(lotNumber, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// Milestone 3 step 4: the attachment bind seam of the race tests (R-ATT-01, D-89): runs whatever a test set while a lot command holds the
/// attachment row it has just bound, before the commit. Nothing set means nothing happens.
/// </summary>
internal sealed class TestAttachmentBindSeam : IAttachmentBindSeam
{
    public Func<Guid, Guid, CancellationToken, Task>? AfterBind { get; set; }

    public Task AfterBindAsync(Guid attachmentId, Guid ownerId, CancellationToken cancellationToken) =>
        AfterBind?.Invoke(attachmentId, ownerId, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// Milestone 3 step 2: the item unit seam of the race tests (P32-11, P32-13, D-86): runs whatever a test set while ITEM_UNIT.CREATE holds the item
/// row FOR SHARE, before its insert, or while ITEM_UNIT.UPDATE holds its own row, after its guards. Nothing set means nothing happens.
/// </summary>
internal sealed class TestItemUnitSeam : IItemUnitSeam
{
    public Func<string, CancellationToken, Task>? AfterLocks { get; set; }

    public Task AfterLocksAsync(string verb, CancellationToken cancellationToken) =>
        AfterLocks?.Invoke(verb, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// Milestone 2 step 8b (P8-8): the test implementation of the party seam; runs whatever a test set right after the class 0
/// advisory lock of the duplicate check and right after a party command's versioned update. Nothing set means nothing happens.
/// </summary>
internal sealed class TestPartySeam : IPartySeam
{
    public Func<string, Guid?, CancellationToken, Task>? AfterAdvisoryLock { get; set; }

    public Func<string, Guid, CancellationToken, Task>? AfterVersionedUpdate { get; set; }

    public Task AfterAdvisoryLockAsync(string verb, Guid? partyId, CancellationToken cancellationToken) =>
        AfterAdvisoryLock is { } hook ? hook(verb, partyId, cancellationToken) : Task.CompletedTask;

    public Task AfterVersionedUpdateAsync(string verb, Guid partyId, CancellationToken cancellationToken) =>
        AfterVersionedUpdate is { } hook ? hook(verb, partyId, cancellationToken) : Task.CompletedTask;
}

/// <summary>
/// Milestone 3 step 3 (D-88): the test implementation of the address, contact, party role and site address seam; runs whatever a test set right after
/// the party row is held FOR SHARE and right after a command's last lock and write. Nothing set means nothing happens.
/// </summary>
internal sealed class TestPartyDetailSeam : IPartyDetailSeam
{
    public Func<string, CancellationToken, Task>? AfterPartyLock { get; set; }

    public Func<string, CancellationToken, Task>? AfterWrites { get; set; }

    public Task AfterPartyLockAsync(string command, CancellationToken cancellationToken) =>
        AfterPartyLock?.Invoke(command, cancellationToken) ?? Task.CompletedTask;

    public Task AfterWritesAsync(string command, CancellationToken cancellationToken) =>
        AfterWrites?.Invoke(command, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>
/// Milestone 2 step 13 (P13-5 to P13-7): the test implementation of the identity seam; runs whatever a test set after the check for a
/// taken subject or role code, right after the access control lock (Lock order class 0b) and right after the versioned update of a user
/// or role row. Nothing set means nothing happens.
/// </summary>
internal sealed class TestIdentitySeam : IIdentitySeam
{
    public Func<string, CancellationToken, Task>? AfterDuplicateCheck { get; set; }

    public Func<string, CancellationToken, Task>? AfterAccessLock { get; set; }

    public Func<string, Guid, CancellationToken, Task>? AfterVersionedUpdate { get; set; }

    public Task AfterDuplicateCheckAsync(string command, CancellationToken cancellationToken) =>
        AfterDuplicateCheck?.Invoke(command, cancellationToken) ?? Task.CompletedTask;

    public Task AfterAccessLockAsync(string command, CancellationToken cancellationToken) =>
        AfterAccessLock?.Invoke(command, cancellationToken) ?? Task.CompletedTask;

    public Task AfterVersionedUpdateAsync(string command, Guid id, CancellationToken cancellationToken) =>
        AfterVersionedUpdate?.Invoke(command, id, cancellationToken) ?? Task.CompletedTask;
}
