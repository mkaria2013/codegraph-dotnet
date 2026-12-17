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

    /// <summary>Chunk size limit in bytes. The default and the maximum are 2 MiB. Smaller values are for tests.</summary>
    public int ChunkBytes { get; set; } = ChunkBuilder.MaxChunkBytes;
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
            PublishGraph graph = await BuildGraphAsync(options, publish, solutionDirectory, loggers, logger);
            logger.LogInformation
            (
                "Graph ready: {Nodes} nodes, {Edges} edges, {Commits} commits in {Seconds:0.0} s.",
                graph.Nodes.Count,
                graph.Edges.Count,
                graph.Commits.Count,
                clock.Elapsed.TotalSeconds
            );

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
