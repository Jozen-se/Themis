namespace Themis.Modules.Purchasing.Infrastructure;

/// <summary>
/// The module's tables and what themis_purchasing may do with each (R-DB-01, I-14): SELECT, INSERT and UPDATE, never DELETE. The migrations hold
/// the grants as literal text; the privilege matrix test compares the database with this list and the kernel's, and a unit test compares the
/// literal grants and row-level security with the standard forms (RR-39). Every table of the module has a company and so the policies of D-79.
/// </summary>
internal static class PurchasingPrivileges
{
    public static IReadOnlyList<string> MutableTables { get; } = ["purchase_order", "purchase_order_line"];
}
