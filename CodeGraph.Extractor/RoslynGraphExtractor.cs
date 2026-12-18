using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CodeGraph.Shared;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeGraph.Extractor;

internal sealed record WebLinkHint
(
    string CallerId,
    string Kind,
    IReadOnlyList<string> Values,
    string? ControllerName,
    string? ActionName
);

internal sealed record ExtractionResult
(
    IReadOnlyList<CodeNode> Nodes,
    IReadOnlyList<CodeEdge> Edges,
    IReadOnlyList<string> Failures,
    IReadOnlyList<WebLinkHint> WebHints,
    ProjectLoadSummary? Load = null
);

internal sealed record PendingProcedureCall(string MethodId, ProcedureCall Call);

internal sealed record GenericCallSite(string CallerId, IMethodSymbol Target);

/// <summary>Calls into generic types and name templates of open generic members. Used to build closed generic nodes.</summary>
internal sealed class GenericCallState
{
    public List<PendingProcedureCall> Pending { get; } = [];

    public List<GenericCallSite> Sites { get; } = [];
}

internal sealed partial class RoslynGraphExtractor
(
    IOptions<CodeGraphOptions> options,
    ILogger<RoslynGraphExtractor> logger
)
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex ClassSuffixPattern = new(@"([A-Z][A-Za-z0-9]*)$", RegexOptions.Compiled);
    private static readonly SymbolDisplayFormat TypeFormat = new
    (
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions:
            SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier |
            SymbolDisplayMiscellaneousOptions.UseSpecialTypes
    );

    private readonly CodeGraphOptions _options = options.Value;
    private readonly ILogger<RoslynGraphExtractor> _logger = logger;
    private EfModel _efModel = new();
    private SqlCatalog _sqlCatalog = SqlCatalog.Empty;
    private ProcedureCallContext _procContext = new();
    private GenericCallState _generic = new();

    public async Task<ExtractionResult> ExtractAsync(CancellationToken cancellationToken)
    {
        List<string> failures = [];
        const bool discoverLayers = true;

        IReadOnlyList<(string Name, string Path)> listedProjects = [];
        try
        {
            listedProjects = SolutionProjectList.Read(_options.SolutionPath);
        }
        catch (Exception exception) when (exception is IOException or System.Xml.XmlException)
        {
            _logger.LogWarning(exception, "Could not read the project list of {SolutionPath}", _options.SolutionPath);
        }

        Dictionary<string, string> reasonByProject = new(StringComparer.OrdinalIgnoreCase);
        using MSBuildWorkspace workspace = MSBuildWorkspace.Create();
        workspace.WorkspaceFailed += (_, args) =>
        {
            string message = $"{args.Diagnostic.Kind}: {args.Diagnostic.Message}";
            _logger.LogWarning("MSBuild workspace diagnostic: {Message}", message);
            if (args.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            {
                Match project = Regex.Match(args.Diagnostic.Message, @"'(?<path>[^']+\.csproj)'", RegexOptions.IgnoreCase);
                string? reason = ProjectLoadSummary.Classify(args.Diagnostic.Message);
                if (project.Success && reason is not null)
                {
                    reasonByProject.TryAdd(Path.GetFullPath(project.Groups["path"].Value), reason);
                }
            }

            if (args.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure && !discoverLayers)
            {
                failures.Add(message);
            }
        };

        AdhocWorkspace? classicWorkspace = null;
        Solution solution;
        try
        {
            if (SolutionProjectList.IsSlnx(_options.SolutionPath))
            {
                foreach ((string name, string path) in listedProjects.Where(item => File.Exists(item.Path)))
                {
                    if (workspace.CurrentSolution.Projects.Any(item => string.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    try
                    {
                        await workspace.OpenProjectAsync(path, cancellationToken: cancellationToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        reasonByProject.TryAdd(path, ProjectLoadSummary.Classify(exception.Message) ?? "project did not load");
                        _logger.LogWarning("Project {Name} did not load: {Message}", name, exception.Message);
                    }
                }

                solution = workspace.CurrentSolution;
                if (!solution.Projects.Any())
                {
                    throw new InvalidOperationException("No project of the .slnx file loaded.");
                }
            }
            else
            {
                solution = await workspace.OpenSolutionAsync
                (
                    _options.SolutionPath,
                    cancellationToken: cancellationToken
                );
            }
        }
        catch (Exception exception) when (discoverLayers && exception is not OperationCanceledException)
        {
            _logger.LogWarning
            (
                exception,
                "MSBuild could not open {SolutionPath}. Loading classic project files.",
                _options.SolutionPath
            );
            classicWorkspace = new AdhocWorkspace();
            solution = ClassicSolutionLoader.Load(classicWorkspace, _options.SolutionPath);
        }

        ProjectLoadSummary loadSummary = ProjectLoadSummary.Build
        (
            listedProjects.Select(item => item.Path).ToList(),
            solution.Projects.Where(project => project.Documents.Any()).Select(project => project.FilePath),
            reasonByProject
        );
        _logger.LogInformation("{Line}.", loadSummary.Line);
        if (loadSummary.Failed > 0)
        {
            _logger.LogWarning("{Failed} projects did not load. Top reasons: {Reasons}", loadSummary.Failed, loadSummary.TopReasons());
        }

        _sqlCatalog = SqlCatalog.Scan(Path.GetDirectoryName(Path.GetFullPath(_options.SolutionPath)) ?? string.Empty);
        _procContext = new ProcedureCallContext();
        _generic = new GenericCallState();
        _logger.LogInformation
        (
            "SQL scripts: {Files} files, {Procedures} procedures, {Tables} tables.",
            _sqlCatalog.FileCount,
            _sqlCatalog.Procedures.Count,
            _sqlCatalog.Tables.Count
        );

        return await ExtractCoreAsync(solution, classicWorkspace, loadSummary, cancellationToken);
    }

    /// <summary>
    /// Extracts a solution that is already loaded. Tests use it with an in-memory workspace.
    /// </summary>
    internal async Task<ExtractionResult> ExtractLoadedAsync(Solution solution, SqlCatalog? catalog, CancellationToken cancellationToken)
    {
        _sqlCatalog = catalog ?? SqlCatalog.Empty;
        _procContext = new ProcedureCallContext();
        _generic = new GenericCallState();
        return await ExtractCoreAsync(solution, null, new ProjectLoadSummary(0, 0, []), cancellationToken);
    }

    private async Task<ExtractionResult> ExtractCoreAsync
    (
        Solution solution,
        AdhocWorkspace? classicWorkspace,
        ProjectLoadSummary loadSummary,
        CancellationToken cancellationToken
    )
    {
        List<CodeNode> nodes = [];
        List<CodeEdge> edges = [];
        List<string> failures = [];
        List<WebLinkHint> webHints = [];
        Dictionary<string, IMethodSymbol> symbolsById = new(StringComparer.Ordinal);
        RoleCensus census = new();
        const bool discoverLayers = true;
        HashSet<string> solutionAssemblies = solution.Projects
            .Select(project => project.AssemblyName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);

        _efModel = new EfModel();
        foreach (Project efProject in solution.Projects)
        {
            try
            {
                Compilation? efCompilation = await efProject.GetCompilationAsync(cancellationToken);
                if (efCompilation is not null)
                {
                    EfCoreLinker.CollectTables(efCompilation, _efModel, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "EF Core table scan failed for {Project}", efProject.Name);
            }
        }

        List<Compilation> compiledLibraries = [];
        List<Project> unresolvedProjects = [];
        foreach (Project project in solution.Projects)
        {
            Compilation? compilation = await project.GetCompilationAsync(cancellationToken);
            bool hasDocuments = project.Documents.Any(IsEligibleDocument);
            if (compilation is null || !hasDocuments)
            {
                unresolvedProjects.Add(project);
                continue;
            }

            compiledLibraries.Add(compilation);
            await ExtractProjectDocumentsAsync
            (
                project,
                compilation,
                solutionAssemblies,
                nodes,
                edges,
                webHints,
                symbolsById,
                discoverLayers,
                census,
                failures,
                cancellationToken
            );
        }

        foreach (Project project in unresolvedProjects)
        {
            if (!discoverLayers)
            {
                failures.Add($"Could not compile project {project.Name}.");
                continue;
            }

            (AdhocWorkspace? recoveredWorkspace, Project? recoveredProject) = await TryRecoverWebProjectAsync
            (
                project,
                compiledLibraries,
                cancellationToken
            );
            if (recoveredWorkspace is null || recoveredProject is null)
            {
                failures.Add($"Could not compile project {project.Name}.");
                continue;
            }

            using (recoveredWorkspace)
            {
                Compilation? compilation = await recoveredProject.GetCompilationAsync(cancellationToken);
                if (compilation is null)
                {
                    failures.Add($"Could not compile project {project.Name}.");
                    continue;
                }

                await ExtractProjectDocumentsAsync
                (
                    recoveredProject,
                    compilation,
                    solutionAssemblies,
                    nodes,
                    edges,
                    webHints,
                    symbolsById,
                    discoverLayers,
                    census,
                    failures,
                    cancellationToken
                );
            }
        }

        if (discoverLayers)
        {
            ApplyDiscoveredRoles(nodes, census);
            AddProjectReferenceGraph(solution, nodes, edges);
        }

        AddImplementationEdges(symbolsById, edges);
        AddContainsEdges(nodes, symbolsById, edges);
        (List<CodeNode> tableNodes, List<CodeEdge> tableEdges) = _efModel.Build();
        nodes.AddRange(tableNodes);
        edges.AddRange(tableEdges);
        ApplyClosedGenerics(compiledLibraries, symbolsById, nodes, edges);
        (List<CodeNode> sqlNodes, List<CodeEdge> sqlEdges) = AddSqlProcedureGraph(tableNodes);
        nodes.AddRange(sqlNodes);
        edges.AddRange(sqlEdges);
        AddStoredProcedureNodes(nodes, edges);
        if (_procContext.Unresolved > 0)
        {
            _logger.LogInformation
            (
                "{Count} procedure-name expressions could not be resolved and were skipped. Examples: {Examples}",
                _procContext.Unresolved,
                string.Join(" | ", _procContext.UnresolvedExamples)
            );
        }

        HashSet<string> nodeIds = nodes
            .Select(node => node.MethodId)
            .ToHashSet(StringComparer.Ordinal);
        classicWorkspace?.Dispose();
        return new ExtractionResult
        (
            nodes
                .GroupBy(node => node.MethodId, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList(),
            edges
                .Where(edge => nodeIds.Contains(edge.CallerId) && nodeIds.Contains(edge.CalleeId))
                .Distinct()
                .ToList(),
            failures,
            webHints,
            loadSummary
        );
    }

    private static async Task ExtractDocumentAsync
    (
        Project project,
        Document document,
        Compilation compilation,
        HashSet<string> solutionAssemblies,
        List<CodeNode> nodes,
        List<CodeEdge> edges,
        List<WebLinkHint> webHints,
        Dictionary<string, IMethodSymbol> symbolsById,
        bool discoverLayers,
        RoleCensus census,
        bool enableDbGraph,
        EfModel efModel,
        SqlCatalog sqlCatalog,
        ProcedureCallContext procContext,
        GenericCallState generic,
        CancellationToken cancellationToken
    )
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken);
        if (root is null)
        {
            return;
        }

        SemanticModel semanticModel = compilation.GetSemanticModel(root.SyntaxTree);
        List<(IMethodSymbol Symbol, SyntaxNode Declaration, SyntaxNode? Body)> declarations = [];

        foreach (SyntaxNode syntax in root.DescendantNodes())
        {
            (IMethodSymbol? symbol, SyntaxNode? body, bool allowImplicit) = syntax switch
            {
                BaseMethodDeclarationSyntax method =>
                    (semanticModel.GetDeclaredSymbol(method, cancellationToken) as IMethodSymbol, GetBody(method), false),
                AccessorDeclarationSyntax accessor when accessor.Body is not null
                    || accessor.ExpressionBody is not null
                    || accessor.Ancestors().Any(ancestor => ancestor is InterfaceDeclarationSyntax) =>
                    (semanticModel.GetDeclaredSymbol(accessor, cancellationToken) as IMethodSymbol, accessor.Body ?? (SyntaxNode?)accessor.ExpressionBody, false),
                PropertyDeclarationSyntax property when property.ExpressionBody is not null =>
                    (GetPropertyAccessor(semanticModel, property, cancellationToken), property.ExpressionBody, true),
                IndexerDeclarationSyntax indexer when indexer.ExpressionBody is not null =>
                    (GetPropertyAccessor(semanticModel, indexer, cancellationToken), indexer.ExpressionBody, true),
                LocalFunctionStatementSyntax local =>
                    (semanticModel.GetDeclaredSymbol(local, cancellationToken) as IMethodSymbol, local.Body ?? (SyntaxNode?)local.ExpressionBody, false),
                TypeDeclarationSyntax type when type.ParameterList is not null =>
                    (GetPrimaryConstructor(semanticModel, type, cancellationToken), type.ParameterList, false),
                _ => (null, null, false)
            };

            if (symbol is null || (!allowImplicit && symbol.IsImplicitlyDeclared) || !IsUserAuthored(symbol))
            {
                continue;
            }

            declarations.Add((symbol, syntax, body));
        }

        ExtractNonMethodSymbols
        (
            project,
            document,
            semanticModel,
            nodes,
            edges,
            discoverLayers,
            census,
            cancellationToken
        );

        foreach ((IMethodSymbol symbol, SyntaxNode declaration, SyntaxNode? body) in declarations)
        {
            string methodId = GetMethodId(symbol);
            FileLinePositionSpan lineSpan = declaration.GetLocation().GetLineSpan();
            DateTime now = DateTime.UtcNow;
            CodeNode node = new
            (
                MethodId: methodId,
                Name: Truncate(symbol.Name, 256),
                ClassName: Truncate(symbol.ContainingType?.ToDisplayString(TypeFormat) ?? "<global>", 256),
                Namespace: Truncate(symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty, 256),
                Layer: ResolveLayer(project, document.FilePath, symbol.ContainingType, symbol.ContainingNamespace?.ToDisplayString()),
                FilePath: Truncate(document.FilePath ?? document.Name, 500),
                LineStart: lineSpan.StartLinePosition.Line + 1,
                LineEnd: lineSpan.EndLinePosition.Line + 1,
                Summary: GetSummary(symbol),
                BodyHash: HashBody(body),
                LastSeen: now,
                Active: true,
                MemberKind: symbol.IsExtensionMethod ? "Extension" : "Method",
                RoutePath: RouteRules.GetDeclaredRoutePath(symbol, RelativeToProject(project, document.FilePath))
            );
            nodes.Add(node);
            symbolsById[methodId] = symbol;

            if (body is null)
            {
                continue;
            }

            if (enableDbGraph)
            {
                foreach (string name in DatabaseCallFinder.Read(semanticModel, body, cancellationToken)
                    .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    edges.Add(new CodeEdge(methodId, DbGraph.ProcedureId(name), "executes"));
                }
            }

            foreach (ProcedureCall call in ProcedureCallFinder.Read(semanticModel, body, procContext, cancellationToken))
            {
                if (call.Name.Contains(ProcedureCallContext.MarkerChar))
                {
                    generic.Pending.Add(new PendingProcedureCall(methodId, call));
                }
                else if (ProcedureEdgeTarget(call, sqlCatalog) is string procedureId)
                {
                    edges.Add(new CodeEdge(methodId, procedureId, "executes"));
                }
            }

            foreach ((string tableId, string access) in EfCoreLinker.FindAccesses(semanticModel, body, efModel, cancellationToken))
            {
                edges.Add(new CodeEdge(methodId, tableId, access));
            }

            IOperation? operation = semanticModel.GetOperation(body, cancellationToken);
            if (operation is null)
            {
                    AddSyntaxResolvedCalls
                    (
                        semanticModel,
                        body,
                        symbol,
                        solutionAssemblies,
                        edges,
                        webHints,
                        cancellationToken
                    );
                    continue;
                }

                CallOperationWalker walker = new(symbol, solutionAssemblies);
                walker.Visit(operation);
                foreach (IMethodSymbol target in walker.Targets)
                {
                    if (target.ContainingType is { IsGenericType: true } && IsSolutionSymbol(NormalizeTarget(target), solutionAssemblies))
                    {
                        generic.Sites.Add(new GenericCallSite(methodId, target));
                    }
                }

                edges.AddRange(walker.Edges);
                webHints.AddRange(walker.Hints);

            if (declaration is ConstructorDeclarationSyntax { Initializer: not null } constructor)
            {
                ISymbol? target = semanticModel.GetSymbolInfo
                (
                    constructor.Initializer,
                    cancellationToken
                ).Symbol;
                if (target is IMethodSymbol targetMethod
                    && IsSolutionSymbol(targetMethod, solutionAssemblies))
                {
                    edges.Add
                    (
                        new CodeEdge(methodId, GetMethodId(NormalizeTarget(targetMethod)), "calls")
                    );
                }
            }
        }
    }

    private static void AddSyntaxResolvedCalls
    (
        SemanticModel semanticModel,
        SyntaxNode body,
        IMethodSymbol caller,
        HashSet<string> solutionAssemblies,
        List<CodeEdge> edges,
        List<WebLinkHint> webHints,
        CancellationToken cancellationToken
    )
    {
        IEnumerable<SyntaxNode> callSyntax = body.DescendantNodesAndSelf().Where
        (
            node => node is InvocationExpressionSyntax
                or ObjectCreationExpressionSyntax
                or ImplicitObjectCreationExpressionSyntax
        );

        foreach (SyntaxNode syntax in callSyntax)
        {
            ISymbol? target = semanticModel.GetSymbolInfo(syntax, cancellationToken).Symbol;
            if (target is IMethodSymbol method && IsSolutionSymbol(method, solutionAssemblies))
            {
                edges.Add(new CodeEdge(GetMethodId(caller), GetMethodId(NormalizeTarget(method)), "calls"));
            }

            if (syntax is InvocationExpressionSyntax invocation
                && target is IMethodSymbol invoked)
            {
                WebLinkHint? hint = TryHintFromSyntax
                (
                    semanticModel,
                    invocation,
                    invoked,
                    caller,
                    cancellationToken
                );
                if (hint is not null)
                {
                    webHints.Add(hint);
                }
            }
        }
    }

    private static void AddImplementationEdges
    (
        IReadOnlyDictionary<string, IMethodSymbol> symbolsById,
        List<CodeEdge> edges
    )
    {
        Dictionary<ISymbol, string> idsBySymbol = new(SymbolEqualityComparer.Default);
        foreach ((string methodId, IMethodSymbol method) in symbolsById)
        {
            ISymbol? original = method.OriginalDefinition;
            if (original is not null)
            {
                idsBySymbol[original] = methodId;
            }
        }

        foreach ((string implementationId, IMethodSymbol implementation) in symbolsById)
        {
            foreach (IMethodSymbol explicitMember in implementation.ExplicitInterfaceImplementations)
            {
                if (idsBySymbol.TryGetValue(explicitMember.OriginalDefinition, out string? interfaceId))
                {
                    edges.Add(new CodeEdge(implementationId, interfaceId, "implements"));
                }
            }

            INamedTypeSymbol? containingType = implementation.ContainingType;
            if (containingType is null)
            {
                continue;
            }

            foreach (INamedTypeSymbol interfaceType in containingType.AllInterfaces)
            {
                foreach (IMethodSymbol interfaceMember in GetInterfaceMethods(interfaceType))
                {
                    ISymbol? resolved = containingType.FindImplementationForInterfaceMember(interfaceMember);
                    if (resolved is IMethodSymbol resolvedMethod
                        && SymbolEqualityComparer.Default.Equals
                        (
                            resolvedMethod.OriginalDefinition,
                            implementation.OriginalDefinition
                        )
                        && idsBySymbol.TryGetValue(interfaceMember.OriginalDefinition, out string? interfaceId))
                    {
                        edges.Add(new CodeEdge(implementationId, interfaceId, "implements"));
                    }
                }
            }
        }
    }

    private static void ExtractNonMethodSymbols
    (
        Project project,
        Document document,
        SemanticModel semanticModel,
        List<CodeNode> nodes,
        List<CodeEdge> edges,
        bool discoverLayers,
        RoleCensus census,
        CancellationToken cancellationToken
    )
    {
        SyntaxNode? root = semanticModel.SyntaxTree.GetRoot(cancellationToken);
        DateTime now = DateTime.UtcNow;
        string filePath = document.FilePath ?? document.Name;

        foreach (SyntaxNode syntax in root.DescendantNodes())
        {
            ISymbol? symbol = syntax switch
            {
                EnumDeclarationSyntax declaration =>
                    semanticModel.GetDeclaredSymbol(declaration, cancellationToken),
                DelegateDeclarationSyntax declaration =>
                    semanticModel.GetDeclaredSymbol(declaration, cancellationToken),
                TypeDeclarationSyntax declaration =>
                    semanticModel.GetDeclaredSymbol(declaration, cancellationToken),
                _ => null
            };

            if (symbol is INamedTypeSymbol type
                && !type.IsImplicitlyDeclared
                && type.Locations.Any(location => location.IsInSource))
            {
                string kind = type.TypeKind switch
                {
                    TypeKind.Enum => "Enum",
                    TypeKind.Delegate => "Delegate",
                    _ => "Type"
                };
                nodes.Add
                (
                    CreateSymbolNode
                    (
                        project,
                        filePath,
                        syntax,
                        type,
                        kind,
                        type.Name,
                        now
                    )
                );
                if (discoverLayers)
                {
                    NoteRole(project.Name, type, census);
                }
                if (type.ContainingType is INamedTypeSymbol parentType)
                {
                    edges.Add(new CodeEdge(GetTypeId(parentType), GetTypeId(type), "contains"));
                }
            }
        }

        foreach (SyntaxNode syntax in root.DescendantNodes())
        {
            (ISymbol? symbol, string kind) = syntax switch
            {
                EnumMemberDeclarationSyntax declaration =>
                    (semanticModel.GetDeclaredSymbol(declaration, cancellationToken), "EnumMember"),
                VariableDeclaratorSyntax declaration
                    when declaration.Parent?.Parent is FieldDeclarationSyntax field
                    && field.Parent is not EnumDeclarationSyntax =>
                    (semanticModel.GetDeclaredSymbol(declaration, cancellationToken), "Field"),
                PropertyDeclarationSyntax declaration =>
                    (semanticModel.GetDeclaredSymbol(declaration, cancellationToken), "Property"),
                IndexerDeclarationSyntax declaration =>
                    (semanticModel.GetDeclaredSymbol(declaration, cancellationToken), "Property"),
                EventDeclarationSyntax declaration =>
                    (semanticModel.GetDeclaredSymbol(declaration, cancellationToken), "Event"),
                VariableDeclaratorSyntax declaration
                    when declaration.Parent?.Parent is EventFieldDeclarationSyntax =>
                    (semanticModel.GetDeclaredSymbol(declaration, cancellationToken), "Event"),
                _ => (null, string.Empty)
            };

            if (symbol is null || symbol.IsImplicitlyDeclared || !symbol.Locations.Any(location => location.IsInSource))
            {
                continue;
            }

            if (string.Equals(kind, "Field", StringComparison.Ordinal)
                && symbol is IFieldSymbol fieldSymbol
                && fieldSymbol.IsConst)
            {
                kind = "Constant";
            }

            string memberId = GetSymbolId(symbol);
            nodes.Add
            (
                CreateSymbolNode
                (
                    project,
                    filePath,
                    syntax,
                    symbol,
                    kind,
                    symbol.Name,
                    now
                )
            );

            if (symbol.ContainingType is INamedTypeSymbol containingType)
            {
                edges.Add(new CodeEdge(GetTypeId(containingType), memberId, "contains"));
            }
        }
    }

    private static void AddContainsEdges
    (
        List<CodeNode> nodes,
        IReadOnlyDictionary<string, IMethodSymbol> symbolsById,
        List<CodeEdge> edges
    )
    {
        HashSet<string> nodeIds = nodes
            .Select(node => node.MethodId)
            .ToHashSet(StringComparer.Ordinal);
        foreach ((string methodId, IMethodSymbol method) in symbolsById)
        {
            if (method.ContainingType is null)
            {
                continue;
            }

            string typeId = GetTypeId(method.ContainingType);
            if (nodeIds.Contains(typeId) && nodeIds.Contains(methodId))
            {
                edges.Add(new CodeEdge(typeId, methodId, "contains"));
            }
        }
    }

    private static CodeNode CreateSymbolNode
    (
        Project project,
        string filePath,
        SyntaxNode syntax,
        ISymbol symbol,
        string memberKind,
        string name,
        DateTime now
    )
    {
        FileLinePositionSpan lineSpan = syntax.GetLocation().GetLineSpan();
        INamedTypeSymbol? containingType = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        return new CodeNode
        (
            MethodId: GetSymbolId(symbol),
            Name: Truncate(name, 256),
            ClassName: Truncate(containingType?.ToDisplayString(TypeFormat) ?? name, 256),
            Namespace: Truncate(symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty, 256),
            Layer: ResolveLayer(project, filePath, containingType, symbol.ContainingNamespace?.ToDisplayString()),
            FilePath: Truncate(filePath, 500),
            LineStart: lineSpan.StartLinePosition.Line + 1,
            LineEnd: lineSpan.EndLinePosition.Line + 1,
            Summary: GetSummary(symbol),
            BodyHash: HashBody(syntax),
            LastSeen: now,
            Active: true,
            MemberKind: memberKind,
            RoutePath: null
        );
    }

    private static string GetSymbolId(ISymbol symbol) => symbol switch
    {
        IMethodSymbol method => GetMethodId(method),
        INamedTypeSymbol type => GetTypeId(type),
        _ => ClampId($"{ContainingDisplay(symbol)}.{symbol.Name}")
    };

    private static string ContainingDisplay(ISymbol symbol) =>
        symbol.ContainingType?.ToDisplayString(TypeFormat)
        ?? symbol.ContainingNamespace?.ToDisplayString()
        ?? "<global>";

    internal static string GetTypeId(INamedTypeSymbol type) =>
        ClampId(type.ToDisplayString(TypeFormat));

    private static string ClampId(string fullId)
    {
        if (fullId.Length <= 450)
        {
            return fullId;
        }

        return $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullId)))}";
    }

    private static IEnumerable<IMethodSymbol> GetInterfaceMethods(INamedTypeSymbol interfaceType)
    {
        foreach (ISymbol member in interfaceType.GetMembers())
        {
            if (member is IMethodSymbol method)
            {
                yield return method;
            }
            else if (member is IPropertySymbol property)
            {
                if (property.GetMethod is not null)
                {
                    yield return property.GetMethod;
                }

                if (property.SetMethod is not null)
                {
                    yield return property.SetMethod;
                }
            }
            else if (member is IEventSymbol eventSymbol)
            {
                if (eventSymbol.AddMethod is not null)
                {
                    yield return eventSymbol.AddMethod;
                }

                if (eventSymbol.RemoveMethod is not null)
                {
                    yield return eventSymbol.RemoveMethod;
                }
            }
        }
    }

    private static SyntaxNode? GetBody(BaseMethodDeclarationSyntax method) => method switch
    {
        MethodDeclarationSyntax value => value.Body ?? (SyntaxNode?)value.ExpressionBody,
        ConstructorDeclarationSyntax value => value.Body ?? (SyntaxNode?)value.ExpressionBody,
        DestructorDeclarationSyntax value => value.Body ?? (SyntaxNode?)value.ExpressionBody,
        OperatorDeclarationSyntax value => value.Body ?? (SyntaxNode?)value.ExpressionBody,
        ConversionOperatorDeclarationSyntax value => value.Body ?? (SyntaxNode?)value.ExpressionBody,
        _ => null
    };

    private static IMethodSymbol? GetPrimaryConstructor
    (
        SemanticModel semanticModel,
        TypeDeclarationSyntax declaration,
        CancellationToken cancellationToken
    )
    {
        INamedTypeSymbol? type = semanticModel.GetDeclaredSymbol(declaration, cancellationToken) as INamedTypeSymbol;
        return type?.InstanceConstructors.FirstOrDefault
        (
            constructor => !constructor.IsImplicitlyDeclared
                && constructor.DeclaringSyntaxReferences.Any
                (
                    reference => reference.SyntaxTree == declaration.SyntaxTree
                        && reference.Span.IntersectsWith(declaration.ParameterList!.Span)
                )
        );
    }

    private static IMethodSymbol? GetPropertyAccessor
    (
        SemanticModel semanticModel,
        BasePropertyDeclarationSyntax declaration,
        CancellationToken cancellationToken
    )
    {
        IPropertySymbol? property = semanticModel.GetDeclaredSymbol(declaration, cancellationToken) as IPropertySymbol;
        return property?.GetMethod;
    }

    private static bool IsEligibleDocument(Document document)
    {
        string path = document.FilePath ?? document.Name;
        string fileName = Path.GetFileName(path);
        return !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            && !fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            && !fileName.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase)
            && !fileName.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
            && !fileName.Equals("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUserAuthored(IMethodSymbol symbol) =>
        symbol.Locations.Any(location => location.IsInSource);

    private static bool IsSolutionSymbol(IMethodSymbol symbol, HashSet<string> solutionAssemblies) =>
        symbol.ContainingAssembly is not null
        && solutionAssemblies.Contains(symbol.ContainingAssembly.Name)
        && symbol.Locations.Any(location => location.IsInSource);

    private static IMethodSymbol NormalizeTarget(IMethodSymbol symbol) =>
        (symbol.ReducedFrom ?? symbol).OriginalDefinition;

    internal static string GetMethodId(IMethodSymbol symbol)
    {
        IMethodSymbol normalized = NormalizeTarget(symbol);
        string containing = normalized.ContainingSymbol is IMethodSymbol containingMethod
            ? GetMethodId(containingMethod) + ".<local>"
            : normalized.ContainingType?.ToDisplayString(TypeFormat) ?? "<global>";
        string parameters = string.Join
        (
            ",",
            normalized.Parameters.Select
            (
                parameter =>
                {
                    string prefix = parameter.RefKind switch
                    {
                        RefKind.Ref => "ref ",
                        RefKind.Out => "out ",
                        RefKind.In => "in ",
                        _ => string.Empty
                    };
                    return prefix + parameter.Type.ToDisplayString(TypeFormat);
                }
            )
        );
        string typeArguments = normalized.TypeParameters.Length == 0
            ? string.Empty
            : $"<{string.Join(",", normalized.TypeParameters.Select(parameter => parameter.Name))}>";
        string fullId = $"{containing}.{normalized.MetadataName}{typeArguments}({parameters})";
        if (fullId.Length <= 450)
        {
            return fullId;
        }

        return $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullId)))}";
    }

    private static string? ProcedureEdgeTarget(ProcedureCall call, SqlCatalog catalog)
    {
        string? canonical = catalog.ResolveProcedure(call.Name);
        if (canonical is not null)
        {
            return DbGraph.ProcedureId(canonical);
        }

        if (!call.Strong)
        {
            return null;
        }

        string? normalized = SqlCatalog.NormalizeName(call.Name);
        return normalized is null ? null : DbGraph.ProcedureId(normalized);
    }

    /// <summary>
    /// Makes one Procedure node for every procedure in the .sql files, and reads and writes edges to Table nodes.
    /// A table name matches an existing Table node by table name or by entity name. Otherwise a Table node is made when
    /// a script has CREATE TABLE for it.
    /// </summary>
    private (List<CodeNode> Nodes, List<CodeEdge> Edges) AddSqlProcedureGraph(IReadOnlyList<CodeNode> existingTables)
    {
        List<CodeNode> nodes = [];
        List<CodeEdge> edges = [];
        if (!_sqlCatalog.HasProcedures)
        {
            return (nodes, edges);
        }

        Dictionary<string, string> tableIds = new(StringComparer.OrdinalIgnoreCase);
        foreach (CodeNode table in existingTables)
        {
            tableIds.TryAdd(table.Name, table.MethodId);
        }

        foreach ((string aliasTableId, string alias) in _efModel.Aliases())
        {
            tableIds.TryAdd(alias, aliasTableId);
        }

        foreach (CodeNode table in existingTables)
        {
            tableIds.TryAdd(table.ClassName, table.MethodId);
        }

        // A name that differs only in singular or plural form (Group and Groups) is the same table.
        Dictionary<string, HashSet<string>> byStem = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in tableIds.ToList())
        {
            foreach (string stem in NameStems(key))
            {
                if (!byStem.TryGetValue(stem, out HashSet<string>? ids))
                {
                    byStem[stem] = ids = new HashSet<string>(StringComparer.Ordinal);
                }

                ids.Add(value);
            }
        }

        DateTime now = DateTime.UtcNow;
        string? TableId(string name)
        {
            if (tableIds.TryGetValue(name, out string? id))
            {
                return id;
            }

            foreach (string stem in NameStems(name))
            {
                if (byStem.TryGetValue(stem, out HashSet<string>? candidates) && candidates.Count == 1)
                {
                    id = candidates.First();
                    tableIds[name] = id;
                    return id;
                }
            }

            if (!_sqlCatalog.IsKnownTable(name))
            {
                return null;
            }

            SqlTable? definition = _sqlCatalog.FindTable(name);
            id = EfModel.TableId(name);
            tableIds[name] = id;
            nodes.Add
            (
                new CodeNode
                (
                    MethodId: id,
                    Name: name,
                    ClassName: name,
                    Namespace: string.Empty,
                    Layer: "Table",
                    FilePath: Truncate(definition?.FilePath ?? string.Empty, 500),
                    LineStart: definition?.Line,
                    LineEnd: definition?.Line,
                    Summary: $"Table {name} (from SQL script)",
                    BodyHash: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))),
                    LastSeen: now,
                    Active: true,
                    MemberKind: "Table"
                )
            );
            return id;
        }

        foreach (SqlProcedure procedure in _sqlCatalog.Procedures.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            string id = DbGraph.ProcedureId(procedure.Name);
            string summary = $"Stored procedure {procedure.Name}"
                + (procedure.Reads.Count > 0 ? $"; reads {string.Join(", ", procedure.Reads.Order(StringComparer.OrdinalIgnoreCase).Take(8))}" : string.Empty)
                + (procedure.Writes.Count > 0 ? $"; writes {string.Join(", ", procedure.Writes.Order(StringComparer.OrdinalIgnoreCase).Take(8))}" : string.Empty);
            nodes.Add
            (
                new CodeNode
                (
                    MethodId: id,
                    Name: procedure.Name,
                    ClassName: "StoredProcedure",
                    Namespace: "db",
                    Layer: "StoredProcedure",
                    FilePath: Truncate(procedure.FilePath, 500),
                    LineStart: procedure.Line,
                    LineEnd: procedure.Line,
                    Summary: Truncate(summary, 500),
                    BodyHash: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(summary))),
                    LastSeen: now,
                    Active: true,
                    MemberKind: "StoredProcedure"
                )
            );
            foreach (string called in procedure.Calls.Order(StringComparer.OrdinalIgnoreCase))
            {
                if (_sqlCatalog.ResolveProcedure(called) is string target)
                {
                    edges.Add(new CodeEdge(id, DbGraph.ProcedureId(target), "executes"));
                }
            }

            foreach (string name in procedure.Reads.Order(StringComparer.OrdinalIgnoreCase))
            {
                if (TableId(name) is string tableId)
                {
                    edges.Add(new CodeEdge(id, tableId, "reads"));
                }
            }

            foreach (string name in procedure.Writes.Order(StringComparer.OrdinalIgnoreCase))
            {
                if (TableId(name) is string tableId)
                {
                    edges.Add(new CodeEdge(id, tableId, "writes"));
                }
            }
        }

        return (nodes, edges);
    }

    /// <summary>Gives the forms of a table name that mean the same table: the name, and its singular and plural.</summary>
    private static IEnumerable<string> NameStems(string name)
    {
        string lower = name.ToLowerInvariant();
        yield return lower;
        if (lower.EndsWith("ies") && lower.Length > 3)
        {
            yield return lower[..^3] + "y";
        }
        else if (lower.EndsWith("es") && lower.Length > 2)
        {
            yield return lower[..^2];
            yield return lower[..^1];
        }
        else if (lower.EndsWith('s') && lower.Length > 1)
        {
            yield return lower[..^1];
        }
        else
        {
            yield return lower + "s";
            yield return lower + "es";
            if (lower.EndsWith('y') && lower.Length > 1)
            {
                yield return lower[..^1] + "ies";
            }
        }
    }

    private static void AddStoredProcedureNodes(List<CodeNode> nodes, List<CodeEdge> edges)
    {
        HashSet<string> have = nodes.Select(node => node.MethodId).ToHashSet(StringComparer.Ordinal);
        DateTime now = DateTime.UtcNow;
        foreach (string callee in edges
            .Where(edge => edge.EdgeType == "executes")
            .Select(edge => edge.CalleeId)
            .Distinct(StringComparer.Ordinal))
        {
            if (!have.Add(callee))
            {
                continue;
            }

            string? name = DbGraph.ProcedureName(callee);
            if (name is null)
            {
                continue;
            }

            nodes.Add(DbGraph.ProcedureNode(name, now));
        }
    }

    private static string HashBody(SyntaxNode? body)
    {
        string normalized = body is null
            ? string.Empty
            : Whitespace.Replace(body.ToFullString(), " ").Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    private static string? GetSummary(ISymbol symbol)
    {
        string? xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml) && symbol is IMethodSymbol method && method.AssociatedSymbol is not null)
        {
            xml = method.AssociatedSymbol.GetDocumentationCommentXml();
        }

        if (string.IsNullOrWhiteSpace(xml) || !xml.Contains('<', StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            XElement root = XElement.Parse(xml);
            string summary = Whitespace.Replace(root.Element("summary")?.Value ?? string.Empty, " ").Trim();
            return string.IsNullOrWhiteSpace(summary) ? null : Truncate(summary, 1000);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string? RelativeToProject(Project project, string? filePath)
    {
        string? projectDirectory = Path.GetDirectoryName(project.FilePath);
        return filePath is not null && !string.IsNullOrEmpty(projectDirectory)
            ? Path.GetRelativePath(projectDirectory, filePath)
            : filePath;
    }

    private static string ResolveLayer(Project project, string? filePath, INamedTypeSymbol? type, string? namespaceName) =>
        LayerRules.Infer
        (
            project.Name,
            RelativeToProject(project, filePath),
            namespaceName,
            type?.Name,
            type is not null && RouteRules.IsController(type),
            type is not null && RouteRules.IsApiController(type),
            type is not null && RouteRules.IsPageModel(type)
        );

    private async Task ExtractProjectDocumentsAsync
    (
        Project project,
        Compilation compilation,
        HashSet<string> solutionAssemblies,
        List<CodeNode> nodes,
        List<CodeEdge> edges,
        List<WebLinkHint> webHints,
        Dictionary<string, IMethodSymbol> symbolsById,
        bool discoverLayers,
        RoleCensus census,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
        foreach (Document document in project.Documents.Where(IsEligibleDocument))
        {
            try
            {
                await ExtractDocumentAsync
                (
                    project,
                    document,
                    compilation,
                    solutionAssemblies,
                    nodes,
                    edges,
                    webHints,
                    symbolsById,
                    discoverLayers,
                    census,
                    _options.EnableDbGraph,
                    _efModel,
                    _sqlCatalog,
                    _procContext,
                    _generic,
                    cancellationToken
                );
            }
            catch (Exception exception)
            {
                string failure = $"{document.FilePath}: {exception.Message}";
                failures.Add(failure);
                _logger.LogError(exception, "Failed to extract {FilePath}", document.FilePath);
            }
        }
    }

    private async Task<(AdhocWorkspace? Workspace, Project? Project)> TryRecoverWebProjectAsync
    (
        Project project,
        IReadOnlyList<Compilation> compiledLibraries,
        CancellationToken cancellationToken
    )
    {
        string? projectDirectory = Path.GetDirectoryName(project.FilePath);
        if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
        {
            return (null, null);
        }

        List<string> files = Directory
            .EnumerateFiles(projectDirectory, "*.*", SearchOption.AllDirectories)
            .Where(IsRecoverableCodeBehind)
            .ToList();
        if (files.Count == 0)
        {
            return (null, null);
        }

        List<MetadataReference> references = [.. project.MetadataReferences];
        foreach (Compilation library in compiledLibraries)
        {
            references.Add(library.ToMetadataReference());
        }

        AdhocWorkspace workspace = new();
        ProjectInfo info = ProjectInfo.Create
        (
            id: ProjectId.CreateNewId(),
            version: VersionStamp.Create(),
            name: project.Name,
            assemblyName: project.AssemblyName ?? project.Name,
            language: LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            metadataReferences: references
        );
        Project recovered = workspace.AddProject(info);
        foreach (string file in files)
        {
            string text = await File.ReadAllTextAsync(file, cancellationToken);
            Document document = recovered.AddDocument
            (
                name: Path.GetFileName(file),
                text: SourceText.From(text),
                filePath: file
            );
            recovered = document.Project;
        }

        _logger.LogWarning
        (
            "Compiled {Count} code-behind files for {Project} without the web project.",
            files.Count,
            project.Name
        );
        return (workspace, recovered);
    }

    private static bool IsRecoverableCodeBehind(string path)
    {
        string name = Path.GetFileName(path);
        return (name.EndsWith(".aspx.cs", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".ascx.cs", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".master.cs", StringComparison.OrdinalIgnoreCase))
            && !name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
            && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }

    private static void NoteRole(string projectName, INamedTypeSymbol type, RoleCensus census)
    {
        if (type.TypeKind != TypeKind.Class || type.DeclaredAccessibility != Accessibility.Public)
        {
            return;
        }

        if (IsController(type))
        {
            census.ControllerTypeIds.Add(GetTypeId(type));
        }

        census.ProjectByTypeId[GetTypeId(type)] = projectName;
        string? suffix = ClassSuffix(type.Name);
        if (string.IsNullOrWhiteSpace(suffix))
        {
            return;
        }

        if (!census.SuffixCounts.TryGetValue(projectName, out Dictionary<string, int>? counts))
        {
            counts = new Dictionary<string, int>(StringComparer.Ordinal);
            census.SuffixCounts[projectName] = counts;
        }

        counts[suffix] = counts.TryGetValue(suffix, out int count) ? count + 1 : 1;
    }

    private static bool IsController(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current.Name is "Controller" or "ControllerBase")
            {
                return true;
            }
        }

        return type.GetAttributes().Any
        (
            attribute => attribute.AttributeClass?.Name is "ApiControllerAttribute" or "ControllerAttribute"
        );
    }

    private static string? ClassSuffix(string name)
    {
        Match match = ClassSuffixPattern.Match(name);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static void ApplyDiscoveredRoles(List<CodeNode> nodes, RoleCensus census)
    {
        Dictionary<string, string> majorityByProject = new(StringComparer.Ordinal);
        foreach ((string projectName, Dictionary<string, int> counts) in census.SuffixCounts)
        {
            int total = counts.Values.Sum();
            if (total == 0)
            {
                continue;
            }

            KeyValuePair<string, int> best = counts.MaxBy(pair => pair.Value);
            if (best.Value * 2 > total)
            {
                majorityByProject[projectName] = best.Key;
            }
        }

        for (int index = 0; index < nodes.Count; index++)
        {
            CodeNode node = nodes[index];
            if (!string.Equals(node.MemberKind, "Type", StringComparison.Ordinal))
            {
                continue;
            }

            if (census.ControllerTypeIds.Contains(node.MethodId))
            {
                nodes[index] = node with { Role = "Controller" };
                continue;
            }

            if (census.ProjectByTypeId.TryGetValue(node.MethodId, out string? projectOfType)
                && majorityByProject.TryGetValue(projectOfType, out string? suffix)
                && node.Name.EndsWith(suffix, StringComparison.Ordinal))
            {
                nodes[index] = node with { Role = suffix };
            }
        }
    }

    private static void AddProjectReferenceGraph(Solution solution, List<CodeNode> nodes, List<CodeEdge> edges)
    {
        DateTime now = DateTime.UtcNow;
        Dictionary<ProjectId, string> ids = [];
        foreach (Project project in solution.Projects)
        {
            string methodId = ClampId($"project:{project.Name}");
            ids[project.Id] = methodId;
            nodes.Add
            (
                new CodeNode
                (
                    MethodId: methodId,
                    Name: Truncate(project.Name, 256),
                    ClassName: Truncate(project.Name, 256),
                    Namespace: string.Empty,
                    Layer: "Other",
                    FilePath: Truncate(project.FilePath ?? project.Name, 500),
                    LineStart: null,
                    LineEnd: null,
                    Summary: null,
                    BodyHash: HashBody(null),
                    LastSeen: now,
                    Active: true,
                    MemberKind: "Project"
                )
            );
        }

        foreach (Project project in solution.Projects)
        {
            if (!ids.TryGetValue(project.Id, out string? callerId))
            {
                continue;
            }

            foreach (ProjectReference reference in project.ProjectReferences)
            {
                if (ids.TryGetValue(reference.ProjectId, out string? calleeId))
                {
                    edges.Add(new CodeEdge(callerId, calleeId, "references"));
                }
            }
        }
    }

    private sealed class RoleCensus
    {
        public Dictionary<string, Dictionary<string, int>> SuffixCounts { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ControllerTypeIds { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> ProjectByTypeId { get; } = new(StringComparer.Ordinal);
    }

    private static WebLinkHint? TryHintFromSyntax
    (
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        IMethodSymbol invoked,
        IMethodSymbol caller,
        CancellationToken cancellationToken
    )
    {
        string name = invoked.Name;
        if (name is not ("View" or "PartialView" or "GetFlurlRequest" or "GetFlurlRequestWithoutToken"))
        {
            return null;
        }

        List<string> values = [];
        foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
        {
            Optional<object?> constant = semanticModel.GetConstantValue(argument.Expression, cancellationToken);
            if (constant.HasValue && constant.Value is string text && !string.IsNullOrWhiteSpace(text))
            {
                values.Add(text);
                continue;
            }

            if (semanticModel.GetSymbolInfo(argument.Expression, cancellationToken).Symbol is IFieldSymbol field
                && field.HasConstantValue
                && field.ConstantValue is string fieldText
                && !string.IsNullOrWhiteSpace(fieldText))
            {
                values.Add(fieldText);
            }
        }

        string kind = name is "View" or "PartialView" ? "view" : "flurl";
        string? controller = caller.ContainingType?.Name;
        if (controller is not null && controller.EndsWith("Controller", StringComparison.Ordinal))
        {
            controller = controller[..^"Controller".Length];
        }

        return new WebLinkHint(GetMethodId(caller), kind, values, controller, caller.Name);
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];

    private sealed class CallOperationWalker
    (
        IMethodSymbol caller,
        HashSet<string> solutionAssemblies
    )
    : OperationWalker
    {
        public List<CodeEdge> Edges { get; } = [];

        public List<WebLinkHint> Hints { get; } = [];

        public List<IMethodSymbol> Targets { get; } = [];

        public override void VisitInvocation(IInvocationOperation operation)
        {
            Add(operation.TargetMethod);
            CollectHint(operation);
            base.VisitInvocation(operation);
        }

        public override void VisitObjectCreation(IObjectCreationOperation operation)
        {
            if (operation.Constructor is not null)
            {
                Add(operation.Constructor);
            }

            base.VisitObjectCreation(operation);
        }

        public override void VisitPropertyReference(IPropertyReferenceOperation operation)
        {
            if (operation.Property.GetMethod is not null)
            {
                Add(operation.Property.GetMethod);
            }

            if (operation.Property.SetMethod is not null
                && operation.Parent is IAssignmentOperation or ICompoundAssignmentOperation
                    or IIncrementOrDecrementOperation)
            {
                Add(operation.Property.SetMethod);
            }

            base.VisitPropertyReference(operation);
        }

        public override void VisitLocalFunction(ILocalFunctionOperation operation)
        {
            /* Local functions are indexed and walked as their own members. */
        }

        private void Add(IMethodSymbol target)
        {
            IMethodSymbol normalized = NormalizeTarget(target);
            if (IsSolutionSymbol(normalized, solutionAssemblies))
            {
                Targets.Add(target);
                Edges.Add(new CodeEdge(GetMethodId(caller), GetMethodId(normalized), "calls"));
            }
        }

        private void CollectHint(IInvocationOperation operation)
        {
            string name = operation.TargetMethod.Name;
            if (name is not ("View" or "PartialView" or "GetFlurlRequest" or "GetFlurlRequestWithoutToken"))
            {
                return;
            }

            List<string> values = [];
            foreach (IArgumentOperation argument in operation.Arguments)
            {
                values.AddRange(ReadConstantStrings(argument.Value));
            }

            string kind = name is "View" or "PartialView" ? "view" : "flurl";
            string? controller = caller.ContainingType?.Name;
            if (controller is not null && controller.EndsWith("Controller", StringComparison.Ordinal))
            {
                controller = controller[..^"Controller".Length];
            }

            Hints.Add(new WebLinkHint(GetMethodId(caller), kind, values, controller, caller.Name));
        }

        private static IEnumerable<string> ReadConstantStrings(IOperation operation)
        {
            IOperation value = operation;
            while (value is IConversionOperation conversion)
            {
                value = conversion.Operand;
            }

            if (value.ConstantValue.HasValue
                && value.ConstantValue.Value is string text
                && !string.IsNullOrWhiteSpace(text))
            {
                yield return text;
                yield break;
            }

            if (value is IFieldReferenceOperation field
                && field.Field.HasConstantValue
                && field.Field.ConstantValue is string fieldText
                && !string.IsNullOrWhiteSpace(fieldText))
            {
                yield return fieldText;
                yield break;
            }

            if (value is IArrayCreationOperation array && array.Initializer is not null)
            {
                foreach (IOperation element in array.Initializer.ElementValues)
                {
                    foreach (string nested in ReadConstantStrings(element))
                    {
                        yield return nested;
                    }
                }
            }
        }
    }
}
