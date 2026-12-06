using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Runtime;

/// <summary>
/// P2-11 oracle for EFL3003, observed on EF Core 8 + SQLite: ExecuteDelete/ExecuteUpdate
/// on a whole DbSet changes every seeded row (3 posts), and a Where limits the statement to
/// the matching rows. The generated SQL has no WHERE clause in the unfiltered case.
/// </summary>
public class BulkWriteRuntimeTests
{
    [Theory]
    [InlineData("db.Posts.ExecuteDelete()", 3L, 0L)]
    [InlineData("db.Posts.Where(p => p.Id == 2).ExecuteDelete()", 1L, 2L)]
    [InlineData("db.Posts.Where(p => true).ExecuteDelete()", 3L, 0L)]
    [InlineData("db.Posts.Where(p => false).ExecuteDelete()", 0L, 3L)]
    [InlineData("db.Posts.AsNoTracking().TagWith(\"cleanup\").ExecuteDelete()", 3L, 0L)]
    [InlineData("db.Posts.ExecuteUpdate(s => s.SetProperty(p => p.Views, 0))", 3L, 0L)]
    [InlineData("db.Posts.Where(p => p.BlogId == 1).ExecuteUpdate(s => s.SetProperty(p => p.Views, 0))", 2L, 1L)]
    public void BulkWrite_AffectsRows(string statement, long expectedAffected, long expectedUntouched)
    {
        var result = (string)SqliteProbe.Run("""
            public static class Probe
            {
                public static object? Run(SqliteConnection connection)
                {
                    using var db = PostContext.Open(connection);
                    var affected = STATEMENT;
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM Posts WHERE Views > 0";
                    var untouched = (long)command.ExecuteScalar()!;
                    return affected + "/" + untouched;
                }
            }
            """.Replace("STATEMENT", statement))!;

        // The seed has three posts with Views 7, 3 and 1; a delete removes rows and an
        // update sets Views to 0, so "untouched" counts the rows the statement missed.
        Assert.Equal($"{expectedAffected}/{expectedUntouched}", result);
    }
}
