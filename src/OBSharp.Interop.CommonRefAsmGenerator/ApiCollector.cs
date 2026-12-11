using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace OBSharp.Interop.CommonRefAsmGenerator;

public sealed record CollectedAssembly(
    string AssemblyName,
    IReadOnlyList<ISymbol> Symbols,
    IReadOnlyList<MetadataReference> InputReferences);

public static class ApiCollector
{
    public static CollectedAssembly Collect(string input, IReadOnlyList<string> referencePackAssemblies)
    {
        string fullInputPath = Path.GetFullPath(input);
        Dictionary<string, MetadataReference> references = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (string path in referencePackAssemblies)
            AddReference(path, references);

        // RID-local dependencies are needed to resolve the input symbols only. They are
        // deliberately kept out of the output compilation.
        string inputDirectory = Path.GetDirectoryName(fullInputPath)!;
        foreach (string dependency in Directory.EnumerateFiles(inputDirectory, "*.dll"))
            AddReference(dependency, references);

        var targetReference = AddReference(fullInputPath, references);
        var compilation = CSharpCompilation.Create(
            nameof(ApiCollector),
            references: references.Values,
            options: new(OutputKind.DynamicallyLinkedLibrary));

        if (compilation.GetAssemblyOrModuleSymbol(targetReference) is not IAssemblySymbol assembly)
            throw new InvalidOperationException($"Unable to read assembly metadata from '{fullInputPath}'.");

        bool friendAssembly = assembly.GetAttributes()
            .Where(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
            .Select(attribute => attribute.ConstructorArguments.FirstOrDefault().Value as string)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Any(value => IsFriendAssembly(value!, assembly.Name));

        List<ISymbol> result = [];
        VisitNamespace(assembly.GlobalNamespace, result, friendAssembly);
        return new(assembly.Name, result, [.. references.Values]);
    }

    private static bool IsFriendAssembly(string identity, string friendAssemblyName)
    {
        try
        {
            var friend = new System.Reflection.AssemblyName(identity);
            // The generated reference assembly is unsigned. A strong-name IVT entry
            // therefore cannot grant this output assembly access to internals.
            return friend.GetPublicKey() is null or { Length: 0 }
                && StringComparer.OrdinalIgnoreCase.Equals(friend.Name, friendAssemblyName);
        }
        catch (Exception exception) when (exception is ArgumentException or System.IO.FileLoadException)
        {
            return false;
        }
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

    private static void VisitNamespace(INamespaceSymbol ns, List<ISymbol> result, bool friendAssembly)
    {
        foreach (var member in ns.GetMembers())
        {
            switch (member)
            {
                case INamespaceSymbol child:
                    VisitNamespace(child, result, friendAssembly);
                    break;
                case INamedTypeSymbol type when IsApi(type, friendAssembly):
                    VisitType(type, result, friendAssembly);
                    break;
            }
        }
    }

    private static void VisitType(INamedTypeSymbol type, List<ISymbol> result, bool friendAssembly)
    {
        if (type.IsImplicitlyDeclared)
            return;

        result.Add(type);
        foreach (var nested in type.GetTypeMembers())
        {
            if (IsApi(nested, friendAssembly))
                VisitType(nested, result, friendAssembly);
        }

        foreach (var member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared || !IsApi(member, friendAssembly))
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

    private static bool IsApi(ISymbol symbol, bool friendAssembly)
    {
        for (var type = symbol.ContainingType; type is not null; type = type.ContainingType)
        {
            if (!IsAccessible(type.DeclaredAccessibility, friendAssembly))
                return false;
        }
        return IsAccessible(symbol.DeclaredAccessibility, friendAssembly);
    }

    private static bool IsAccessible(Accessibility accessibility, bool friendAssembly) => accessibility switch
    {
        Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal => true,
        Accessibility.Internal or Accessibility.ProtectedAndInternal => friendAssembly,
        _ => false
    };
}
