using System.Text.RegularExpressions;
using Acornima;
using Acornima.Ast;
using CodeGraph.Shared;

namespace CodeGraph.Extractor;

internal static class JsFunctionExtractor
{
    private static readonly Regex ScriptBlock = new
    (
        @"<script(?<attrs>[^>]*)>(?<body>[\s\S]*?)</script>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    public static (IReadOnlyList<CodeNode> Nodes, IReadOnlyList<CodeEdge> Edges) Extract
    (
        string webRoot
    )
    {
        List<CodeNode> nodes = [];
        List<CodeEdge> edges = [];
        DateTime now = DateTime.UtcNow;
        string wwwRoot = Path.Combine(webRoot, "wwwroot");
        List<ParsedFunction> functions = [];

        if (Directory.Exists(wwwRoot))
        {
            foreach (string script in Directory.EnumerateFiles(wwwRoot, "*.js", SearchOption.AllDirectories)
                .Where(IsFirstPartyScript))
            {
                ExtractFile
                (
                    webRoot,
                    script,
                    File.ReadAllText(script),
                    lineOffset: 0,
                    fileKind: "script",
                    now,
                    nodes,
                    edges,
                    functions
                );
            }
        }

        foreach (string viewPath in EnumerateCshtml(webRoot))
        {
            string text = File.ReadAllText(viewPath);
            foreach (Match block in ScriptBlock.Matches(text))
            {
                if (!IsExecutableScript(block.Groups["attrs"].Value))
                {
                    continue;
                }

                string body = block.Groups["body"].Value;
                if (string.IsNullOrWhiteSpace(body) || body.Contains('@'))
                {
                    continue;
                }

                int lineOffset = text[..block.Groups["body"].Index].Count(ch => ch == '\n');
                ExtractFile
                (
                    webRoot,
                    viewPath,
                    body,
                    lineOffset,
                    fileKind: "view",
                    now,
                    nodes,
                    edges,
                    functions
                );
            }
        }

        AddCallEdges(functions, edges);
        return
        (
            nodes.GroupBy(node => node.MethodId, StringComparer.Ordinal).Select(group => group.First()).ToList(),
            edges.Distinct().ToList()
        );
    }

    private static readonly string[] VendorFolders =
    [
        "node_modules", "bower_components", "vendor", "vendors", "third-party", "third_party", "thirdparty", "external", "plugins-lib"
    ];

    private const long MaxScriptBytes = 200 * 1024;

    /// <summary>
    /// True for a script of the product itself. False for vendor code: a folder that starts with "lib" (lib, lib_npm, libs),
    /// node_modules and other vendor folders, minified files, and files over 200 KB.
    /// </summary>
    internal static bool IsFirstPartyScript(string path)
    {
        string normalized = path.Replace('\\', '/');
        int root = normalized.LastIndexOf("/wwwroot/", StringComparison.OrdinalIgnoreCase);
        string[] folders = (root >= 0 ? normalized[(root + "/wwwroot/".Length)..] : normalized)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int index = 0; index < folders.Length - 1; index++)
        {
            string folder = folders[index];
            if (VendorFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)
                || (root >= 0 || index > 0) && folder.StartsWith("lib", StringComparison.OrdinalIgnoreCase)
                    && (folder.Length == 3 || folder[3] is '_' or '-' or 's' or 'S' or 'r' or 'R'))
            {
                return false;
            }
        }

        if (normalized.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".bundle.js", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            FileInfo info = new(path);
            if (info.Exists && info.Length > MaxScriptBytes)
            {
                return false;
            }
        }
        catch (IOException)
        {
            /* A file that cannot be measured is kept. */
        }

        return true;
    }

    internal static IEnumerable<string> EnumerateCshtml(string webRoot)
    {
        if (!Directory.Exists(webRoot))
        {
            yield break;
        }

        foreach (string path in Directory.EnumerateFiles(webRoot, "*.cshtml", SearchOption.AllDirectories))
        {
            string normalized = path.Replace('\\', '/');
            if (normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return path;
        }
    }

    private static void ExtractFile
    (
        string webRoot,
        string filePath,
        string source,
        int lineOffset,
        string fileKind,
        DateTime now,
        List<CodeNode> nodes,
        List<CodeEdge> edges,
        List<ParsedFunction> functions
    )
    {
        string relative = WebGraphLinker.IdRelative(webRoot, filePath);
        string containerId = fileKind == "view"
            ? WebGraphLinker.Truncate($"View:{relative}", 450)
            : WebGraphLinker.Truncate($"Script:{relative}", 450);

        if (fileKind == "script")
        {
            nodes.Add
            (
                new CodeNode
                (
                    MethodId: containerId,
                    Name: Path.GetFileNameWithoutExtension(filePath),
                    ClassName: Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? "wwwroot/js",
                    Namespace: "Web.wwwroot",
                    Layer: "Script",
                    FilePath: WebGraphLinker.Truncate(filePath, 500),
                    LineStart: 1,
                    LineEnd: Math.Max(1, source.Split('\n').Length),
                    Summary: null,
                    BodyHash: WebGraphLinker.HashText(source),
                    LastSeen: now,
                    Active: true,
                    MemberKind: "Script",
                    RoutePath: null
                )
            );
        }

        Node? ast = TryParse(source);
        if (ast is null)
        {
            return;
        }

        FunctionCollector collector = new(source, relative, filePath, containerId, lineOffset, now);
        collector.Visit(ast, prefix: string.Empty);
        foreach (ParsedFunction function in collector.Functions)
        {
            nodes.Add(function.Node);
            edges.Add(new CodeEdge(containerId, function.Node.MethodId, "contains"));
            functions.Add(function);
        }
    }

    private static void AddCallEdges
    (
        List<ParsedFunction> functions,
        List<CodeEdge> edges
    )
    {
        Dictionary<string, List<string>> idsByName = new(StringComparer.Ordinal);
        foreach (ParsedFunction function in functions)
        {
            AddName(idsByName, function.QualifiedName, function.Node.MethodId);
        }

        foreach (ParsedFunction function in functions)
        {
            foreach (string calleeName in function.CalleeNames)
            {
                if (!idsByName.TryGetValue(calleeName, out List<string>? targets)
                    || targets.Count != 1
                    || string.Equals(targets[0], function.Node.MethodId, StringComparison.Ordinal))
                {
                    continue;
                }

                edges.Add(new CodeEdge(function.Node.MethodId, targets[0], "calls"));
            }
        }
    }

    private static void AddName(Dictionary<string, List<string>> idsByName, string name, string methodId)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length < 3)
        {
            return;
        }

        if (!idsByName.TryGetValue(name, out List<string>? list))
        {
            list = [];
            idsByName[name] = list;
        }

        if (!list.Contains(methodId, StringComparer.Ordinal))
        {
            list.Add(methodId);
        }
    }

    private static Node? TryParse(string source)
    {
        Parser parser = new();
        try
        {
            return parser.ParseScript(source);
        }
        catch (SyntaxErrorException)
        {
            try
            {
                return parser.ParseModule(source);
            }
            catch (SyntaxErrorException)
            {
                return null;
            }
        }
    }

    private static bool IsExecutableScript(string attributes)
    {
        if (Regex.IsMatch(attributes, @"\bsrc\s*=", RegexOptions.IgnoreCase))
        {
            return false;
        }

        Match type = Regex.Match(attributes, @"\btype\s*=\s*['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
        if (!type.Success)
        {
            return true;
        }

        string value = type.Groups[1].Value.Trim();
        return value.Equals("text/javascript", StringComparison.OrdinalIgnoreCase)
            || value.Equals("application/javascript", StringComparison.OrdinalIgnoreCase)
            || value.Equals("module", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FunctionCollector(string source, string relative, string filePath, string containerId, int lineOffset, DateTime now)
    {
        public List<ParsedFunction> Functions { get; } = [];

        public void Visit(Node? node, string prefix)
        {
            if (node is null)
            {
                return;
            }

            switch (node)
            {
                case FunctionDeclaration declaration:
                    Record(Qualify(prefix, declaration.Id?.Name), declaration);
                    Visit(declaration.Body, Qualify(prefix, declaration.Id?.Name));
                    return;
                case VariableDeclaration declaration:
                    foreach (VariableDeclarator declarator in declaration.Declarations)
                    {
                        VisitDeclarator(declarator, prefix);
                    }

                    return;
                case AssignmentExpression assignment:
                    VisitAssignment(assignment, prefix);
                    return;
                case ObjectExpression objectExpression:
                    VisitObject(objectExpression, prefix);
                    return;
                case ClassDeclaration classDeclaration:
                    VisitClass(classDeclaration.Id?.Name, classDeclaration.Body, prefix);
                    return;
                case ClassExpression classExpression:
                    VisitClass(classExpression.Id?.Name, classExpression.Body, prefix);
                    return;
                case IFunction function:
                    Visit(function.Body, prefix);
                    return;
                default:
                    foreach (Node child in node.ChildNodes)
                    {
                        Visit(child, prefix);
                    }

                    return;
            }
        }

        private void VisitDeclarator(VariableDeclarator declarator, string prefix)
        {
            string name = declarator.Id is Identifier identifier
                ? Qualify(prefix, identifier.Name)
                : prefix;
            VisitValue(declarator.Init, name, prefix);
        }

        private void VisitAssignment(AssignmentExpression assignment, string prefix)
        {
            string name = MemberName(assignment.Left);
            if (string.IsNullOrWhiteSpace(name))
            {
                name = prefix;
            }

            VisitValue(assignment.Right, name, prefix);
        }

        private void VisitObject(ObjectExpression objectExpression, string prefix)
        {
            foreach (Node propertyNode in objectExpression.Properties)
            {
                if (propertyNode is not ObjectProperty property)
                {
                    Visit(propertyNode, prefix);
                    continue;
                }

                string? key = KeyName(property.Key);
                string name = Qualify(prefix, key);
                VisitValue(property.Value, name, prefix);
            }
        }

        private void VisitClass(string? className, ClassBody body, string prefix)
        {
            string owner = Qualify(prefix, className);
            foreach (Node element in body.Body)
            {
                if (element is MethodDefinition method)
                {
                    string name = Qualify(owner, KeyName(method.Key) ?? "anonymous");
                    Record(name, method.Value);
                    Visit(method.Value.Body, name);
                    continue;
                }

                Visit(element, owner);
            }
        }

        private void VisitValue(Node? value, string name, string prefix)
        {
            switch (value)
            {
                case IFunction function:
                    Record(name, function);
                    Visit(function.Body, name);
                    return;
                case ObjectExpression objectExpression:
                    VisitObject(objectExpression, name);
                    return;
                case ClassExpression classExpression:
                    VisitClass(classExpression.Id?.Name ?? LastSegment(name), classExpression.Body, prefix);
                    return;
                default:
                    Visit(value, prefix);
                    return;
            }
        }

        private void Record(string qualifiedName, IFunction function)
        {
            if (string.IsNullOrWhiteSpace(qualifiedName) || qualifiedName == "anonymous")
            {
                return;
            }

            Node functionNode = (Node)function;
            int start = functionNode.Range.Start;
            int end = functionNode.Range.End;
            string slice = start >= 0 && end > start && end <= source.Length
                ? source[start..end]
                : qualifiedName;
            int lineStart = functionNode.Location.Start.Line + lineOffset;
            int lineEnd = functionNode.Location.End.Line + lineOffset;
            string methodId = WebGraphLinker.Truncate($"Js:{relative}:{qualifiedName}", 450);
            string className = qualifiedName.Contains('.', StringComparison.Ordinal)
                ? qualifiedName[..qualifiedName.LastIndexOf('.')]
                : Path.GetFileNameWithoutExtension(filePath);
            ParsedFunction parsed = new
            (
                QualifiedName: qualifiedName,
                Source: slice,
                FunctionNode: functionNode,
                Node: new CodeNode
                (
                    MethodId: methodId,
                    Name: WebGraphLinker.Truncate(LastSegment(qualifiedName), 256),
                    ClassName: WebGraphLinker.Truncate(className, 256),
                    Namespace: containerId.StartsWith("View:", StringComparison.Ordinal)
                        ? "Web.Views"
                        : "Web.wwwroot",
                    Layer: "Script",
                    FilePath: WebGraphLinker.Truncate(filePath, 500),
                    LineStart: Math.Max(1, lineStart),
                    LineEnd: Math.Max(lineStart, lineEnd),
                    Summary: null,
                    BodyHash: WebGraphLinker.HashText(slice),
                    LastSeen: now,
                    Active: true,
                    MemberKind: "Function",
                    RoutePath: null
                )
            );
            parsed.CalleeNames.AddRange(CollectCalleeNames(functionNode, functionNode));
            Functions.Add(parsed);
        }

        private static List<string> CollectCalleeNames(Node node, Node root)
        {
            List<string> names = [];
            CollectCalleeNames(node, root, names);
            return names;
        }

        private static void CollectCalleeNames(Node node, Node root, List<string> names)
        {
            if (node is IFunction && !ReferenceEquals(node, root))
            {
                return;
            }

            if (node is CallExpression call)
            {
                string name = MemberName(call.Callee);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
            }

            foreach (Node child in node.ChildNodes)
            {
                CollectCalleeNames(child, root, names);
            }
        }
    }

    private static string Qualify(string prefix, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.IsNullOrWhiteSpace(prefix) ? "anonymous" : prefix;
        }

        return string.IsNullOrWhiteSpace(prefix) ? name : $"{prefix}.{name}";
    }

    private static string LastSegment(string qualifiedName)
    {
        int lastDot = qualifiedName.LastIndexOf('.');
        return lastDot < 0 ? qualifiedName : qualifiedName[(lastDot + 1)..];
    }

    private static string MemberName(Node? node) => node switch
    {
        Identifier identifier => identifier.Name,
        MemberExpression member when !member.Computed =>
            string.IsNullOrWhiteSpace(MemberName(member.Object))
                ? KeyName(member.Property) ?? string.Empty
                : $"{MemberName(member.Object)}.{KeyName(member.Property)}",
        _ => string.Empty
    };

    private static string? KeyName(Node? node) => node switch
    {
        Identifier identifier => identifier.Name,
        StringLiteral literal => literal.Value,
        PrivateIdentifier privateIdentifier => privateIdentifier.Name,
        _ => null
    };

    private sealed record ParsedFunction
    (
        string QualifiedName,
        string Source,
        Node FunctionNode,
        CodeNode Node
    )
    {
        public List<string> CalleeNames { get; } = [];
    }
}
