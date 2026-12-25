using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>
/// Four-eyes posting (milestone 2 step 13; R-SEC-03, D-62, D-78, P13-8): with the company's setting of the document type on, the
/// user who posts is neither the user who created the document nor the user who last changed it. The POST handlers call it once
/// their versioned update has succeeded, which proves that the row read before it is the current one, and before the posting
/// service takes any number. A service account counts as any user. REVERSE is not checked.
/// </summary>
internal static class FourEyes
{
    public const string RuleId = "R-SEC-03";
    public const string Required = "four_eyes_required";

    /// <summary>The refusal, or null when the principal may post. <paramref name="before"/> is the row as read before POST's own update, which makes the poster the last changer.</summary>
    public static async Task<Error?> CheckAsync(ISettingsReader settings, IUnitOfWork unitOfWork, DocumentRow before, string settingKey, UserId poster, CancellationToken cancellationToken)
    {
        if (!await settings.GetBooleanAsync(unitOfWork, settingKey, SettingTarget.ForCompany(before.CompanyId), cancellationToken))
        {
            return null;
        }

        if (before.CreatedBy is not { } creator || before.UpdatedBy is not { } lastChanger)
        {
            throw new InvalidOperationException($"Document {before.Id} was not read with its creator and last changer.");
        }

        return creator == poster.Value || lastChanger == poster.Value
            ? Error.Rule(RuleId, Required, "The user who created the document or last changed it cannot post it: the company requires a second person (four-eyes posting).")
            : null;
    }
}
