using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodeGraph.Shared;

namespace CodeGraph.Extractor;

internal static class WebGraphLinker
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex PageDirective = new(@"^\s*@page\b", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex ViewReference = new
    (
        """
        Html\.(?:Partial|PartialAsync|RenderPartial|RenderPartialAsync)\s*\(\s*[$@]?["']([^"']+)["']
        |<partial\s+[^>]*\bname\s*=\s*["']([^"']+)["']
        |Layout\s*=\s*[$@]?["']([^"']+)["']
        |Component\.InvokeAsync\s*\(\s*["']([^"']+)["']
        """,
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace
    );

    public static (IReadOnlyList<CodeNode> Nodes, IReadOnlyList<CodeEdge> Edges) Link
    (
        string webRoot,
        IReadOnlyList<CodeNode> existingNodes,
        IReadOnlyList<WebLinkHint> hints
    )
    {
        List<CodeNode> nodes = [];
        List<CodeEdge> edges = [];
        DateTime now = DateTime.UtcNow;
        Dictionary<string, string> apiIndex = BuildApiIndex(existingNodes);
        Dictionary<string, string> mvcByRoute = existingNodes
            .Where
            (
                node => string.Equals(node.Layer, "Controller", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(node.RoutePath)
            )
            .GroupBy(node => node.RoutePath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().MethodId, StringComparer.OrdinalIgnoreCase);

        string viewsRoot = Path.Combine(webRoot, "Views");
        foreach (WebLinkHint hint in hints)
        {
            if (string.Equals(hint.Kind, "flurl", StringComparison.Ordinal))
            {
                string? apiId = ResolveApiMethod(hint.Values, apiIndex);
                if (!string.IsNullOrWhiteSpace(apiId))
                {
                    edges.Add(new CodeEdge(hint.CallerId, apiId, "http"));
                }

                continue;
            }

            if (!string.Equals(hint.Kind, "view", StringComparison.Ordinal))
            {
                continue;
            }

            string viewName = hint.Values.FirstOrDefault() ?? hint.ActionName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(viewName))
            {
                continue;
            }

            string? viewPath = FindView(viewsRoot, hint.ControllerName, viewName);
            if (string.IsNullOrWhiteSpace(viewPath))
            {
                continue;
            }

            CodeNode viewNode = CreateViewNode(webRoot, viewPath, now);
            nodes.Add(viewNode);
            edges.Add(new CodeEdge(hint.CallerId, viewNode.MethodId, "renders"));
        }

        return
        (
            nodes.GroupBy(node => node.MethodId, StringComparer.Ordinal).Select(group => group.First()).ToList(),
            edges.Distinct().ToList()
        );
    }

    public static (IReadOnlyList<CodeNode> Nodes, IReadOnlyList<CodeEdge> Edges) ExtractAllViews(string webRoot)
    {
        List<CodeNode> nodes = [];
        List<CodeEdge> edges = [];
        DateTime now = DateTime.UtcNow;
        Dictionary<string, string> viewIds = new(StringComparer.OrdinalIgnoreCase);
        foreach (string viewPath in JsFunctionExtractor.EnumerateCshtml(webRoot))
        {
            string fullPath = Path.GetFullPath(viewPath);
            CodeNode viewNode = CreateViewNode(webRoot, fullPath, now);
            nodes.Add(viewNode);
            viewIds[fullPath] = viewNode.MethodId;
        }

        foreach (string viewPath in viewIds.Keys)
        {
            string text = File.ReadAllText(viewPath);
            string callerId = viewIds[viewPath];
            foreach (string reference in FindViewReferences(text))
            {
                string? targetPath = ResolveReferencedView(webRoot, viewPath, reference);
                if (string.IsNullOrWhiteSpace(targetPath)
                    || string.Equals(targetPath, viewPath, StringComparison.OrdinalIgnoreCase)
                    || !viewIds.TryGetValue(targetPath, out string? calleeId))
                {
                    continue;
                }

                edges.Add(new CodeEdge(callerId, calleeId, "renders"));
            }
        }

        return (nodes, edges.Distinct().ToList());
    }

    internal static CodeNode CreateViewNode(string webRoot, string viewPath, DateTime now)
    {
        string relative = IdRelative(webRoot, viewPath);
        string methodId = Truncate($"View:{relative}", 450);
        string name = Path.GetFileNameWithoutExtension(viewPath);
        string folder = Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? "Views";
        string text = File.ReadAllText(viewPath);
        string? pageUrl = PageDirective.IsMatch(text)
            ? RouteRules.GetPageUrl(Path.GetRelativePath(webRoot, viewPath))
            : null;
        return new CodeNode
        (
            MethodId: methodId,
            Name: Truncate(name, 256),
            ClassName: Truncate(folder, 256),
            Namespace: pageUrl is null ? "Web.Views" : "Web.Pages",
            Layer: pageUrl is null ? "View" : "Page",
            FilePath: Truncate(viewPath, 500),
            LineStart: 1,
            LineEnd: Math.Max(1, text.Split('\n').Length),
            Summary: null,
            BodyHash: HashText(text),
            LastSeen: now,
            Active: true,
            MemberKind: pageUrl is null ? "View" : "Page",
            RoutePath: pageUrl
        );
    }

    /// <summary>Path of a file relative to the parent of the web root. It keeps ids unique across web projects.</summary>
    internal static string IdRelative(string webRoot, string path)
    {
        string parent = Directory.GetParent(Path.GetFullPath(webRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName
            ?? webRoot;
        return Path.GetRelativePath(parent, path).Replace('\\', '/');
    }

    internal static string HashText(string text)
    {
        string normalized = Whitespace.Replace(text, " ").Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    internal static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];

    internal static string NormalizeRoute(string path)
    {
        string trimmed = path.Trim();
        int query = trimmed.IndexOfAny(['?', '#']);
        if (query >= 0)
        {
            trimmed = trimmed[..query];
        }

        trimmed = trimmed.Replace("\\", "/", StringComparison.Ordinal);
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        return trimmed.TrimEnd('/') is { Length: > 0 } result ? result : "/";
    }

    private static IEnumerable<string> FindViewReferences(string text)
    {
        foreach (Match match in ViewReference.Matches(text))
        {
            if (match.Groups[4].Success)
            {
                yield return "component:" + match.Groups[4].Value.Trim();
                continue;
            }

            string value = match.Groups[1].Success
                ? match.Groups[1].Value
                : match.Groups[2].Success
                    ? match.Groups[2].Value
                    : match.Groups[3].Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                yield return value.Trim();
            }
        }
    }

    private static string? ResolveReferencedView(string webRoot, string currentViewPath, string reference)
    {
        string viewsRoot = Path.Combine(webRoot, "Views");
        if (reference.StartsWith("component:", StringComparison.OrdinalIgnoreCase))
        {
            string component = reference["component:".Length..];
            string[] componentCandidates =
            [
                Path.Combine(viewsRoot, "Shared", "Components", component, "Default.cshtml"),
                Path.Combine(Path.GetDirectoryName(currentViewPath) ?? viewsRoot, "Components", component, "Default.cshtml")
            ];
            foreach (string candidate in componentCandidates)
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }

            if (Directory.Exists(viewsRoot))
            {
                string? found = Directory.EnumerateFiles
                (
                    viewsRoot,
                    "Default.cshtml",
                    SearchOption.AllDirectories
                ).FirstOrDefault
                (
                    path => path.Replace('\\', '/').EndsWith
                    (
                        $"/Components/{component}/Default.cshtml",
                        StringComparison.OrdinalIgnoreCase
                    )
                );
                return found is null ? null : Path.GetFullPath(found);
            }

            return null;
        }

        string trimmed = reference.Replace('\\', '/').Trim();
        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        if (trimmed.StartsWith("Views/", StringComparison.OrdinalIgnoreCase))
        {
            string rooted = Path.Combine(webRoot, trimmed.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(rooted) ? Path.GetFullPath(rooted) : null;
        }

        string fileName = trimmed.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileName(trimmed)
            : $"{trimmed}.cshtml";
        string? currentDirectory = Path.GetDirectoryName(currentViewPath);
        string? controller = Path.GetFileName(currentDirectory);
        string? sameFolder = currentDirectory is null ? null : Path.Combine(currentDirectory, fileName);
        if (!string.IsNullOrWhiteSpace(sameFolder) && File.Exists(sameFolder))
        {
            return Path.GetFullPath(sameFolder);
        }

        string? located = FindView(viewsRoot, controller, trimmed);
        return located is null ? null : Path.GetFullPath(located);
    }

    private static string? ResolveApiMethod
    (
        IReadOnlyList<string> values,
        IReadOnlyDictionary<string, string> apiIndex
    )
    {
        if (values.Count >= 2)
        {
            string key = $"{values[^2].Trim('/')}/{values[^1].Trim('/')}";
            if (apiIndex.TryGetValue(key, out string? methodId))
            {
                return methodId;
            }

            if (apiIndex.TryGetValue($"v1/{key}", out methodId))
            {
                return methodId;
            }
        }

        if (values.Count == 1 && apiIndex.TryGetValue(values[0].Trim('/'), out string? single))
        {
            return single;
        }

        return null;
    }

    private static string? FindView(string viewsRoot, string? controller, string viewName)
    {
        if (!Directory.Exists(viewsRoot) || string.IsNullOrWhiteSpace(viewName))
        {
            return null;
        }

        string normalized = viewName.Replace('\\', '/').Trim();
        if (normalized.StartsWith("~/", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized.Contains("..", StringComparison.Ordinal) || normalized.Contains('~', StringComparison.Ordinal))
        {
            return null;
        }

        if (normalized.Contains('/', StringComparison.Ordinal))
        {
            string? webRoot = Path.GetDirectoryName(viewsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(webRoot))
            {
                return null;
            }

            string relativeFile = normalized.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)
                ? normalized
                : $"{normalized}.cshtml";
            string absolute = Path.GetFullPath(Path.Combine(webRoot, relativeFile.Replace('/', Path.DirectorySeparatorChar)));
            string webRootFull = Path.GetFullPath(webRoot);
            if (!absolute.StartsWith(webRootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(absolute))
            {
                return null;
            }

            return absolute;
        }

        string fileName = normalized.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : $"{normalized}.cshtml";
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return null;
        }

        string[] candidates =
        [
            string.IsNullOrWhiteSpace(controller) ? string.Empty : Path.Combine(viewsRoot, controller, fileName),
            Path.Combine(viewsRoot, "Shared", fileName),
            Path.Combine(viewsRoot, "Design", fileName)
        ];

        foreach (string candidate in candidates.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Directory.EnumerateFiles(viewsRoot, fileName, SearchOption.AllDirectories).FirstOrDefault();
    }

    private static Dictionary<string, string> BuildApiIndex(IReadOnlyList<CodeNode> existingNodes)
    {
        Dictionary<string, string> index = new(StringComparer.OrdinalIgnoreCase);
        foreach (CodeNode node in existingNodes.Where
        (
            item => !string.IsNullOrWhiteSpace(item.RoutePath)
                && string.Equals(item.Layer, "Api", StringComparison.Ordinal)
        ))
        {
            string route = node.RoutePath!.Trim('/');
            index[route] = node.MethodId;
            if (route.StartsWith("v1/", StringComparison.OrdinalIgnoreCase))
            {
                index[route[3..]] = node.MethodId;
            }
        }

        return index;
    }
}
