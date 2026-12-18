using CodeGraph.Shared;
using Microsoft.Build.Locator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeGraph.Extractor;

/// <summary>
/// Indexes one solution into one source. The encryption key comes from config or the env var CODEGRAPH_ENCRYPTION_KEY.
/// </summary>
public static class ExtractionRunner
{
    /// <summary>
    /// Extracts the solution in <paramref name="options"/> and saves that source.
    /// </summary>
    public static async Task<int> ExecuteAsync(CodeGraphOptions options, bool forceFull, bool forceDiff)
    {
        if (forceFull && forceDiff)
        {
            Console.Error.WriteLine("Use either --full or --diff, not both.");
            return 2;
        }

        options.EncryptionKey = CodeGraphKey.Resolve(options.EncryptionKey);
        if (string.IsNullOrWhiteSpace(options.ChangelogDirectory))
        {
            string solutionDirectory = Path.GetDirectoryName(options.SolutionPath) ?? string.Empty;
            options.ChangelogDirectory = Path.Combine(solutionDirectory, ".codegraph", "changelog");
        }

        RegisterMsBuild();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder
        (
            new HostApplicationBuilderSettings
            {
                Args = [],
                ContentRootPath = AppContext.BaseDirectory
            }
        );
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole
        (
            console =>
            {
                console.SingleLine = true;
                console.TimestampFormat = "HH:mm:ss ";
            }
        );
        builder.Services.AddSingleton<IOptions<CodeGraphOptions>>(Options.Create(options));
        builder.Services.AddSingleton<CodeGraphRepository>();
        builder.Services.AddSingleton<RoslynGraphExtractor>();

        using IHost host = builder.Build();
        using IServiceScope scope = host.Services.CreateScope();
        ILogger logger = scope.ServiceProvider
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("CodeGraph");
        try
        {
            return await RunAsync(scope.ServiceProvider, options, forceFull, forceDiff, logger);
        }
        catch (Exception exception)
        {
            logger.LogCritical(exception, "CodeGraph extraction failed.");
            return 1;
        }
    }

    private static async Task<int> RunAsync
    (
        IServiceProvider services,
        CodeGraphOptions options,
        bool forceFull,
        bool forceDiff,
        ILogger logger
    )
    {
        CodeGraphRepository repository = services.GetRequiredService<CodeGraphRepository>();
        RoslynGraphExtractor extractor = services.GetRequiredService<RoslynGraphExtractor>();
        int existingCount = await repository.GetNodeCountAsync();
        bool fullBuild = forceFull || existingCount == 0;
        if (forceDiff && existingCount == 0)
        {
            logger.LogWarning("Nodes is empty; running a full build even though --diff was supplied.");
        }

        string sourceId = string.IsNullOrWhiteSpace(options.SourceId) ? "main" : options.SourceId;
        logger.LogInformation
        (
            "Starting {Mode} extraction for {SourceId} from {SolutionPath}",
            fullBuild ? "full" : "diff",
            sourceId,
            options.SolutionPath
        );
        ExtractionResult extraction = await extractor.ExtractAsync(CancellationToken.None);
        MergedGraph merged = GraphMerger.Merge(options, extraction, logger);
        bool dbImported = merged.DbImported;
        extraction = new ExtractionResult(merged.Nodes, merged.Edges, extraction.Failures, extraction.WebHints, extraction.Load);
        IReadOnlyDictionary<string, CodeNode> existing;
        bool legacyMigration = false;
        try
        {
            existing = await repository.GetAllNodesAsync();
        }
        catch (CodeGraphLegacyPlaintextException) when (fullBuild)
        {
            logger.LogWarning("Stored nodes are plaintext. This full build will replace them with ciphertext.");
            existing = new Dictionary<string, CodeNode>(StringComparer.Ordinal);
            legacyMigration = true;
        }

        if (options.EnableDbGraph && !dbImported)
        {
            List<CodeNode> keptTables = existing.Values
                .Where(node => node.MethodId.StartsWith("db:table:", StringComparison.Ordinal))
                .ToList();
            List<CodeEdge> keptEdges = fullBuild
                ? (await repository.GetDatabaseEdgesAsync(existing.Keys)).ToList()
                : [];
            if (keptTables.Count > 0 || keptEdges.Count > 0)
            {
                logger.LogWarning
                (
                    "Keeping {Tables} table nodes and {Edges} database edges because the export was not imported.",
                    keptTables.Count,
                    keptEdges.Count
                );
                extraction = new ExtractionResult
                (
                    extraction.Nodes.Concat(keptTables)
                        .GroupBy(node => node.MethodId, StringComparer.Ordinal)
                        .Select(group => group.First())
                        .ToList(),
                    extraction.Edges.Concat(keptEdges).Distinct().ToList(),
                    extraction.Failures,
                    extraction.WebHints
                );
            }
        }

        HashSet<string> foundIds = extraction.Nodes
            .Select(node => node.MethodId)
            .ToHashSet(StringComparer.Ordinal);
        List<CodeNode> newNodes = extraction.Nodes
            .Where(node => !existing.ContainsKey(node.MethodId))
            .ToList();
        List<CodeNode> changedNodes = extraction.Nodes
            .Where
            (
                node => existing.TryGetValue(node.MethodId, out CodeNode? old)
                    && (!old.Active
                        || !string.Equals(node.BodyHash, old.BodyHash, StringComparison.Ordinal))
            )
            .ToList();
        List<CodeNode> removedNodes = existing.Values
            .Where(node => node.Active && !foundIds.Contains(node.MethodId))
            .ToList();
        HashSet<string> affectedIds = newNodes
            .Concat(changedNodes)
            .Select(node => node.MethodId)
            .ToHashSet(StringComparer.Ordinal);

        foreach (CodeEdge edge in extraction.Edges.Where(edge => edge.EdgeType == "implements"))
        {
            if (affectedIds.Contains(edge.CalleeId))
            {
                affectedIds.Add(edge.CallerId);
            }
        }

        HashSet<string> extraEdgeTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "http", "route", "renders", "contains", "references", "reads", "writes"
        };
        if (options.EnableDbGraph)
        {
            extraEdgeTypes.Add("executes");
        }

        if (dbImported)
        {
            extraEdgeTypes.Add("reads");
            extraEdgeTypes.Add("writes");
            extraEdgeTypes.Add("joins");
        }

        IReadOnlyCollection<CodeNode> nodesToSave = extraction.Nodes;
        IReadOnlyCollection<CodeEdge> edgesToSave = fullBuild
            ? extraction.Edges
            : extraction.Edges
                .Where
                (
                    edge => affectedIds.Contains(edge.CallerId) || extraEdgeTypes.Contains(edge.EdgeType)
                )
                .ToList();

        await repository.SaveExtractionAsync
        (
            nodesToSave,
            edgesToSave,
            affectedIds,
            removedNodes.Select(node => node.MethodId).ToList(),
            fullBuild,
            replaceDatabaseEdges: dbImported,
            replaceExecutes: options.EnableDbGraph
        );
        if (legacyMigration)
        {
            logger.LogInformation("Skipped the changelog because this full build replaced plaintext rows.");
        }
        else
        {
            await ChangelogWriter.WriteAsync(options.ChangelogDirectory, newNodes, changedNodes, removedNodes);
        }

        logger.LogInformation
        (
            "Indexed {Total} members: {New} new, {Changed} changed, {Removed} removed, {Edges} edges.",
            extraction.Nodes.Count,
            newNodes.Count,
            changedNodes.Count,
            removedNodes.Count,
            extraction.Edges.Count
        );
        if (extraction.Failures.Count > 0)
        {
            logger.LogError("Extraction completed with {Count} failures.", extraction.Failures.Count);
            foreach (string failure in extraction.Failures)
            {
                logger.LogError("{Failure}", failure);
            }

            return 1;
        }

        return 0;
    }

    internal static void RegisterMsBuild()
    {
        if (MSBuildLocator.IsRegistered)
        {
            return;
        }

        /* Self-contained CodeGraph.exe: QueryVisualStudioInstances can throw DllNotFoundException on hostfxr. Prefer known paths first. */
        string? configuredMsBuildPath = Environment.GetEnvironmentVariable("CODEGRAPH_MsBuildPath");
        if (!string.IsNullOrWhiteSpace(configuredMsBuildPath) && Directory.Exists(configuredMsBuildPath))
        {
            MSBuildLocator.RegisterMSBuildPath(configuredMsBuildPath);
            return;
        }

        string[] candidatePaths =
        [
            @"C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin",
            @"C:\Program Files\Microsoft Visual Studio\18\Professional\MSBuild\Current\Bin",
            @"C:\Program Files\Microsoft Visual Studio\18\Enterprise\MSBuild\Current\Bin",
            @"C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin",
            @"C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin",
            @"C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin",
            @"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin"
        ];
        string? msBuildPath = candidatePaths.FirstOrDefault(Directory.Exists);
        if (!string.IsNullOrWhiteSpace(msBuildPath))
        {
            MSBuildLocator.RegisterMSBuildPath(msBuildPath);
            return;
        }

        try
        {
            VisualStudioInstance[] instances =
            [
                .. MSBuildLocator.QueryVisualStudioInstances().OrderByDescending(instance => instance.Version)
            ];
            if (instances.Length > 0)
            {
                MSBuildLocator.RegisterInstance(instances[0]);
                return;
            }
        }
        catch (DllNotFoundException)
        {
            /* Single-file publish cannot resolve hostfxr for SDK discovery. */
        }

        throw new InvalidOperationException
        (
            "No MSBuild instance was found. Install Visual Studio 2022+ or Build Tools, then rerun the extractor."
        );
    }
}
