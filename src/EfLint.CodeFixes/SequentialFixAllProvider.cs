using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;

namespace EfLint.CodeFixes;

/// <summary>
/// Fix All for code fixes that may also add <c>using Microsoft.EntityFrameworkCore;</c>.
/// <para>
/// The well-known batch fixer computes every fix against the original document and merges
/// the text changes. When several fixes each insert the same using directive, their edits
/// overlap and the batch fixer drops some of them, so a single Fix All (or one
/// <c>dotnet format</c> pass) leaves diagnostics behind. This provider applies the fixes one
/// after another on the evolving document, re-locating each diagnostic through syntax
/// node tracking, and adds the import once at the end.
/// </para>
/// </summary>
internal static class SequentialFixAllProvider
{
    public static FixAllProvider Create(
        Func<Document, Diagnostic, CancellationToken, Task<Document>> fixWithoutImport,
        Func<Document, CancellationToken, Task<Document>> addImportIfNeeded)
    {
        return FixAllProvider.Create(
            async (context, document, diagnostics) =>
                await FixDocumentAsync(document, diagnostics, fixWithoutImport, addImportIfNeeded, context.CancellationToken)
                    .ConfigureAwait(false));
    }

    private static async Task<Document> FixDocumentAsync(
        Document document,
        ImmutableArray<Diagnostic> diagnostics,
        Func<Document, Diagnostic, CancellationToken, Task<Document>> fixWithoutImport,
        Func<Document, CancellationToken, Task<Document>> addImportIfNeeded,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || diagnostics.IsEmpty)
        {
            return document;
        }

        var targets = new List<(SyntaxNode Node, Diagnostic Diagnostic)>();
        foreach (var diagnostic in diagnostics.OrderBy(d => d.Location.SourceSpan.Start))
        {
            if (diagnostic.Location.SourceTree != root.SyntaxTree)
            {
                continue;
            }

            targets.Add((root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true), diagnostic));
        }

        var current = document.WithSyntaxRoot(root.TrackNodes(targets.Select(target => target.Node)));
        foreach (var (node, diagnostic) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentRoot = await current.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var currentNode = currentRoot?.GetCurrentNode(node);
            if (currentRoot is null || currentNode is null)
            {
                // An earlier fix rewrote this node; leave the diagnostic for the next pass.
                continue;
            }

            var relocated = Diagnostic.Create(
                diagnostic.Descriptor,
                Location.Create(currentRoot.SyntaxTree, currentNode.Span),
                diagnostic.Properties);
            current = await fixWithoutImport(current, relocated, cancellationToken).ConfigureAwait(false);
        }

        return await addImportIfNeeded(current, cancellationToken).ConfigureAwait(false);
    }
}
