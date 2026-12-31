using System.Text;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>The three duplicate keys of a party (R-MD-01, D-73, P8-6), each null when its normalised source is empty.</summary>
/// <param name="Organisation">The country code, a bar and the normalised organisation number.</param>
/// <param name="Vat">The normalised VAT number.</param>
/// <param name="Name">The country code, a bar and the normalised name.</param>
internal sealed record DuplicateKeySet(string? Organisation, string? Vat, string? Name);

/// <summary>
/// The party duplicate keys of R-MD-01 (milestone 2 step 8a; D-73, P8-6): three keys, stored in three nullable columns so
/// that the check of step 8b can match on any one of them. Each source is normalised by <see cref="Normalise"/>: upper
/// case, letters and digits only, so all whitespace and punctuation go ("Jan Erik" and "Janerik" give the same key). The
/// same function normalises the company's organisation number of R-MD-05, so the company key and the party keys stay
/// identical (RR-130). The active keys and the check itself are the setting and the service of step 8b; this is the
/// normalisation only. Since milestone 3 step 3 the name key is compared together with a postal key (D-55, D-88).
/// </summary>
internal static class DuplicateKeys
{
    public static DuplicateKeySet ForParty(CountryCode countryCode, string? organisationNumber, string? vatNumber, string? name) =>
        new(WithCountry(countryCode, organisationNumber), NullWhenEmpty(Normalise(vatNumber)), WithCountry(countryCode, name));

    /// <summary>The postal key of a party (R-MD-01, D-88): the normalised postal code of its Legal address, without a country; null without an address and when nothing is left of the code.</summary>
    public static string? PostalKey(string? postalCode) => NullWhenEmpty(Normalise(postalCode));

    public static string Normalise(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        StringBuilder builder = new(value.Length);
        foreach (char c in value.ToUpperInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static string? WithCountry(CountryCode countryCode, string? value) =>
        Normalise(value) is { Length: > 0 } normalised ? countryCode.Value + "|" + normalised : null;

    private static string? NullWhenEmpty(string value) => value.Length == 0 ? null : value;
}
