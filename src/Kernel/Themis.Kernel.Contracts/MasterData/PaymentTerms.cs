using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>Phase 0 Specification, PaymentTerms: the date the net days are counted from.</summary>
public enum PaymentTermsBasis
{
    DocumentDate,
    EndOfMonth,
}

/// <summary>
/// PAYMENT_TERMS.CREATE (milestone 3 step 2, P32-2, D-86): installation-wide payment terms with a code unique in the
/// installation (R-MD-05, 422 also under a race, RR-45), a name of at most 200 characters, 0 to 365 net days and a basis.
/// No due date is computed from them yet. Installation scope and Normal.
/// </summary>
[CommandRules("D-86", "R-MD-05", "RR-45")]
[CommandAudits("PaymentTerms")]
[CommandEvents("PAYMENT_TERMS_CREATED")]
[CommandErrors("code_required", "name_required", "name_too_long", "net_days_required", "net_days_out_of_range", "basis_required", "payment_terms_duplicate")]
[Command("PAYMENT_TERMS.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreatePaymentTerms(
    Code Code,
    string Name,
    [property: RequiredMember] int? NetDays,
    [property: RequiredMember] PaymentTermsBasis? Basis) : ICommand<PaymentTermsView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// PAYMENT_TERMS.UPDATE (P32-2, D-86): name, net days and basis on the current version (R-API-02). The code is fixed from
/// creation: a request carrying one is invalid input (400, payment_terms_code_fixed).
/// </summary>
[CommandRules("D-86", "R-API-02")]
[CommandAudits("PaymentTerms")]
[CommandEvents("PAYMENT_TERMS_UPDATED")]
[CommandErrors("payment_terms_code_fixed", "name_required", "name_too_long", "net_days_required", "net_days_out_of_range", "basis_required", "payment_terms_not_found", "version_stale")]
[Command("PAYMENT_TERMS.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdatePaymentTerms(
    Guid Id,
    string Name,
    [property: RequiredMember] int? NetDays,
    [property: RequiredMember] PaymentTermsBasis? Basis,
    long ExpectedVersion,
    Code? Code = null) : ICommand<PaymentTermsView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>Payment terms as the commands and queries return them (Specification, PaymentTerms).</summary>
public sealed record PaymentTermsView(Guid Id, Code Code, string Name, int NetDays, PaymentTermsBasis Basis, long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/payment-terms/{id} (PAYMENT_TERMS.READ): installation scope; missing payment terms are 404.</summary>
[Query("PAYMENT_TERMS.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetPaymentTerms(Guid Id) : IQuery<PaymentTermsView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/payment-terms (PAYMENT_TERMS.READ): every row ordered by code, at most <see cref="Organisation.OrganisationRoutes.ListLimit"/> rows.</summary>
[Query("PAYMENT_TERMS.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListPaymentTerms : IQuery<IReadOnlyList<PaymentTermsView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The payment terms routes (P32-8; Build Brief, API conventions).</summary>
public static class PaymentTermsRoutes
{
    public const string All = "/v1/kernel/payment-terms";
    public const string One = "/v1/kernel/payment-terms/{id}";
    public const string Update = "/v1/kernel/payment-terms/{id}/update";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreatePaymentTerms, PaymentTermsView>(All),
        new CommandRoute<UpdatePaymentTerms, PaymentTermsView>(Update),
    ];
}
