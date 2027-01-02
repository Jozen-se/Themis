using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Posting;

/// <summary>
/// Registers the account resolver of step 6, the posting service of step 8 (R-LED-07) and, since milestone 2 step 5, the
/// completeness check and the posting profile rule commands and queries (D-71). Called by the composition root only; the
/// integration tests register their own <see cref="IPostingHook"/> first (Build Brief, Test seams).
/// </summary>
internal static class KernelPostingServices
{
    public static IServiceCollection AddKernelPosting(this IServiceCollection services)
    {
        services.AddSingleton<IAccountResolver, PostingProfileAccountResolver>();
        // Step 4 (D-69): the one active-rule definition, for ACCOUNT.BLOCK and ACCOUNT.DEACTIVATE (R-PP-05).
        services.AddSingleton<IPostingRuleActivity, PostingRuleActivity>();
        // Milestone 2 step 5 (D-71): the completeness check, the R-PP-05 guard of ITEM.CREATE and POSTING_PROFILE_RULE.END and later VALIDATE_POSTING_PROFILE.
        services.AddSingleton<IPostingProfileCompleteness, PostingProfileCompletenessCheck>();
        services.TryAddSingleton<IPostingHook, NoPostingHook>();
        // The test seam of the step 5 race tests (docs/development/test-seams.md); the integration tests register theirs first.
        services.TryAddSingleton<IPostingProfileRuleSeam, NoPostingProfileRuleSeam>();
        // Milestone 2 step 6: the named lock points of the P6-1 race tests (docs/development/test-seams.md); the integration tests register theirs first.
        services.TryAddSingleton<IPostingLockSeam, NoPostingLockSeam>();
        // D-91 (S6-3): the posting service resolves a module's type too; the same registration as in the document framework.
        services.TryAddSingleton(provider => new DocumentTypeCatalogue(provider.GetServices<ModuleDocumentTypes>()));
        services.AddSingleton<IPostingService, InventoryPostingService>();

        // Milestone 2 step 5 (D-71): the posting profile rule commands, company scope and Sensitive, and their read.
        services.AddScoped<ICommandHandler<CreatePostingProfileRule, PostingProfileRuleView>, CreatePostingProfileRuleHandler>();
        services.AddScoped<ICommandHandler<UpdatePostingProfileRule, PostingProfileRuleChange>, UpdatePostingProfileRuleHandler>();
        services.AddScoped<ICommandHandler<EndPostingProfileRule, PostingProfileRuleView>, EndPostingProfileRuleHandler>();
        services.AddSingleton<ICommandValidator<CreatePostingProfileRule>, CreatePostingProfileRuleValidator>();
        services.AddSingleton<ICommandValidator<UpdatePostingProfileRule>, UpdatePostingProfileRuleValidator>();
        services.AddSingleton<ICommandValidator<EndPostingProfileRule>, EndPostingProfileRuleValidator>();
        services.AddSingleton<PostingProfileRuleScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdatePostingProfileRule>>(provider => provider.GetRequiredService<PostingProfileRuleScopeResolver>());
        services.AddSingleton<IScopeResolver<EndPostingProfileRule>>(provider => provider.GetRequiredService<PostingProfileRuleScopeResolver>());
        services.AddSingleton<IScopeResolver<GetPostingProfileRule>>(provider => provider.GetRequiredService<PostingProfileRuleScopeResolver>());
        services.AddScoped<IQueryHandler<GetPostingProfileRule, PostingProfileRuleView>, GetPostingProfileRuleHandler>();
        services.AddScoped<IQueryHandler<ListPostingProfileRules, IReadOnlyList<PostingProfileRuleView>>, ListPostingProfileRulesHandler>();

        // Step 5 brief, item 7: an overlap only the exclusion constraint finds (SQLSTATE 23P01, two CREATEs racing) is the R-MD-02 rejection, never a 500.
        // R-DOC-01 (D-77): as for a document number, a journal entry number the JOURNAL_ENTRY series already gave.
        services.AddSingleton(new UniqueConstraintRule("ux_journal_entry_company_number", NumberAlreadyIssued.RuleId, NumberAlreadyIssued.Code, NumberAlreadyIssued.Message("journal entry")));
        services.AddSingleton(new UniqueConstraintRule(PostingRules.OverlapConstraint, "R-MD-02", PostingRules.Overlap, "A rule with the same role and keys overlaps this validity."));
        // Milestone 2 step 6 (P6-3, P6-4): VALIDATE_POSTING_PROFILE.
        services.AddPostingProfileValidation();
        return services;
    }
}
