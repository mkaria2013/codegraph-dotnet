using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace CodeGraph.Extractor;

internal static class ClassicSolutionLoader
{
    private static readonly Regex SolutionProject = new
    (
        @"=\s*""(?<name>[^""]+)""\s*,\s*""(?<path>[^""]+)""",
        RegexOptions.Compiled
    );

    private static readonly string FrameworkDirectory = Path.Combine
    (
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        "Reference Assemblies",
        "Microsoft",
        "Framework",
        ".NETFramework",
        "v4.8"
    );

    public static Solution Load(AdhocWorkspace workspace, string solutionPath)
    {
        string solutionDirectory = Path.GetDirectoryName(solutionPath) ?? string.Empty;
        List<ClassicProject> projects = ParseSolution(solutionDirectory, solutionPath);
        Dictionary<string, ClassicProject> byPath = projects.ToDictionary
        (
            project => project.ProjectPath,
            StringComparer.OrdinalIgnoreCase
        );
        List<ClassicProject> ordered = OrderProjects(projects, byPath);
        Dictionary<string, ProjectId> ids = ordered.ToDictionary
        (
            project => project.ProjectPath,
            _ => ProjectId.CreateNewId(),
            StringComparer.OrdinalIgnoreCase
        );

        foreach (ClassicProject project in ordered)
        {
            IEnumerable<ProjectReference> references = project.ProjectReferencePaths
                .Where(ids.ContainsKey)
                .Select(path => new ProjectReference(ids[path]));
            ProjectInfo info = ProjectInfo.Create
            (
                id: ids[project.ProjectPath],
                version: VersionStamp.Create(),
                name: project.Name,
                assemblyName: project.AssemblyName,
                language: LanguageNames.CSharp,
                filePath: project.ProjectPath,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                metadataReferences: project.MetadataReferences,
                projectReferences: references
            );
            workspace.AddProject(info);
        }

        Solution snapshot = workspace.CurrentSolution;
        foreach (ClassicProject project in ordered)
        {
            Project? current = snapshot.GetProject(ids[project.ProjectPath]);
            if (current is null)
            {
                continue;
            }

            foreach (string file in project.SourceFiles)
            {
                string text = File.ReadAllText(file);
                current = current.AddDocument
                (
                    name: Path.GetFileName(file),
                    text: SourceText.From(text),
                    filePath: file
                ).Project;
            }

            snapshot = current.Solution;
        }

        if (!workspace.TryApplyChanges(snapshot))
        {
            throw new InvalidOperationException("Could not apply classic project documents to the workspace.");
        }

        return workspace.CurrentSolution;
    }

    private static List<ClassicProject> ParseSolution(string solutionDirectory, string solutionPath)
    {
        List<ClassicProject> projects = [];
        foreach (string line in File.ReadLines(solutionPath))
        {
            if (!line.StartsWith("Project(", StringComparison.Ordinal))
            {
                continue;
            }

            Match match = SolutionProject.Match(line);
            if (!match.Success)
            {
                continue;
            }

            string projectFile = match.Groups["path"].Value;
            if (!projectFile.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string name = match.Groups["name"].Value;
            string projectPath = Path.GetFullPath
            (
                Path.Combine(solutionDirectory, projectFile.Replace('/', Path.DirectorySeparatorChar))
            );
            if (!File.Exists(projectPath))
            {
                continue;
            }

            projects.Add(ReadProject(name, projectPath));
        }

        return projects;
    }

    private static ClassicProject ReadProject(string name, string projectPath)
    {
        XDocument document = XDocument.Load(projectPath);
        XNamespace ns = document.Root?.Name.Namespace ?? XNamespace.None;
        string projectDirectory = Path.GetDirectoryName(projectPath) ?? string.Empty;
        string? assemblyName = document.Descendants(ns + "AssemblyName").FirstOrDefault()?.Value;
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            assemblyName = name;
        }

        bool webProject = document
            .Descendants(ns + "ProjectTypeGuids")
            .Any(node => (node.Value ?? string.Empty).Contains("349c5851-65df-11da-9384-00065b846f21", StringComparison.OrdinalIgnoreCase));
        List<string> sources = webProject
            ? Directory.EnumerateFiles(projectDirectory, "*.*", SearchOption.AllDirectories)
                .Where(IsCodeBehind)
                .ToList()
            : document.Descendants(ns + "Compile")
                .Select(node => node.Attribute("Include")?.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .SelectMany(value => ExpandCompile(projectDirectory, value!))
                .Where(IsSourceFile)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        if (!webProject && sources.Count == 0 && Directory.Exists(projectDirectory))
        {
            sources = Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
                .Where(IsSourceFile)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        List<string> projectReferences = document.Descendants(ns + "ProjectReference")
            .Select(node => node.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => Path.GetFullPath(Path.Combine(projectDirectory, value!.Replace('/', Path.DirectorySeparatorChar))))
            .ToList();
        List<MetadataReference> metadata = [];
        foreach (string hint in document.Descendants(ns + "HintPath").Select(node => node.Value))
        {
            string hintPath = Path.GetFullPath(Path.Combine(projectDirectory, hint.Replace('/', Path.DirectorySeparatorChar)));
            if (File.Exists(hintPath))
            {
                metadata.Add(MetadataReference.CreateFromFile(hintPath));
            }
        }

        foreach (XElement reference in document.Descendants(ns + "Reference"))
        {
            string? include = reference.Attribute("Include")?.Value;
            if (string.IsNullOrWhiteSpace(include) || reference.Element(ns + "HintPath") is not null)
            {
                continue;
            }

            string assembly = include.Split(',')[0].Trim();
            string frameworkPath = Path.Combine(FrameworkDirectory, assembly + ".dll");
            if (File.Exists(frameworkPath))
            {
                metadata.Add(MetadataReference.CreateFromFile(frameworkPath));
            }
        }

        string coreLibrary = Path.Combine(FrameworkDirectory, "mscorlib.dll");
        if (File.Exists(coreLibrary))
        {
            metadata.Add(MetadataReference.CreateFromFile(coreLibrary));
        }

        return new ClassicProject(name, projectPath, assemblyName, sources, projectReferences, metadata);
    }

    private static List<ClassicProject> OrderProjects
    (
        List<ClassicProject> projects,
        Dictionary<string, ClassicProject> byPath
    )
    {
        Dictionary<string, int> remaining = projects.ToDictionary
        (
            project => project.ProjectPath,
            project => project.ProjectReferencePaths.Count(byPath.ContainsKey),
            StringComparer.OrdinalIgnoreCase
        );
        List<ClassicProject> ordered = [];
        HashSet<string> ready = remaining
            .Where(pair => pair.Value == 0)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (ready.Count > 0)
        {
            string path = ready.First();
            ready.Remove(path);
            ClassicProject project = byPath[path];
            ordered.Add(project);
            foreach (ClassicProject dependent in projects)
            {
                if (!dependent.ProjectReferencePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                remaining[dependent.ProjectPath]--;
                if (remaining[dependent.ProjectPath] == 0)
                {
                    ready.Add(dependent.ProjectPath);
                }
            }
        }

        foreach (ClassicProject project in projects)
        {
            if (ordered.All(item => !string.Equals(item.ProjectPath, project.ProjectPath, StringComparison.OrdinalIgnoreCase)))
            {
                ordered.Add(project);
            }
        }

        return ordered;
    }

    private static IEnumerable<string> ExpandCompile(string projectDirectory, string include)
    {
        string normalized = include.Replace('/', Path.DirectorySeparatorChar);
        if (!normalized.Contains('*'))
        {
            yield return Path.GetFullPath(Path.Combine(projectDirectory, normalized));
            yield break;
        }

        string directory = Path.GetDirectoryName(normalized) ?? string.Empty;
        string root = Path.GetFullPath(Path.Combine(projectDirectory, directory.Replace("**", string.Empty)));
        if (!Directory.Exists(root))
        {
            yield break;
        }

        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            yield return file;
        }
    }

    private static bool IsSourceFile(string path) =>
        File.Exists(path)
        && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static bool IsCodeBehind(string path)
    {
        string name = Path.GetFileName(path);
        return (name.EndsWith(".aspx.cs", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".ascx.cs", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".master.cs", StringComparison.OrdinalIgnoreCase))
            && IsSourceFile(path);
    }

    private sealed record ClassicProject
    (
        string Name,
        string ProjectPath,
        string AssemblyName,
        IReadOnlyList<string> SourceFiles,
        IReadOnlyList<string> ProjectReferencePaths,
        IReadOnlyList<MetadataReference> MetadataReferences
    );
}
