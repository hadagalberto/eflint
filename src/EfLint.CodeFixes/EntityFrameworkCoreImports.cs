using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EfLint.CodeFixes;

/// <summary>
/// Adds <c>using Microsoft.EntityFrameworkCore;</c> when a code fix introduces an EF Core
/// extension method (<c>ToListAsync</c>, <c>AsNoTracking</c>, <c>AsSplitQuery</c>, ...)
/// into a file that does not import that namespace. Repository classes frequently only
/// have <c>System.Linq</c> in scope through implicit usings, and without the import the
/// fixed code does not compile (CS1061).
/// </summary>
internal static class EntityFrameworkCoreImports
{
    public const string Namespace = "Microsoft.EntityFrameworkCore";

    /// <summary>Marks the node whose binding decides whether the import is needed.</summary>
    public static readonly SyntaxAnnotation BindingCheck = new("EfLint.EntityFrameworkCoreImports.BindingCheck");

    /// <summary>
    /// Replaces the root of <paramref name="document"/> with <paramref name="newRoot"/> and
    /// then applies <see cref="AddImportIfUnboundAsync"/>.
    /// </summary>
    public static Task<Document> WithRootAndImportAsync(
        Document document,
        SyntaxNode newRoot,
        CancellationToken cancellationToken) =>
        AddImportIfUnboundAsync(document.WithSyntaxRoot(newRoot), cancellationToken);

    /// <summary>
    /// Adds the using directive when a node annotated with <see cref="BindingCheck"/> does
    /// not bind and the file does not import the namespace yet.
    /// </summary>
    public static async Task<Document> AddImportIfUnboundAsync(Document document, CancellationToken cancellationToken)
    {
        // Take the nodes from the document's own tree so its semantic model can bind them.
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is not CompilationUnitSyntax compilationUnit || HasUsingDirective(compilationUnit))
        {
            return document;
        }

        var annotated = compilationUnit.GetAnnotatedNodes(BindingCheck).ToList();
        if (annotated.Count == 0)
        {
            return document;
        }

        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (model is null || annotated.All(node => model.GetSymbolInfo(node, cancellationToken).Symbol is not null))
        {
            return document;
        }

        return document.WithSyntaxRoot(AddUsing(compilationUnit, GetNewLine(document, compilationUnit)));
    }

    /// <summary>Adds the using directive when the file does not have it yet, whether or not it is needed.</summary>
    public static async Task<Document> AddImportIfMissingAsync(Document document, CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        return root is CompilationUnitSyntax compilationUnit && !HasUsingDirective(compilationUnit)
            ? document.WithSyntaxRoot(AddUsing(compilationUnit, GetNewLine(document, compilationUnit)))
            : document;
    }

    /// <summary>True when the file already has a <c>using Microsoft.EntityFrameworkCore;</c>.</summary>
    public static bool HasUsingDirective(CompilationUnitSyntax root)
    {
        foreach (var directive in root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                     .OfType<UsingDirectiveSyntax>())
        {
            if (directive.Alias is not null || !directive.StaticKeyword.IsKind(SyntaxKind.None))
            {
                continue;
            }

            var name = directive.Name?.ToString();
            if (name == Namespace || name == "global::" + Namespace)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Appends the using directive to the file-level usings, keeping the document's newline.</summary>
    public static CompilationUnitSyntax AddUsing(CompilationUnitSyntax root, string newLine)
    {
        var directive = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(Namespace))
            .WithTrailingTrivia(SyntaxFactory.EndOfLine(newLine));

        if (root.Usings.Count > 0)
        {
            return root.AddUsings(directive);
        }

        // No usings yet: keep any file header (comments, #nullable) above the new using and
        // separate the using from the first member with a blank line.
        var firstToken = root.GetFirstToken(includeZeroWidth: true);
        var header = firstToken.LeadingTrivia;
        var stripped = root.ReplaceToken(firstToken, firstToken.WithLeadingTrivia());
        directive = directive
            .WithLeadingTrivia(header)
            .WithTrailingTrivia(SyntaxFactory.EndOfLine(newLine), SyntaxFactory.EndOfLine(newLine));
        return stripped.AddUsings(directive);
    }

    /// <summary>
    /// The newline the document already uses. ElasticLineFeed always materializes as LF,
    /// which would corrupt CRLF documents.
    /// </summary>
    public static string GetNewLine(Document document, SyntaxNode root)
    {
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
        {
            if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
            {
                return trivia.ToString();
            }
        }

        return document.Project.Solution.Options
            .GetOption(Microsoft.CodeAnalysis.Formatting.FormattingOptions.NewLine, LanguageNames.CSharp)
            ?? "\n";
    }
}
