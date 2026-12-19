// Deliberate floating point for the R-MON-01 guard's self-tests (RuleSelfTests), one fixture per kind the guard reports
// (guards task brief, items 1.1 and 1.3). They compile into the test assembly only, which the guard's production set
// excludes, and the banned-symbol analyzer is switched off for this file alone by the pragma below, so it does not stop
// the build. Nothing calls these members; they exist to be read as compiled code.

#pragma warning disable RS0030 // R-MON-01 fixtures: floating point on purpose, read by FloatingPointScanner only
#pragma warning disable CA1812
#pragma warning disable CS0649
#pragma warning disable CA1822
#pragma warning disable CA1823
#pragma warning disable CA2211
#pragma warning disable IDE0060
#pragma warning disable IDE0079

namespace Themis.Architecture.Tests.FloatingPointFixtures;

/// <summary>The drill's line (assurance drill, pull request 95, MovingAverageCost.UnitCost).</summary>
internal static class DrillLine
{
    public static decimal UnitCost(decimal costAmount, decimal quantityBase) =>
        (decimal)Math.Round((double)costAmount / (double)quantityBase, 10, MidpointRounding.AwayFromZero);
}

/// <summary>Signatures: a method's return and parameter, a field, a property, a local variable.</summary>
internal static class Signatures
{
    public static float FieldOfFloat;

    public static double PropertyOfDouble { get; set; }

    public static Half MethodReturningHalf() => default;

    public static void MethodTakingDouble(double value)
    {
    }

    public static decimal LocalVariable(ref decimal amount)
    {
        // A local whose address is taken survives the optimizing compiler, so the body's local signature keeps it.
        double local = default;
        Touch(ref local);
        return amount;
    }

    private static void Touch(ref double value)
    {
    }
}

/// <summary>Member references: a framework method over double, and the decimal to double conversion operator.</summary>
internal static class MemberReferences
{
    public static object CallsMathRound(object value) => Math.Round((double)value);

    public static object DecimalToDoubleOperator(decimal amount) => (double)amount;
}

/// <summary>Generic instantiations: a type specification and a method specification.</summary>
internal static class GenericInstantiations
{
    public static object TypeSpecification() => new List<double>().Count;

    public static int MethodSpecification() => Generic<float>();

    private static int Generic<T>() => 0;
}

/// <summary>Type tokens in IL: typeof, array creation and boxing.</summary>
internal static class TypeTokens
{
    public static Type TypeOf() => typeof(double);

    public static object ArrayCreation(int length) => new float[length];

    public static object Boxing(double value) => value;
}

/// <summary>The five IL instructions.</summary>
internal static class Instructions
{
    public static object LdcR4() => 1.5f;

    public static object LdcR8() => 2.5;

    public static object ConvR4(int value) => (float)value;

    public static object ConvR8(int value) => (double)value;

    public static object ConvRUn(ulong value) => (double)value;
}
