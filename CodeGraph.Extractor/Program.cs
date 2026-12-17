using CodeGraph.Extractor;
using CodeGraph.Shared;
using Microsoft.Extensions.Configuration;

IConfiguration configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
    .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false)
    .AddEnvironmentVariables(prefix: "CODEGRAPH_")
    .Build();

CodeGraphOptions options = new();
configuration.GetSection(CodeGraphOptions.SectionName).Bind(options);
options.EncryptionKey = CodeGraphKey.Resolve(options.EncryptionKey);
ApplyArguments(options, args);

bool forceFull = args.Contains("--full", StringComparer.OrdinalIgnoreCase);
bool forceDiff = args.Contains("--diff", StringComparer.OrdinalIgnoreCase);
return await ExtractionRunner.ExecuteAsync(options, forceFull, forceDiff);

static void ApplyArguments(CodeGraphOptions options, string[] args)
{
    string? connection = ReadArgument(args, "--connection");
    string? source = ReadArgument(args, "--source");
    string? solution = ReadArgument(args, "--solution");
    string? product = ReadArgument(args, "--product");
    if (!string.IsNullOrWhiteSpace(connection))
    {
        options.ConnectionString = connection;
    }

    if (!string.IsNullOrWhiteSpace(source))
    {
        options.SourceId = source;
    }

    if (!string.IsNullOrWhiteSpace(solution))
    {
        options.SolutionPath = solution;
    }

    if (!string.IsNullOrWhiteSpace(product))
    {
        options.ProductId = product;
    }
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
