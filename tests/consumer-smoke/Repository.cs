// Consumer smoke test (P3-12): a repository file that, like most repository classes in a
// console or web project, gets System.Linq from implicit usings and does not import
// Microsoft.EntityFrameworkCore. The EFL2001 fix introduces CountAsync, an EF Core
// extension method, so the fixed file only compiles if the fix adds the EF Core using (P1-3).
namespace EfLint.Sample;

public sealed class Repository
{
    public async Task<int> CountBlogsAsync(BlogContext context)
    {
        await Task.Yield();
        return context.Blogs.Count(blog => blog.Id > 0);
    }
}
