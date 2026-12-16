using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using EfLint.Infrastructure;

namespace EfLint.CodeFixes.Security;

/// <summary>
/// Converts a raw SQL call whose SQL text is an interpolated string (or a
/// string concatenation) into the equivalent FormattableString overload.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(RawSqlToFormattableStringCodeFixProvider)), Shared]
public sealed class RawSqlToFormattableStringCodeFixProvider : CodeFixProvider
{
    private const string FixAllEquivalenceKey = "EFL3001.UseFormattableString";

    public override ImmutableArray<string> FixableDiagnosticIds =>
        ImmutableArray.Create(EfLintDiagnostics.RawSqlInjectionId);

    public override FixAllProvider GetFixAllProvider() => SequentialFixAllProvider.Create(
        FixDiagnosticWithoutImportAsync,
        EntityFrameworkCoreImports.AddImportIfMissingAsync);

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null || model is null)
        {
            return;
        }

        foreach (var diagnostic in context.Diagnostics)
        {
            var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            var invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
            if (invocation is null)
            {
                continue;
            }

            var sqlArgument = FindSqlArgument(invocation, diagnostic.Location.SourceSpan);
            if (sqlArgument is null
                || !TryGetMethodName(invocation.Expression, out var rawName)
                || !RawSqlMethodNames.TryGetSafeName(rawName, out var safeName)
                || safeName is null
                || !HasCompatibleArguments(invocation, model, context.CancellationToken)
                || !TryBuildFixedContents(sqlArgument.Expression, model, context.CancellationToken, out _))
            {
                continue;
            }

            var title = $"Use {safeName} with a FormattableString";
            context.RegisterCodeFix(
                CodeAction.Create(
                    title,
                    cancellationToken => FixAsync(context.Document, sqlArgument.SpanStart, safeName, cancellationToken),
                    equivalenceKey: FixAllEquivalenceKey),
                diagnostic);
        }
    }

    /// <summary>Fix All entry point: the same checks as <see cref="RegisterCodeFixesAsync"/>, no import.</summary>
    private static async Task<Document> FixDiagnosticWithoutImportAsync(
        Document document,
        Diagnostic diagnostic,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var invocation = root?.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true)
            .FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (invocation is null)
        {
            return document;
        }

        var sqlArgument = FindSqlArgument(invocation, diagnostic.Location.SourceSpan);
        if (sqlArgument is null
            || !TryGetMethodName(invocation.Expression, out var rawName)
            || !RawSqlMethodNames.TryGetSafeName(rawName, out var safeName)
            || safeName is null)
        {
            return document;
        }

        return await FixAsync(document, sqlArgument.SpanStart, safeName, cancellationToken, addImport: false)
            .ConfigureAwait(false);
    }

    private static async Task<Document> FixAsync(
        Document document,
        int sqlArgumentPosition,
        string safeName,
        CancellationToken cancellationToken,
        bool addImport = true)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || model is null)
        {
            return document;
        }

        var positionSpan = new TextSpan(sqlArgumentPosition, 0);
        var currentInvocation = root.FindNode(positionSpan).FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (currentInvocation is null)
        {
            return document;
        }

        var argument = FindSqlArgument(currentInvocation, positionSpan);
        if (argument is null)
        {
            return document;
        }

        if (!HasCompatibleArguments(currentInvocation, model, cancellationToken)
            || !TryBuildFixedContents(argument.Expression, model, cancellationToken, out var contents))
        {
            return document;
        }

        var newSql = SyntaxFactory.InterpolatedStringExpression(
                SyntaxFactory.Token(SyntaxKind.InterpolatedStringStartToken),
                contents,
                SyntaxFactory.Token(SyntaxKind.InterpolatedStringEndToken))
            .WithTriviaFrom(argument.Expression);
        var invocationWithSql = currentInvocation.ReplaceNode(argument.Expression, newSql);

        var methodExpression = Unparen(invocationWithSql.Expression);
        InvocationExpressionSyntax result;
        switch (methodExpression)
        {
            case MemberAccessExpressionSyntax memberAccess:
                SimpleNameSyntax newMemberName = memberAccess.Name is GenericNameSyntax genericMemberName
                    ? genericMemberName.WithIdentifier(
                        SyntaxFactory.Identifier(safeName).WithTriviaFrom(genericMemberName.Identifier))
                    : SyntaxFactory.IdentifierName(safeName).WithTriviaFrom(memberAccess.Name);
                result = invocationWithSql.ReplaceNode(memberAccess, memberAccess.WithName(newMemberName));
                break;

            case SimpleNameSyntax simpleName:
                SimpleNameSyntax newName = simpleName is GenericNameSyntax genericName
                    ? genericName.WithIdentifier(SyntaxFactory.Identifier(safeName).WithTriviaFrom(genericName.Identifier))
                    : SyntaxFactory.IdentifierName(safeName).WithTriviaFrom(simpleName);
                result = invocationWithSql.ReplaceNode(simpleName, newName);
                break;

            default:
                return document;
        }

        SyntaxNode newRoot = root.ReplaceNode(currentInvocation, result);
        if (addImport && newRoot is CompilationUnitSyntax compilationUnit && !EntityFrameworkCoreImports.HasUsingDirective(compilationUnit))
        {
            newRoot = EntityFrameworkCoreImports.AddUsing(
                compilationUnit,
                EntityFrameworkCoreImports.GetNewLine(document, root));
        }

        return document.WithSyntaxRoot(newRoot);
    }

    private static ArgumentSyntax? FindSqlArgument(InvocationExpressionSyntax invocation, TextSpan span)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (argument.Span.Contains(span))
            {
                return argument;
            }
        }

        return invocation.ArgumentList.Arguments.Count > 0 ? invocation.ArgumentList.Arguments[0] : null;
    }

    private static bool HasCompatibleArguments(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken cancellationToken)
    {
        if (model.GetOperation(invocation, cancellationToken) is not IInvocationOperation call)
        {
            return false;
        }

        foreach (var argument in call.Arguments)
        {
            if (argument.Parameter?.Name == "parameters"
                && argument is not { IsImplicit: true, Value: IArrayCreationOperation { Initializer.ElementValues.Length: 0 } })
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryBuildFixedContents(
        ExpressionSyntax expression,
        SemanticModel model,
        CancellationToken cancellationToken,
        out SyntaxList<InterpolatedStringContentSyntax> contents)
    {
        contents = default;
        var segments = new List<SqlSegment>();
        var unwrapped = Unparen(expression);

        if (unwrapped is InterpolatedStringExpressionSyntax interpolated)
        {
            foreach (var content in interpolated.Contents)
            {
                switch (content)
                {
                    case InterpolatedStringTextSyntax text:
                        segments.Add(SqlSegment.ForText(text.TextToken.ValueText ?? string.Empty, text));
                        break;
                    case InterpolationSyntax { AlignmentClause: null, FormatClause: null } hole:
                        segments.Add(SqlSegment.ForHole(hole));
                        break;
                    default:
                        return false;
                }
            }
        }
        else if (IsStringConcatenation(unwrapped))
        {
            var parts = new List<ExpressionSyntax>();
            FlattenConcatenation(unwrapped, parts, model, cancellationToken);
            foreach (var part in parts)
            {
                if (part is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                {
                    segments.Add(SqlSegment.ForText(literal.Token.ValueText ?? string.Empty, literal));
                }
                else
                {
                    segments.Add(SqlSegment.ForHole(part.WithoutTrivia()));
                }
            }
        }
        else
        {
            return false;
        }

        if (!TryPlanQuoteRemoval(segments))
        {
            return false;
        }

        var result = new List<InterpolatedStringContentSyntax>(segments.Count);
        foreach (var segment in segments)
        {
            if (segment.IsHole)
            {
                result.Add(segment.Source is InterpolationSyntax interpolation
                    ? interpolation
                    : SyntaxFactory.Interpolation((ExpressionSyntax)segment.Source));
                continue;
            }

            var value = segment.Text;
            if (segment.TrimStart && value.Length > 0)
            {
                value = value.Substring(1);
            }

            if (segment.TrimEnd && value.Length > 0)
            {
                value = value.Substring(0, value.Length - 1);
            }

            if (value.Length == 0)
            {
                continue;
            }

            var escaped = EscapeInterpolatedText(value);
            var token = SyntaxFactory.Token(
                SyntaxTriviaList.Empty,
                SyntaxKind.InterpolatedStringTextToken,
                escaped,
                value,
                SyntaxTriviaList.Empty);
            result.Add(SyntaxFactory.InterpolatedStringText(token));
        }

        contents = SyntaxFactory.List(result);
        return true;
    }

    /// <summary>
    /// Classifies every hole with <see cref="SqlHoleClassifier"/>. The fix is offered only
    /// when every hole is in a proven value position (after a comparison operator or
    /// <c>LIKE</c>, a <c>BETWEEN</c> bound, <c>LIMIT</c>/<c>OFFSET</c>, one item of a
    /// multi-item list), or every hole is exactly wrapped by one quote pair (those quotes
    /// are then removed). A hole inside a longer literal, in an identifier position, in a
    /// comment or in any position not proven to hold a value (<c>WHERE {column} = 7</c>,
    /// <c>IN ({list})</c>) could change the query as a parameter, so the diagnostic stays
    /// and no fix is registered.
    /// </summary>
    private static bool TryPlanQuoteRemoval(List<SqlSegment> segments)
    {
        var parts = new List<string?>(segments.Count);
        foreach (var segment in segments)
        {
            parts.Add(segment.IsHole ? null : segment.Text);
        }

        var kinds = SqlHoleClassifier.Classify(parts);
        var quotedCount = 0;
        var unquotedCount = 0;
        var holeIndex = 0;

        for (var i = 0; i < segments.Count; i++)
        {
            if (!segments[i].IsHole)
            {
                continue;
            }

            switch (kinds[holeIndex++])
            {
                case SqlHoleKind.Value:
                    unquotedCount++;
                    break;

                case SqlHoleKind.QuotedValue:
                    var before = FindAdjacentText(segments, i, step: -1);
                    var after = FindAdjacentText(segments, i, step: 1);
                    if (before is null || after is null)
                    {
                        return false;
                    }

                    before.TrimEnd = true;
                    after.TrimStart = true;
                    quotedCount++;
                    break;

                default:
                    return false;
            }
        }

        // Quoting one hole but not another has no single correct transformation.
        return quotedCount == 0 || unquotedCount == 0;
    }

    /// <summary>The nearest non-empty text segment next to a hole, or null if a hole comes first.</summary>
    private static SqlSegment? FindAdjacentText(List<SqlSegment> segments, int holeIndex, int step)
    {
        for (var i = holeIndex + step; i >= 0 && i < segments.Count; i += step)
        {
            if (segments[i].IsHole)
            {
                return null;
            }

            if (segments[i].Text.Length > 0)
            {
                return segments[i];
            }
        }

        return null;
    }

    private static string EscapeInterpolatedText(string value)
    {
        if (value.Length == 0)
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '{': builder.Append("{{"); break;
                case '}': builder.Append("}}"); break;
                case '\r': builder.Append("\\r"); break;
                case '\n': builder.Append("\\n"); break;
                case '\t': builder.Append("\\t"); break;
                case '\0': builder.Append("\\0"); break;
                default: builder.Append(c); break;
            }
        }

        return builder.ToString();
    }

    private sealed class SqlSegment
    {
        private SqlSegment(bool isHole, string text, SyntaxNode source)
        {
            IsHole = isHole;
            Text = text;
            Source = source;
        }

        public bool IsHole { get; }
        public string Text { get; }
        public SyntaxNode Source { get; }
        public bool TrimStart { get; set; }
        public bool TrimEnd { get; set; }

        public static SqlSegment ForText(string text, SyntaxNode source) => new(false, text, source);
        public static SqlSegment ForHole(SyntaxNode source) => new(true, string.Empty, source);
    }

    private static void FlattenConcatenation(ExpressionSyntax expression, List<ExpressionSyntax> parts,
        SemanticModel model, CancellationToken cancellationToken)
    {
        var pending = new Stack<ExpressionSyntax>();
        pending.Push(expression);
        while (pending.Count > 0)
        {
            var current = Unparen(pending.Pop());
            if (current is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression)
                && model.GetOperation(binary, cancellationToken) is IBinaryOperation { OperatorMethod: null, Type.SpecialType: SpecialType.System_String })
            {
                pending.Push(binary.Right);
                pending.Push(binary.Left);
            }
            else
            {
                parts.Add(current);
            }
        }
    }

    private static bool IsStringConcatenation(ExpressionSyntax expression)
    {
        var unwrapped = Unparen(expression);
        return unwrapped is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression);
    }

    private static ExpressionSyntax Unparen(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }

    private static bool TryGetMethodName(ExpressionSyntax expression, out string methodName)
    {
        switch (Unparen(expression))
        {
            case MemberAccessExpressionSyntax memberAccess:
                methodName = memberAccess.Name.Identifier.ValueText;
                return methodName.Length > 0;

            case SimpleNameSyntax simpleName:
                methodName = simpleName.Identifier.ValueText;
                return methodName.Length > 0;

            default:
                methodName = string.Empty;
                return false;
        }
    }
}
