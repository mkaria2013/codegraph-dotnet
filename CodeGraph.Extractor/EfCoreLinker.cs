using System.Security.Cryptography;
using System.Text;
using CodeGraph.Shared;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeGraph.Extractor;

/// <summary>
/// One database table found through a DbSet property of an Entity Framework Core DbContext.
/// </summary>
internal sealed record EfTable(string Name, INamedTypeSymbol Entity, string FilePath, int Line);

/// <summary>
/// Entity-to-table map for a solution. Filled once per compilation, then used for every member body.
/// </summary>
public sealed class EfModel
{
    private readonly Dictionary<string, EfTable> _sets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _attributeNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _fluentNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dbSetNames = new(StringComparer.Ordinal);

    public bool HasTables => _sets.Count > 0;

    internal static string Key(ITypeSymbol type) => type.OriginalDefinition.ToDisplayString();

    internal void AddSet(string propertyName, INamedTypeSymbol entity, string filePath, int line)
    {
        _sets.TryAdd(Key(entity), new EfTable(propertyName, entity, filePath, line));
        _dbSetNames.Add(propertyName);
    }

    /// <summary>
    /// Adds a table for an entity that a repository or a LinqToDB table uses, when no DbSet gives it a table.
    /// The table is named after the entity. A Table attribute name wins.
    /// </summary>
    internal void EnsureRepositoryEntity(INamedTypeSymbol entity)
    {
        string key = Key(entity);
        if (_sets.ContainsKey(key))
        {
            return;
        }

        Location? location = entity.Locations.FirstOrDefault(item => item.IsInSource);
        FileLinePositionSpan span = location?.GetLineSpan() ?? default;
        _sets.TryAdd(key, new EfTable(entity.Name, entity, span.Path ?? string.Empty, span.StartLinePosition.Line + 1));
        EfCoreLinker.AddAttributeName(this, entity);
    }

    internal bool HasDbSets => _dbSetNames.Count > 0;

    internal void AddAttributeName(INamedTypeSymbol entity, string name) =>
        _attributeNames.TryAdd(Key(entity), name);

    internal void AddFluentName(INamedTypeSymbol entity, string name) =>
        _fluentNames.TryAdd(Key(entity), name);

    internal string? TableNameOf(ITypeSymbol? type)
    {
        if (type is null || type is ITypeParameterSymbol)
        {
            return null;
        }

        string key = Key(type);
        if (!_sets.TryGetValue(key, out EfTable? set))
        {
            return null;
        }

        if (_fluentNames.TryGetValue(key, out string? fluent))
        {
            return fluent;
        }

        return _attributeNames.TryGetValue(key, out string? attribute) ? attribute : set.Name;
    }

    /// <summary>
    /// Every name that points to a table: DbSet property, entity class, Table attribute name and fluent ToTable name.
    /// </summary>
    internal IEnumerable<(string TableId, string Alias)> Aliases()
    {
        foreach ((string key, EfTable set) in _sets.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string id = TableId(TableNameOf(set.Entity) ?? set.Name);
            yield return (id, set.Name);
            yield return (id, set.Entity.Name);
            if (_fluentNames.TryGetValue(key, out string? fluent))
            {
                yield return (id, fluent);
            }

            if (_attributeNames.TryGetValue(key, out string? attribute))
            {
                yield return (id, attribute);
            }
        }
    }

    public static string TableId(string name) => "table:" + name;

    /// <summary>
    /// Builds one Table node per table name, and a references edge from each entity type to its table.
    /// </summary>
    internal (List<CodeNode> Nodes, List<CodeEdge> Edges) Build()
    {
        List<CodeNode> nodes = [];
        List<CodeEdge> edges = [];
        HashSet<string> done = new(StringComparer.Ordinal);
        DateTime now = DateTime.UtcNow;
        foreach ((string key, EfTable set) in _sets.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string name = TableNameOf(set.Entity) ?? set.Name;
            string id = TableId(name);
            if (done.Add(id))
            {
                nodes.Add
                (
                    new CodeNode
                    (
                        MethodId: id,
                        Name: name,
                        ClassName: set.Entity.Name,
                        Namespace: string.Empty,
                        Layer: "Table",
                        FilePath: set.FilePath,
                        LineStart: set.Line,
                        LineEnd: set.Line,
                        Summary: $"Table {name} (entity {set.Entity.Name})",
                        BodyHash: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))),
                        LastSeen: now,
                        Active: true,
                        MemberKind: "Table"
                    )
                );
            }

            edges.Add(new CodeEdge(RoslynGraphExtractor.GetTypeId(set.Entity), id, "references"));
        }

        return (nodes, edges);
    }
}

/// <summary>
/// Links members to database tables through Entity Framework Core.
/// Uses type shapes and method name prefixes only. It does not use product names.
/// </summary>
public static class EfCoreLinker
{
    private const string EfNamespace = "Microsoft.EntityFrameworkCore";

    private static readonly HashSet<string> WriteNames = new(StringComparer.Ordinal)
    {
        "Add", "AddAsync", "AddRange", "AddRangeAsync", "Update", "UpdateRange", "Remove", "RemoveRange",
        "Attach", "AttachRange", "ExecuteDelete", "ExecuteDeleteAsync", "ExecuteUpdate", "ExecuteUpdateAsync",
        "Insert", "InsertAsync", "InsertOrReplace", "InsertOrReplaceAsync", "InsertWithIdentity", "InsertWithIdentityAsync",
        "Delete", "DeleteAsync", "Truncate", "TruncateAsync"
    };

    private static readonly string[] RepositoryWritePrefixes =
        ["Add", "Update", "Delete", "Remove", "SaveChanges", "Insert", "BulkInsert", "BulkDelete", "BulkUpdate", "Truncate", "Merge", "Upsert"];

    private static readonly string[] RepositoryReadPrefixes =
        ["Get", "List", "First", "Single", "Count", "Any", "Find", "Load", "Select", "Query", "Exists"];

    /// <summary>
    /// Finds DbContext classes in one compilation and adds their DbSet entities and table names to the model.
    /// </summary>
    public static void CollectTables(Compilation compilation, EfModel model, CancellationToken cancellationToken)
    {
        List<(INamedTypeSymbol Entity, string Name)> fluent = [];
        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            SemanticModel semantic = compilation.GetSemanticModel(tree);
            SyntaxNode root = tree.GetRoot(cancellationToken);
            foreach (SyntaxNode node in root.DescendantNodes())
            {
                if (node is ClassDeclarationSyntax declaration
                    && semantic.GetDeclaredSymbol(declaration, cancellationToken) is INamedTypeSymbol type
                    && IsDbContext(type))
                {
                    foreach (IPropertySymbol property in type.GetMembers().OfType<IPropertySymbol>())
                    {
                        if (TryGetDbSetEntity(property.Type, out INamedTypeSymbol? entity))
                        {
                            Location? location = property.Locations.FirstOrDefault(item => item.IsInSource);
                            FileLinePositionSpan span = location?.GetLineSpan() ?? default;
                            model.AddSet
                            (
                                property.Name,
                                entity,
                                span.Path ?? string.Empty,
                                span.StartLinePosition.Line + 1
                            );
                            AddAttributeName(model, entity);
                        }
                    }
                }
                else if (node is InvocationExpressionSyntax invocation
                    && invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "ToTable" }
                    && invocation.ArgumentList.Arguments.Count > 0
                    && semantic.GetConstantValue(invocation.ArgumentList.Arguments[0].Expression, cancellationToken)
                        is { HasValue: true, Value: string tableName }
                    && !string.IsNullOrWhiteSpace(tableName))
                {
                    INamedTypeSymbol? entity = FindConfiguredEntity(semantic, invocation, cancellationToken);
                    if (entity is not null)
                    {
                        fluent.Add((entity, tableName));
                    }
                }
            }
        }

        foreach ((INamedTypeSymbol entity, string name) in fluent)
        {
            model.AddFluentName(entity, name);
        }
    }

    /// <summary>
    /// Returns the tables that a member body reads or writes, as (tableId, "reads" or "writes").
    /// </summary>
    public static IEnumerable<(string TableId, string Access)> FindAccesses
    (
        SemanticModel semantic,
        SyntaxNode body,
        EfModel model,
        CancellationToken cancellationToken
    )
    {
        HashSet<(string, string)> seen = [];
        List<(string, string)> found = [];
        bool dbSets = model.HasDbSets;
        foreach (SyntaxNode node in body.DescendantNodesAndSelf())
        {
            if (node is SimpleNameSyntax name
                && (dbSets || name.Identifier.Text.StartsWith("Table", StringComparison.Ordinal))
                && semantic.GetSymbolInfo(name, cancellationToken).Symbol is IPropertySymbol property)
            {
                if (TryGetDbSetEntity(property.Type, out INamedTypeSymbol? setEntity))
                {
                    SyntaxNode expression = name.Parent is MemberAccessExpressionSyntax access && access.Name == name
                        ? access
                        : name;
                    AddAccess(model, setEntity, ClassifyDbSetUse(expression), seen, found);
                }
                else if (name.Identifier.Text.StartsWith("Table", StringComparison.Ordinal)
                    && FindGenericWithEntity(property.ContainingType, model) is { } tableRepository)
                {
                    model.EnsureRepositoryEntity((INamedTypeSymbol)tableRepository.TypeArguments[0]);
                    AddAccess(model, tableRepository.TypeArguments[0], "reads", seen, found);
                }
            }
            else if (node is InvocationExpressionSyntax invocation
                && semantic.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol method)
            {
                if (method.Name == "Set"
                    && method.TypeArguments.Length == 1
                    && method.ContainingType is not null
                    && IsDbContext(method.ContainingType))
                {
                    AddAccess(model, method.TypeArguments[0], ClassifyDbSetUse(invocation), seen, found);
                }
                else if (method.ContainingType is not null
                    && IsDbContext(method.ContainingType)
                    && WriteNames.Contains(method.Name))
                {
                    ITypeSymbol? entity = method.TypeArguments.FirstOrDefault(argument => model.TableNameOf(argument) is not null)
                        ?? invocation.ArgumentList.Arguments
                            .Select(argument => UnwrapEntity(semantic.GetTypeInfo(argument.Expression, cancellationToken).Type))
                            .FirstOrDefault(type => model.TableNameOf(type) is not null);
                    AddAccess(model, entity, "writes", seen, found);
                }
                else if (method.Name == "GetTable"
                    && method.TypeArguments.Length == 1
                    && method.TypeArguments[0] is INamedTypeSymbol tableEntity
                    && IsSourceEntity(tableEntity)
                    && (method.ContainingType?.ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith("LinqToDB", StringComparison.Ordinal))
                {
                    model.EnsureRepositoryEntity(tableEntity);
                    AddAccess(model, tableEntity, ClassifyTableChain(invocation), seen, found);
                }
                else
                {
                    AddRepositoryAccess(semantic, invocation, method, model, seen, found, cancellationToken);
                }
            }
        }

        foreach ((string, string) item in found)
        {
            yield return item;
        }
    }

    /// <summary>
    /// Compiles one snippet and returns "Type.Method|table:Name|reads" lines. Used by tests.
    /// </summary>
    public static (IReadOnlyList<string> Tables, IReadOnlyList<string> Accesses) FindInSource(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        string[] paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        CSharpCompilation compilation = CSharpCompilation.Create
        (
            "ef-scan",
            [tree],
            paths.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        EfModel model = new();
        CollectTables(compilation, model, CancellationToken.None);
        SemanticModel semantic = compilation.GetSemanticModel(tree);
        List<string> accesses = [];
        foreach (BaseMethodDeclarationSyntax method in tree.GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
        {
            SyntaxNode? body = (SyntaxNode?)method.Body ?? (method as MethodDeclarationSyntax)?.ExpressionBody;
            if (body is null || semantic.GetDeclaredSymbol(method) is not IMethodSymbol symbol)
            {
                continue;
            }

            foreach ((string tableId, string access) in FindAccesses(semantic, body, model, CancellationToken.None))
            {
                accesses.Add($"{symbol.ContainingType.Name}.{symbol.Name}|{tableId}|{access}");
            }
        }

        (List<CodeNode> nodes, _) = model.Build();
        return (nodes.Select(node => node.MethodId).OrderBy(id => id, StringComparer.Ordinal).ToList(), accesses);
    }

    private static void AddAccess
    (
        EfModel model,
        ITypeSymbol? entity,
        string access,
        HashSet<(string, string)> seen,
        List<(string, string)> found
    )
    {
        string? table = model.TableNameOf(entity);
        if (table is null)
        {
            return;
        }

        (string, string) item = (EfModel.TableId(table), access);
        if (seen.Add(item))
        {
            found.Add(item);
        }
    }

    /// <summary>
    /// A LinqToDB call chain such as GetTable&lt;T&gt;().Where(...).Delete(): a write when any call in the chain is a write call.
    /// </summary>
    private static string ClassifyTableChain(SyntaxNode expression)
    {
        SyntaxNode current = expression;
        while (current.Parent is MemberAccessExpressionSyntax member
            && member.Expression == current
            && member.Parent is InvocationExpressionSyntax call
            && call.Expression == member)
        {
            if (WriteNames.Contains(member.Name.Identifier.Text))
            {
                return "writes";
            }

            current = call;
        }

        return "reads";
    }

    private static string ClassifyDbSetUse(SyntaxNode expression)
    {
        if (expression.Parent is MemberAccessExpressionSyntax member
            && member.Expression == expression
            && member.Parent is InvocationExpressionSyntax call
            && call.Expression == member
            && WriteNames.Contains(member.Name.Identifier.Text))
        {
            return "writes";
        }

        return "reads";
    }

    private static void AddRepositoryAccess
    (
        SemanticModel semantic,
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        EfModel model,
        HashSet<(string, string)> seen,
        List<(string, string)> found,
        CancellationToken cancellationToken
    )
    {
        string name = method.Name;
        string? accessKind = RepositoryWritePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
            || WriteNames.Contains(name)
            ? "writes"
            : RepositoryReadPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
                ? "reads"
                : null;
        bool anyMethod = false;
        if (accessKind is null)
        {
            /* A LinqToDB table: any other call on ITable<T> (Where, Select) is a read. */
            if (invocation.Expression is not MemberAccessExpressionSyntax)
            {
                return;
            }

            anyMethod = true;
        }

        ITypeSymbol? receiver = invocation.Expression is MemberAccessExpressionSyntax access
            ? semantic.GetTypeInfo(access.Expression, cancellationToken).Type
            : method.ReceiverType;
        INamedTypeSymbol? generic = FindGenericWithEntity(receiver, model);
        if (generic is null || (anyMethod && generic.Name != "ITable"))
        {
            return;
        }

        model.EnsureRepositoryEntity((INamedTypeSymbol)generic.TypeArguments[0]);
        AddAccess(model, generic.TypeArguments[0], accessKind ?? "reads", seen, found);
    }

    /// <summary>
    /// Finds a generic type with one type argument T, where T is an entity with a DbSet.
    /// Checks the type, its base types and its interfaces. Skips framework types and open generics.
    /// </summary>
    private static INamedTypeSymbol? FindGenericWithEntity(ITypeSymbol? type, EfModel model)
    {
        if (type is not INamedTypeSymbol named)
        {
            return null;
        }

        for (INamedTypeSymbol? current = named; current is not null; current = current.BaseType)
        {
            if (IsEntityGeneric(current, model))
            {
                return current;
            }
        }

        return named.AllInterfaces.FirstOrDefault(item => IsEntityGeneric(item, model));
    }

    private static bool IsEntityGeneric(INamedTypeSymbol type, EfModel model) =>
        type.TypeArguments.Length == 1
        && type.TypeArguments[0] is INamedTypeSymbol argument
        && !IsFrameworkNamespace(type.ContainingNamespace)
        && (model.TableNameOf(argument) is not null
            || (!model.HasDbSets && IsRepositoryName(type.Name) && IsSourceEntity(argument)));

    /// <summary>
    /// A repository type of a data layer without DbSet (used only when the solution has no DbSet property at all): IRepository&lt;T&gt;, EntityRepository&lt;T&gt;, or a LinqToDB ITable&lt;T&gt;.
    /// </summary>
    private static bool IsRepositoryName(string name) =>
        name.EndsWith("Repository", StringComparison.Ordinal) || name == "ITable";

    /// <summary>An entity class that the solution defines. Framework types and type parameters do not count.</summary>
    private static bool IsSourceEntity(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Class
        && !type.IsGenericType
        && type.Locations.Any(location => location.IsInSource);

    private static bool IsFrameworkNamespace(INamespaceSymbol? ns)
    {
        while (ns is { IsGlobalNamespace: false })
        {
            if (ns.ContainingNamespace is null || ns.ContainingNamespace.IsGlobalNamespace)
            {
                return ns.Name is "System" or "Microsoft";
            }

            ns = ns.ContainingNamespace;
        }

        return false;
    }

    private static ITypeSymbol? UnwrapEntity(ITypeSymbol? type)
    {
        return type switch
        {
            IArrayTypeSymbol array => array.ElementType,
            INamedTypeSymbol { TypeArguments.Length: 1 } generic when IsFrameworkNamespace(generic.ContainingNamespace) =>
                generic.TypeArguments[0],
            _ => type
        };
    }

    private static bool IsDbContext(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current.Name == "DbContext" && current.ContainingNamespace?.ToDisplayString() == EfNamespace)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetDbSetEntity(ITypeSymbol type, out INamedTypeSymbol entity)
    {
        if (type is INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 } set
            && set.ContainingNamespace?.ToDisplayString() == EfNamespace
            && set.TypeArguments[0] is INamedTypeSymbol argument)
        {
            entity = argument;
            return true;
        }

        entity = null!;
        return false;
    }

    internal static void AddAttributeName(EfModel model, INamedTypeSymbol entity)
    {
        foreach (AttributeData attribute in entity.GetAttributes())
        {
            if (attribute.AttributeClass?.Name != "TableAttribute")
            {
                continue;
            }

            string? name = attribute.ConstructorArguments.Length > 0
                ? attribute.ConstructorArguments[0].Value as string
                : attribute.NamedArguments.FirstOrDefault(pair => pair.Key == "Name").Value.Value as string;
            if (!string.IsNullOrWhiteSpace(name))
            {
                model.AddAttributeName(entity, name);
                return;
            }
        }
    }

    /// <summary>
    /// Finds the entity of a ToTable call: modelBuilder.Entity&lt;T&gt;(...) or Configure(EntityTypeBuilder&lt;T&gt; builder).
    /// </summary>
    private static INamedTypeSymbol? FindConfiguredEntity
    (
        SemanticModel semantic,
        InvocationExpressionSyntax toTable,
        CancellationToken cancellationToken
    )
    {
        if (toTable.Expression is MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax receiver }
            && semantic.GetSymbolInfo(receiver, cancellationToken).Symbol is IMethodSymbol { Name: "Entity", TypeArguments.Length: 1 } direct
            && direct.TypeArguments[0] is INamedTypeSymbol directEntity)
        {
            return directEntity;
        }

        foreach (SyntaxNode ancestor in toTable.Ancestors())
        {
            if (ancestor is InvocationExpressionSyntax outer
                && semantic.GetSymbolInfo(outer, cancellationToken).Symbol is IMethodSymbol { Name: "Entity", TypeArguments.Length: 1 } entityMethod
                && entityMethod.TypeArguments[0] is INamedTypeSymbol entity)
            {
                return entity;
            }

            if (ancestor is MethodDeclarationSyntax declaration
                && semantic.GetDeclaredSymbol(declaration, cancellationToken) is IMethodSymbol method)
            {
                foreach (IParameterSymbol parameter in method.Parameters)
                {
                    if (parameter.Type is INamedTypeSymbol { Name: "EntityTypeBuilder", TypeArguments.Length: 1 } builder
                        && builder.TypeArguments[0] is INamedTypeSymbol configured)
                    {
                        return configured;
                    }
                }

                return null;
            }
        }

        return null;
    }
}
