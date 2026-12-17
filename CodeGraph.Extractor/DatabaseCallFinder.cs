using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeGraph.Extractor;

/// <summary>
/// Finds reads of string constants of any static class named StoredProcedures.
/// A plain string literal is not a procedure call.
/// </summary>
public static class DatabaseCallFinder
{
    public const string TypeName = "StoredProcedures";

    public static bool IsStoredProcedureConstant(IFieldSymbol field)
    {
        if (!field.HasConstantValue || field.ConstantValue is not string text || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string? display = field.ContainingType?.Name;
        return string.Equals(display, TypeName, StringComparison.Ordinal);
    }

    public static IEnumerable<string> Read(SemanticModel model, SyntaxNode body, CancellationToken cancellationToken)
    {
        foreach (SyntaxNode node in body.DescendantNodesAndSelf())
        {
            if (node is not MemberAccessExpressionSyntax and not IdentifierNameSyntax)
            {
                continue;
            }

            if (model.GetSymbolInfo(node, cancellationToken).Symbol is IFieldSymbol field
                && IsStoredProcedureConstant(field)
                && field.ConstantValue is string name)
            {
                yield return name;
            }
        }
    }

    /// <summary>
    /// Compiles one snippet and returns the procedure names it reads. Used by tests.
    /// </summary>
    public static IReadOnlyList<string> FindInSource(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        string runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? string.Empty;
        IEnumerable<MetadataReference> references = Directory
            .EnumerateFiles(runtimeDirectory, "*.dll")
            .Where(path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Private.CoreLib.dll")
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path));
        CSharpCompilation compilation = CSharpCompilation.Create
        (
            "stored-procedure-scan",
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        SemanticModel model = compilation.GetSemanticModel(tree);
        return Read(model, tree.GetRoot(), CancellationToken.None)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
