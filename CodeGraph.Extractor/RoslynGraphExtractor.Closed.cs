using System.Security.Cryptography;
using System.Text;
using CodeGraph.Shared;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace CodeGraph.Extractor;

/// <summary>
/// Closed generic nodes. A generic data-access method such as Repository&lt;T, TId&gt;.GetByIdAsync builds its procedure name from T.
/// The open method has no procedure edges, because the facts differ for each T. A call site that knows T gets a closed node
/// (Repository&lt;Organization, Guid&gt;.GetByIdAsync) that executes the procedures of that T only.
/// A closed node is made only for a member and a type argument that a call site really uses.
/// </summary>
internal sealed partial class RoslynGraphExtractor
{
    public const string ClosedRole = "closed-generic";

    private void ApplyClosedGenerics
    (
        IReadOnlyList<Compilation> compilations,
        Dictionary<string, IMethodSymbol> symbolsById,
        List<CodeNode> nodes,
        List<CodeEdge> edges
    )
    {
        Dictionary<string, List<ProcedureCall>> templates = _generic.Pending
            .GroupBy(item => item.MethodId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Call).ToList(), StringComparer.Ordinal);
        if (templates.Count == 0)
        {
            return;
        }

        Dictionary<string, CodeNode> nodeById = new(StringComparer.Ordinal);
        foreach (CodeNode node in nodes)
        {
            nodeById.TryAdd(node.MethodId, node);
        }

        Dictionary<string, List<GenericCallSite>> sitesByCaller = _generic.Sites
            .GroupBy(item => item.CallerId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        /* A method is data-access when it has name templates, or calls such a method of its own generic type with its own type parameters. */
        HashSet<string> bearing = new(templates.Keys, StringComparer.Ordinal);
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach ((string callerId, List<GenericCallSite> sites) in sitesByCaller)
            {
                if (bearing.Contains(callerId) || !symbolsById.TryGetValue(callerId, out IMethodSymbol? caller))
                {
                    continue;
                }

                if (sites.Any(site => IsOwnTypeCall(caller, site.Target) && bearing.Contains(GetMethodId(site.Target))))
                {
                    bearing.Add(callerId);
                    changed = true;
                }
            }
        }

        HashSet<string> bearingInterfaceMembers = edges
            .Where(edge => edge.EdgeType == "implements" && bearing.Contains(edge.CallerId))
            .Select(edge => edge.CalleeId)
            .ToHashSet(StringComparer.Ordinal);

        Dictionary<string, List<INamedTypeSymbol>>? implementors = null;
        DerivedIndex? derived = null;
        Dictionary<string, string> closedIds = new(StringComparer.Ordinal);
        List<CodeNode> newNodes = [];
        List<CodeEdge> newEdges = [];

        /* The one concrete class (or interface) that closes the generic type and does not redeclare the member. A caller can then find the member by that name. */
        INamedTypeSymbol? HostOf(INamedTypeSymbol container, string member)
        {
            derived ??= IndexDerived(compilations);
            if (!derived.TryGetValue(container.ToDisplayString(), out List<INamedTypeSymbol>? hosts) || hosts.Count != 1)
            {
                return null;
            }

            INamedTypeSymbol host = hosts[0];
            for (INamedTypeSymbol? type = host; type is not null && !SymbolEqualityComparer.Default.Equals(type, container); type = type.BaseType)
            {
                if (type.GetMembers(member).Any())
                {
                    return null;
                }
            }

            return host;
        }

        string Closed(IMethodSymbol constructed)
        {
            string id = ClosedMethodId(constructed);
            if (closedIds.ContainsKey(id))
            {
                return id;
            }

            closedIds[id] = id;
            string openId = GetMethodId(constructed);
            CodeNode? open = nodeById.GetValueOrDefault(openId);
            INamedTypeSymbol container = constructed.ContainingType;
            if (open is not null)
            {
                newNodes.Add
                (
                    open with
                    {
                        MethodId = id,
                        ClassName = Truncate((HostOf(container, constructed.Name) ?? container).ToDisplayString(TypeFormat), 256),
                        Role = ClosedRole,
                        RoutePath = null,
                        BodyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id + open.BodyHash)))
                    }
                );
            }

            newEdges.Add(new CodeEdge(id, openId, "calls"));
            if (templates.TryGetValue(openId, out List<ProcedureCall>? calls))
            {
                foreach (ProcedureCall call in calls)
                {
                    string? name = ProcedureNameClosing.Close(call.Name, _procContext, container);
                    if (name is not null && ProcedureEdgeTarget(new ProcedureCall(name, false), _sqlCatalog) is string target)
                    {
                        newEdges.Add(new CodeEdge(id, target, "executes"));
                    }
                }
            }

            if (symbolsById.TryGetValue(openId, out IMethodSymbol? openSymbol) && sitesByCaller.TryGetValue(openId, out List<GenericCallSite>? inner))
            {
                foreach (GenericCallSite site in inner.Where(item => IsOwnTypeCall(openSymbol, item.Target) && bearing.Contains(GetMethodId(item.Target))))
                {
                    IMethodSymbol? sibling = container.GetMembers(site.Target.Name)
                        .OfType<IMethodSymbol>()
                        .FirstOrDefault(member => SymbolEqualityComparer.Default.Equals(member.OriginalDefinition, site.Target.OriginalDefinition));
                    if (sibling is not null)
                    {
                        newEdges.Add(new CodeEdge(id, Closed(sibling), "calls"));
                    }
                }
            }

            return id;
        }

        Dictionary<(string Caller, string Open), HashSet<string>> closedCalls = [];
        HashSet<(string Caller, string Open)> keptOpen = [];
        int unknown = 0;
        foreach (GenericCallSite site in _generic.Sites)
        {
            IMethodSymbol target = site.Target;
            string openId = GetMethodId(target);
            INamedTypeSymbol container = target.ContainingType;
            bool concrete = container.TypeArguments.All(argument => argument.TypeKind != TypeKind.TypeParameter);
            bool isInterface = container.TypeKind == TypeKind.Interface;
            bool relevant = bearing.Contains(openId) || (isInterface && bearingInterfaceMembers.Contains(openId));
            if (!relevant)
            {
                continue;
            }

            if (!concrete)
            {
                if (!IsOwnTypeCall(symbolsById.GetValueOrDefault(site.CallerId), target))
                {
                    unknown++;
                }

                keptOpen.Add((site.CallerId, openId));
                continue;
            }

            string? closedId = null;
            if (!isInterface)
            {
                closedId = Closed(target);
            }
            else
            {
                implementors ??= IndexImplementors(compilations);
                string key = container.ToDisplayString();
                string interfaceClosedId = ClosedMethodId(target);
                if (closedIds.ContainsKey(interfaceClosedId))
                {
                    closedId = interfaceClosedId;
                }
                else if (implementors.TryGetValue(key, out List<INamedTypeSymbol>? types))
                {
                    List<string> implementations = [];
                    foreach (INamedTypeSymbol type in types)
                    {
                        if (type.FindImplementationForInterfaceMember(target) is not IMethodSymbol resolved)
                        {
                            continue;
                        }

                        string resolvedOpen = GetMethodId(resolved);
                        bool closedResolved = bearing.Contains(resolvedOpen)
                            && resolved.ContainingType.TypeArguments.All(argument => argument.TypeKind != TypeKind.TypeParameter);
                        if (closedResolved)
                        {
                            implementations.Add(Closed(resolved));
                        }
                        else if (nodeById.ContainsKey(resolvedOpen))
                        {
                            /* A generic implementation that is not data-access (for example an Entity Framework base class) is shared by every type argument.
                               It gets its own closed node, so that the callers of one type argument do not show under another. */
                            bool sharedGeneric = resolved.ContainingType.IsGenericType
                                && resolved.ContainingType.TypeArguments.All(argument => argument.TypeKind != TypeKind.TypeParameter);
                            implementations.Add(sharedGeneric ? Closed(resolved) : resolvedOpen);
                        }
                    }

                    if (implementations.Count > 0)
                    {
                        closedIds[interfaceClosedId] = interfaceClosedId;
                        string interfaceOpenId = GetMethodId(target);
                        if (nodeById.TryGetValue(interfaceOpenId, out CodeNode? openInterface))
                        {
                            newNodes.Add
                            (
                                openInterface with
                                {
                                    MethodId = interfaceClosedId,
                                    ClassName = Truncate((HostOf(container, target.Name) ?? container).ToDisplayString(TypeFormat), 256),
                                    Role = ClosedRole,
                                    BodyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(interfaceClosedId + openInterface.BodyHash)))
                                }
                            );
                        }

                        /* No edge to the open interface member. Any edge to it makes the tools show the callers of every other type argument under this node. */
                        foreach (string implementation in implementations.Distinct(StringComparer.Ordinal))
                        {
                            newEdges.Add(new CodeEdge(implementation, interfaceClosedId, "implements"));
                        }

                        closedId = interfaceClosedId;
                    }
                }
            }

            if (closedId is null)
            {
                keptOpen.Add((site.CallerId, openId));
                continue;
            }

            if (!closedCalls.TryGetValue((site.CallerId, openId), out HashSet<string>? set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                closedCalls[(site.CallerId, openId)] = set;
            }

            set.Add(closedId);
        }

        HashSet<(string Caller, string Open)> dropped = closedCalls.Keys.Where(key => !keptOpen.Contains(key)).ToHashSet();
        if (dropped.Count > 0)
        {
            edges.RemoveAll(edge => edge.EdgeType == "calls" && dropped.Contains((edge.CallerId, edge.CalleeId)));
        }

        foreach (((string caller, _), HashSet<string> targets) in closedCalls)
        {
            foreach (string target in targets)
            {
                newEdges.Add(new CodeEdge(caller, target, "calls"));
            }
        }

        nodes.AddRange(newNodes);
        edges.AddRange(newEdges);
        _logger.LogInformation
        (
            "Closed generic nodes: {Nodes} nodes for {Sites} call sites. {Unknown} call sites reach a generic data-access member with an unknown type argument; they got no database edge.",
            newNodes.Count,
            closedCalls.Count,
            unknown
        );
    }

    private static bool IsOwnTypeCall(IMethodSymbol? caller, IMethodSymbol target) =>
        caller?.ContainingType is { IsGenericType: true } owner
        && SymbolEqualityComparer.Default.Equals(owner.OriginalDefinition, target.ContainingType.OriginalDefinition)
        && target.ContainingType.TypeArguments.All(argument => argument.TypeKind == TypeKind.TypeParameter);

    private static string ClosedMethodId(IMethodSymbol constructed)
    {
        IMethodSymbol method = constructed.ReducedFrom ?? constructed;
        string parameters = string.Join
        (
            ",",
            method.Parameters.Select(parameter => parameter.Type.ToDisplayString(TypeFormat))
        );
        string typeArguments = method.TypeParameters.Length == 0
            ? string.Empty
            : $"<{string.Join(",", method.OriginalDefinition.TypeParameters.Select(parameter => parameter.Name))}>";
        string fullId = $"{method.ContainingType.ToDisplayString(TypeFormat)}.{method.MetadataName}{typeArguments}({parameters})";
        return fullId.Length <= 450
            ? fullId
            : $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullId)))}";
    }

    private sealed class DerivedIndex : Dictionary<string, List<INamedTypeSymbol>>
    {
        public DerivedIndex() : base(StringComparer.Ordinal) { }
    }

    /// <summary>
    /// For each closed generic class, its concrete non-generic subclasses (any depth).
    /// For each closed generic interface, the non-generic interfaces that extend it (any depth).
    /// </summary>
    private static DerivedIndex IndexDerived(IReadOnlyList<Compilation> compilations)
    {
        DerivedIndex result = new();
        void Add(string key, INamedTypeSymbol type)
        {
            if (!result.TryGetValue(key, out List<INamedTypeSymbol>? list))
            {
                list = [];
                result[key] = list;
            }

            if (!list.Contains(type, SymbolEqualityComparer.Default))
            {
                list.Add(type);
            }
        }

        foreach (Compilation compilation in compilations)
        {
            Stack<INamespaceOrTypeSymbol> pending = new();
            pending.Push(compilation.Assembly.GlobalNamespace);
            while (pending.Count > 0)
            {
                foreach (ISymbol member in pending.Pop().GetMembers())
                {
                    if (member is not INamespaceOrTypeSymbol child)
                    {
                        continue;
                    }

                    pending.Push(child);
                    if (child is not INamedTypeSymbol { IsGenericType: false } type)
                    {
                        continue;
                    }

                    if (type is { TypeKind: TypeKind.Class, IsAbstract: false })
                    {
                        for (INamedTypeSymbol? baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
                        {
                            if (baseType.IsGenericType)
                            {
                                Add(baseType.ToDisplayString(), type);
                            }
                        }
                    }
                    else if (type.TypeKind == TypeKind.Interface)
                    {
                        foreach (INamedTypeSymbol contract in type.AllInterfaces.Where(item => item.IsGenericType))
                        {
                            Add(contract.ToDisplayString(), type);
                        }
                    }
                }
            }
        }

        return result;
    }

    /// <summary>Concrete classes of the solution by each closed generic interface they implement.</summary>
    private static Dictionary<string, List<INamedTypeSymbol>> IndexImplementors(IReadOnlyList<Compilation> compilations)
    {
        Dictionary<string, List<INamedTypeSymbol>> result = new(StringComparer.Ordinal);
        foreach (Compilation compilation in compilations)
        {
            Stack<INamespaceOrTypeSymbol> pending = new();
            pending.Push(compilation.Assembly.GlobalNamespace);
            while (pending.Count > 0)
            {
                foreach (ISymbol member in pending.Pop().GetMembers())
                {
                    if (member is not INamespaceOrTypeSymbol child)
                    {
                        continue;
                    }

                    pending.Push(child);
                    if (child is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsGenericType: false } type)
                    {
                        foreach (INamedTypeSymbol contract in type.AllInterfaces.Where(item => item.IsGenericType))
                        {
                            string key = contract.ToDisplayString();
                            if (!result.TryGetValue(key, out List<INamedTypeSymbol>? list))
                            {
                                list = [];
                                result[key] = list;
                            }

                            list.Add(type);
                        }
                    }
                }
            }
        }

        return result;
    }
}
