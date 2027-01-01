namespace Themis.Modules.Purchasing.Domain;

/// <summary>The eleven rules of Incoterms 2020, the same list a party role accepts (D-88), and the length of the named place.</summary>
internal static class Incoterms
{
    public const int PlaceMaxLength = 100;

    public static IReadOnlyList<string> All { get; } = ["EXW", "FCA", "CPT", "CIP", "DAP", "DPU", "DDP", "FAS", "FOB", "CFR", "CIF"];
}
