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

/// <summary>Planner, after review: types that compute in binary floating point without naming Single or Double.</summary>
internal static class OtherFloatingPointTypes
{
    public static decimal NFloatDivision(decimal cost, decimal quantity) =>
        (decimal)((System.Runtime.InteropServices.NFloat)cost / (System.Runtime.InteropServices.NFloat)quantity);

    public static object ComplexDivision(decimal cost, decimal quantity) =>
        (System.Numerics.Complex)cost / (System.Numerics.Complex)quantity;
}

/// <summary>Planner, after review: the indirect and element loads and stores in their r4 and r8 forms.</summary>
internal static class LoadsAndStores
{
    public static object LdindR4(ref float value) => value;

    public static object LdindR8(ref double value) => value;

    public static void StindR4(ref float value, int source) => value = source;

    public static void StindR8(ref double value, int source) => value = source;

    public static object LdelemR4(float[] values) => values[0];

    public static object LdelemR8(double[] values) => values[0];

    public static void StelemR4(float[] values, int source) => values[0] = source;

    public static void StelemR8(double[] values, int source) => values[0] = source;
}

/// <summary>Planner, after review: the kinds beyond the brief's list that had no fixture.</summary>
internal static class OtherKinds
{
    public static event Action<double>? EventOfDouble;

    public static int Constrained<T>()
        where T : IComparable<double> => 0;

    public static void AttributeOnParameter([FloatingPointAttribute(1.5)] int value)
    {
    }

    [return: FloatingPointAttribute(1.5)]
    public static int AttributeOnReturnValue() => 0;

    public static int AttributeOnGenericParameter<[FloatingPointAttribute(1.5)] T>() => 0;

    public static void Raise() => EventOfDouble?.Invoke(0);
}

/// <summary>A base type that is a generic instantiation over double.</summary>
internal sealed class BaseTypeOfDouble : List<double>
{
}

/// <summary>An interface that is a generic instantiation over double.</summary>
internal sealed class InterfaceOfDouble : IComparable<double>
{
    public int CompareTo(double other) => 0;
}

/// <summary>An attribute whose constructor takes a double.</summary>
[AttributeUsage(AttributeTargets.All)]
internal sealed class FloatingPointAttribute(double value) : Attribute
{
    public double Value { get; } = value;
}
