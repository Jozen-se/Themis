using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>
/// The segregation of duties check of a company whose time zone changes (milestone 2 step 13, release 13-4; R-SEC-02, D-70, D-78),
/// implemented in Themis.Kernel.Identity on the command's unit of work. An assignment is valid on the business dates of its company
/// (R-TIME-01), so a new zone moves every assignment in it and can make two that followed each other overlap.
/// </summary>
public interface ICompanyAccessCheck
{
    /// <summary>
    /// Checks every user who has an assignment in the company that has not ended, over all of that user's assignments, with the time
    /// zone the company row holds now. A held pair is 422 R-SEC-02 segregation_of_duties_conflict. The caller has taken the access
    /// control lock (Lock order, class 0b) before its first row lock and has written the new zone.
    /// </summary>
    Task<Result> CheckAsync(ICommandContext context, Guid companyId, CancellationToken cancellationToken);
}
