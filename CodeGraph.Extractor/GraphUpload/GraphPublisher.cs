using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CodeGraph.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeGraph.Extractor.Publish;

/// <summary>
/// Settings of the --publish mode.
/// </summary>
public sealed class PublishOptions
{
    public string SolutionPath { get; set; } = string.Empty;

    public string ProductId { get; set; } = string.Empty;

    public string SourceId { get; set; } = string.Empty;

    public string? Url { get; set; }

    public string? Secret { get; set; }

    public string? OutFile { get; set; }

    public string? DbGraphPath { get; set; }

    public int MaxCommits { get; set; } = 300;

    /// <summary>Keep going when more than 20 percent of the projects did not load. The default stops with exit code 3.</summary>
    public bool AllowPartial { get; set; }

    /// <summary>Chunk size limit in bytes. The default and the maximum are 2 MiB. Smaller values are for tests.</summary>
    public int ChunkBytes { get; set; } = ChunkBuilder.MaxChunkBytes;
}

/// <summary>
/// The extraction stopped because too many projects did not load.
/// </summary>
public sealed class PartialLoadException(ProjectLoadSummary summary) : Exception
{
    public ProjectLoadSummary Summary { get; } = summary;

    public override string Message =>
        $"{summary.Line}. {summary.Failed} projects ({summary.FailureShare:P0}) did not load. Top reasons: {summary.TopReasons()}. "
        + "Fix the cause, or use --allow-partial to keep the partial graph.";
}

/// <summary>
/// Extracts a solution and writes the graph to a file or uploads it to Forge. No SQL Server is used.
/// </summary>
public static class GraphPublisher
{
    public static async Task<int> RunAsync(PublishOptions publish)
    {
        if (string.IsNullOrWhiteSpace(publish.SolutionPath) || !File.Exists(publish.SolutionPath))
        {
            Console.Error.WriteLine("--solution must name an existing solution file.");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(publish.ProductId) || string.IsNullOrWhiteSpace(publish.SourceId))
        {
            Console.Error.WriteLine("--publish requires --product and --source.");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(publish.Url) && string.IsNullOrWhiteSpace(publish.OutFile))
        {
            Console.Error.WriteLine("--publish requires --url or --out.");
            return 2;
        }

        if (!string.IsNullOrWhiteSpace(publish.Url) && string.IsNullOrWhiteSpace(publish.Secret))
        {
            Console.Error.WriteLine("The upload secret is missing. Use --secret or the env var CODEGRAPH_UPLOAD_SECRET.");
            return 2;
        }

        Stopwatch clock = Stopwatch.StartNew();
        publish.SolutionPath = Path.GetFullPath(publish.SolutionPath);
        string solutionDirectory = Path.GetDirectoryName(publish.SolutionPath) ?? string.Empty;
        using ILoggerFactory loggers = LoggerFactory.Create
        (
            builder => builder.AddSimpleConsole(console =>
            {
                console.SingleLine = true;
                console.TimestampFormat = "HH:mm:ss ";
            })
        );
        ILogger logger = loggers.CreateLogger("CodeGraph");
        CodeGraphOptions options = new()
        {
            SolutionPath = publish.SolutionPath,
            ProductId = publish.ProductId,
            SourceId = publish.SourceId,
            EnableDbGraph = !string.IsNullOrWhiteSpace(publish.DbGraphPath),
            DbGraphPath = publish.DbGraphPath ?? string.Empty
        };

        try
        {
            PublishGraph graph;
            try
            {
                graph = await BuildGraphAsync(options, publish, solutionDirectory, loggers, logger);
            }
            catch (PartialLoadException exception)
            {
                Console.Error.WriteLine(exception.Message);
                return 3;
            }

            logger.LogInformation
            (
                "Graph ready: {Nodes} nodes, {Edges} edges, {Commits} commits in {Seconds:0.0} s.",
                graph.Nodes.Count,
                graph.Edges.Count,
                graph.Commits.Count,
                clock.Elapsed.TotalSeconds
            );

            logger.LogInformation("{Summary}", QualitySummary(graph));

            if (!string.IsNullOrWhiteSpace(publish.OutFile))
            {
                string path = Path.GetFullPath(publish.OutFile);
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                await using FileStream stream = File.Create(path);
                await JsonSerializer.SerializeAsync(stream, graph, PublishJson.Options);
                logger.LogInformation("Wrote {Path} ({Bytes} bytes). Nothing was uploaded.", path, stream.Length);
                return 0;
            }

            string uploadId = Guid.NewGuid().ToString();
            IReadOnlyList<byte[]> bodies = ChunkBuilder.Build(graph, uploadId, Math.Clamp(publish.ChunkBytes, 16 * 1024, ChunkBuilder.MaxChunkBytes));
            logger.LogInformation("Uploading {Count} chunks. Upload id {UploadId}.", bodies.Count, uploadId);
            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(120) };
            ChunkUploader uploader = new(client, publish.Url!, publish.Secret!, message => logger.LogInformation("{Message}", message));
            string response = await uploader.UploadAsync(bodies);
            Console.WriteLine("Server response: " + response);
            logger.LogInformation("Upload finished in {Seconds:0.0} s.", clock.Elapsed.TotalSeconds);
            return 0;
        }
        catch (UploadRejectedException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
        catch (Exception exception)
        {
            logger.LogCritical(exception, "CodeGraph publish failed.");
            return 1;
        }
    }

    /// <summary>
    /// One line with the numbers a reader checks first: routes, tables, procedures and database edges.
    /// </summary>
    public static string QualitySummary(PublishGraph graph)
    {
        int routes = graph.Nodes.Count(node => !string.IsNullOrEmpty(node.Route));
        int tables = graph.Nodes.Count(node => node.Layer == "Table");
        int procedures = graph.Nodes.Count(node => node.Kind == "Procedure");
        int Edges(string type) => graph.Edges.Count(edge => edge.Type == type);
        return $"Quality: {routes} routes, {tables} tables, {procedures} procedures, {Edges("executes")} executes edges, {Edges("reads")} reads edges, {Edges("writes")} writes edges.";
    }

    /// <summary>
    /// Runs the extraction and the merge, then maps the result to the contract shapes. It opens no SQL connection.
    /// </summary>
    public static async Task<PublishGraph> BuildGraphAsync
    (
        CodeGraphOptions options,
        PublishOptions publish,
        string solutionDirectory,
        ILoggerFactory loggers,
        ILogger logger
    )
    {
        ExtractionRunner.RegisterMsBuild();
        RoslynGraphExtractor extractor = new
        (
            Options.Create(options),
            loggers.CreateLogger<RoslynGraphExtractor>()
        );
        logger.LogInformation("Extracting {Solution}", options.SolutionPath);
        ExtractionResult extraction = await extractor.ExtractAsync(CancellationToken.None);
        if (extraction.Failures.Count > 0)
        {
            logger.LogWarning("Extraction had {Count} failures. The graph can be partial.", extraction.Failures.Count);
            foreach (string failure in extraction.Failures.Take(10))
            {
                logger.LogWarning("{Failure}", failure);
            }
        }

        if (extraction.Load is { TooManyFailures: true } load && !publish.AllowPartial)
        {
            throw new PartialLoadException(load);
        }

        MergedGraph merged = GraphMerger.Merge(options, extraction, logger);
        List<GraphNodeDto> nodes = merged.Nodes
            .Select(node => ContractMapper.Map(node, solutionDirectory))
            .ToList();
        List<GraphEdgeDto> edges = merged.Edges
            .Select(ContractMapper.Map)
            .Distinct()
            .ToList();
        if (nodes.Count == 0)
        {
            throw new InvalidOperationException("The extraction found no code members.");
        }

        IReadOnlyList<GraphCommitDto> commits = GitHistory.Read
        (
            solutionDirectory,
            publish.MaxCommits,
            nodes,
            message => logger.LogInformation("{Message}", message)
        );
        string version = typeof(GraphPublisher).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?.Split('+')[0] ?? "1.0.0";
        GraphMetaDto meta = new
        (
            publish.ProductId,
            publish.SourceId,
            Path.GetFileName(publish.SolutionPath),
            GitHistory.CurrentRef(solutionDirectory) ?? "unknown",
            DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            "CodeGraph " + version,
            new GraphCountsDto(nodes.Count, edges.Count, commits.Count)
        );
        return new PublishGraph(meta, nodes, edges, commits);
    }
}
