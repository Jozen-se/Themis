namespace Themis.Architecture.Tests;

/// <summary>
/// R-MON-01, D-37: no floating point anywhere in the Themis assemblies built from src. The banned-symbol analyzer
/// (RS0030, eng/BannedSymbols.txt) catches only some spellings at compile time (see the comment there); this test reads
/// the compiled code with <see cref="FloatingPointScanner"/>, so a cast, a local, a literal that survives compilation or a
/// call such as Math.Round(double) fails too. Known limits, which compiled code cannot show (planner, after review): a
/// floating point expression the compiler folds into a constant (<c>(decimal)(1.0 / 3.0)</c> becomes a decimal
/// constant), arithmetic through <c>dynamic</c> over a run-time chosen type, and floating point custom attribute
/// argument values. Self-tests against the fixtures are in <see cref="RuleSelfTests"/>.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class FloatingPointGuardTests
{
    /// <summary>
    /// R-MON-01: members allowed to hold floating point, by the member name the scanner reports, each with the reason it
    /// is not money, quantity, cost or a rate. Empty at the start; an entry is added only after the planner agrees.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> Allowlist = new Dictionary<string, string>(StringComparer.Ordinal);

    [Fact]
    public void R_MON_01_the_Themis_assemblies_built_from_src_hold_no_floating_point()
    {
        // The production set of ArchitectureFixture: every Themis.*.dll next to the test assembly except the test
        // assemblies, which adds the test fixture module to the assemblies built from src (accepted by the brief, 1.1).
        string[] assemblies = [.. Directory.GetFiles(AppContext.BaseDirectory, "Themis.*.dll")
            .Where(path => !Path.GetFileNameWithoutExtension(path).EndsWith("Tests", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];
        Assert.True(assemblies.Length >= 10, $"Expected the Themis assemblies next to the test assembly, found {assemblies.Length} (R-MON-01).");

        FloatingPointUse[] uses = [.. assemblies.SelectMany(path => FloatingPointScanner.Scan(path)).Where(use => !Allowlist.ContainsKey(use.Member))];

        Assert.True(uses.Length == 0,
            $"Floating point in the Themis assemblies (R-MON-01, D-37); use decimal for money, quantity, cost and rates:{Environment.NewLine}{string.Join(Environment.NewLine, uses.Select(use => use.ToString()))}");
    }

    [Fact]
    public void R_MON_01_the_floating_point_allowlist_is_empty() => Assert.Empty(Allowlist);
}
