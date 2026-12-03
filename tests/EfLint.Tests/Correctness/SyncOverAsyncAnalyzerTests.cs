using System.Threading.Tasks;
using EfLint.Analyzers;
using EfLint.Tests.TestInfrastructure;
using Xunit;

namespace EfLint.Tests.Correctness;

public class SyncOverAsyncAnalyzerTests
{
    [Fact]
    public async Task ToList_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    var blogs = db.Blogs.{|EFL2001:ToList|}();
                }
            }
            """);
    }

    [Fact]
    public async Task Count_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task<int> M(BlogContext db)
                {
                    return db.Blogs.{|EFL2001:Count|}();
                }
            }
            """);
    }

    [Fact]
    public async Task First_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task<Blog> M(BlogContext db)
                {
                    return db.Blogs.{|EFL2001:First|}();
                }
            }
            """);
    }

    [Fact]
    public async Task Any_AfterWhere_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task<bool> M(BlogContext db)
                {
                    return db.Blogs.Where(b => b.Id > 0).{|EFL2001:Any|}();
                }
            }
            """);
    }

    [Fact]
    public async Task SaveChanges_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    db.Blogs.Add(new Blog());
                    db.{|EFL2001:SaveChanges|}();
                }
            }
            """);
    }

    [Fact]
    public async Task Find_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task<Blog> M(BlogContext db)
                {
                    return db.{|EFL2001:Find<Blog>|}(1);
                }
            }
            """);
    }

    [Fact]
    public async Task ToArray_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    var blogs = db.Blogs.{|EFL2001:ToArray|}();
                }
            }
            """);
    }

    [Fact]
    public async Task FirstOrDefault_AfterOrderBy_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task<Blog> M(BlogContext db)
                {
                    return db.Blogs.OrderBy(b => b.Id).{|EFL2001:FirstOrDefault|}();
                }
            }
            """);
    }

    // Hand-derived: DbSet<T>.Find is the synchronous lookup with an async equivalent,
    // just like DbContext.Find<T>. It must be diagnosed inside an async method.
    [Fact]
    public async Task FindOnDbSet_InAsyncMethod_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task<Blog> M(BlogContext db)
                {
                    return db.Blogs.{|EFL2001:Find|}(1);
                }
            }
            """);
    }

    [Fact]
    public async Task ToList_InSyncMethod_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    var blogs = db.Blogs.ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task ToListAsync_AlreadyUsed_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    var blogs = await db.Blogs.ToListAsync();
                }
            }
            """);
    }

    [Fact]
    public async Task ToList_OnInMemoryList_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M()
                {
                    var items = new List<Blog>();
                    var copy = items.ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task ToList_InNonAsyncLambda_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    var actions = new List<System.Action>();
                    actions.Add(() => { var blogs = db.Blogs.ToList(); });
                }
            }
            """);
    }

    [Fact]
    public async Task SaveChangesAsync_AlreadyUsed_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    await db.SaveChangesAsync();
                }
            }
            """);
    }

    [Fact]
    public async Task UserDefinedToList_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class FakeQuery
            {
                public object ToList() => new object();
            }

            public class Sample
            {
                public async Task M(FakeQuery query)
                {
                    var value = query.ToList();
                }
            }
            """);
    }

    [Fact]
    public async Task ToList_OnLinqToObjectsQueryable_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M()
                {
                    var blogs = new[] { new Blog() }.AsQueryable().ToList();
                }
            }
            """);
    }

    // P2-11: synchronous DatabaseFacade operations block a thread just like a sync
    // materializer. Instance methods (EnsureCreated, CanConnect) and the relational
    // extensions (ExecuteSqlRaw, Migrate, BeginTransaction) are both covered.
    [Fact]
    public async Task DatabaseFacadeExecuteSqlRaw_InAsync_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task<int> M(BlogContext db)
                {
                    return db.Database.{|EFL2001:ExecuteSqlRaw|}("DELETE FROM Blogs");
                }
            }
            """);
    }

    [Fact]
    public async Task EnsureCreated_InAsync_Reports()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    db.Database.{|EFL2001:EnsureCreated|}();
                }
            }
            """);
    }

    [Theory]
    [InlineData("db.Database.{|EFL2001:EnsureDeleted|}();")]
    [InlineData("db.Database.{|EFL2001:Migrate|}();")]
    [InlineData("var ok = db.Database.{|EFL2001:CanConnect|}();")]
    [InlineData("using var tx = db.Database.{|EFL2001:BeginTransaction|}();")]
    [InlineData("db.Database.{|EFL2001:CommitTransaction|}();")]
    [InlineData("db.Database.{|EFL2001:RollbackTransaction|}();")]
    [InlineData("var n = db.Database.{|EFL2001:ExecuteSql|}($\"DELETE FROM Blogs WHERE Id = {1}\");")]
    [InlineData("var n = db.Database.{|EFL2001:ExecuteSqlInterpolated|}($\"DELETE FROM Blogs WHERE Id = {1}\");")]
    [InlineData("var n = RelationalDatabaseFacadeExtensions.{|EFL2001:ExecuteSqlRaw|}(db.Database, \"DELETE FROM Blogs\");")]
    public async Task DatabaseFacadeSyncMethod_InAsync_Reports(string statement)
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>($$"""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    {{statement}}
                    await Task.Yield();
                }
            }
            """);
    }

    [Fact]
    public async Task DatabaseFacade_InSyncMethod_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public void M(BlogContext db)
                {
                    db.Database.EnsureCreated();
                    db.Database.ExecuteSqlRaw("DELETE FROM Blogs");
                    db.Database.Migrate();
                }
            }
            """);
    }

    [Fact]
    public async Task DatabaseFacadeAsyncMethods_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db, CancellationToken ct)
                {
                    await db.Database.EnsureCreatedAsync(ct);
                    await db.Database.ExecuteSqlRawAsync("DELETE FROM Blogs", ct);
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    var ok = await db.Database.CanConnectAsync(ct);
                }
            }
            """);
    }

    // Methods without an async twin (GetDbConnection, IsRelational) and same-named
    // methods on unrelated types are not reported.
    [Fact]
    public async Task DatabaseFacadeMethodsWithoutAsyncTwin_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Migrator
            {
                public void Migrate() { }
                public bool EnsureCreated() => true;
                public int ExecuteSqlRaw(string sql) => 0;
            }

            public class Sample
            {
                public async Task M(BlogContext db, Migrator migrator)
                {
                    var connection = db.Database.GetDbConnection();
                    var relational = db.Database.IsRelational();
                    var name = db.Database.ProviderName;
                    migrator.Migrate();
                    migrator.EnsureCreated();
                    migrator.ExecuteSqlRaw("x");
                    await Task.Yield();
                }
            }
            """);
    }

    [Fact]
    public async Task DatabaseFacade_InSyncLambdaInsideAsyncMethod_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    Action create = () => db.Database.EnsureCreated();
                    create();
                    await Task.Yield();
                }
            }
            """);
    }

    [Fact]
    public async Task DatabaseFacade_RuleDisabled_NoDiagnostic()
    {
        await EfLintTestResources.VerifyAnalyzerWithEditorConfigAsync<SyncOverAsyncAnalyzer>("""
            public class Sample
            {
                public async Task M(BlogContext db)
                {
                    db.Database.EnsureCreated();
                    await Task.Yield();
                }
            }
            """, "eflint.EFL2001.enabled = false");
    }
}
