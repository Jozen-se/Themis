namespace Themis.Integration.Tests.Pipeline;

/// <summary>
/// The two advisory lock classes of R-LED-08 as pg_locks shows them: classid and objid are the key pair, objsubid is 2 for a
/// two-int key. pg_locks lists the locks of the whole server, so every query here names the current database: a test that runs in
/// another database at the same time holds the same keys, and is not counted (RR-158 (8)).
/// </summary>
internal static class AdvisoryLocks
{
    private const string ThisDatabase = "locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())";
    private const string ClassZero = ThisDatabase + " AND classid = 1414024531 AND objid = 1 AND objsubid = 2";
    private const string Access = ThisDatabase + " AND classid = 1414024531 AND objid = 2 AND objsubid = 2";

    /// <summary>How many backends hold the party and company key lock, class 0.</summary>
    public const string ClassZeroHeld = "SELECT count(*) FROM pg_locks WHERE " + ClassZero + " AND granted";

    /// <summary>How many backends hold the access lock, class 0b.</summary>
    public const string AccessHeld = "SELECT count(*) FROM pg_locks WHERE " + Access + " AND granted";

    /// <summary>The backends that hold the access lock.</summary>
    public const string AccessHolders = "SELECT pid FROM pg_locks WHERE " + Access + " AND granted";

    /// <summary>The backends that wait for the access lock.</summary>
    public const string AccessWaiters = "SELECT pid FROM pg_locks WHERE " + Access + " AND NOT granted";
}
