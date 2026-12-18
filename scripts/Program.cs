using CodeGraph.Extractor;
using CodeGraph.Extractor.Publish;
using CodeGraph.McpServer;
using CodeGraph.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

bool setup = args.Contains("--setup", StringComparer.OrdinalIgnoreCase);
bool forceFull = args.Contains("--full", StringComparer.OrdinalIgnoreCase);
bool forceDiff = args.Contains("--diff", StringComparer.OrdinalIgnoreCase);
bool publish = args.Contains("--publish", StringComparer.OrdinalIgnoreCase);
int modes = (setup ? 1 : 0) + (forceFull ? 1 : 0) + (forceDiff ? 1 : 0) + (publish ? 1 : 0);
if (modes > 1)
{
    Console.Error.WriteLine("Use one of --setup, --full, --diff, or --publish.");
    return 2;
}

if (publish)
{
    return await RunPublishAsync(args);
}

if (setup || forceFull || forceDiff)
{
    return await RunCommandAsync(args, setup, forceFull, forceDiff);
}

return await RunMcpAsync(args);

static async Task<int> RunPublishAsync(string[] args)
{
    int commits = 300;
    string? commitsText = ReadArgument(args, "--commits");
    if (commitsText is not null && (!int.TryParse(commitsText, out commits) || commits < 0))
    {
        Console.Error.WriteLine("--commits must be a number of 0 or more.");
        return 2;
    }

    PublishOptions options = new()
    {
        SolutionPath = ReadArgument(args, "--solution") ?? string.Empty,
        ProductId = ReadArgument(args, "--product") ?? string.Empty,
        SourceId = ReadArgument(args, "--source") ?? string.Empty,
        Url = ReadArgument(args, "--url"),
        Secret = ReadArgument(args, "--secret") ?? Environment.GetEnvironmentVariable("CODEGRAPH_UPLOAD_SECRET"),
        OutFile = ReadArgument(args, "--out"),
        DbGraphPath = ReadArgument(args, "--db-graph"),
        AllowPartial = args.Contains("--allow-partial", StringComparer.OrdinalIgnoreCase),
        MaxCommits = Math.Min(commits, 300),
        ChunkBytes = int.TryParse(ReadArgument(args, "--chunk-bytes"), out int chunkBytes) ? chunkBytes : ChunkBuilder.DefaultChunkBytes
    };
    return await GraphPublisher.RunAsync(options);
}

static async Task<int> RunCommandAsync(string[] args, bool setup, bool forceFull, bool forceDiff)
{
    string? connection = ReadArgument(args, "--connection");
    string? source = ReadArgument(args, "--source");
    string? solution = ReadArgument(args, "--solution");
    string product = ReadArgument(args, "--product") ?? "default";
    string? dbGraph = ReadArgument(args, "--db-graph");
    if (string.IsNullOrWhiteSpace(connection))
    {
        Console.Error.WriteLine("--connection is required.");
        return 2;
    }

    if (setup)
    {
        await CodeGraphSchema.ApplyAsync(connection);
        await CodeGraphSchema.WriteConnectionFileAsync(AppContext.BaseDirectory, connection, product);
        Console.WriteLine("CodeGraph schema is ready.");
        return 0;
    }

    if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(solution))
    {
        Console.Error.WriteLine("--full and --diff require --source and --solution.");
        return 2;
    }

    CodeGraphOptions options = new()
    {
        ConnectionString = connection,
        SourceId = source,
        SolutionPath = solution,
        ProductId = product,
        EncryptionKey = CodeGraphKey.Resolve(null),
        ReadByProduct = false,
        EnableDbGraph = !string.IsNullOrWhiteSpace(dbGraph),
        DbGraphPath = dbGraph ?? string.Empty
    };
    return await ExtractionRunner.ExecuteAsync(options, forceFull, forceDiff);
}

static async Task<int> RunMcpAsync(string[] args)
{
    HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
    builder.Configuration.Sources.Clear();
    builder.Configuration
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
        .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false)
        .AddEnvironmentVariables(prefix: "CODEGRAPH_");
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Services.Configure<CodeGraphOptions>(builder.Configuration.GetSection(CodeGraphOptions.SectionName));
    builder.Services.PostConfigure<CodeGraphOptions>
    (
        options =>
        {
            options.EncryptionKey = CodeGraphKey.Resolve(options.EncryptionKey);
            options.ReadByProduct = true;
            if (string.IsNullOrWhiteSpace(options.ProductId))
            {
                options.ProductId = "default";
            }
        }
    );
    builder.Services.AddSingleton<CodeGraphRepository>();
    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithTools<CodeGraphTools>();

    await builder.Build().RunAsync();
    return 0;
}

static string? ReadArgument(string[] args, string name)
{
    for (int index = 0; index < args.Length - 1; index++)
    {
        if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
        {
            return args[index + 1];
        }
    }

    return null;
}
