using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace EfLint.Infrastructure;

/// <summary>Where an interpolation hole (or concatenated value) sits inside the SQL text.</summary>
internal enum SqlHoleKind
{
    /// <summary>
    /// A position that can only hold one SQL value: right after a comparison operator or
    /// <c>LIKE</c> (<c>WHERE Id = {id}</c>), a <c>BETWEEN</c> bound, <c>LIMIT</c>/<c>OFFSET</c>,
    /// or one item of a <c>VALUES</c>/<c>IN</c> list that has at least two items.
    /// Parameterizing keeps the meaning of the query.
    /// </summary>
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

    /// <summary>
    /// The hole is plain SQL text, but nothing around it proves that it holds one value:
    /// <c>WHERE {column} = 7</c>, <c>AND {column} &gt; 5</c>, a whole <c>IN ({list})</c>,
    /// <c>COALESCE({x}, 0)</c>, <c>SELECT {expression}</c>. It may hold a column name, a
    /// comma-separated list or a SQL fragment, which a parameter would turn into a string
    /// value. This is the default for every hole that matches no value rule.
    /// </summary>
    Unknown,
}

/// <summary>
/// Minimal SQL lexer used by EFL3001 to decide whether converting a raw SQL call to its
/// FormattableString overload keeps the meaning of the query. It tracks single-quoted
/// strings (with <c>''</c> escapes), double-quoted and bracketed identifiers and comments,
/// and recognizes the clause keywords that are followed by an identifier.
/// </summary>
internal static class SqlHoleClassifier
{
    private const char HoleMarker = '\uFFFF';
    private const string HolePlaceholder = "@p";
    private const int MaxSqlLength = 16 * 1024;
    private const int MaxHoleCount = 64;
    private static readonly System.TimeSpan RegexTimeout = System.TimeSpan.FromMilliseconds(50);
    private static readonly ImmutableArray<SqlHoleKind> Unclassified = ImmutableArray.Create(SqlHoleKind.Unknown);

    private static readonly Regex IdentifierKeywordBefore = new(
        @"\b(?:FROM|JOIN|INTO|UPDATE|TABLE|EXEC|EXECUTE)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    // ORDER BY / GROUP BY followed by an optional list of already named columns. The text
    // is trimmed before matching, so no whitespace is required after the keyword.
    private static readonly Regex OrderOrGroupByBefore = new(
        @"\b(?:ORDER|GROUP)\s+BY(?:\s+(?:" + IdentifierItem + @"(?:\s+(?:ASC|DESC))?\s*,\s*)*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    // SELECT followed by a comma-separated column list that ends right before the hole.
    private static readonly Regex SelectListBefore = new(
        @"\bSELECT(?:\s+(?:DISTINCT|ALL))?(?:\s+(?:" + IdentifierItem + @"\s*,\s*)*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex FromKeyword = new(
        @"\bFROM\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex ComparisonBefore = new(
        @"(?:=|<>|!=|<|>|\bLIKE)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    // x BETWEEN {low} AND {high}: both bounds are values.
    private static readonly Regex BetweenBoundBefore = new(
        @"\bBETWEEN(?:\s+(?:" + ListItem + @")\s+AND)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex LimitOrOffsetBefore = new(
        @"\b(?:LIMIT|OFFSET)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    // IN ( / VALUES ( followed by the items already written. Earlier rows of a multi-row
    // VALUES list are skipped: VALUES (1, 2), ({a}, {b}).
    private static readonly Regex ListItemBefore = new(
        @"\b(?:IN|VALUES)\s*(?:\([^()]*\)\s*,\s*)*\(\s*(?<items>(?:" + ListItem + @"\s*,\s*)*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    // A literal, a name, a number or another hole (written as @p).
    private const string ListItem = @"(?:@p|-?[\w.]+|'(?:[^']|'')*')";

    private const string IdentifierItem = @"(?:[\w.]+|\[[^\]]*\]|""[^""]*""|`[^`]*`|@p)";

    private enum LexState
    {
        Normal,
        SingleQuoted,
        DoubleQuoted,
        Bracketed,
        BacktickQuoted,
        DollarQuoted,
        LineComment,
        BlockComment,
    }

    /// <summary>
    /// Classifies every hole of a SQL text given as alternating parts. A null entry in
    /// <paramref name="parts"/> is a hole; any other entry is literal SQL text.
    /// Returns a single Unknown marker when the input exceeds the classification budget.
    /// </summary>
    public static ImmutableArray<SqlHoleKind> Classify(IReadOnlyList<string?> parts)
    {
        try
        {
            return ClassifyWithinBudget(parts);
        }
        catch (RegexMatchTimeoutException)
        {
            return Unclassified;
        }
    }

    private static ImmutableArray<SqlHoleKind> ClassifyWithinBudget(IReadOnlyList<string?> parts)
    {
        var builder = new StringBuilder();
        var holeCount = 0;
        foreach (var part in parts)
        {
            if ((part?.Length ?? 1) > MaxSqlLength - builder.Length)
            {
                return Unclassified;
            }

            if (part is null)
            {
                if (++holeCount > MaxHoleCount)
                {
                    return Unclassified;
                }

                builder.Append(HoleMarker);
            }
            else
            {
                // Keep the marker exclusive to interpolation holes. U+FFFD has
                // the same lexical role as a literal U+FFFF in this scanner.
                builder.Append(part.Replace(HoleMarker, '\uFFFD'));
            }
        }

        var sql = builder.ToString();
        var kinds = ImmutableArray.CreateBuilder<SqlHoleKind>(holeCount);
        var state = LexState.Normal;
        var literalStart = -1;
        var commentDepth = 0;
        var dollarDelimiter = string.Empty;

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
                    else if (c == '$' && TryReadDollarDelimiter(sql, i) is { } delimiter)
                    {
                        dollarDelimiter = delimiter;
                        state = LexState.DollarQuoted;
                        i += delimiter.Length - 1;
                    }
                    else if (c == '"')
                    {
                        state = LexState.DoubleQuoted;
                        literalStart = i;
                    }
                    else if (c == '`')
                    {
                        state = LexState.BacktickQuoted;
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
                        commentDepth = 1;
                        i++;
                    }

                    break;

                case LexState.DollarQuoted:
                    if (c == HoleMarker)
                    {
                        kinds.Add(SqlHoleKind.InsideLiteral);
                    }
                    else if (c == '$' && sql.Length - i >= dollarDelimiter.Length
                        && string.CompareOrdinal(sql, i, dollarDelimiter, 0, dollarDelimiter.Length) == 0)
                    {
                        state = LexState.Normal;
                        i += dollarDelimiter.Length - 1;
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
                case LexState.BacktickQuoted:
                    var identifierEnd = state == LexState.Bracketed ? ']' : '`';
                    if (c == HoleMarker)
                    {
                        kinds.Add(SqlHoleKind.Identifier);
                    }
                    else if (c == identifierEnd)
                    {
                        if (next == identifierEnd)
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
                    else if (c == '/' && next == '*')
                    {
                        commentDepth++;
                        i++;
                    }
                    else if (c == '*' && next == '/')
                    {
                        if (--commentDepth == 0)
                        {
                            state = LexState.Normal;
                        }

                        i++;
                    }

                    break;
            }
        }

        return state is LexState.Normal or LexState.LineComment ? kinds.MoveToImmutable() : Unclassified;
    }

    private static string? TryReadDollarDelimiter(string sql, int start)
    {
        // PostgreSQL uses $$ or a case-sensitive $tag$. A $tag$ directly after an
        // identifier belongs to that identifier rather than opening a literal.
        if (start > 0 && (char.IsLetterOrDigit(sql[start - 1]) || sql[start - 1] is '_' or '$'))
        {
            return null;
        }

        var end = start + 1;
        if (end < sql.Length && (char.IsLetter(sql[end]) || sql[end] == '_'))
        {
            end++;
            while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_'))
            {
                end++;
            }
        }

        return end < sql.Length && sql[end] == '$' ? sql.Substring(start, end - start + 1) : null;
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

    /// <summary>True when at least one hole is in a position not proven to hold a value.</summary>
    public static bool HasUnknownHole(ImmutableArray<SqlHoleKind> kinds)
    {
        foreach (var kind in kinds)
        {
            if (kind == SqlHoleKind.Unknown)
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

        // The hole must be a token of its own: "= x{n}", "= {n}0", "= {a}{b}" and
        // "= {f}(Id)" build one token out of the hole and its neighbour.
        if ((index > 0 && IsGluedBefore(sql[index - 1]))
            || (index + 1 < sql.Length && IsGluedAfter(sql[index + 1])))
        {
            return SqlHoleKind.Unknown;
        }

        return IsProvenValuePosition(before, after) ? SqlHoleKind.Value : SqlHoleKind.Unknown;
    }

    /// <summary>
    /// The positions in which a well-formed query can only have a single value, so a
    /// parameter there means what the inlined text meant. Every other position (after
    /// <c>WHERE</c>/<c>AND</c>/<c>OR</c>/<c>SET</c>, inside a function call, a whole
    /// parenthesized list, a <c>SELECT</c> list) may hold a column name, a list or a SQL
    /// fragment and is left to the caller.
    /// </summary>
    private static bool IsProvenValuePosition(string before, string after)
    {
        if (ComparisonBefore.IsMatch(before)
            || BetweenBoundBefore.IsMatch(before)
            || LimitOrOffsetBefore.IsMatch(before))
        {
            return true;
        }

        // One item of IN (...) / VALUES (...): the list must already have another item, so a
        // single hole that fills the whole list ("IN ({csv})") is not taken for a value.
        var list = ListItemBefore.Match(before);
        if (list.Success)
        {
            var hasItemBefore = list.Groups["items"].Length > 0;
            return after.StartsWith(",", System.StringComparison.Ordinal)
                || (hasItemBefore && after.StartsWith(")", System.StringComparison.Ordinal));
        }

        return false;
    }

    private static bool IsGluedBefore(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '@' || c == '$' || c == ':' || c == '?' || c == HoleMarker;

    private static bool IsGluedAfter(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '@' || c == '$' || c == '(' || c == '[' || c == HoleMarker;

    private static SqlHoleKind ClassifyQuotedHole(string sql, int index, int literalStart, char quote)
    {
        var isExactWrapper = literalStart == index - 1
            && index + 1 < sql.Length
            && sql[index + 1] == quote
            && (index + 2 >= sql.Length || sql[index + 2] != quote);

        if (quote == '"')
        {
            return SqlHoleKind.Identifier;
        }

        if (!isExactWrapper)
        {
            return SqlHoleKind.InsideLiteral;
        }

        var before = Placeholders(sql.Substring(0, literalStart)).TrimEnd();
        return IdentifierKeywordBefore.IsMatch(before) ? SqlHoleKind.Identifier : SqlHoleKind.QuotedValue;
    }

    private static bool IsQuote(char c) => c == '\'' || c == '"';

    private static string Placeholders(string text) =>
        text.IndexOf(HoleMarker) < 0 ? text : text.Replace(HoleMarker.ToString(), HolePlaceholder);
}
