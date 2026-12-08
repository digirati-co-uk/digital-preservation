using System.Text;
using System.Text.Json;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.AccessConditions;

namespace DigitalPreservation.UI.Pages.Shared;

/// <summary>
/// The installation's <see cref="AccessConditionProfile"/> laid out for a person to read (issue
/// #536): every statement with what it produces, and the matrices that turn a restriction and a
/// statement into derived values such as a tier.
/// </summary>
/// <remarks>
/// Nothing here decides anything. Every derived value comes from
/// <see cref="StatementProfile.ResolveDerived"/>, which is what the METS writer uses, so the page
/// cannot disagree with what a save writes. The one rule this class repeats is the writer's own:
/// a node with no access conditions on it or above it has nothing derived (<see cref="Outcome"/>).
/// </remarks>
public class AccessConditionsReference
{
    /// <summary>A restriction the profile does not list. Matches only a wildcard matrix row.</summary>
    public const string UnknownRestriction = "\u001funknown";

    /// <summary>A statement the profile does not list. Matches only a wildcard matrix column.</summary>
    public const string UnknownStatement = "\u001funknown";

    private static readonly JsonSerializerOptions ExplorerJsonOptions = new(JsonSerializerDefaults.Web);

    private AccessConditionsReference(AccessConditionProfile profile)
    {
        Profile = profile;
    }

    public AccessConditionProfile Profile { get; }
    public StatementProfile? Statements => Profile.Statements;
    public IReadOnlyList<AccessRestriction> Restrictions => Profile.RestrictionAxis.Values;
    public IReadOnlyList<StatementRow> StatementRows { get; private set; } = [];
    public IReadOnlyList<MatrixTable> Matrices { get; private set; } = [];

    /// <summary>The identifier schemes any value carries (for Leeds, <c>emu-sprig</c> and <c>emu-irn</c>), in first-seen order.</summary>
    public IReadOnlyList<string> ExternalIdSchemes { get; private set; } = [];

    public static AccessConditionsReference From(AccessConditionProfile profile)
    {
        var statements = profile.Statements;
        if (statements == null) return new AccessConditionsReference(profile);

        var reference = new AccessConditionsReference(profile);
        reference.StatementRows = statements.Values.Select(statement => new StatementRow(
            statement,
            statements.Categories.FirstOrDefault(c => c.Value == statement.Category),
            statements.IiifRightsFor(statement.Value),
            statements.RightsFor(statement.Value),
            profile.RestrictionAxis.Values
                .Select(r => new RestrictionOutcome(r, reference.Cells(r.Value, statement.Value)))
                .ToList())).ToList();
        reference.Matrices = statements.Derived.Select(reference.MatrixFor).ToList();
        reference.ExternalIdSchemes = statements.Values.Select(s => s.ExternalIds)
            .Concat(profile.RestrictionAxis.Values.Select(r => r.ExternalIds))
            .Concat(statements.Derived.SelectMany(d => d.Values).Select(v => v.ExternalIds))
            .OfType<Dictionary<string, List<string>>>()
            .SelectMany(ids => ids.Keys)
            .Distinct()
            .ToList();
        return reference;
    }

    /// <summary>
    /// The derived values for one pair of choices, keyed by type. Null for either means "nothing
    /// set on the node or above it". With both null nothing is derived, as in the METS writer:
    /// content with no access conditions at all carries no derived values.
    /// </summary>
    public IReadOnlyDictionary<string, string> Outcome(string? restriction, string? statement)
    {
        if (Statements == null || (restriction == null && statement == null))
            return new Dictionary<string, string>();
        IReadOnlyList<string> restrictions = restriction == null ? [] : [restriction];
        return Statements.ResolveDerived(restrictions, statement);
    }

    private List<DerivedCell> Cells(string? restriction, string? statement)
    {
        var outcome = Outcome(restriction, statement);
        return Statements!.Derived.Select(derived => CellFor(derived, outcome.GetValueOrDefault(derived.Type))).ToList();
    }

    private static DerivedCell CellFor(DerivedAccessCondition derived, string? value)
    {
        if (value == null) return new DerivedCell(derived.Type, null, null, null, -1, derived.Values.Count);
        return new DerivedCell(
            derived.Type, value, derived.LabelFor(value) ?? value, derived.ShortLabelFor(value) ?? value,
            derived.Values.FindIndex(v => v.Value == value), derived.Values.Count);
    }

    private MatrixTable MatrixFor(DerivedAccessCondition derived)
    {
        var statements = Statements!;
        // A column per category, shown through any one statement in it; then the two columns for
        // "no statement" and "a statement the profile does not know".
        var columns = statements.Categories
            .Select(c => new MatrixColumn(c.Value, c.Label, c.Description, false,
                statements.Values.FirstOrDefault(s => s.Category == c.Value)?.Value))
            .Where(c => c.SampleStatement != null)
            .Append(new MatrixColumn(StatementProfile.NoneKey, $"No {statements.Label.ToLowerInvariant()} set", null, true, null))
            .Append(new MatrixColumn(StatementProfile.Wildcard, "One the profile does not know", null, true, UnknownStatement))
            .ToList();

        var rows = Restrictions
            .Select(r => (Key: r.Value, r.Label, Fallback: false, Restriction: (string?)r.Value))
            .Append((Key: StatementProfile.NoneKey, Label: $"No {Profile.RestrictionAxis.Label.ToLowerInvariant()} set", Fallback: true, Restriction: null))
            .Append((Key: StatementProfile.Wildcard, Label: "One the profile does not know", Fallback: true, Restriction: UnknownRestriction))
            .Select(row => new MatrixRow(row.Key, row.Label, row.Fallback,
                columns.Select(column => CellFor(derived,
                    Outcome(row.Restriction, column.SampleStatement).GetValueOrDefault(derived.Type))).ToList()))
            .ToList();

        return new MatrixTable(derived, columns, rows);
    }

    /// <summary>
    /// Everything the page's "try it" panel needs, with every outcome already worked out here, so
    /// the script looks values up and never repeats the matrix rules.
    /// </summary>
    public string ExplorerJson()
    {
        var statements = Statements;
        if (statements == null) return "null";
        string?[] restrictionChoices = [null, .. Restrictions.Select(r => r.Value)];
        string?[] statementChoices = [null, .. statements.Values.Select(s => s.Value)];
        var explorer = new
        {
            RestrictionType = AccessConditionProfile.ReservedTypes.RestrictionOnAccess,
            StatementType = statements.Type,
            RightsType = AccessConditionProfile.ReservedTypes.UseAndReproduction,
            NoneColumn = StatementProfile.NoneKey,
            NoneRow = StatementProfile.NoneKey,
            Statements = StatementRows.ToDictionary(row => row.Statement.Value, row => new
            {
                row.Statement.Label,
                Column = statements.ColumnFor(row.Statement.Value),
                Category = row.Category?.Label,
                row.Statement.Description,
                Rights = row.Rights?.ToString(),
                RightsLabel = row.Rights == null ? null : RightsStatement.GetShortLabel(row.Rights),
                row.Iiif?.RequiredStatement,
                RequiredStatementLabel = row.Iiif?.RequiredStatementLabel ?? statements.Iiif?.RequiredStatementLabel
            }),
            Derived = statements.Derived.Select(d => new { d.Type, d.Label }),
            // outcomes[restriction][statement], "" standing for nothing set.
            Outcomes = restrictionChoices.ToDictionary(r => r ?? "", r =>
                statementChoices.ToDictionary(s => s ?? "", s => Cells(r, s)))
        };
        return JsonSerializer.Serialize(explorer, ExplorerJsonOptions);
    }

    /// <summary>The statements as CSV, one row each, for keeping beside other systems' lists.</summary>
    public string StatementsCsv()
    {
        var statements = Statements;
        if (statements == null) return "";
        var csv = new StringBuilder();
        List<string> header = ["Key", statements.Label, "Short label", "Category", "When to use"];
        header.AddRange(statements.Derived.SelectMany(d => Restrictions.Select(r => $"{d.Label} at {r.ShortLabel ?? r.Label}")));
        header.AddRange(["Rights statement", "Rights statement URI", "Public text"]);
        header.AddRange(ExternalIdSchemes);
        AppendCsvRow(csv, header);
        foreach (var row in StatementRows)
        {
            List<string?> fields =
            [
                row.Statement.Value, row.Statement.Label, row.Statement.ShortLabel, row.Category?.Label,
                row.Statement.Description
            ];
            for (var d = 0; d < statements.Derived.Count; d++)
            {
                var index = d;
                fields.AddRange(row.ByRestriction.Select(o => o.Cells[index].Value));
            }
            fields.AddRange(
            [
                row.Rights == null ? null : RightsStatement.GetShortLabel(row.Rights),
                row.Rights?.ToString(),
                row.Iiif?.RequiredStatement
            ]);
            fields.AddRange(ExternalIdSchemes.Select(scheme => JoinIds(row.Statement.ExternalIds, scheme)));
            AppendCsvRow(csv, fields);
        }
        return csv.ToString();
    }

    public static string? JoinIds(Dictionary<string, List<string>>? ids, string scheme) =>
        ids != null && ids.TryGetValue(scheme, out var values) ? string.Join("; ", values) : null;

    private static void AppendCsvRow(StringBuilder csv, IEnumerable<string?> fields)
    {
        csv.AppendJoin(',', fields.Select(CsvField)).Append("\r\n");
    }

    private static string CsvField(string? field)
    {
        if (string.IsNullOrEmpty(field)) return "";
        // A leading =, +, - or @ would be read as a formula by a spreadsheet.
        if (field[0] is '=' or '+' or '-' or '@') field = "'" + field;
        return field.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{field.Replace("\"", "\"\"")}\"" : field;
    }
}

/// <summary>One statement with what the profile says it produces.</summary>
public record StatementRow(
    AccessStatement Statement,
    AccessCategory? Category,
    IiifRightsEntry? Iiif,
    Uri? Rights,
    IReadOnlyList<RestrictionOutcome> ByRestriction);

/// <summary>The derived values (one per derived type, in profile order) a statement gets with one restriction.</summary>
public record RestrictionOutcome(AccessRestriction Restriction, IReadOnlyList<DerivedCell> Cells);

public record MatrixTable(DerivedAccessCondition Derived, IReadOnlyList<MatrixColumn> Columns, IReadOnlyList<MatrixRow> Rows);

/// <param name="Fallback">True for the columns that are not a category: nothing set, or a value the profile does not know.</param>
/// <param name="SampleStatement">A statement that falls in this column; null when the column is "no statement".</param>
public record MatrixColumn(string Key, string Label, string? Description, bool Fallback, string? SampleStatement);

public record MatrixRow(string Key, string Label, bool Fallback, IReadOnlyList<DerivedCell> Cells);

/// <param name="Value">Null when nothing is derived.</param>
/// <param name="Step">The value's position among the derived type's values, which run from least to most restrictive; -1 when there is none.</param>
public record DerivedCell(string Type, string? Value, string? Label, string? ShortLabel, int Step, int Steps);
