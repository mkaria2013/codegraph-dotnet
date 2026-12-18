using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeGraph.Extractor;

/// <summary>One procedure name that a member passes to a database call.</summary>
/// <param name="Name">The name. It holds a marker (see <see cref="ProcedureCallContext.Marker"/>) when a generic type argument is still open.</param>
/// <param name="Strong">True when the call also names CommandType.StoredProcedure. A weak name counts only when a .sql file defines it.</param>
public sealed record ProcedureCall(string Name, bool Strong);

/// <summary>Shared state of one extraction run for procedure call detection.</summary>
public sealed class ProcedureCallContext
{
    public const char MarkerChar = '\u0001';

    /// <summary>Generic base types whose type arguments fill a marker, by display name.</summary>
    public Dictionary<string, INamedTypeSymbol> Owners { get; } = new(StringComparer.Ordinal);

    /// <summary>Count of procedure-name expressions that were passed with CommandType.StoredProcedure and could not be resolved.</summary>
    public int Unresolved { get; set; }

    public Dictionary<string, List<string>> DerivedCache { get; } = new(StringComparer.Ordinal);

    /// <summary>One example of an unresolved expression per file, for the log.</summary>
    public List<string> UnresolvedExamples { get; } = [];

    public string Marker(INamedTypeSymbol owner, int index)
    {
        string key = owner.OriginalDefinition.ToDisplayString();
        Owners.TryAdd(key, owner.OriginalDefinition);
        return $"{MarkerChar}{key}|{index}{MarkerChar}";
    }
}

/// <summary>
/// Finds string procedure names in Dapper-style calls (Query*, Execute*), in SqlCommand constructors and in CommandText assignments.
/// A name is found when it is a constant, an interpolation of constants, or an interpolation whose parts come from a property
/// with a constant value or from typeof(T).Name of a generic base class.
/// </summary>
public static class ProcedureCallFinder
{
    private const int MaxVariants = 64;

    public static IEnumerable<ProcedureCall> Read
    (
        SemanticModel model,
        SyntaxNode body,
        ProcedureCallContext context,
        CancellationToken cancellationToken
    )
    {
        bool hasStoredProcedure = false;
        List<SyntaxNode> candidates = [];
        foreach (SyntaxNode node in body.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case MemberAccessExpressionSyntax { Name.Identifier.Text: "StoredProcedure" } access
                    when access.Expression.ToString().EndsWith("CommandType", StringComparison.Ordinal):
                    hasStoredProcedure = true;
                    break;
                case InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
                    or AssignmentExpressionSyntax:
                    candidates.Add(node);
                    break;
            }
        }

        if (candidates.Count == 0)
        {
            yield break;
        }

        INamedTypeSymbol? contextType = model.GetEnclosingSymbol(body.SpanStart, cancellationToken)?.ContainingType;
        foreach (SyntaxNode node in candidates)
        {
            (ExpressionSyntax? expression, bool strong) = Pick(model, node, hasStoredProcedure, cancellationToken);
            if (expression is null)
            {
                continue;
            }

            List<string>? names = Resolve(model, expression, contextType, context, 0, cancellationToken);
            if (names is null || names.Count == 0)
            {
                if (strong && IsStringTyped(model, expression, cancellationToken))
                {
                    context.Unresolved++;
                    if (context.UnresolvedExamples.Count < 5)
                    {
                        context.UnresolvedExamples.Add(expression.ToString());
                    }
                }

                continue;
            }

            foreach (string name in names.Distinct(StringComparer.Ordinal))
            {
                if (name.Contains(ProcedureCallContext.MarkerChar) || SqlCatalog.NormalizeName(name) is not null)
                {
                    yield return new ProcedureCall(name, strong);
                }
            }
        }
    }

    /// <summary>Compiles one snippet and returns "Type.Method|name|strong" lines for every procedure call. Used by tests.</summary>
    public static IReadOnlyList<string> FindInSource(string source, SqlCatalog? catalog = null)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        string[] paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        CSharpCompilation compilation = CSharpCompilation.Create
        (
            "proc-scan",
            [tree],
            paths.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        SemanticModel model = compilation.GetSemanticModel(tree);
        ProcedureCallContext context = new();
        List<(string Method, ProcedureCall Call)> found = [];
        foreach (BaseMethodDeclarationSyntax method in tree.GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
        {
            SyntaxNode? body = (SyntaxNode?)method.Body ?? (method as MethodDeclarationSyntax)?.ExpressionBody;
            if (body is null || model.GetDeclaredSymbol(method) is not IMethodSymbol symbol)
            {
                continue;
            }

            foreach (ProcedureCall call in Read(model, body, context, CancellationToken.None))
            {
                found.Add(($"{symbol.ContainingType.Name}.{symbol.Name}", call));
            }
        }

        List<string> lines = [];
        foreach ((string method, ProcedureCall call) in found)
        {
            foreach (string name in Expand(call.Name, context, [compilation]))
            {
                string? known = catalog?.ResolveProcedure(name);
                string? shown = known ?? (call.Strong ? SqlCatalog.NormalizeName(name) : null);
                if (shown is not null || catalog is null)
                {
                    lines.Add($"{method}|{shown ?? name}|{(call.Strong ? "strong" : "weak")}");
                }
            }
        }

        lines.Add("unresolved|" + context.Unresolved);
        return lines;
    }

    /// <summary>
    /// Replaces markers in a name by the type arguments of the types that derive from the marker owner.
    /// A name without a marker is returned as is.
    /// </summary>
    public static IEnumerable<string> Expand
    (
        string name,
        ProcedureCallContext context,
        IReadOnlyList<Compilation> compilations
    )
    {
        if (!name.Contains(ProcedureCallContext.MarkerChar))
        {
            yield return name;
            yield break;
        }

        string[] parts = name.Split(ProcedureCallContext.MarkerChar);
        List<StringBuilder> variants = [new StringBuilder()];
        for (int index = 0; index < parts.Length; index++)
        {
            if (index % 2 == 0)
            {
                foreach (StringBuilder variant in variants)
                {
                    variant.Append(parts[index]);
                }

                continue;
            }

            string[] key = parts[index].Split('|');
            if (key.Length != 2 || !context.Owners.TryGetValue(key[0], out INamedTypeSymbol? owner))
            {
                yield break;
            }

            List<string> values = DerivedArguments(owner, int.Parse(key[1], System.Globalization.CultureInfo.InvariantCulture), compilations, context);
            List<StringBuilder> next = [];
            foreach (StringBuilder variant in variants)
            {
                foreach (string value in values)
                {
                    next.Add(new StringBuilder(variant.ToString()).Append(value));
                    if (next.Count > 400)
                    {
                        break;
                    }
                }
            }

            variants = next;
        }

        foreach (StringBuilder variant in variants)
        {
            yield return variant.ToString();
        }
    }

    private static List<string> DerivedArguments(INamedTypeSymbol owner, int index, IReadOnlyList<Compilation> compilations, ProcedureCallContext context)
    {
        string key = owner.ToDisplayString() + "|" + index;
        if (context.DerivedCache.TryGetValue(key, out List<string>? cached))
        {
            return cached;
        }

        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (Compilation compilation in compilations)
        {
            Stack<INamespaceOrTypeSymbol> pending = new();
            pending.Push(compilation.Assembly.GlobalNamespace);
            while (pending.Count > 0)
            {
                INamespaceOrTypeSymbol current = pending.Pop();
                foreach (ISymbol member in current.GetMembers())
                {
                    if (member is INamespaceOrTypeSymbol child)
                    {
                        if (child is INamedTypeSymbol type)
                        {
                            for (INamedTypeSymbol? baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
                            {
                                if (SymbolEqualityComparer.Default.Equals(baseType.OriginalDefinition, owner.OriginalDefinition))
                                {
                                    if (index < baseType.TypeArguments.Length
                                        && baseType.TypeArguments[index] is { TypeKind: not TypeKind.TypeParameter } argument)
                                    {
                                        names.Add(argument.Name);
                                    }

                                    break;
                                }
                            }
                        }

                        pending.Push(child);
                    }
                }
            }
        }

        List<string> result = names.Order(StringComparer.Ordinal).ToList();
        context.DerivedCache[key] = result;
        return result;
    }

    private static (ExpressionSyntax? Expression, bool Strong) Pick
    (
        SemanticModel model,
        SyntaxNode node,
        bool bodyHasStoredProcedure,
        CancellationToken cancellationToken
    )
    {
        switch (node)
        {
            case InvocationExpressionSyntax invocation:
            {
                string name = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax access => access.Name.Identifier.Text,
                    IdentifierNameSyntax identifier => identifier.Identifier.Text,
                    GenericNameSyntax generic => generic.Identifier.Text,
                    _ => string.Empty
                };
                if (!name.StartsWith("Query", StringComparison.Ordinal) && !name.StartsWith("Execute", StringComparison.Ordinal))
                {
                    return (null, false);
                }

                bool strong = invocation.ArgumentList.Arguments.Any(argument => IsStoredProcedureType(argument.Expression));
                foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
                {
                    if (argument.NameColon is not null && argument.NameColon.Name.Identifier.Text is not ("sql" or "command" or "name" or "storedProcedure"))
                    {
                        continue;
                    }

                    if (IsStringTyped(model, argument.Expression, cancellationToken))
                    {
                        return (argument.Expression, strong);
                    }
                }

                return (null, false);
            }

            case ObjectCreationExpressionSyntax creation:
                return PickCommand(model, creation.Type.ToString(), creation.ArgumentList, bodyHasStoredProcedure, cancellationToken);
            case ImplicitObjectCreationExpressionSyntax implicitCreation:
                return model.GetTypeInfo(implicitCreation, cancellationToken).Type is { } type
                    ? PickCommand(model, type.Name, implicitCreation.ArgumentList, bodyHasStoredProcedure, cancellationToken)
                    : (null, false);
            case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.Text: "CommandText" } } assignment
                when bodyHasStoredProcedure:
                return (assignment.Right, true);
            default:
                return (null, false);
        }
    }

    private static (ExpressionSyntax? Expression, bool Strong) PickCommand
    (
        SemanticModel model,
        string typeName,
        ArgumentListSyntax? arguments,
        bool bodyHasStoredProcedure,
        CancellationToken cancellationToken
    )
    {
        if (!typeName.EndsWith("Command", StringComparison.Ordinal) || arguments is null || arguments.Arguments.Count == 0)
        {
            return (null, false);
        }

        ExpressionSyntax first = arguments.Arguments[0].Expression;
        return IsStringTyped(model, first, cancellationToken) ? (first, bodyHasStoredProcedure) : (null, false);
    }

    private static bool IsStoredProcedureType(ExpressionSyntax expression) =>
        expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "StoredProcedure" } access
        && access.Expression.ToString().EndsWith("CommandType", StringComparison.Ordinal);

    private static bool IsStringTyped(SemanticModel model, ExpressionSyntax expression, CancellationToken cancellationToken) =>
        model.GetTypeInfo(expression, cancellationToken).Type?.SpecialType == SpecialType.System_String
        || expression is InterpolatedStringExpressionSyntax;

    private static List<string>? Resolve
    (
        SemanticModel model,
        ExpressionSyntax expression,
        INamedTypeSymbol? contextType,
        ProcedureCallContext context,
        int depth,
        CancellationToken cancellationToken
    )
    {
        if (depth > 4)
        {
            return null;
        }

        Optional<object?> constant = model.GetConstantValue(expression, cancellationToken);
        if (constant.HasValue && constant.Value is string text)
        {
            return [text];
        }

        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Resolve(model, parenthesized.Expression, contextType, context, depth, cancellationToken);
            case InterpolatedStringExpressionSyntax interpolated:
            {
                List<string> variants = [string.Empty];
                foreach (InterpolatedStringContentSyntax part in interpolated.Contents)
                {
                    List<string>? values = part switch
                    {
                        InterpolatedStringTextSyntax literal => [literal.TextToken.ValueText],
                        InterpolationSyntax hole => Resolve(model, hole.Expression, contextType, context, depth + 1, cancellationToken),
                        _ => null
                    };
                    if (values is null || values.Count == 0)
                    {
                        return null;
                    }

                    variants = Cross(variants, values);
                }

                return variants;
            }

            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } add:
            {
                List<string>? left = Resolve(model, add.Left, contextType, context, depth + 1, cancellationToken);
                List<string>? right = Resolve(model, add.Right, contextType, context, depth + 1, cancellationToken);
                return left is null || right is null ? null : Cross(left, right);
            }

            case InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } nameOf
                when nameOf.ArgumentList.Arguments.Count == 1:
                return NameOfType(model, nameOf.ArgumentList.Arguments[0].Expression, contextType, context, cancellationToken);
            case MemberAccessExpressionSyntax { Name.Identifier.Text: "Name", Expression: TypeOfExpressionSyntax typeOf }:
                return NameOfTypeSymbol(model.GetTypeInfo(typeOf.Type, cancellationToken).Type, contextType, context);
        }

        ISymbol? symbol = model.GetSymbolInfo(expression, cancellationToken).Symbol;
        if (symbol is IPropertySymbol or IFieldSymbol)
        {
            foreach (SyntaxReference reference in symbol.DeclaringSyntaxReferences)
            {
                SyntaxNode declaration = reference.GetSyntax(cancellationToken);
                ExpressionSyntax? value = declaration switch
                {
                    PropertyDeclarationSyntax property => property.Initializer?.Value ?? property.ExpressionBody?.Expression,
                    VariableDeclaratorSyntax variable => variable.Initializer?.Value,
                    _ => null
                };
                if (value is null)
                {
                    continue;
                }

                if (value.SyntaxTree != expression.SyntaxTree && !model.Compilation.ContainsSyntaxTree(value.SyntaxTree))
                {
                    /* The member is declared in another project. Its tree is not in this compilation. */
                    return null;
                }

                SemanticModel valueModel = value.SyntaxTree == expression.SyntaxTree
                    ? model
                    : model.Compilation.GetSemanticModel(value.SyntaxTree);
                return Resolve(valueModel, value, contextType, context, depth + 1, cancellationToken);
            }
        }

        return null;
    }

    private static List<string>? NameOfType
    (
        SemanticModel model,
        ExpressionSyntax expression,
        INamedTypeSymbol? contextType,
        ProcedureCallContext context,
        CancellationToken cancellationToken
    )
    {
        ISymbol? symbol = model.GetSymbolInfo(expression, cancellationToken).Symbol;
        return symbol is ITypeSymbol type ? NameOfTypeSymbol(type, contextType, context) : null;
    }

    /// <summary>
    /// The name of a type. A type parameter of a generic base class gives the type argument of the context type,
    /// or a marker when the argument is still open.
    /// </summary>
    private static List<string>? NameOfTypeSymbol(ITypeSymbol? type, INamedTypeSymbol? contextType, ProcedureCallContext context)
    {
        if (type is null)
        {
            return null;
        }

        if (type is not ITypeParameterSymbol parameter)
        {
            return [type.Name];
        }

        if (parameter.ContainingSymbol is not INamedTypeSymbol owner)
        {
            return null;
        }

        int index = parameter.Ordinal;
        for (INamedTypeSymbol? current = contextType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, owner.OriginalDefinition))
            {
                if (index < current.TypeArguments.Length && current.TypeArguments[index] is { TypeKind: not TypeKind.TypeParameter } closed)
                {
                    return [closed.Name];
                }

                break;
            }
        }

        return [context.Marker(owner, index)];
    }

    private static List<string> Cross(List<string> left, List<string> right)
    {
        List<string> result = [];
        foreach (string first in left)
        {
            foreach (string second in right)
            {
                result.Add(first + second);
                if (result.Count >= MaxVariants)
                {
                    return result;
                }
            }
        }

        return result;
    }
}

/// <summary>Fills the markers of a name with the type arguments of one closed type.</summary>
public static class ProcedureNameClosing
{
    /// <summary>
    /// Replaces each marker by the name of the type argument that <paramref name="closedType"/> (or one of its base types) gives.
    /// Returns null when a marker has no concrete type argument there.
    /// </summary>
    public static string? Close(string name, ProcedureCallContext context, INamedTypeSymbol closedType)
    {
        if (!name.Contains(ProcedureCallContext.MarkerChar))
        {
            return name;
        }

        string[] parts = name.Split(ProcedureCallContext.MarkerChar);
        StringBuilder text = new();
        for (int index = 0; index < parts.Length; index++)
        {
            if (index % 2 == 0)
            {
                text.Append(parts[index]);
                continue;
            }

            string[] key = parts[index].Split('|');
            if (key.Length != 2 || !context.Owners.TryGetValue(key[0], out INamedTypeSymbol? owner))
            {
                return null;
            }

            int position = int.Parse(key[1], System.Globalization.CultureInfo.InvariantCulture);
            string? argument = null;
            for (INamedTypeSymbol? current = closedType; current is not null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, owner.OriginalDefinition))
                {
                    if (position < current.TypeArguments.Length && current.TypeArguments[position].TypeKind != TypeKind.TypeParameter)
                    {
                        argument = current.TypeArguments[position].Name;
                    }

                    break;
                }
            }

            if (argument is null)
            {
                return null;
            }

            text.Append(argument);
        }

        return text.ToString();
    }
}
