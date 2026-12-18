using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>Phase 0 Specification, NumberSeries: one running number per company and type, or one per fiscal year.</summary>
public enum NumberSeriesScope
{
    Continuous,
    PerFiscalYear,
}

/// <summary>
/// Phase 0 Specification, NumberSeries, as the test and development fixture defines a series (step 7 brief). The
/// fiscal year is required exactly when the scope is PerFiscalYear and belongs to the series' company; gapless
/// cannot be false where the registry requires it; padding is a minimum width, not a limit. Since milestone 2 step 6 a
/// PerFiscalYear series carries its prefix template ({fiscal_year} exactly once), a Continuous series none.
/// </summary>
public sealed record NumberSeriesDefinition(
    Guid Id,
    Guid? CompanyId,
    string DocumentType,
    NumberSeriesScope Scope,
    Guid? FiscalYearId,
    string? Prefix,
    int Padding,
    long NextNumber,
    bool Gapless,
    string? PrefixTemplate = null);

/// <summary>The number series of a test and development fixture, written by the migrator's seeder.</summary>
public sealed record NumberSeriesFixtureDefinition(IReadOnlyList<NumberSeriesDefinition> Series);

/// <summary>A series a command needs a number from: the document type and, for a per-fiscal-year series, the fiscal year.</summary>
public sealed record NumberRequest(string DocumentType, Guid? FiscalYearId = null);

/// <summary>A number taken from a series: the formatted number and the sequence it came from.</summary>
public sealed record NumberTaken(NumberRequest Request, Guid SeriesId, string Number, long Sequence);

/// <summary>
/// Numbering (R-DOC-07, R-LED-08, Specification NumberSeries): every series, gapless or not, takes its numbers from
/// its locked series row, never from a database sequence. A command asks for every number it needs in one call;
/// the service locks the series rows in one statement in primary key order, as the last lock class of the lock
/// order, so the numbers of a failed transaction return with it and no gap appears. The caller orders its requests
/// so that the document number comes first and the journal entry number last before commit. Step 8 is the first
/// caller; step 7 proves the service with tests.
/// </summary>
public interface INumberSeriesService
{
    Task<Result<IReadOnlyList<NumberTaken>>> TakeAsync(IUnitOfWork unitOfWork, Guid companyId, IReadOnlyList<NumberRequest> requests, DateTimeOffset now, UserId takenBy, CancellationToken cancellationToken);

    /// <summary>
    /// The same for the installation-level series, those with an empty company (milestone 2 step 3, D-64): the PARTY
    /// series of party numbers. Continuous only, so a request never names a fiscal year; the same one-statement
    /// FOR UPDATE and the same rejection under R-DOC-08 when the series does not exist.
    /// </summary>
    Task<Result<IReadOnlyList<NumberTaken>>> TakeInstallationAsync(IUnitOfWork unitOfWork, IReadOnlyList<NumberRequest> requests, DateTimeOffset now, UserId takenBy, CancellationToken cancellationToken);
}

/// <summary>
/// The prefix template of a PerFiscalYear series (milestone 2 step 6; Specification, NumberSeries): the prefix with the token
/// {fiscal_year} exactly once, replaced by the fiscal year's code, so JE{fiscal_year}- gives JE2027- for year code 2027. An
/// expanded prefix, like every prefix, is at most <see cref="MaxPrefixLength"/> characters.
/// </summary>
public static class NumberSeriesPrefix
{
    public const string FiscalYearToken = "{fiscal_year}";
    public const int MaxPrefixLength = 40;

    /// <summary>The length of every number column (document_number, entry_number, party_number: varchar(40)).</summary>
    public const int MaxNumberLength = 40;

    /// <summary>The most digits a counter can have: next_number is a bigint, and a start number is below 10^18 (D2, owner 2026-12-18).</summary>
    public const int MaxCounterDigits = 19;

    /// <summary>A start number is at least 1 and below this (D2, owner 2026-12-18).</summary>
    public const long StartNumberLimit = 1_000_000_000_000_000_000;

    /// <summary>
    /// True when the template contains the token exactly once, as the check ck_number_series_prefix_template requires, and ends with a
    /// literal character that is not a digit (D3, owner 2026-12-18), so the year code is never followed directly by the counter and two
    /// years' numbers cannot run together.
    /// </summary>
    public static bool IsValidTemplate(string? template)
    {
        if (string.IsNullOrEmpty(template))
        {
            return false;
        }

        int first = template.IndexOf(FiscalYearToken, StringComparison.Ordinal);
        return first >= 0
            && template.IndexOf(FiscalYearToken, first + FiscalYearToken.Length, StringComparison.Ordinal) < 0
            && !template.EndsWith(FiscalYearToken, StringComparison.Ordinal)
            && !char.IsAsciiDigit(template[^1]);
    }

    /// <summary>
    /// D1 (owner 2026-12-18): a format fits the number columns when its expanded prefix plus the wider of the padding and the counter's
    /// 19 digits holds at most 40 characters, so no number it gives can exceed its column.
    /// </summary>
    public static bool Fits(string? expandedPrefix, int padding) =>
        (expandedPrefix?.Length ?? 0) + Math.Max(padding, MaxCounterDigits) <= MaxNumberLength;

    /// <summary>The prefix of the fiscal year with code <paramref name="fiscalYearCode"/>.</summary>
    public static string Expand(string template, string fiscalYearCode)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template.Replace(FiscalYearToken, fiscalYearCode, StringComparison.Ordinal);
    }
}

/// <summary>The one way a number is written (Specification, NumberSeries): the prefix, then the sequence padded to at least the padding width.</summary>
public static class NumberFormat
{
    /// <summary>
    /// E3 (owner 2026-12-18): every command that sets a padding takes 0 to 18, so every number has at most 18 digits after its prefix
    /// once the counter stays below 10^18 (D2), and the I-09 check parses every number.
    /// </summary>
    public const int MaxPadding = 18;

    /// <summary>The widest padding the column allows (ck_number_series_padding, 0 to 20); a row stored before E3 still formats.</summary>
    public const int MaxStoredPadding = 20;

    public static string Format(string? prefix, int padding, long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(padding);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(padding, MaxStoredPadding);
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        return prefix + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(padding, '0');
    }
}
