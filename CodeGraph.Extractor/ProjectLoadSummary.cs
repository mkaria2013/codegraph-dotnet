using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CodeGraph.Extractor;

/// <summary>
/// The C# projects that a solution lists, how many of them loaded, and why the others did not.
/// </summary>
/// <param name="Total">Number of C# projects in the solution file.</param>
/// <param name="Loaded">Number of those projects that the workspace loaded.</param>
/// <param name="Reasons">Failure reasons with the number of projects for each, largest first.</param>
public sealed record ProjectLoadSummary(int Total, int Loaded, IReadOnlyList<(string Reason, int Count)> Reasons)
{
    public const double MaxFailureShare = 0.20;

    public int Failed => Math.Max(0, Total - Loaded);

    public double FailureShare => Total == 0 ? 0 : (double)Failed / Total;

    public bool TooManyFailures => Total > 0 && FailureShare > MaxFailureShare;

    public string Line => $"Loaded {Loaded} of {Total} projects";

    public string TopReasons(int count = 3) =>
        string.Join("; ", Reasons.Take(count).Select(item => $"{item.Reason} ({item.Count})"));

    /// <summary>Gives a short reason for one workspace failure message, or null when the message is not about a C# project.</summary>
    public static string? Classify(string message)
    {
        if (message.Contains("is not associated with a language", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Match sdk = Regex.Match(message, @"NETSDK1045.*?\.NET (?<v>\d+(?:\.\d+)?)", RegexOptions.Singleline);
        if (sdk.Success)
        {
            return $"requires .NET {sdk.Groups["v"].Value.Split('.')[0]} SDK";
        }

        Match package = Regex.Match(message, @"NU1202.*?(?:net|\.NETCoreApp,Version=v)(?<v>\d+)\.\d", RegexOptions.Singleline);
        if (message.Contains("NU1202", StringComparison.Ordinal))
        {
            return package.Success ? "package needs a newer .NET (NU1202)" : "package does not support the target framework (NU1202)";
        }

        if (message.Contains("A compatible .NET SDK was not found", StringComparison.OrdinalIgnoreCase)
            || message.Contains("global.json", StringComparison.OrdinalIgnoreCase))
        {
            return "no matching .NET SDK (global.json)";
        }

        if (message.Contains("NU1101", StringComparison.Ordinal) || message.Contains("NU1301", StringComparison.Ordinal))
        {
            return "NuGet restore missing or failed";
        }

        if (message.Contains("project.assets.json", StringComparison.OrdinalIgnoreCase))
        {
            return "NuGet restore missing (project.assets.json)";
        }

        int marker = message.IndexOf("with message:", StringComparison.Ordinal);
        string text = marker >= 0 ? message[(marker + "with message:".Length)..] : message;
        string clean = Regex.Replace(text, @"[A-Za-z]:\\[^\s'""]+|'[^']+'", string.Empty).Trim();
        int stop = clean.IndexOf(". ", StringComparison.Ordinal);
        if (stop > 0)
        {
            clean = clean[..stop];
        }

        return clean.Length > 90 ? clean[..90] : clean;
    }

    public static ProjectLoadSummary Build
    (
        IReadOnlyCollection<string> listedProjects,
        IEnumerable<string?> loadedProjectPaths,
        IReadOnlyDictionary<string, string> reasonByProject
    )
    {
        HashSet<string> loaded = loadedProjectPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> failed = listedProjects
            .Select(Path.GetFullPath)
            .Where(path => !loaded.Contains(path))
            .ToList();
        List<(string Reason, int Count)> reasons = failed
            .GroupBy(path => reasonByProject.TryGetValue(path, out string? reason) ? reason : "no reason reported")
            .Select(group => (group.Key, group.Count()))
            .OrderByDescending(item => item.Item2)
            .ToList();
        return new ProjectLoadSummary(listedProjects.Count, listedProjects.Count - failed.Count, reasons);
    }
}

/// <summary>Reads the project list of a .sln or .slnx file.</summary>
internal static class SolutionProjectList
{
    private static readonly Regex SolutionProject = new
    (
        @"=\s*""(?<name>[^""]+)""\s*,\s*""(?<path>[^""]+)""",
        RegexOptions.Compiled
    );

    public static bool IsSlnx(string solutionPath) =>
        solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns (name, full path) of every .csproj in the solution file. The path may not exist on disk.
    /// </summary>
    public static IReadOnlyList<(string Name, string Path)> Read(string solutionPath)
    {
        string directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(solutionPath)) ?? string.Empty;
        List<(string, string)> projects = [];
        if (IsSlnx(solutionPath))
        {
            XDocument document = XDocument.Load(solutionPath);
            foreach (XElement element in document.Descendants().Where(item => item.Name.LocalName == "Project"))
            {
                string? path = element.Attribute("Path")?.Value;
                if (!string.IsNullOrWhiteSpace(path))
                {
                    Add(projects, directory, System.IO.Path.GetFileNameWithoutExtension(path), path);
                }
            }
        }
        else
        {
            foreach (string line in File.ReadLines(solutionPath))
            {
                if (!line.StartsWith("Project(", StringComparison.Ordinal))
                {
                    continue;
                }

                Match match = SolutionProject.Match(line);
                if (match.Success)
                {
                    Add(projects, directory, match.Groups["name"].Value, match.Groups["path"].Value);
                }
            }
        }

        return projects.DistinctBy(item => item.Item2, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void Add(List<(string, string)> projects, string directory, string name, string relative)
    {
        if (!relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string full = System.IO.Path.GetFullPath
        (
            System.IO.Path.Combine(directory, relative.Replace('/', System.IO.Path.DirectorySeparatorChar).Replace('\\', System.IO.Path.DirectorySeparatorChar))
        );
        projects.Add((name, full));
    }
}
