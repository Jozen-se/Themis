using System.Text;
using Npgsql;
using Themis.Integration.Tests.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests;

/// <summary>
/// The sentinel every classified value of the integration tests' data carries (milestone 2 step 8a; D-66, "Tests, Step 8a"):
/// every legal name, organisation number and VAT number a test writes, and from step 8b every party reason. Upper-case
/// letters and digits only, so it survives the duplicate keys' normalisation. A value without it is a test data mistake
/// that <see cref="PersonalDataLeakGuard"/> reports for party and company names.
/// </summary>
internal static class TestPersonalData
{
    public const string Sentinel = "ZPD8";

    /// <summary>A legal name or party name carrying the sentinel.</summary>
    public static string Name(string name) => $"{name} {Sentinel}";

    /// <summary>An organisation number carrying the sentinel; two numbers that normalise alike still do.</summary>
    public static string OrganisationNumber(string number) => $"{number}-{Sentinel}";

    /// <summary>A VAT number carrying the sentinel.</summary>
    public static string VatNumber(string number) => number + Sentinel;

    /// <summary>The default legal name of a company a test creates.</summary>
    public const string CompanyLegalName = "Nordic Bolts AB " + Sentinel;

    /// <summary>The default organisation number of a company a test creates.</summary>
    public const string CompanyOrganisationNumber = "556677-8899-" + Sentinel;

    /// <summary>The default VAT number of a company a test creates.</summary>
    public const string CompanyVatNumber = "SE556677889901" + Sentinel;
}

/// <summary>
/// The D-66 leak guard, by value (milestone 2 step 8a, "Tests, Step 8a"). Run by <see cref="PostgresFixture.TruncateAsync"/>
/// before it wipes and by the fixture's disposal: no audit event's changes and no outbox event's payload, as text, may hold
/// the sentinel or the milestone 1 fixture's legal name, organisation number or VAT number, raw or normalised (also in a normalised copy of the text, so other spaces or hyphens do not hide it), and every
/// party and company row that is not the fixture's (or the fixture's under its own legal name), and since step 8b not an anonymised
/// party under the fixed name, must carry the sentinel in its name, and since milestone 3 step 3 every address in its first line and every contact in its name and every incoterm place of a party role, and since step 4 every file name of an attachment, so a test that forgets it fails; and every registered field of a Party, Company or, since step 13, User audit entry is a reference or null.
/// It does not cover stored command responses (P8-16) or log output.
/// </summary>
internal static class PersonalDataLeakGuard
{
    /// <summary>
    /// Removes the PersonalDataValue rows the test commands wrote and keeps the rows the seeded (SYSTEM.%) audit events refer
    /// to, so the seeded fixture keeps its references. Run through the cleanup seam, before the audit events go. Only non-null
    /// references feed the NOT IN, so an object without ref can never make it match nothing.
    /// </summary>
    public const string ValueRowCleanupSql =
        "DELETE FROM kernel.personal_data_value WHERE id NOT IN (" +
        "SELECT (c.value -> s.side ->> 'ref')::uuid FROM kernel.audit_event a CROSS JOIN LATERAL jsonb_each(a.changes) c CROSS JOIN (VALUES ('before'), ('after')) s(side) " +
        "WHERE a.command_name LIKE 'SYSTEM.%' AND (c.value -> s.side ->> 'ref') IS NOT NULL); ";

    /// <summary>The values the guard searches for: the sentinel, and the fixture's classified values raw and normalised.</summary>
    public static IReadOnlyList<string> Needles { get; } = new[]
    {
        TestPersonalData.Sentinel,
        Milestone1OrganisationFixture.LegalName,
        DuplicateKeys.Normalise(Milestone1OrganisationFixture.LegalName),
        Milestone1OrganisationFixture.OrganisationNumber,
        DuplicateKeys.Normalise(Milestone1OrganisationFixture.OrganisationNumber),
        Milestone1OrganisationFixture.VatNumber,
        DuplicateKeys.Normalise(Milestone1OrganisationFixture.VatNumber),
    }.Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// The same values normalised as the duplicate keys normalise (upper case, letters and digits only). The guard also searches
    /// a normalised copy of each audit change and outbox payload for them, so a value respelled with other spaces or hyphens,
    /// such as "5555 5555-55" for the fixture's organisation number, is found too.
    /// </summary>
    public static IReadOnlyList<string> NormalisedNeedles { get; } = Needles.Select(DuplicateKeys.Normalise).Where(needle => needle.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>A description of every leak and every party or company row without the sentinel, or null when there is none.</summary>
    public static async Task<string?> FindAsync(PostgresFixture db, CancellationToken cancellationToken)
    {
        StringBuilder found = new();
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(db.SuperuserConnectionString, cancellationToken);

        await using (NpgsqlCommand leaks = new(
            "SELECT 'kernel.audit_event', a.command_name || ' ' || a.entity_type || ' ' || a.entity_id, n FROM kernel.audit_event a CROSS JOIN unnest(@needles) n WHERE strpos(a.changes::text, n) > 0 " +
            "UNION ALL SELECT 'kernel.outbox_event', o.event_type || ' ' || o.aggregate_id, n FROM kernel.outbox_event o CROSS JOIN unnest(@needles) n WHERE strpos(o.payload::text, n) > 0 " +
            "UNION ALL SELECT 'kernel.audit_event', a.command_name || ' ' || a.entity_type || ' ' || a.entity_id, n FROM kernel.audit_event a CROSS JOIN unnest(@normalised) n WHERE strpos(regexp_replace(upper(a.changes::text), '[^A-Z0-9]', '', 'g'), n) > 0 " +
            "UNION ALL SELECT 'kernel.outbox_event', o.event_type || ' ' || o.aggregate_id, n FROM kernel.outbox_event o CROSS JOIN unnest(@normalised) n WHERE strpos(regexp_replace(upper(o.payload::text), '[^A-Z0-9]', '', 'g'), n) > 0",
            connection))
        {
            leaks.Parameters.AddWithValue("needles", Needles.ToArray());
            leaks.Parameters.AddWithValue("normalised", NormalisedNeedles.ToArray());
            await using NpgsqlDataReader reader = await leaks.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found.AppendLine($"D-66 leak: {reader.GetString(0)} row {reader.GetString(1)} holds '{reader.GetString(2)}' as a plain value.");
            }
        }

        // D-66, registry (P8-3): after every test class's commands, every registered field of a Party or Company audit entry is a reference object or null; since milestone 3 step 5 the fields a module classifies too, a product module or the fixture (S5-7).
        foreach ((string entityType, IReadOnlySet<string> fields) in new PersonalDataCatalogue([.. Themis.Migrator.Program.ModuleFields, .. ModuleDocumentsDatabase.ModuleFields]).Fields)
        {
            await using NpgsqlCommand registry = new(
                "SELECT a.command_name || ' ' || a.entity_type || ' ' || a.entity_id, c.key FROM kernel.audit_event a CROSS JOIN LATERAL jsonb_each(a.changes) c " +
                "WHERE a.entity_type = @entityType AND a.entity_id <> @systemUser AND c.key = ANY(@fields) AND (jsonb_typeof(c.value -> 'before') NOT IN ('object', 'null') OR jsonb_typeof(c.value -> 'after') NOT IN ('object', 'null'))",
                connection);
            registry.Parameters.AddWithValue("entityType", entityType);
            // Since milestone 2 step 13 (D-78): the one exception is the system user, whom a migration of milestone 1 audited in plain text; it names no person.
            registry.Parameters.AddWithValue("systemUser", WellKnownUsers.System.Value);
            registry.Parameters.AddWithValue("fields", fields.ToArray());
            await using NpgsqlDataReader reader = await registry.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found.AppendLine($"D-66 registry: kernel.audit_event row {reader.GetString(0)} holds {reader.GetString(1)} as neither a reference object nor null.");
            }
        }

        await using (NpgsqlCommand coverage = new(
            "SELECT 'kernel.party', id::text, name FROM kernel.party WHERE strpos(name, @sentinel) = 0 AND NOT (id = @party AND name = @legalName) AND NOT (anonymised_at IS NOT NULL AND name = @anonymised) " +
            "UNION ALL SELECT 'kernel.company', id::text, legal_name FROM kernel.company WHERE strpos(legal_name, @sentinel) = 0 AND NOT (id = @company AND legal_name = @legalName) " +
            // Since milestone 3 step 3 (D-88): every address by its first line and every contact by its name; an erased one holds the fixed text.
            "UNION ALL SELECT 'kernel.address', id::text, line1 FROM kernel.address WHERE strpos(line1, @sentinel) = 0 AND NOT (is_anonymised AND line1 = @anonymisedAddress) " +
            "UNION ALL SELECT 'kernel.contact', id::text, name FROM kernel.contact WHERE strpos(name, @sentinel) = 0 AND NOT (is_anonymised AND name = @anonymisedContact) " +
            // Release 3-2: an incoterm place is free text; an erased one is empty.
            "UNION ALL SELECT 'kernel.party_role', id::text, incoterm_place FROM kernel.party_role WHERE strpos(incoterm_place, @sentinel) = 0 " +
            // Milestone 3 step 4 (D-89): the file name of every attachment.
            "UNION ALL SELECT 'kernel.attachment', id::text, file_name FROM kernel.attachment WHERE strpos(file_name, @sentinel) = 0",
            connection))
        {
            coverage.Parameters.AddWithValue("party", Milestone1OrganisationFixture.CompanyPartyId);
            coverage.Parameters.AddWithValue("company", Milestone1OrganisationFixture.CompanyId);
            coverage.Parameters.AddWithValue("sentinel", TestPersonalData.Sentinel);
            coverage.Parameters.AddWithValue("legalName", Milestone1OrganisationFixture.LegalName);
            // Since step 8b: ANONYMISE leaves the fixed name, which holds no personal data (P8-13).
            coverage.Parameters.AddWithValue("anonymised", PartyStore.AnonymisedName);
            coverage.Parameters.AddWithValue("anonymisedAddress", Addresses.AnonymisedText);
            coverage.Parameters.AddWithValue("anonymisedContact", Contacts.AnonymisedName);
            await using NpgsqlDataReader reader = await coverage.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found.AppendLine($"D-66 leak guard coverage: {reader.GetString(0)} row {reader.GetString(1)} is named '{reader.GetString(2)}' without the sentinel {TestPersonalData.Sentinel}; test data must carry it.");
            }
        }

        return found.Length == 0 ? null : found.ToString();
    }
}
