using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodeGraph.Shared;

namespace CodeGraph.Extractor;

internal sealed record WebFormsLinkResult
(
    IReadOnlyList<CodeNode> Nodes,
    IReadOnlyList<CodeEdge> Edges,
    IReadOnlyDictionary<string, string> RoutePaths
);

internal static class WebFormsGraphLinker
{
    private static readonly Regex Directive = new
    (
        @"<%\s*@\s*(?<kind>Page|Control|Master|Register)\b(?<attrs>[^%]*)%>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex Attribute = new
    (
        @"\b(?<name>CodeBehind|CodeFile|Inherits|Src)\s*=\s*""(?<value>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex WebMethod = new
    (
        @"\[WebMethod(?:\([^\]]*\))?\]\s*public\s+static\s+[\w<>,\.\[\]\?]+\s+(?<name>\w+)\s*\(",
        RegexOptions.Compiled
    );

    private static readonly Regex ScriptSource = new
    (
        @"<script\b[^>]*\bsrc\s*=\s*[""'](?<src>[^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex WebMethodCall = new
    (
        @"(?<page>[\w.-]+\.aspx)/(?<method>[A-Za-z_]\w*)",
        RegexOptions.Compiled
    );

    public static WebFormsLinkResult Extract(string solutionDirectory, IReadOnlyList<CodeNode> existingNodes)
    {
        List<CodeNode> nodes = [];
        List<CodeEdge> edges = [];
        Dictionary<string, string> routePaths = new(StringComparer.Ordinal);
        string webRoot = solutionDirectory;
        if (!Directory.Exists(webRoot) || !EnumerateMarkup(webRoot).Any())
        {
            return new WebFormsLinkResult(nodes, edges, routePaths);
        }

        DateTime now = DateTime.UtcNow;
        List<(string PagePath, string PageId, string? Inherits, string? CodeBehind)> pages = [];

        foreach (string pagePath in EnumerateMarkup(webRoot))
        {
            string text = File.ReadAllText(pagePath);
            string relative = Path.GetRelativePath(webRoot, pagePath).Replace('\\', '/');
            string pageId = Truncate($"Page:{relative}", 450);
            (string? inherits, string? codeBehind, List<string> registers) = ReadDirectives(text);
            nodes.Add(CreatePageNode(pagePath, relative, pageId, inherits, text, now));
            pages.Add((pagePath, pageId, inherits, codeBehind));

            foreach (string registerSrc in registers)
            {
                string? controlPath = ResolvePath(webRoot, pagePath, registerSrc);
                if (!string.IsNullOrWhiteSpace(controlPath))
                {
                    edges.Add(new CodeEdge(pageId, PageIdFor(webRoot, controlPath), "renders"));
                }
            }
        }

        Dictionary<string, List<CodeNode>> methodsByType = existingNodes
            .Where(node => string.Equals(node.MemberKind, "Method", StringComparison.Ordinal))
            .GroupBy(node => TypePrefix(node.MethodId), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        HashSet<string> typeIds = existingNodes
            .Where(node => string.Equals(node.MemberKind, "Type", StringComparison.Ordinal))
            .Select(node => node.MethodId)
            .ToHashSet(StringComparer.Ordinal);

        foreach ((string pagePath, string pageId, string? inherits, string? codeBehind) in pages)
        {
            if (!string.IsNullOrWhiteSpace(inherits) && typeIds.Contains(inherits))
            {
                edges.Add(new CodeEdge(pageId, inherits, "contains"));
            }

            string? codeBehindPath = string.IsNullOrWhiteSpace(codeBehind)
                ? null
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(pagePath) ?? webRoot, codeBehind.Replace('/', Path.DirectorySeparatorChar)));
            if (string.IsNullOrWhiteSpace(codeBehindPath) || !File.Exists(codeBehindPath) || string.IsNullOrWhiteSpace(inherits))
            {
                continue;
            }

            if (!methodsByType.TryGetValue(inherits, out List<CodeNode>? methods))
            {
                continue;
            }

            string pageFile = Path.GetFileName(pagePath);
            string code = File.ReadAllText(codeBehindPath);
            foreach (Match match in WebMethod.Matches(code))
            {
                string methodName = match.Groups["name"].Value;
                CodeNode? method = methods.FirstOrDefault
                (
                    node => string.Equals(node.Name, methodName, StringComparison.Ordinal)
                );
                if (method is null)
                {
                    continue;
                }

                string routePath = $"{pageFile}/{methodName}";
                routePaths.TryAdd(method.MethodId, routePath);
                edges.Add(new CodeEdge(pageId, method.MethodId, "route"));
            }
        }

        Dictionary<string, string> scriptIds = new(StringComparer.OrdinalIgnoreCase);
        foreach (string pagePath in pages.Select(page => page.PagePath))
        {
            string text = File.ReadAllText(pagePath);
            foreach (Match match in ScriptSource.Matches(text))
            {
                string? scriptPath = ResolvePath(webRoot, pagePath, match.Groups["src"].Value);
                if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
                {
                    continue;
                }

                LinkScriptCalls
                (
                    solutionDirectory,
                    scriptPath,
                    File.ReadAllText(scriptPath),
                    now,
                    routePaths,
                    nodes,
                    edges,
                    scriptIds
                );
            }
        }

        HashSet<string> nodeIds = nodes.Select(node => node.MethodId).ToHashSet(StringComparer.Ordinal);
        nodeIds.UnionWith(existingNodes.Select(node => node.MethodId));
        return new WebFormsLinkResult
        (
            nodes
                .GroupBy(node => node.MethodId, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList(),
            edges
                .Where(edge => nodeIds.Contains(edge.CallerId) && nodeIds.Contains(edge.CalleeId))
                .Distinct()
                .ToList(),
            routePaths
        );
    }

    private static void LinkScriptCalls
    (
        string solutionDirectory,
        string scriptPath,
        string text,
        DateTime now,
        IReadOnlyDictionary<string, string> routePaths,
        List<CodeNode> nodes,
        List<CodeEdge> edges,
        Dictionary<string, string> scriptIds
    )
    {
        string fullPath = Path.GetFullPath(scriptPath);
        if (!scriptIds.TryGetValue(fullPath, out string? scriptId))
        {
            string relative = Path.GetRelativePath(solutionDirectory, fullPath).Replace('\\', '/');
            scriptId = Truncate($"Script:{relative}", 450);
            scriptIds[fullPath] = scriptId;
            nodes.Add
            (
                new CodeNode
                (
                    MethodId: scriptId,
                    Name: Truncate(Path.GetFileNameWithoutExtension(fullPath), 256),
                    ClassName: Truncate(Path.GetFileName(fullPath), 256),
                    Namespace: "WebForms",
                    Layer: "Script",
                    FilePath: Truncate(fullPath, 500),
                    LineStart: 1,
                    LineEnd: Math.Max(1, text.Split('\n').Length),
                    Summary: null,
                    BodyHash: HashText(text),
                    LastSeen: now,
                    Active: true,
                    MemberKind: "Script"
                )
            );
        }

        Dictionary<string, string> methodIdByRoute = routePaths.ToDictionary
        (
            pair => pair.Value,
            pair => pair.Key,
            StringComparer.OrdinalIgnoreCase
        );
        foreach (Match match in WebMethodCall.Matches(text))
        {
            string route = $"{match.Groups["page"].Value}/{match.Groups["method"].Value}";
            if (methodIdByRoute.TryGetValue(route, out string? methodId))
            {
                edges.Add(new CodeEdge(scriptId, methodId, "calls"));
            }
        }
    }

    private static (string? Inherits, string? CodeBehind, List<string> Registers) ReadDirectives(string text)
    {
        string? inherits = null;
        string? codeBehind = null;
        List<string> registers = [];
        foreach (Match directive in Directive.Matches(text))
        {
            string kind = directive.Groups["kind"].Value;
            Dictionary<string, string> attributes = ReadAttributes(directive.Groups["attrs"].Value);
            if (kind.Equals("Register", StringComparison.OrdinalIgnoreCase))
            {
                if (attributes.TryGetValue("Src", out string? src))
                {
                    registers.Add(src);
                }

                continue;
            }

            if (attributes.TryGetValue("Inherits", out string? inheritsValue))
            {
                inherits = inheritsValue;
            }

            if (attributes.TryGetValue("CodeBehind", out string? codeBehindValue)
                || attributes.TryGetValue("CodeFile", out codeBehindValue))
            {
                codeBehind = codeBehindValue;
            }
        }

        return (inherits, codeBehind, registers);
    }

    private static Dictionary<string, string> ReadAttributes(string text)
    {
        Dictionary<string, string> attributes = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Attribute.Matches(text))
        {
            attributes[match.Groups["name"].Value] = match.Groups["value"].Value;
        }

        return attributes;
    }

    private static CodeNode CreatePageNode
    (
        string pagePath,
        string relative,
        string pageId,
        string? inherits,
        string text,
        DateTime now
    )
    {
        string folder = Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? string.Empty;
        return new CodeNode
        (
            MethodId: pageId,
            Name: Truncate(Path.GetFileName(pagePath), 256),
            ClassName: Truncate(string.IsNullOrWhiteSpace(folder) ? "WebForms" : folder, 256),
            Namespace: inherits ?? "WebForms",
            Layer: "Page",
            FilePath: Truncate(pagePath, 500),
            LineStart: 1,
            LineEnd: Math.Max(1, text.Split('\n').Length),
            Summary: null,
            BodyHash: HashText(text),
            LastSeen: now,
            Active: true,
            MemberKind: "Page",
            RoutePath: relative
        );
    }

    private static string PageIdFor(string webRoot, string pagePath)
    {
        string relative = Path.GetRelativePath(webRoot, pagePath).Replace('\\', '/');
        return Truncate($"Page:{relative}", 450);
    }

    private static string? ResolvePath(string webRoot, string pagePath, string reference)
    {
        string cleaned = reference.Split('?', '#')[0].Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        string combined = cleaned.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(webRoot, cleaned[2..].Replace('/', Path.DirectorySeparatorChar))
            : Path.Combine(Path.GetDirectoryName(pagePath) ?? webRoot, cleaned.Replace('/', Path.DirectorySeparatorChar));
        string fullPath = Path.GetFullPath(combined);
        return File.Exists(fullPath) ? fullPath : null;
    }

    private static readonly string[] SkippedFolders = ["obj", "bin", "node_modules", ".git", "packages"];

    private static IEnumerable<string> EnumerateMarkup(string webRoot)
    {
        foreach (string pattern in new[] { "*.aspx", "*.ascx", "*.master" })
        {
            foreach (string path in Directory.EnumerateFiles(webRoot, pattern, SearchOption.AllDirectories))
            {
                if (!SkippedFolders.Any(folder => path.Contains($"{Path.DirectorySeparatorChar}{folder}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)))
                {
                    yield return path;
                }
            }
        }
    }

    private static string TypePrefix(string methodId)
    {
        int parenthesis = methodId.IndexOf('(');
        string withoutParameters = parenthesis < 0 ? methodId : methodId[..parenthesis];
        int lastDot = withoutParameters.LastIndexOf('.');
        return lastDot < 0 ? withoutParameters : withoutParameters[..lastDot];
    }

    private static string HashText(string text)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];
}
