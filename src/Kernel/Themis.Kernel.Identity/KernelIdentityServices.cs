using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Identity;

/// <summary>Registers the identity capability. Called by the composition root only (and by the integration tests, with the test issuer).</summary>
internal static class KernelIdentityServices
{
    /// <summary>The authentication scheme every command and query is authenticated with: the standard JWT bearer handler (D-12).</summary>
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The environments in which the test issuer may be configured (step 4 brief).</summary>
    public static IReadOnlyList<string> TestIssuerEnvironments { get; } = ["Development", "Test", "Testing"];

    /// <summary>
    /// Bearer tokens from the configured OpenID Connect provider (section "Identity"), or from the test issuer in
    /// Development and Test. With neither configured the handler is not registered and the deny-all default stays:
    /// no subject, every command and query 401.
    /// </summary>
    public static IServiceCollection AddKernelIdentity(this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);
        IdentityOptions options = new();
        configuration.GetSection(IdentityOptions.SectionName).Bind(options);

        if (options.HasTestIssuer)
        {
            // Step 4 brief: the host refuses to start with the test issuer configured outside Development and Test.
            if (!TestIssuerEnvironments.Contains(environmentName, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Identity:TestIssuer is configured in environment '{environmentName}'; the test issuer is allowed in {string.Join(", ", TestIssuerEnvironments)} only.");
            }

            return services.AddKernelIdentityWithTestIssuer(options.TestIssuer.Issuer, options.Audience, options.TestIssuer.SigningKey);
        }

        services.AddKernelAccessControl();
        if (string.IsNullOrWhiteSpace(options.Authority))
        {
            return services;
        }

        return services.AddKernelIdentity(bearer =>
        {
            bearer.Authority = options.Authority;
            bearer.Audience = options.Audience;
            bearer.RequireHttpsMetadata = options.RequireHttpsMetadata;
        });
    }

    /// <summary>Bearer tokens signed with a local key for tests: issuer, audience, signature and lifetime are still validated.</summary>
    public static IServiceCollection AddKernelIdentityWithTestIssuer(this IServiceCollection services, string issuer, string audience, string signingKeyBase64)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);
        byte[] key = Convert.FromBase64String(signingKeyBase64);
        if (key.Length < 32)
        {
            throw new InvalidOperationException("Identity:TestIssuer:SigningKey holds at least 32 bytes, base64.");
        }

        return services.AddKernelIdentity(bearer =>
        {
            bearer.RequireHttpsMetadata = false;
            bearer.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = issuer,
                ValidAudience = audience,
                IssuerSigningKey = new SymmetricSecurityKey(key),
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateIssuerSigningKey = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
            };
        });
    }

    /// <summary>Bearer tokens validated as the caller configures: the provider's discovery document in the host, a local signing key in tests.</summary>
    public static IServiceCollection AddKernelIdentity(this IServiceCollection services, Action<JwtBearerOptions> configureBearer)
    {
        ArgumentNullException.ThrowIfNull(configureBearer);
        services.AddKernelAccessControl();
        services.AddHttpContextAccessor();
        services.AddAuthentication(Scheme).AddJwtBearer(Scheme, bearer =>
        {
            configureBearer(bearer);
            // Build Brief, Authorisation: the subject claim is the only claim mapped, under its own name.
            bearer.MapInboundClaims = false;
            bearer.TokenValidationParameters.NameClaimType = HttpSubject.SubjectClaim;
            bearer.TokenValidationParameters.RoleClaimType = "themis:roles-are-not-read-from-tokens";
            // RR-71: the 401 carries no token error details; the kernel's shared writer answers every challenge.
            bearer.IncludeErrorDetails = false;
            JwtBearerEvents events = bearer.Events ?? new JwtBearerEvents();
            Func<TokenValidatedContext, Task> validated = events.OnTokenValidated;
            events.OnTokenValidated = async context =>
            {
                await validated(context);
                // RR-71: a token without a sub claim is not a valid token here, so the request is anonymous and gets 401.
                if (string.IsNullOrWhiteSpace(context.Principal?.FindFirst(HttpSubject.SubjectClaim)?.Value))
                {
                    context.Fail("The token carries no sub claim.");
                }
            };
            bearer.Events = events;
        });
        services.Replace(ServiceDescriptor.Scoped<ICurrentSubject, HttpSubject>());
        return services;
    }

    /// <summary>The database-backed principal resolution and authorisation (R-SEC-01), independent of how the subject arrives.</summary>
    public static IServiceCollection AddKernelAccessControl(this IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton<IAccessControl, AccessControl>());
        // D-73, P8-14 (milestone 2 step 8a): the personal data resolver checks AUDIT.READ_PERSONAL_DATA for the audit trail query (step 13).
        services.Replace(ServiceDescriptor.Singleton<IPersonalDataResolver, PersonalDataResolver>());
        services.AddIdentityCommands();
        return services;
    }

    /// <summary>
    /// The principal the operator commands run as (milestone 2 step 13; D-78): the system user. Called by Themis.Operator and
    /// by the tests that stand in for it, never by Themis.Host: without it the dispatcher refuses every operator command.
    /// </summary>
    public static IServiceCollection AddKernelOperator(this IServiceCollection services)
    {
        services.AddSingleton<IOperatorPrincipal, OperatorPrincipal>();
        return services;
    }

    /// <summary>The user, role, role assignment, conflict pair and master data domain commands and reads and the audit trail query (milestone 2 step 13; D-78, P13-5 to P13-12), with their test seam (docs/development/test-seams.md).</summary>
    private static void AddIdentityCommands(this IServiceCollection services)
    {
        services.TryAddSingleton<IIdentitySeam, NoIdentitySeam>();
        // S5-17 (D-90): the kernel's permissions and those each module registers; every check of a code reads this one list.
        services.TryAddSingleton(provider => new PermissionCatalogue(PermissionCatalog.Definition, provider.GetServices<ModulePermissions>()));
        services.AddSingleton<IInstallationIdentity, InstallationIdentity>();
        services.AddSingleton<ICompanyAccessCheck, CompanyAccessCheck>();

        services.AddScoped<ICommandHandler<CreateUser, UserView>, CreateUserHandler>();
        services.AddScoped<ICommandHandler<UpdateUser, UserView>, UpdateUserHandler>();
        services.AddScoped<ICommandHandler<DisableUser, UserView>, DisableUserHandler>();
        services.AddScoped<ICommandHandler<EnableUser, UserView>, EnableUserHandler>();
        services.AddScoped<ICommandHandler<AnonymiseUser, UserView>, AnonymiseUserHandler>();
        services.AddScoped<ICommandHandler<CreateRole, RoleView>, CreateRoleHandler>();
        services.AddScoped<ICommandHandler<UpdateRole, RoleView>, UpdateRoleHandler>();
        services.AddScoped<ICommandHandler<SetRolePermissions, RoleView>, SetRolePermissionsHandler>();
        services.AddScoped<ICommandHandler<AssignRole, RoleAssignmentView>, AssignRoleHandler>();
        services.AddScoped<ICommandHandler<EndRoleAssignment, RoleAssignmentView>, EndRoleAssignmentHandler>();
        services.AddScoped<ICommandHandler<RecoverAccessAdministrator, RoleAssignmentView>, RecoverAccessAdministratorHandler>();
        services.AddScoped<ICommandHandler<CreateSodConflict, SodConflictView>, CreateSodConflictHandler>();
        services.AddScoped<ICommandHandler<SetMasterDataDomainOwner, MasterDataDomainView>, SetMasterDataDomainOwnerHandler>();

        services.AddSingleton<ICommandValidator<CreateUser>, CreateUserValidator>();
        services.AddSingleton<ICommandValidator<UpdateUser>, UpdateUserValidator>();
        services.AddSingleton<ICommandValidator<DisableUser>, UserReasonValidator>();
        services.AddSingleton<ICommandValidator<EnableUser>, UserReasonValidator>();
        services.AddSingleton<ICommandValidator<AnonymiseUser>, UserReasonValidator>();
        services.AddSingleton<ICommandValidator<CreateRole>, CreateRoleValidator>();
        services.AddSingleton<ICommandValidator<UpdateRole>, UpdateRoleValidator>();
        services.AddSingleton<ICommandValidator<SetRolePermissions>, SetRolePermissionsValidator>();
        services.AddSingleton<ICommandValidator<AssignRole>, AssignRoleValidator>();
        services.AddSingleton<ICommandValidator<EndRoleAssignment>, EndRoleAssignmentValidator>();
        services.AddSingleton<ICommandValidator<RecoverAccessAdministrator>, RecoverAccessAdministratorValidator>();
        services.AddSingleton<ICommandValidator<CreateSodConflict>, CreateSodConflictValidator>();
        services.AddSingleton<ICommandValidator<SetMasterDataDomainOwner>, SetMasterDataDomainOwnerValidator>();

        services.AddSingleton<IScopeResolver<UpdateUser>, UserScopeResolver>();
        services.AddSingleton<IScopeResolver<DisableUser>, UserScopeResolver>();
        services.AddSingleton<IScopeResolver<EnableUser>, UserScopeResolver>();
        services.AddSingleton<IScopeResolver<AnonymiseUser>, UserScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdateRole>, RoleScopeResolver>();
        services.AddSingleton<IScopeResolver<SetRolePermissions>, RoleScopeResolver>();
        services.AddSingleton<IScopeResolver<EndRoleAssignment>, RoleAssignmentScopeResolver>();

        // RR-45: the unique indexes behind R-MD-05 and R-SEC-02, so a race past the handler's check is the rule's rejection, not a 500.
        services.AddSingleton(new UniqueConstraintRule("ux_user_account_external_subject", IdentityErrors.RuleUnique, IdentityErrors.UserSubjectTaken, "A user already has this external subject."));
        services.AddSingleton(new UniqueConstraintRule("ux_role_code", IdentityErrors.RuleUnique, IdentityErrors.RoleCodeTaken, "The role code already exists."));
        services.AddSingleton(new UniqueConstraintRule("ux_sod_conflict_pair", SegregationOfDuties.RuleId, IdentityErrors.SodConflictExists, "The conflict pair already exists."));

        services.AddScoped<IQueryHandler<GetUser, UserView>, GetUserHandler>();
        services.AddScoped<IQueryHandler<ListUsers, UserPage>, ListUsersHandler>();
        services.AddScoped<IQueryHandler<GetRole, RoleView>, GetRoleHandler>();
        services.AddScoped<IQueryHandler<ListRoles, IReadOnlyList<RoleSummary>>, ListRolesHandler>();
        services.AddScoped<IQueryHandler<GetRoleAssignment, RoleAssignmentView>, GetRoleAssignmentHandler>();
        services.AddScoped<IQueryHandler<ListRoleAssignments, RoleAssignmentPage>, ListRoleAssignmentsHandler>();
        services.AddScoped<IQueryHandler<ListSodConflicts, IReadOnlyList<SodConflictView>>, ListSodConflictsHandler>();
        services.AddScoped<IQueryHandler<GetMasterDataDomain, MasterDataDomainView>, GetMasterDataDomainHandler>();
        services.AddScoped<IQueryHandler<ListMasterDataDomains, IReadOnlyList<MasterDataDomainView>>, ListMasterDataDomainsHandler>();
        services.AddScoped<IQueryHandler<ListAuditEvents, AuditEventPage>, ListAuditEventsHandler>();
    }
}
