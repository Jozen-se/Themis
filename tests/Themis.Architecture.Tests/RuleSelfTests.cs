using ArchUnitNET.Fluent;

namespace Themis.Architecture.Tests;

/// <summary>
/// Each boundary rule is proven against the deliberate violations in Fixtures/. A rule that stops catching its
/// violation fails here, so the guard cannot silently rot. The brief's acceptance line "an illegal reference from the
/// fixture module into a kernel internal project makes the architecture tests fail" is the ARCH-04 case below.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class RuleSelfTests : IClassFixture<ArchitectureFixture>
{
    private readonly ArchitectureFixture _architecture;

    public RuleSelfTests(ArchitectureFixture architecture)
    {
        _architecture = architecture;
    }

    [Fact]
    public void Fixtures_expose_two_modules_and_three_kernel_capabilities()
    {
        Assert.Equal(["Themis.Modules.Alpha", "Themis.Modules.Beta"], ThemisArchitectureRules.ModuleRoots(_architecture.Fixtures));
        Assert.Equal(["Documents", "Pipeline", "Posting"], ThemisArchitectureRules.KernelCapabilities(_architecture.Fixtures));
    }

    [Fact]
    public void RR_84_discovery_on_a_model_without_modules_or_kernel_capabilities_throws_instead_of_passing_on_nothing()
    {
        // The xunit assertion library holds no Themis namespace at all.
        ArchUnitNET.Domain.Architecture empty = new ArchUnitNET.Loader.ArchLoader().LoadAssemblies(typeof(Assert).Assembly).Build();

        InvalidOperationException modules = Assert.Throws<InvalidOperationException>(() => ThemisArchitectureRules.ModuleRoots(empty));
        InvalidOperationException capabilities = Assert.Throws<InvalidOperationException>(() => ThemisArchitectureRules.KernelCapabilities(empty));
        InvalidOperationException rules = Assert.Throws<InvalidOperationException>(() => ThemisArchitectureRules.ModulesUseOnlyPrimitivesAndContracts(empty).ToList());

        Assert.All(new[] { modules, capabilities, rules }, refused => Assert.Contains("RR-84", refused.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void ARCH_01_catches_a_type_outside_its_assembly_namespace() =>
        AssertCatches(ThemisArchitectureRules.NamespacesFollowAssemblyNames(_architecture.Fixtures).Select(pair => pair.Rule), "Elsewhere.StrayType");

    [Fact]
    public void ARCH_02_catches_kernel_code_that_uses_a_module() =>
        AssertCatches([ThemisArchitectureRules.KernelDependsOnNoModuleHostOrMigrator], "Themis.Kernel.Documents.KernelUsingModule");

    [Fact]
    public void ARCH_02_catches_kernel_code_that_uses_the_migrator() =>
        AssertCatches([ThemisArchitectureRules.KernelDependsOnNoModuleHostOrMigrator], "Themis.Kernel.Pipeline.UsesMigrator");

    [Fact]
    public void ARCH_03_catches_module_code_that_uses_the_host() =>
        AssertCatches([ThemisArchitectureRules.NothingDependsOnHostOrMigrator], "Themis.Modules.Beta.Application.UsesHost");

    [Fact]
    public void ARCH_03_catches_code_that_uses_the_invariant_check_program() =>
        AssertCatches([ThemisArchitectureRules.NothingDependsOnHostOrMigrator], "Themis.Modules.Beta.Application.UsesInvariantCheck");

    [Fact]
    public void ARCH_09_catches_an_invariant_check_program_that_uses_the_kernel() =>
        AssertCatches([ThemisArchitectureRules.InvariantCheckUsesNothingOfThemis], "Themis.InvariantCheck.UsesKernel");

    [Fact]
    public void ARCH_04_catches_a_module_that_uses_a_kernel_capability() =>
        AssertCatches(ThemisArchitectureRules.ModulesUseOnlyPrimitivesAndContracts(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Modules.Alpha.Domain.UsesKernelInternals");

    [Fact]
    public void ARCH_04_catches_a_module_that_uses_another_modules_internals() =>
        AssertCatches(ThemisArchitectureRules.ModulesUseOnlyPrimitivesAndContracts(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Modules.Alpha.Application.UsesOtherModuleInternals");

    [Fact]
    public void ARCH_04_allows_a_module_to_use_another_modules_contracts_and_the_kernel_primitives()
    {
        IEnumerable<IArchRule> rules = ThemisArchitectureRules.ModulesUseOnlyPrimitivesAndContracts(_architecture.Fixtures).Select(pair => pair.Rule).ToList();
        AssertDoesNotCatch(rules, "Themis.Modules.Alpha.Application.UsesOtherModuleContracts");
        AssertDoesNotCatch(rules, "Themis.Modules.Alpha.Application.UsesKernelPrimitives");
    }

    [Fact]
    public void ARCH_05_catches_contracts_that_use_the_domain() =>
        AssertCatches(ThemisArchitectureRules.LayersDependDownwards(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Modules.Beta.Contracts.ContractUsingDomain");

    [Fact]
    public void ARCH_05_catches_an_application_layer_that_uses_infrastructure() =>
        AssertCatches(ThemisArchitectureRules.LayersDependDownwards(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Modules.Beta.Application.UsesOwnInfrastructure");

    [Fact]
    public void ARCH_05_allows_an_application_layer_that_uses_its_own_domain() =>
        AssertDoesNotCatch(ThemisArchitectureRules.LayersDependDownwards(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Modules.Beta.Application.UsesOwnDomain");

    [Fact]
    public void ARCH_06_catches_a_primitive_that_uses_a_web_framework() =>
        AssertCatches([ThemisArchitectureRules.SharedTypesAreFrameworkFree], "Themis.Kernel.Primitives.UsesWebFramework");

    [Fact]
    public void ARCH_07_catches_a_public_type_in_a_kernel_capability() =>
        AssertCatches([ThemisArchitectureRules.PublicTypesOnlyInSharedSurface], "Themis.Kernel.Pipeline.PublicLeak");

    [Fact]
    public void ARCH_07_allows_public_types_in_contracts_and_primitives()
    {
        AssertDoesNotCatch([ThemisArchitectureRules.PublicTypesOnlyInSharedSurface], "Themis.Modules.Beta.Contracts.BetaCommand");
        AssertDoesNotCatch([ThemisArchitectureRules.PublicTypesOnlyInSharedSurface], "Themis.Kernel.Primitives.FixturePrimitive");
    }

    [Fact]
    public void ARCH_08_catches_a_capability_that_uses_another_capability() =>
        AssertCatches(ThemisArchitectureRules.KernelCapabilitiesUseOnlyContracts(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Kernel.Posting.UsesOtherCapability");

    [Fact]
    public void ARCH_08_catches_contracts_that_use_a_capability() =>
        AssertCatches(ThemisArchitectureRules.KernelCapabilitiesUseOnlyContracts(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Kernel.Contracts.ContractUsingCapability");

    [Fact]
    public void ARCH_08_catches_primitives_that_use_contracts() =>
        AssertCatches(ThemisArchitectureRules.KernelCapabilitiesUseOnlyContracts(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Kernel.Primitives.UsesContracts");

    [Fact]
    public void ARCH_08_allows_a_capability_to_use_contracts_and_primitives() =>
        AssertDoesNotCatch(ThemisArchitectureRules.KernelCapabilitiesUseOnlyContracts(_architecture.Fixtures).Select(pair => pair.Rule), "Themis.Kernel.Posting.UsesContracts");

    [Fact]
    public void R_MON_01_guard_catches_the_drill_line_in_MovingAverageCost_UnitCost()
    {
        // The assurance drill's seeded line (pull request 95), which compiled and passed CI under the banned-symbol analyzer.
        string[] uses = [.. FloatingPointFixtureUses().Where(use => use.Member == $"{FloatingPointFixtures}.DrillLine.UnitCost").Select(use => use.Kind)];
        Assert.Contains(uses, kind => kind.StartsWith("call System.Math::Round", StringComparison.Ordinal));
        Assert.Contains(uses, kind => kind.StartsWith("IL conv.r8", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Signatures.MethodReturningHalf", "method signature")]
    [InlineData("Signatures.MethodTakingDouble", "method signature")]
    [InlineData("Signatures.FieldOfFloat", "field signature")]
    [InlineData("Signatures.PropertyOfDouble", "property signature")]
    [InlineData("Signatures.LocalVariable", "local variable")]
    [InlineData("MemberReferences.CallsMathRound", "call System.Math::Round")]
    [InlineData("MemberReferences.DecimalToDoubleOperator", "call System.Decimal::op_Explicit")]
    [InlineData("GenericInstantiations.TypeSpecification", "newobj System.Collections.Generic.List`1<System.Double>::.ctor")]
    [InlineData("GenericInstantiations.MethodSpecification", "call Themis.Architecture.Tests.FloatingPointFixtures.GenericInstantiations::Generic<System.Single>")]
    [InlineData("TypeTokens.TypeOf", "ldtoken System.Double")]
    [InlineData("TypeTokens.ArrayCreation", "newarr System.Single")]
    [InlineData("TypeTokens.Boxing", "box System.Double")]
    [InlineData("Instructions.LdcR4", "IL ldc.r4")]
    [InlineData("Instructions.LdcR8", "IL ldc.r8")]
    [InlineData("Instructions.ConvR4", "IL conv.r4")]
    [InlineData("Instructions.ConvR8", "IL conv.r8")]
    [InlineData("Instructions.ConvRUn", "IL conv.r.un")]
    [InlineData("OtherFloatingPointTypes.NFloatDivision", "call System.Runtime.InteropServices.NFloat::op_Division")]
    [InlineData("OtherFloatingPointTypes.ComplexDivision", "call System.Numerics.Complex::op_Division")]
    [InlineData("LoadsAndStores.LdindR4", "IL ldind.r4")]
    [InlineData("LoadsAndStores.LdindR8", "IL ldind.r8")]
    [InlineData("LoadsAndStores.StindR4", "IL stind.r4")]
    [InlineData("LoadsAndStores.StindR8", "IL stind.r8")]
    [InlineData("LoadsAndStores.LdelemR4", "IL ldelem.r4")]
    [InlineData("LoadsAndStores.LdelemR8", "IL ldelem.r8")]
    [InlineData("LoadsAndStores.StelemR4", "IL stelem.r4")]
    [InlineData("LoadsAndStores.StelemR8", "IL stelem.r8")]
    [InlineData("OtherKinds.EventOfDouble", "event type System.Action`1<System.Double>")]
    [InlineData("OtherKinds.Constrained", "generic constraint System.IComparable`1<System.Double>")]
    [InlineData("OtherKinds.AttributeOnParameter", "custom attribute Themis.Architecture.Tests.FloatingPointFixtures.FloatingPointAttribute::.ctor on the parameter value")]
    [InlineData("OtherKinds.AttributeOnReturnValue", "custom attribute Themis.Architecture.Tests.FloatingPointFixtures.FloatingPointAttribute::.ctor on the return value")]
    [InlineData("OtherKinds.AttributeOnGenericParameter", "custom attribute Themis.Architecture.Tests.FloatingPointFixtures.FloatingPointAttribute::.ctor on the generic parameter T")]
    [InlineData("BaseTypeOfDouble", "base type System.Collections.Generic.List`1<System.Double>")]
    [InlineData("InterfaceOfDouble", "interface System.IComparable`1<System.Double>")]
    public void R_MON_01_guard_catches_each_kind_and_names_the_member(string member, string kind)
    {
        string name = $"{FloatingPointFixtures}.{member}";
        FloatingPointUse[] uses = [.. FloatingPointFixtureUses()];
        Assert.True(uses.Any(use => use.Member == name && use.Kind.StartsWith(kind, StringComparison.Ordinal) && use.ToString().Contains(name, StringComparison.Ordinal)),
            $"Expected {kind} on {name}. Found:{Environment.NewLine}{string.Join(Environment.NewLine, uses.Select(use => use.ToString()))}");
    }

    private const string FloatingPointFixtures = "Themis.Architecture.Tests.FloatingPointFixtures";

    private static IReadOnlyList<FloatingPointUse> FloatingPointFixtureUses() =>
        FloatingPointScanner.Scan(typeof(RuleSelfTests).Assembly.Location, type => type.StartsWith(FloatingPointFixtures + ".", StringComparison.Ordinal));

    // R-LED-08 guard fixtures (guards task brief, item 2.5): C# source text as the guard reads it from src.
    private const string DrillLockWithoutOrderBy = """"
        return await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT b.id, b.item_id, b.warehouse_id, b.lot_id, b.stock_status, b.on_hand_base, b.reserved_base, b.version
            FROM kernel.stock_balance b
            WHERE b.company_id = @company
              AND EXISTS (SELECT 1 FROM unnest(@items, @warehouses, @lots::uuid[], @statuses) AS t(item_id, warehouse_id, lot_id, stock_status)
                          WHERE t.item_id = b.item_id AND t.warehouse_id = b.warehouse_id AND t.lot_id IS NOT DISTINCT FROM b.lot_id AND t.stock_status = b.stock_status)
            FOR UPDATE
            """,
            parameters, Read, cancellationToken);
        """";

    private const string DrillLockWithOrderBy = """"
        return await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT b.id, b.item_id, b.warehouse_id, b.lot_id, b.stock_status, b.on_hand_base, b.reserved_base, b.version
            FROM kernel.stock_balance b
            WHERE b.company_id = @company
              AND EXISTS (SELECT 1 FROM unnest(@items, @warehouses, @lots::uuid[], @statuses) AS t(item_id, warehouse_id, lot_id, stock_status)
                          WHERE t.item_id = b.item_id AND t.warehouse_id = b.warehouse_id AND t.lot_id IS NOT DISTINCT FROM b.lot_id AND t.stock_status = b.stock_status)
            ORDER BY b.company_id, b.item_id, b.warehouse_id, b.lot_id, b.stock_status
            FOR UPDATE
            """,
            parameters, Read, cancellationToken);
        """";

    [Fact]
    public void R_LED_08_guard_catches_the_drill_lock_without_its_ORDER_BY() =>
        AssertLockFails(DrillLockWithoutOrderBy, "neither ordered");

    [Fact]
    public void R_LED_08_guard_passes_the_drill_lock_with_its_ORDER_BY() =>
        AssertLockPasses(DrillLockWithOrderBy, "ordered");

    [Fact]
    public void R_LED_08_guard_passes_a_single_row_lock_with_a_parameter_not_named_id() =>
        AssertLockPasses("""Lock("SELECT base_currency FROM kernel.company WHERE id = @company FOR SHARE");""", "single row");

    [Fact]
    public void R_LED_08_guard_passes_an_ordered_lock_with_LIMIT_and_SKIP_LOCKED() =>
        AssertLockPasses(""""
            private const string ClaimSql =
                """
                SELECT id FROM kernel.outbox_event
                WHERE published_at IS NULL
                ORDER BY occurred_at, id
                LIMIT @batch
                FOR UPDATE SKIP LOCKED
                """;
            """", "ordered");

    [Fact]
    public void R_LED_08_guard_passes_an_ordered_lock_with_OF_table() =>
        AssertLockPasses("""Lock("SELECT co.id FROM kernel.company co WHERE co.id IN (SELECT c.company_id FROM kernel.item_company c WHERE c.item_id = @item) ORDER BY co.id FOR UPDATE OF co");""", "ordered");

    [Fact]
    public void R_LED_08_guard_catches_an_ORDER_BY_only_inside_a_subquery() =>
        AssertLockFails("""Lock("SELECT a.id FROM kernel.account a WHERE a.id IN (SELECT id FROM kernel.account ORDER BY id) FOR SHARE");""", "neither ordered");

    [Fact]
    public void R_LED_08_guard_passes_an_interpolated_lock_with_its_holes_before_the_ORDER_BY() =>
        AssertLockPasses(""""
            await unitOfWork.QueryAsync(DatabaseRole.Kernel,
                $"""
                SELECT id FROM kernel.number_series
                WHERE {companyCondition} AND ({string.Join(" OR ", conditions)})
                ORDER BY id
                FOR UPDATE
                """, parameters, Read, cancellationToken);
            """", "ordered");

    [Fact]
    public void R_LED_08_guard_catches_an_interpolated_lock_with_a_hole_after_the_ORDER_BY() =>
        AssertLockFails("""Lock($"SELECT id FROM kernel.warehouse WHERE site_id = @id ORDER BY {orderKey} FOR NO KEY UPDATE");""", "interpolation hole");

    [Fact]
    public void R_LED_08_guard_catches_a_lock_in_a_text_built_by_concatenation() =>
        AssertLockFails("""Lock("SELECT id FROM kernel.account WHERE chart_id = @chart ORDER BY id " + "FOR SHARE");""", "concatenation");

    [Theory]
    [InlineData("""Lock("SELECT id FROM kernel.stock_balance WHERE company_id = @company FOR /* x */ UPDATE");""")]
    [InlineData("""Lock("SELECT id FROM kernel.stock_balance WHERE company_id = @company FOR -- note\nUPDATE");""")]
    public void R_LED_08_guard_finds_a_lock_clause_with_a_SQL_comment_between_its_keywords(string source) =>
        AssertLockFails(source, "neither ordered");

    [Theory]
    [InlineData("""Lock("SELECT id FROM kernel.stock_balance WHERE company_id = @company FOR " + "UPDATE");""")]
    [InlineData("""Lock("SELECT id FROM kernel.stock_balance WHERE company_id = @company FOR " + Strength);""")]
    [InlineData("""Lock($"SELECT id FROM kernel.stock_balance WHERE company_id = @company FOR {strength}");""")]
    [InlineData("""Lock($"SELECT id FROM kernel.stock_balance WHERE company_id = @c FOR NO KEY {u}");""")]
    public void R_LED_08_guard_catches_a_lock_clause_whose_keywords_come_from_concatenation_or_a_hole(string source) =>
        AssertLockFails(source, "split");

    [Fact]
    public void R_LED_08_guard_reads_past_a_preprocessor_line_with_an_apostrophe() =>
        AssertLockFails("""
            #region the company's locks
            Lock("SELECT id FROM kernel.stock_balance WHERE company_id = @c FOR UPDATE");
            #endregion
            // it's
            """, "neither ordered");

    [Fact]
    public void R_LED_08_guard_reads_no_comment_or_documentation_text_as_SQL() =>
        Assert.Empty(RowLockScanner.Scan("fixture.cs", """
            /// <summary>Takes the company row FOR UPDATE (class 1b).</summary>
            // The versioned update waits behind a posting's FOR SHARE.
            /* SELECT id FROM kernel.company FOR UPDATE */
            int unrelated = 0;
            """));

    [Fact]
    public void R_LED_08_D_79_guard_skips_a_CREATE_or_ALTER_POLICY_statement_and_still_reports_a_row_lock_beside_it()
    {
        // The policy DDL of step 13a names FOR UPDATE as its statement kind; it is not a row lock and is skipped.
        Assert.Empty(RowLockScanner.Scan("fixture.cs", """
            Sql($"CREATE POLICY rls_kernel_update ON kernel.{table} AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id));");
            Sql("alter policy rls_kernel_update on kernel.site for update to themis_kernel");
            """));

        // A real row lock in the same text as a policy statement, after it or before it, is still judged and reported.
        AssertLockFails("""
            Sql("CREATE POLICY p ON kernel.site FOR UPDATE TO themis_kernel USING (true); SELECT id FROM kernel.site WHERE company_id = @c FOR UPDATE");
            """, "neither ordered");
        AssertLockFails("""
            Sql("SELECT id FROM kernel.site WHERE company_id = @c FOR SHARE; ALTER POLICY p ON kernel.site TO themis_kernel");
            """, "neither ordered");

        // The skip is anchored at the start of the statement: a lock statement that only mentions a policy is still judged.
        AssertLockFails("""
            Sql("SELECT id FROM kernel.site WHERE name = 'CREATE POLICY' OR company_id = @c FOR UPDATE");
            """, "neither ordered");
    }

    private static void AssertLockPasses(string source, string kind)
    {
        RowLockStatement statement = Assert.Single(RowLockScanner.Scan("fixture.cs", source));
        Assert.True(statement.Failure is null && statement.Kind == kind, $"Expected {kind}, got: {statement}");
    }

    private static void AssertLockFails(string source, string reason)
    {
        RowLockStatement statement = Assert.Single(RowLockScanner.Scan("fixture.cs", source));
        Assert.True(statement.Failure is not null && statement.Failure.Contains(reason, StringComparison.Ordinal) && statement.ToString().Contains("fixture.cs:", StringComparison.Ordinal),
            $"Expected a failure ({reason}) naming the file and the statement, got: {statement}");
    }

    private void AssertCatches(IEnumerable<IArchRule> rules, string offendingType)
    {
        IReadOnlyList<string> violations = rules.SelectMany(rule => ArchitectureFixture.Violations(rule, _architecture.Fixtures)).ToList();
        Assert.True(violations.Any(description => description.Contains(offendingType, StringComparison.Ordinal)),
            $"Expected a violation naming {offendingType}. Violations found:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    private void AssertDoesNotCatch(IEnumerable<IArchRule> rules, string allowedType)
    {
        IReadOnlyList<string> violations = rules.SelectMany(rule => ArchitectureFixture.Violations(rule, _architecture.Fixtures)).ToList();
        Assert.DoesNotContain(violations, description => description.Contains(allowedType, StringComparison.Ordinal));
    }
}
