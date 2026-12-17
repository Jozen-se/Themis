using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Commands;

/// <summary>
/// A business key whose unique constraint in the database stands behind a rule (RR-45): when two commands race past
/// the handler's own check and the database refuses the second with a unique violation (SQLSTATE 23505) on this
/// constraint, the pipeline turns it into the rule's rejection, stored as the key's result like any other (R-API-03),
/// instead of a 500. Since milestone 2 step 5 an exclusion constraint (SQLSTATE 23P01) is registered the same way: the
/// posting profile rules' no-overlap constraint stands behind R-MD-02. A capability registers one per constraint; an
/// unmapped unique or exclusion violation stays an error. The kind
/// is the rule's rejection (422) unless the constraint guards a record version, where the loser of the race gets the
/// stale-version answer (412, R-API-02), which the pipeline never stores.
/// </summary>
public sealed record UniqueConstraintRule(string ConstraintName, string RuleId, string Code, string Message, ErrorKind Kind = ErrorKind.RuleViolation);
