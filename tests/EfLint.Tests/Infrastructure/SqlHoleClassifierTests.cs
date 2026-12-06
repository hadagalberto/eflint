using System.Collections.Generic;
using System.Linq;
using EfLint.Infrastructure;
using Xunit;

namespace EfLint.Tests.Infrastructure;

/// <summary>
/// P1-1 review follow-up: <see cref="SqlHoleClassifier"/> answers "value" only when the SQL
/// grammar leaves no other reading for the hole. The expected kind of each shape comes from
/// what the SQL text can hold there (SQL-92 §8.2 comparison predicate, §8.3 BETWEEN, §8.4
/// IN list, §13.8 INSERT VALUES; SQLite's LIMIT/OFFSET expression), not from the classifier:
/// <list type="bullet">
/// <item>right of a comparison operator, a LIKE, a BETWEEN bound or LIMIT/OFFSET, a
/// well-formed query has one value expression;</item>
/// <item>one item of an IN/VALUES list that already has another item is one value;</item>
/// <item>everywhere else (after WHERE/AND/SET, a whole parenthesized list, a function
/// argument, a SELECT list) the text may also be a column name, a comma-separated list or a
/// fragment, so the answer is Unknown.</item>
/// </list>
/// In the shapes below <c>{}</c> marks a hole.
/// </summary>
public class SqlHoleClassifierTests
{
    [Fact]
    public void UnicodeNoncharacterInSqlText_IsNotAnInterpolationHole()
    {
        // An interpolation hole is represented by a null part. U+FFFF in a non-null
        // C# string literal remains literal text regardless of its Unicode category.
        Assert.Equal(new[] { SqlHoleKind.Value }, SqlHoleClassifier.Classify(
            new string?[] { "SELECT * FROM Posts WHERE Title = '\uFFFF' AND Id = ", null }));
    }

    [Fact]
    public void OversizedSql_IsUnknownAndCannotBeRewritten()
    {
        // Classification is intentionally limited to 16 Ki UTF-16 units. An unknown
        // hole preserves the warning without letting analysis scale quadratically.
        Assert.Equal(new[] { SqlHoleKind.Unknown }, SqlHoleClassifier.Classify(
            new string?[] { "SELECT * FROM Posts WHERE Id = " + new string(' ', 16 * 1024), null }));
    }

    [Fact]
    public void ListsAtAndAboveTheHoleBudget()
    {
        // Every comma-delimited entry in this IN list is a single value position.
        // Once the 64-hole budget is exhausted the entire classification is unknown.
        var list = "SELECT * FROM Posts WHERE Id IN (" + string.Join(", ", Enumerable.Repeat("{}", 64));
        Assert.Equal(Enumerable.Repeat(SqlHoleKind.Value, 64), Classify(list + ")"));
        Assert.Equal(new[] { SqlHoleKind.Unknown }, Classify(list + ", {})"));
    }

    // https://www.postgresql.org/docs/current/sql-syntax-lexical.html#SQL-SYNTAX-COMMENTS
    [Fact]
    public void NestedComment_HoleIsStillInComment() =>
        Assert.Equal(new[] { SqlHoleKind.Comment }, Classify("SELECT 1 /* outer /* nested */ WHERE Id = {} */"));

    // https://www.sqlite.org/lang_keywords.html lists backticks as identifiers.
    [Fact]
    public void BacktickQuotedHole_IsIdentifier() =>
        Assert.Equal(new[] { SqlHoleKind.Identifier }, Classify("SELECT * FROM Posts WHERE Title = `{}`"));

    // https://www.postgresql.org/docs/current/sql-syntax-lexical.html#SQL-SYNTAX-DOLLAR-QUOTING
    [Theory]
    [InlineData("SELECT $$where val = {}$$")]
    [InlineData("SELECT $Tag$where val = {}$Tag$")]
    public void DollarQuotedHole_IsLiteralText(string sql) =>
        Assert.Equal(new[] { SqlHoleKind.InsideLiteral }, Classify(sql));

    [Theory]
    [InlineData("SELECT * FROM Posts WHERE Id = {}")]
    [InlineData("SELECT * FROM Posts WHERE Id=  {}")]
    [InlineData("SELECT * FROM Posts WHERE Views > {}")]
    [InlineData("SELECT * FROM Posts WHERE Views >= {} ORDER BY Id")]
    [InlineData("SELECT * FROM Posts WHERE Views <> {}")]
    [InlineData("SELECT * FROM Posts WHERE Views != {}")]
    [InlineData("SELECT * FROM Posts WHERE Title LIKE {}")]
    [InlineData("SELECT * FROM Posts WHERE Title NOT LIKE {}")]
    [InlineData("SELECT * FROM Posts WHERE Views BETWEEN {} AND 5")]
    [InlineData("SELECT * FROM Posts WHERE Views BETWEEN 1 AND {}")]
    [InlineData("SELECT * FROM Posts ORDER BY Id LIMIT {}")]
    [InlineData("SELECT * FROM Posts ORDER BY Id LIMIT 1 OFFSET {}")]
    [InlineData("SELECT * FROM Posts WHERE Id IN ({}, 3)")]
    [InlineData("SELECT * FROM Posts WHERE Id IN (1, {})")]
    [InlineData("SELECT * FROM Posts WHERE Id IN (1, {}, 3)")]
    [InlineData("SELECT * FROM Posts WHERE Title IN ('a', {})")]
    [InlineData("INSERT INTO Posts (Id, Title) VALUES ({}, 'x')")]
    [InlineData("INSERT INTO Posts (Id, Title) VALUES (1, 'a'), ({}, 'b')")]
    [InlineData("UPDATE Posts SET Views = {} WHERE Id = 1")]
    [InlineData("SELECT * FROM Posts WHERE Id IN (SELECT Id FROM Posts WHERE Views = {})")]
    public void SingleHole_ProvenValuePosition_IsValue(string shape)
    {
        Assert.Equal(new[] { SqlHoleKind.Value }, Classify(shape));
    }

    [Theory]
    // The three shapes from the review: a column name after AND / WHERE, a CSV list.
    [InlineData("SELECT * FROM Posts WHERE 1=1 AND {} > 5")]
    [InlineData("SELECT * FROM Posts WHERE Id IN ({})")]
    [InlineData("SELECT * FROM Posts WHERE {} = 7")]
    [InlineData("SELECT * FROM Posts WHERE Views = 7 OR {}")]
    [InlineData("SELECT * FROM Posts WHERE {}")]
    [InlineData("INSERT INTO Posts (Id) VALUES ({})")]
    [InlineData("INSERT INTO Posts (Id, {}) VALUES (1, 2)")]
    [InlineData("UPDATE Posts SET {} = 0")]
    [InlineData("SELECT * FROM Posts WHERE Views = COALESCE({}, 0)")]
    [InlineData("SELECT * FROM Posts WHERE Views = {}(Id)")]
    [InlineData("SELECT * FROM Posts WHERE Views = 1{}")]
    [InlineData("SELECT * FROM Posts WHERE Views = {}0")]
    [InlineData("SELECT * FROM Posts WHERE Views = -{}")]
    [InlineData("SELECT * FROM Posts WHERE Views + {} > 5")]
    [InlineData("SELECT {} AS Value")]
    [InlineData("SELECT * FROM Posts WHERE Views BETWEEN Id + 1 AND {}")]
    public void SingleHole_UnprovenPosition_IsUnknown(string shape)
    {
        Assert.Equal(new[] { SqlHoleKind.Unknown }, Classify(shape));
    }

    [Fact]
    public void AdjacentHoles_AreUnknown()
    {
        // "= {a}{b}" builds one token out of two values: neither is a value on its own.
        Assert.Equal(new[] { SqlHoleKind.Unknown, SqlHoleKind.Unknown }, Classify("SELECT * FROM Posts WHERE Id = {}{}"));
    }

    [Fact]
    public void TwoHoleList_BothAreValues()
    {
        Assert.Equal(new[] { SqlHoleKind.Value, SqlHoleKind.Value }, Classify("SELECT * FROM Posts WHERE Id IN ({}, {})"));
    }

    [Fact]
    public void IdentifierAndLiteralKinds_AreUnchanged()
    {
        Assert.Equal(new[] { SqlHoleKind.Identifier }, Classify("SELECT * FROM {}"));
        Assert.Equal(new[] { SqlHoleKind.Identifier }, Classify("SELECT * FROM Posts ORDER BY {}"));
        Assert.Equal(new[] { SqlHoleKind.QuotedValue }, Classify("SELECT * FROM Posts WHERE Title = '{}'"));
        Assert.Equal(new[] { SqlHoleKind.InsideLiteral }, Classify("SELECT * FROM Posts WHERE Title LIKE '%{}%'"));
        Assert.Equal(new[] { SqlHoleKind.Comment }, Classify("SELECT * FROM Posts -- {}"));
    }

    private static SqlHoleKind[] Classify(string shape)
    {
        var parts = new List<string?>();
        var pieces = shape.Split(new[] { "{}" }, System.StringSplitOptions.None);
        for (var i = 0; i < pieces.Length; i++)
        {
            if (i > 0)
            {
                parts.Add(null);
            }

            parts.Add(pieces[i]);
        }

        return SqlHoleClassifier.Classify(parts).ToArray();
    }
}
