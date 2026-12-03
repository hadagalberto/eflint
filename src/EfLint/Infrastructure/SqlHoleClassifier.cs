using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace EfLint.Infrastructure;

/// <summary>Where an interpolation hole (or concatenated value) sits inside the SQL text.</summary>
internal enum SqlHoleKind
{
    /// <summary>A plain value position: <c>WHERE Id = {id}</c>. Parameterizing is safe.</summary>
    Value,

    /// <summary>
    /// The hole is exactly wrapped by one string-literal quote pair: <c>'{name}'</c>.
    /// Parameterizing is safe once the two quotes are removed.
    /// </summary>
    QuotedValue,

    /// <summary>
    /// The hole is part of a longer string literal (<c>'%{term}%'</c>) or touches an
    /// escaped quote. A parameter cannot be spliced into a literal.
    /// </summary>
    InsideLiteral,

    /// <summary>
    /// The hole names a table, column, schema or procedure (<c>FROM {table}</c>,
    /// <c>ORDER BY {column}</c>, <c>"{column}"</c>, <c>[{column}]</c>). Identifiers cannot
    /// be parameters.
    /// </summary>
    Identifier,

    /// <summary>The hole is inside a <c>--</c> or <c>/* */</c> comment.</summary>
    Comment,
}

/// <summary>
/// Minimal SQL lexer used by EFL3001 to decide whether converting a raw SQL call to its
/// FormattableString overload keeps the meaning of the query. It tracks single-quoted
/// strings (with <c>''</c> escapes), double-quoted and bracketed identifiers and comments,
/// and recognizes the clause keywords that are followed by an identifier.
/// </summary>
internal static class SqlHoleClassifier
{
    private const char HoleMarker = '￿';
    private const string HolePlaceholder = "@p";

    private static readonly Regex IdentifierKeywordBefore = new(
        @"\b(?:FROM|JOIN|INTO|UPDATE|TABLE|EXEC|EXECUTE)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // ORDER BY / GROUP BY followed by an optional list of already named columns. The text
    // is trimmed before matching, so no whitespace is required after the keyword.
    private static readonly Regex OrderOrGroupByBefore = new(
        @"\b(?:ORDER|GROUP)\s+BY(?:\s+(?:" + IdentifierItem + @"(?:\s+(?:ASC|DESC))?\s*,\s*)*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // SELECT followed by a comma-separated column list that ends right before the hole.
    private static readonly Regex SelectListBefore = new(
        @"\bSELECT(?:\s+(?:DISTINCT|ALL))?(?:\s+(?:" + IdentifierItem + @"\s*,\s*)*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FromKeyword = new(
        @"\bFROM\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ComparisonBefore = new(
        @"(?:=|<>|!=|<|>|\bLIKE)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const string IdentifierItem = @"(?:[\w.]+|\[[^\]]*\]|""[^""]*""|`[^`]*`|@p)";

    private enum LexState
    {
        Normal,
        SingleQuoted,
        DoubleQuoted,
        Bracketed,
        LineComment,
        BlockComment,
    }

    /// <summary>
    /// Classifies every hole of a SQL text given as alternating parts. A null entry in
    /// <paramref name="parts"/> is a hole; any other entry is literal SQL text.
    /// </summary>
    public static ImmutableArray<SqlHoleKind> Classify(IReadOnlyList<string?> parts)
    {
        var builder = new StringBuilder();
        var holeCount = 0;
        foreach (var part in parts)
        {
            if (part is null)
            {
                builder.Append(HoleMarker);
                holeCount++;
            }
            else
            {
                builder.Append(part);
            }
        }

        var sql = builder.ToString();
        var kinds = ImmutableArray.CreateBuilder<SqlHoleKind>(holeCount);
        var state = LexState.Normal;
        var literalStart = -1;

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            switch (state)
            {
                case LexState.Normal:
                    if (c == HoleMarker)
                    {
                        kinds.Add(ClassifyUnquotedHole(sql, i));
                    }
                    else if (c == '\'')
                    {
                        state = LexState.SingleQuoted;
                        literalStart = i;
                    }
                    else if (c == '"')
                    {
                        state = LexState.DoubleQuoted;
                        literalStart = i;
                    }
                    else if (c == '[')
                    {
                        state = LexState.Bracketed;
                    }
                    else if (c == '-' && next == '-')
                    {
                        state = LexState.LineComment;
                        i++;
                    }
                    else if (c == '/' && next == '*')
                    {
                        state = LexState.BlockComment;
                        i++;
                    }

                    break;

                case LexState.SingleQuoted:
                case LexState.DoubleQuoted:
                    var quote = state == LexState.SingleQuoted ? '\'' : '"';
                    if (c == HoleMarker)
                    {
                        kinds.Add(ClassifyQuotedHole(sql, i, literalStart, quote));
                    }
                    else if (c == quote)
                    {
                        if (next == quote)
                        {
                            // Escaped quote inside the literal or identifier.
                            i++;
                        }
                        else
                        {
                            state = LexState.Normal;
                        }
                    }

                    break;

                case LexState.Bracketed:
                    if (c == HoleMarker)
                    {
                        kinds.Add(SqlHoleKind.Identifier);
                    }
                    else if (c == ']')
                    {
                        if (next == ']')
                        {
                            i++;
                        }
                        else
                        {
                            state = LexState.Normal;
                        }
                    }

                    break;

                case LexState.LineComment:
                    if (c == HoleMarker)
                    {
                        kinds.Add(SqlHoleKind.Comment);
                    }
                    else if (c == '\n')
                    {
                        state = LexState.Normal;
                    }

                    break;

                case LexState.BlockComment:
                    if (c == HoleMarker)
                    {
                        kinds.Add(SqlHoleKind.Comment);
                    }
                    else if (c == '*' && next == '/')
                    {
                        state = LexState.Normal;
                        i++;
                    }

                    break;
            }
        }

        return kinds.MoveToImmutable();
    }

    /// <summary>True when at least one hole is used as an identifier.</summary>
    public static bool HasIdentifierHole(ImmutableArray<SqlHoleKind> kinds)
    {
        foreach (var kind in kinds)
        {
            if (kind == SqlHoleKind.Identifier)
            {
                return true;
            }
        }

        return false;
    }

    private static SqlHoleKind ClassifyUnquotedHole(string sql, int index)
    {
        // A quote touching the hole from outside a literal ('' before or after) is an
        // escaped or empty literal next to the value: no single correct rewrite exists.
        if ((index > 0 && IsQuote(sql[index - 1])) || (index + 1 < sql.Length && IsQuote(sql[index + 1])))
        {
            return SqlHoleKind.InsideLiteral;
        }

        var before = Placeholders(sql.Substring(0, index)).TrimEnd();
        var after = Placeholders(sql.Substring(index + 1)).TrimStart();

        // schema.{table}, alias.{column}, {schema}.Table
        if (before.EndsWith(".", System.StringComparison.Ordinal)
            || after.StartsWith(".", System.StringComparison.Ordinal))
        {
            return SqlHoleKind.Identifier;
        }

        if (IdentifierKeywordBefore.IsMatch(before)
            || OrderOrGroupByBefore.IsMatch(before)
            || (SelectListBefore.IsMatch(before) && FromKeyword.IsMatch(after)))
        {
            return SqlHoleKind.Identifier;
        }

        return SqlHoleKind.Value;
    }

    private static SqlHoleKind ClassifyQuotedHole(string sql, int index, int literalStart, char quote)
    {
        var isExactWrapper = literalStart == index - 1
            && index + 1 < sql.Length
            && sql[index + 1] == quote
            && (index + 2 >= sql.Length || sql[index + 2] != quote);

        var before = Placeholders(sql.Substring(0, literalStart)).TrimEnd();
        if (quote == '"')
        {
            // Standard SQL (SQL Server, PostgreSQL, SQLite) reads "..." as an identifier.
            // Only an exact "{x}" wrapper compared against something is accepted as a
            // MySQL-style string value; every other shape names a column or table.
            return isExactWrapper && ComparisonBefore.IsMatch(before)
                ? SqlHoleKind.QuotedValue
                : SqlHoleKind.Identifier;
        }

        if (!isExactWrapper)
        {
            return SqlHoleKind.InsideLiteral;
        }

        return IdentifierKeywordBefore.IsMatch(before) ? SqlHoleKind.Identifier : SqlHoleKind.QuotedValue;
    }

    private static bool IsQuote(char c) => c == '\'' || c == '"';

    private static string Placeholders(string text) =>
        text.IndexOf(HoleMarker) < 0 ? text : text.Replace(HoleMarker.ToString(), HolePlaceholder);
}
