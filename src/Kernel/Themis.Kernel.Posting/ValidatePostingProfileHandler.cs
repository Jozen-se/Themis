using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>The registrations of VALIDATE_POSTING_PROFILE (milestone 2 step 6 brief, Build item 6; P6-3, P6-4).</summary>
internal static class PostingProfileValidationServices
{
    public static IServiceCollection AddPostingProfileValidation(this IServiceCollection services)
    {
        services.AddScoped<IQueryHandler<ValidatePostingProfile, PostingProfileValidation>, ValidatePostingProfileHandler>();
        // The test seam of the P6-3 snapshot test (docs/development/test-seams.md); the integration tests register theirs first.
        services.TryAddSingleton<IPostingProfileValidationSeam, NoPostingProfileValidationSeam>();
        return services;
    }
}

/// <summary>
/// VALIDATE_POSTING_PROFILE (milestone 2 step 6 brief, Build item 6; P6-3, P6-4; D-67, D-71): a company-scope query under
/// POSTING_PROFILE_RULE.READ. It takes no row lock, writes no audit or outbox event and needs no Idempotency-Key (P6-3): the
/// query dispatcher runs it as one REPEATABLE READ READ ONLY transaction (QuerySnapshot, RR-81), so every statement below reads
/// the one snapshot the transaction's first statement took, and a change committed between two of them is not seen. It calls
/// the step 5 completeness check with no pending change for the gaps (D-71), lists the roles of the events whose document
/// types are not built as information (D-67) and adds the hidden-rule warnings (P6-4). Complete means no gap; warnings never
/// block. A missing company never reaches the handler through the pipeline (the request's company scope has no assignment, so
/// R-SEC-01 answers 403 out_of_scope, as for the company's rule list); answered here as 404 company_not_found all the same.
/// </summary>
internal sealed class ValidatePostingProfileHandler : IQueryHandler<ValidatePostingProfile, PostingProfileValidation>
{
    public const string CompanyNotFound = "company_not_found";

    private readonly IPostingProfileCompleteness _completeness;
    private readonly IPostingProfileValidationSeam _seam;

    public ValidatePostingProfileHandler(IPostingProfileCompleteness completeness, IPostingProfileValidationSeam seam)
    {
        _completeness = completeness;
        _seam = seam;
    }

    /// <summary>The events whose document types are not built (D-67): their roles are information, never gaps.</summary>
    public static IReadOnlyList<UnbuiltPostingEvent> Unbuilt { get; } =
        [.. PostingEvents.All.Where(posting => !PostingEvents.Built.Contains(posting)).Select(posting => new UnbuiltPostingEvent(posting.Id, posting.Description, posting.DocumentType, posting.Roles))];

    public async Task<Result<PostingProfileValidation>> HandleAsync(ValidatePostingProfile query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // P6-3: no row lock (a READ ONLY transaction refuses FOR SHARE, RR-81); the snapshot makes the reads agree instead.
        if (await PostingProfileRuleStore.CompanyCodeAsync(unitOfWork, query.CompanyId, cancellationToken) is null)
        {
            return Error.NotFound(CompanyNotFound, $"Company {query.CompanyId} does not exist.");
        }

        // D-71: the step 5 check with no pending change, the whole company; P6-3: the same code SOFT_CLOSE runs under its lock.
        IReadOnlyList<PostingProfileGap> gaps = await _completeness.FindGapsAsync(unitOfWork, query.CompanyId, change: null, cancellationToken);

        await _seam.AfterGapsAsync(query.CompanyId, cancellationToken);

        // P6-4: the hidden-rule warnings over every rule of the company, read in the same snapshot as the gaps (P6-3).
        IReadOnlyList<PostingRuleCandidate> rules = await PostingProfileStore.CompanyRulesAsync(unitOfWork, query.CompanyId, cancellationToken);
        IReadOnlyList<HiddenRuleWarning> warnings = PostingProfileWarnings.Find(rules);

        return new PostingProfileValidation(query.CompanyId, gaps.Count == 0, gaps, Unbuilt, warnings);
    }
}
