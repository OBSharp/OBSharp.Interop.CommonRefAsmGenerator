using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace OBSharp.Interop.CommonRefAsmGenerator;

public static class ApiCollector
{
    public static (IReadOnlyList<ISymbol> Symbols, IEnumerable<MetadataReference> References) Collect(string input)
    {
        Dictionary<string, MetadataReference> references = [with(StringComparer.OrdinalIgnoreCase)];

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (string path in tpa.Split(Path.PathSeparator))
                AddReference(path, references);
        }

        var targetReference = AddReference(Path.GetFullPath(input), references);

        var compilation = CSharpCompilation.Create(
            nameof(ApiCollector),
            references: references.Values,
            options: new(OutputKind.DynamicallyLinkedLibrary));

        if (compilation.GetAssemblyOrModuleSymbol(targetReference) is not IAssemblySymbol assembly)
            throw new InvalidOperationException("Unable to read assembly metadata.");

        List<ISymbol> result = [];

        VisitNamespace(assembly.GlobalNamespace, result);

        return (result, compilation.References);
    }

    private static MetadataReference AddReference(string path, Dictionary<string, MetadataReference> references)
    {
        path = Path.GetFullPath(path);

        if (!references.TryGetValue(path, out var reference))
        {
            reference = MetadataReference.CreateFromFile(path);
            references.Add(path, reference);
        }

        return reference;
    }

    private static void VisitNamespace(INamespaceSymbol ns, List<ISymbol> result)
    {
        foreach (var member in ns.GetMembers())
        {
            switch (member)
            {
                case INamespaceSymbol child:
                    VisitNamespace(child, result);
                    break;

                case INamedTypeSymbol type when IsApi(type):
                    VisitType(type, result);
                    break;
            }
        }
    }

    private static void VisitType(INamedTypeSymbol type, List<ISymbol> result)
    {
        if (type.IsImplicitlyDeclared)
            return;

        result.Add(type);

        foreach (var nested in type.GetTypeMembers())
        {
            if (IsApi(nested))
                VisitType(nested, result);
        }

        foreach (var member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared || !IsApi(member))
                continue;

            switch (member)
            {
                case IMethodSymbol method:
                    result.Add(method);
                    break;

                case IPropertySymbol property:
                    result.Add(property);
                    break;

                case IFieldSymbol field:
                    result.Add(field);
                    break;

                case IEventSymbol @event:
                    result.Add(@event);
                    break;
            }
        }
    }

    private static bool IsApi(ISymbol symbol)
    {
        for (var type = symbol.ContainingType; type is not null; type = type.ContainingType)
        {
            if (!IsAccessible(type.DeclaredAccessibility))
                return false;
        }

        return IsAccessible(symbol.DeclaredAccessibility);
    }

    private static bool IsAccessible(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => true,
        Accessibility.Protected => true,
        Accessibility.ProtectedOrInternal => true,
        Accessibility.Internal => true,
        Accessibility.ProtectedAndInternal => true,
        _ => false
    };
}
