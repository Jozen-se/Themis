using System.Data.Common;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Persistence;

/// <summary>
/// The one connection and one transaction of a command (D-41, R-DB-01). Every statement, raw SQL included, goes
/// through it, and it switches to the owning module's role whenever the current role differs. Nothing opens a
/// second connection. The pipeline owns the lifecycle; handlers only execute statements.
/// </summary>
public interface IUnitOfWork
{
    /// <summary>The role the connection currently runs as; null before the first switch.</summary>
    DatabaseRole? CurrentRole { get; }

    /// <summary>Issues SET LOCAL ROLE when the current role differs (R-DB-01).</summary>
    Task EnsureRoleAsync(DatabaseRole role, CancellationToken cancellationToken);

    /// <summary>
    /// The shared connection and transaction, for a module's data context to enlist in, handed out only after the
    /// connection switched to <paramref name="role"/> (RR-62, R-DB-01). The role holds until the next call into the
    /// kernel, which hands the connection back as themis_app; a module's data context therefore switches again before
    /// each statement through a command interceptor that calls <see cref="EnsureRoleAsync"/>.
    /// </summary>
    Task<UnitOfWorkConnection> ForRoleAsync(DatabaseRole role, CancellationToken cancellationToken);

    Task<int> ExecuteAsync(DatabaseRole role, string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken);

    Task<object?> ScalarAsync(DatabaseRole role, string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken);

    Task<IReadOnlyList<T>> QueryAsync<T>(DatabaseRole role, string sql, IReadOnlyDictionary<string, object?>? parameters, Func<DbDataReader, T> map, CancellationToken cancellationToken);

    /// <summary>
    /// Lock order class 0, the party duplicate check (R-LED-08, R-MD-01, D-73; milestone 2 step 8b, P8-8): one blocking
    /// transaction-scoped advisory lock on a fixed pair in the two-integer key space, held to the end of the transaction.
    /// A command that will create a party or company, or change a key field, takes it before any row lock, and reads the
    /// check and its setting in statements after it. No handler asks for it while it holds a row lock.
    /// </summary>
    Task LockPartyDuplicateCheckAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Lock order class 0b, access control (R-LED-08, R-SEC-02, D-78; milestone 2 step 13, P13-7): one blocking
    /// transaction-scoped advisory lock on a fixed pair of its own in the two-integer key space, held to the end of the
    /// transaction. Every command that can make a user hold a conflict pair (ROLE_ASSIGNMENT.ASSIGN and RECOVER,
    /// ROLE.SET_PERMISSIONS, SOD_CONFLICT.CREATE, INSTALLATION.BOOTSTRAP, a COMPANY.UPDATE that changes the time zone) takes it before any row lock and reads its check in statements after it.
    /// A command that takes class 0 too takes class 0 first.
    /// </summary>
    Task LockAccessControlAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The pipeline's view of the unit of work: lifecycle, savepoints and the transaction-scoped advisory lock the
/// idempotency check uses so that a concurrent duplicate is refused without blocking (R-API-01). Kernel use only.
/// </summary>
public interface IKernelUnitOfWork : IUnitOfWork, IAsyncDisposable
{
    /// <summary>
    /// SET LOCAL ROLE NONE and forget the tracked role, so the connection runs as themis_app again (RR-62, R-DB-01).
    /// Only on a healthy transaction: after a failed statement PostgreSQL answers 25P02, which would hide the
    /// original SQLSTATE (40P01, 40001, 23505, 22003).
    /// </summary>
    Task ResetRoleAsync(CancellationToken cancellationToken);

    Task SavepointAsync(string name, CancellationToken cancellationToken);

    Task RollbackToSavepointAsync(string name, CancellationToken cancellationToken);

    Task ReleaseSavepointAsync(string name, CancellationToken cancellationToken);

    /// <summary>pg_try_advisory_xact_lock: true when acquired, false when another transaction holds it. Released at commit or rollback.</summary>
    Task<bool> TryAdvisoryLockAsync(long key, CancellationToken cancellationToken);

    Task CommitAsync(CancellationToken cancellationToken);

    Task RollbackAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The company context of the transaction (D-79, step 13a P13a-1): the transaction-local setting the row-level security
    /// policies read. Null for a unit of work opened without a context, whose transaction sees no guarded row and writes none.
    /// </summary>
    CompanyContext? Context { get; }

    /// <summary>
    /// Narrows the installation context once to the scope of the request (D-79, P13a-1): to its company for a Company or Site
    /// scope, or keeps installation for an Installation scope. Refused (InvalidOperationException) on a unit of work opened
    /// without a context and on a second call, so a context is never widened again. The pipeline calls it after the access
    /// check and before the idempotency lookup, the business savepoint and any handler code.
    /// </summary>
    Task NarrowAsync(RequestScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// Limits the roles this unit of work may switch to, once, to those <paramref name="requestName"/> declares (R-DB-01, I-14;
    /// RR-33, <see cref="DatabaseRolesAttribute"/>). From then on every call that names another role throws
    /// <see cref="DatabaseRoleRefusedException"/> before a statement is sent, and the unit of work no longer commits. The
    /// dispatchers call it right after the transaction begins, before any module code. A unit of work nobody restricted (the
    /// outbox relay, the idempotency purge) may switch to every role its login is a member of. A SET ROLE that module code
    /// sends itself, as text on the shared connection, is out of its reach.
    /// </summary>
    void RestrictRoles(string requestName, IReadOnlyCollection<DatabaseRole> roles);

    /// <summary>
    /// Throws the refusal of <see cref="RestrictRoles"/> again when there was one, so module code that caught it does not hide
    /// it. The dispatchers call it after the scope resolver and after the handler.
    /// </summary>
    void ThrowIfRoleRefused();
}

/// <summary>Where the company context of a unit of work stands (D-79, P13a-1).</summary>
public enum CompanyContextState
{
    /// <summary>The installation context of the pipeline's first phase, the outbox relay and the idempotency purge: every row.</summary>
    Installation,

    /// <summary>Narrowed once to the request's scope; never changed again.</summary>
    Narrowed,
}

/// <summary>The company context of a unit of work (D-79): its state and, once narrowed to a company, that company.</summary>
public sealed record CompanyContext(CompanyContextState State, Guid? CompanyId);

/// <summary>The company context a unit of work opens with (D-79, P13a-1).</summary>
public enum UnitOfWorkContext
{
    /// <summary>No context: the row-level security policies show no guarded row and accept no write (fail closed).</summary>
    None,

    /// <summary>The installation context, narrowed once later; for the dispatchers, the outbox relay and the idempotency purge only.</summary>
    Installation,
}

/// <summary>The shared connection and transaction a module's data context enlists in (RR-62).</summary>
public sealed record UnitOfWorkConnection(DbConnection Connection, DbTransaction Transaction);

/// <summary>Opens the command's connection as themis_app and begins its transaction. Kernel use only.</summary>
public interface IUnitOfWorkFactory
{
    Task<IKernelUnitOfWork> BeginAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The query's unit of work (RR-81): SET TRANSACTION READ ONLY right after BEGIN, so a write, a row lock or a
    /// temporary table is refused with 25006; role switches and advisory locks still work. Used by the query dispatcher, which opens it with a company context (D-79), and by the check of the document type registry (P31-6).
    /// </summary>
    Task<IKernelUnitOfWork> BeginReadOnlyAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The read-only unit of work of a query that must read one snapshot (milestone 2 step 6, P6-3): the same as
    /// <see cref="BeginReadOnlyAsync(CancellationToken)"/>, at REPEATABLE READ, so every statement of the transaction reads the snapshot its first
    /// statement took. Used by the query dispatcher for a query marked with QuerySnapshotAttribute only.
    /// </summary>
    Task<IKernelUnitOfWork> BeginReadOnlySnapshotAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="BeginAsync(CancellationToken)"/> with a company context (D-79, P13a-1). With <see cref="UnitOfWorkContext.Installation"/>
    /// the transaction starts in the installation context, so the policies show every company, and the
    /// unit of work can be narrowed once (<see cref="IKernelUnitOfWork.NarrowAsync"/>). Only the command dispatcher, the outbox
    /// relay and the idempotency purge pass Installation in src; an architecture test lists them. A unit of work opened
    /// without a context sees no guarded row and writes none.
    /// </summary>
    Task<IKernelUnitOfWork> BeginAsync(UnitOfWorkContext context, CancellationToken cancellationToken);

    /// <summary><see cref="BeginReadOnlyAsync(CancellationToken)"/> with a company context (D-79); the query dispatcher's form.</summary>
    Task<IKernelUnitOfWork> BeginReadOnlyAsync(UnitOfWorkContext context, CancellationToken cancellationToken);

    /// <summary><see cref="BeginReadOnlySnapshotAsync(CancellationToken)"/> with a company context (D-79); the query dispatcher's form.</summary>
    Task<IKernelUnitOfWork> BeginReadOnlySnapshotAsync(UnitOfWorkContext context, CancellationToken cancellationToken);
}
