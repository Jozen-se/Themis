using System.Text;
using System.Text.RegularExpressions;

namespace Themis.Architecture.Tests;

/// <summary>One row lock clause in a SQL text of the source (R-LED-08): where it is, the statement, and how it was judged.</summary>
/// <param name="File">The source file, relative to the repository root.</param>
/// <param name="Line">The line on which the string literal that holds the statement starts.</param>
/// <param name="Statement">The statement, whitespace collapsed; an interpolation hole shows as {…}.</param>
/// <param name="Kind">"ordered" or "single row" when the statement is one of the two kinds; null when it fails.</param>
/// <param name="Failure">Why the statement fails; null when it passes.</param>
internal sealed record RowLockStatement(string File, int Line, string Statement, string? Kind, string? Failure)
{
    public override string ToString() => $"{File}:{Line}: {Failure ?? Kind}: {Statement}";
}

/// <summary>
/// R-LED-08: finds every SQL text in C# source that carries a row lock clause (FOR UPDATE, FOR NO KEY UPDATE, FOR SHARE or
/// FOR KEY SHARE, with or without OF &lt;table&gt;, SKIP LOCKED or NOWAIT) and judges each statement, per the guards task
/// brief, item 2:
/// <list type="bullet">
/// <item>Ordered: the locking SELECT's own top-level ORDER BY stands before the lock clause, with at most a LIMIT between
/// them; an ORDER BY inside a subquery or in another statement does not count. Interpolation holes may stand only before
/// that ORDER BY: the ORDER BY, its keys and the lock clause are literal text after the last hole.</item>
/// <item>Single row: the whole WHERE clause of the locking SELECT is the column id equal to one parameter of any name
/// (<c>WHERE id = @id</c>), recognised by the fixed pattern <see cref="SingleRowWhere"/>, never by a comment or marker;
/// the statement carries no interpolation hole.</item>
/// <item>Everything else fails, and so does a lock clause in a string literal joined to another by +, a text built by
/// concatenation, and a lock clause split across texts: FOR, FOR NO KEY or FOR KEY at the end of a text or before an
/// interpolation hole, so that the lock strength comes from somewhere else.</item>
/// </list>
/// Comments and documentation text are not SQL texts: the lexer skips C# comments, and SQL comments inside a literal are
/// removed before the statement is judged. A SQL text is a C# string literal of any form: regular, verbatim, raw, and
/// their interpolated forms.
/// </summary>
internal static partial class RowLockScanner
{
    private const char Hole = '\u0001';

    /// <summary>Every row lock clause in the C# source text, with its statement and the verdict.</summary>
    public static IReadOnlyList<RowLockStatement> Scan(string file, string source)
    {
        List<RowLockStatement> statements = [];
        foreach (SourceLiteral literal in CSharpLiterals(source))
        {
            // SQL comments are removed first, so a comment between the keywords of a lock clause cannot hide it.
            foreach (string statement in SqlStatements(literal.Text))
            {
                // D-79 (milestone 2 step 13a, planner ruling 2026-12-26): a row-level security policy names its statement kind with
                // FOR SELECT, INSERT, UPDATE or DELETE, which is DDL and takes no row lock. Only a statement that starts with CREATE
                // POLICY or ALTER POLICY is skipped; any other statement of the same text is judged as before.
                if (PolicyStatement().IsMatch(statement))
                {
                    continue;
                }

                foreach (Match clause in LockClause().Matches(statement))
                {
                    (string? kind, string? failure) = literal.Concatenated
                        ? (null, "the lock clause is in a text built by concatenation")
                        : Judge(statement, clause);
                    statements.Add(new RowLockStatement(file, literal.Line, Display(statement), kind, failure));
                }

                // A lock clause whose keywords this text does not hold whole: FOR (or FOR NO KEY, FOR KEY) at the end of
                // a SELECT text or before an interpolation hole, so the lock strength comes from concatenation or a hole.
                // The SELECT keeps prose such as "Expected a string for {value}" out.
                if (!Select().IsMatch(statement))
                {
                    continue;
                }

                foreach (Match _ in SplitLockClause().Matches(statement))
                {
                    statements.Add(new RowLockStatement(file, literal.Line, Display(statement), null, "the lock clause is split: its keywords come from concatenation or an interpolation hole"));
                }
            }
        }

        return statements;
    }

    private static (string? Kind, string? Failure) Judge(string statement, Match clause)
    {
        // The locking SELECT is the innermost parenthesis group that holds the lock clause, or the whole statement.
        int start = clause.Index;
        int depth = 0;
        while (start > 0)
        {
            char c = statement[start - 1];
            if (c == ')')
            {
                depth++;
            }
            else if (c == '(')
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
            }

            start--;
        }

        // Its own level only: every nested parenthesis group (a subquery, a function call) collapses to "()".
        string select = Collapse(statement[start..clause.Index]);
        string afterClause = statement[(clause.Index + clause.Length)..];

        Match order = OrderBy().Matches(select).LastOrDefault() ?? Match.Empty;
        if (order.Success && OrderedTail().IsMatch(select[order.Index..]))
        {
            // The ORDER BY, its keys and the lock clause are literal text after the last hole.
            return select[order.Index..].Contains(Hole, StringComparison.Ordinal) || clause.Value.Contains(Hole, StringComparison.Ordinal) || afterClause.Contains(Hole, StringComparison.Ordinal)
                ? (null, "an interpolation hole stands at or after the ORDER BY")
                : ("ordered", null);
        }

        if (SingleRowWhere().IsMatch(select))
        {
            return statement.Contains(Hole, StringComparison.Ordinal)
                ? (null, "a single row statement carries an interpolation hole")
                : ("single row", null);
        }

        return (null, "the statement is neither ordered (its own top-level ORDER BY, at most a LIMIT, then the lock clause) nor single row (WHERE id = @parameter)");
    }

    /// <summary>Replaces every parenthesis group of the text with "()", so that only the text's own level is left.</summary>
    private static string Collapse(string text)
    {
        StringBuilder level = new();
        int depth = 0;
        foreach (char c in text)
        {
            if (c == '(')
            {
                if (depth++ == 0)
                {
                    level.Append("()");
                }
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0)
            {
                level.Append(c);
            }
        }

        return level.ToString();
    }

    /// <summary>The statements of a SQL text: SQL comments removed, SQL string literals blanked, split at semicolons.</summary>
    private static IEnumerable<string> SqlStatements(string sql)
    {
        StringBuilder current = new();
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }

                current.Append(' ');
            }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 1;
                current.Append(' ');
            }
            else if (c == '\'')
            {
                // A SQL string literal ('' escapes a quote) is data, not SQL: kept as an empty literal.
                i++;
                while (i < sql.Length && !(sql[i] == '\'' && (i + 1 >= sql.Length || sql[i + 1] != '\'')))
                {
                    i += sql[i] == '\'' ? 2 : 1;
                }

                current.Append("''");
            }
            else if (c == ';')
            {
                yield return current.ToString();
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        yield return current.ToString();
    }

    private static string Display(string statement) => Whitespace().Replace(statement.Replace(Hole.ToString(), "{…}", StringComparison.Ordinal), " ").Trim();

    /// <summary>A C# string literal: the line it starts on, its text with each interpolation hole as one Hole character, whether + joins it to something, and whether + joins it to the literal right before it.</summary>
    internal sealed record SourceLiteral(int Line, string Text, bool Concatenated, bool JoinsPrevious);

    /// <summary>
    /// The string literals of a C# source text, comments skipped: regular, verbatim (@), raw (three or more quotes) and the
    /// interpolated form of each ($, $@, @$, $$...). Interpolation holes are skipped as code, nested literals included.
    /// </summary>
    internal static List<SourceLiteral> CSharpLiterals(string source)
    {
        List<SourceLiteral> literals = [];
        int i = 0;
        int line = 1;
        char lastCode = '\0';
        char beforeLastCode = '\0';
        int lastLiteral = -1;
        bool lineStart = true;

        while (i < source.Length)
        {
            char c = source[i];
            if (c == '\n')
            {
                line++;
                i++;
                lineStart = true;
                continue;
            }

            if (lineStart && c == '#')
            {
                // A preprocessor line (#region, #pragma, #error and the rest) is free text to its end and never holds a
                // literal; skipped whole, so an apostrophe in it cannot hide the literals after it (planner, after review).
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (!char.IsWhiteSpace(c))
            {
                lineStart = false;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '/' && Peek(source, i + 1) == '/')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }
            }
            else if (c == '/' && Peek(source, i + 1) == '*')
            {
                int end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                int stop = end < 0 ? source.Length : end + 2;
                line += Count(source, i, stop, '\n');
                i = stop;
            }
            else if (c == '\'')
            {
                i = SkipCharLiteral(source, i);
            }
            else if (c == '"' || ((c == '$' || c == '@') && IsLiteralStart(source, i)))
            {
                int startLine = line;
                (string text, int end) = ReadLiteral(source, i);
                line += Count(source, i, end, '\n');
                bool joinedBefore = lastCode == '+' || (lastCode == '=' && beforeLastCode == '+');
                literals.Add(new SourceLiteral(startLine, text, joinedBefore, JoinsPrevious: lastCode == '+' && beforeLastCode == '"'));
                lastLiteral = literals.Count - 1;
                i = end;
                beforeLastCode = lastCode;
                lastCode = '"';
            }
            else
            {
                // A + right after a literal joins it to what follows (a text built by concatenation).
                if (c == '+' && lastCode == '"' && lastLiteral >= 0 && Peek(source, i + 1) != '+')
                {
                    literals[lastLiteral] = literals[lastLiteral] with { Concatenated = true };
                }

                beforeLastCode = lastCode;
                lastCode = c;
                i++;
            }
        }

        return literals;
    }

    private static bool IsLiteralStart(string source, int i)
    {
        int j = i;
        while (j < source.Length && source[j] is '$' or '@')
        {
            j++;
        }

        return j > i && Peek(source, j) == '"';
    }

    /// <summary>Reads the literal that starts at <paramref name="start"/> (its prefix included) and returns its text and the index after it.</summary>
    private static (string Text, int End) ReadLiteral(string source, int start)
    {
        int i = start;
        int dollars = 0;
        bool verbatim = false;
        while (source[i] is '$' or '@')
        {
            dollars += source[i] == '$' ? 1 : 0;
            verbatim |= source[i] == '@';
            i++;
        }

        int quotes = 0;
        while (Peek(source, i + quotes) == '"')
        {
            quotes++;
        }

        StringBuilder text = new();
        if (quotes >= 3)
        {
            // Raw: ends at the same number of quotes; holes open with as many braces as there are dollar signs.
            i += quotes;
            string close = new('"', quotes);
            while (i < source.Length && string.CompareOrdinal(source, i, close, 0, quotes) != 0)
            {
                if (dollars > 0 && IsRawHole(source, i, dollars))
                {
                    i = SkipHole(source, i + dollars);
                    text.Append(Hole);
                }
                else
                {
                    text.Append(source[i]);
                    i++;
                }
            }

            return (text.ToString(), Math.Min(source.Length, i + quotes));
        }

        i++; // the opening quote
        while (i < source.Length)
        {
            char c = source[i];
            if (verbatim && c == '"' && Peek(source, i + 1) == '"')
            {
                text.Append('"');
                i += 2;
            }
            else if (c == '"')
            {
                i++;
                break;
            }
            else if (!verbatim && c == '\\')
            {
                // The escapes that change how SQL reads (line breaks end a -- comment) are decoded; others stay as written.
                text.Append(Peek(source, i + 1) switch
                {
                    'n' => "\n",
                    'r' => "\r",
                    't' => "\t",
                    '"' => "\"",
                    '\\' => "\\",
                    '\'' => "'",
                    _ => source.Substring(i, Math.Min(2, source.Length - i)),
                });
                i += 2;
            }
            else if (dollars > 0 && c == '{' && Peek(source, i + 1) == '{')
            {
                text.Append('{');
                i += 2;
            }
            else if (dollars > 0 && c == '}' && Peek(source, i + 1) == '}')
            {
                text.Append('}');
                i += 2;
            }
            else if (dollars > 0 && c == '{')
            {
                i = SkipHole(source, i + 1);
                text.Append(Hole);
            }
            else
            {
                text.Append(c);
                i++;
            }
        }

        // A UTF-8 literal suffix belongs to the literal.
        if (Peek(source, i) is 'u' or 'U' && Peek(source, i + 1) == '8')
        {
            i += 2;
        }

        return (text.ToString(), i);
    }

    private static bool IsRawHole(string source, int i, int dollars)
    {
        for (int k = 0; k < dollars; k++)
        {
            if (Peek(source, i + k) != '{')
            {
                return false;
            }
        }

        return Peek(source, i + dollars) != '{';
    }

    /// <summary>Skips an interpolation hole's code from just after its opening brace; returns the index after its closing brace(s).</summary>
    private static int SkipHole(string source, int i)
    {
        int depth = 0;
        while (i < source.Length)
        {
            char c = source[i];
            if (c == '"' || ((c == '$' || c == '@') && IsLiteralStart(source, i)))
            {
                i = ReadLiteral(source, i).End;
                continue;
            }

            if (c == '\'')
            {
                i = SkipCharLiteral(source, i);
                continue;
            }

            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                depth--;
            }
            else if (c == '}')
            {
                if (depth == 0)
                {
                    // A raw hole closes with as many braces as it opened with.
                    while (Peek(source, i) == '}')
                    {
                        i++;
                    }

                    return i;
                }

                depth--;
            }

            i++;
        }

        return i;
    }

    private static int SkipCharLiteral(string source, int i)
    {
        i++;
        while (i < source.Length && source[i] != '\'')
        {
            i += source[i] == '\\' ? 2 : 1;
        }

        return i + 1;
    }

    private static char Peek(string source, int i) => i < source.Length ? source[i] : '\0';

    private static int Count(string source, int from, int to, char c)
    {
        int count = 0;
        for (int k = from; k < Math.Min(to, source.Length); k++)
        {
            count += source[k] == c ? 1 : 0;
        }

        return count;
    }

    /// <summary>R-LED-08: a row lock clause, with its optional OF list and SKIP LOCKED or NOWAIT.</summary>
    [GeneratedRegex(@"\bFOR\s+(?:NO\s+KEY\s+UPDATE|UPDATE|KEY\s+SHARE|SHARE)\b(?:\s+OF\s+[\w.\u0001]+(?:\s*,\s*[\w.\u0001]+)*)?(?:\s+(?:SKIP\s+LOCKED|NOWAIT)\b)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LockClause();

    /// <summary>R-LED-08: the start of a lock clause whose strength is not in the same text: FOR, FOR NO KEY or FOR KEY at the end of the text or before a hole.</summary>
    [GeneratedRegex(@"\bFOR(?:\s+NO(?:\s+KEY)?|\s+KEY)?\s*(?:\u0001|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitLockClause();

    [GeneratedRegex(@"\bSELECT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Select();

    [GeneratedRegex(@"\bORDER\s+BY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrderBy();

    /// <summary>Ordered: ORDER BY and its keys (each a column, an expression whose parentheses collapsed, ASC or DESC, NULLS FIRST or LAST), at most a LIMIT, then the end of the SELECT's own text before the lock clause.</summary>
    [GeneratedRegex(@"^ORDER\s+BY\s+[\w.\u0001]+(?:\(\))?(?:\s+(?:ASC|DESC))?(?:\s+NULLS\s+(?:FIRST|LAST))?(?:\s*,\s*[\w.\u0001]+(?:\(\))?(?:\s+(?:ASC|DESC))?(?:\s+NULLS\s+(?:FIRST|LAST))?)*(?:\s+LIMIT\s+(?:\d+|@\w+|ALL))?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrderedTail();

    /// <summary>Single row: the whole WHERE clause of the SELECT's own text is the column id equal to one parameter, right before the lock clause.</summary>
    [GeneratedRegex(@"\bWHERE\s+id\s*=\s*@\w+\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleRowWhere();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>A statement that starts with CREATE POLICY or ALTER POLICY (D-79): row-level security DDL, not a row lock.</summary>
    [GeneratedRegex(@"^\s*(?:CREATE|ALTER)\s+POLICY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PolicyStatement();
}
