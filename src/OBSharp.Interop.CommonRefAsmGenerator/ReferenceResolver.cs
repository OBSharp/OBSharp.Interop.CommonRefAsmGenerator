using System.Security.Cryptography;

using Microsoft.CodeAnalysis;

namespace OBSharp.Interop.CommonRefAsmGenerator;

public static class ReferenceResolver
{
    public static IReadOnlyList<MetadataReference> CreateOutputReferences(
        IReadOnlyList<string> inputPaths,
        IReadOnlyList<string> referencePackAssemblies)
    {
        Dictionary<string, string> paths = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (string path in referencePackAssemblies)
            paths[Path.GetFullPath(path)] = path;

        // A local dependency is an output reference only when every RID has the
        // same file. A RID-specific copy is intentionally available only through
        // the per-input references used by ApiCollector.
        string[] inputDirectories = [.. inputPaths
            .Select(path => Path.GetDirectoryName(Path.GetFullPath(path))!)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        var packNames = referencePackAssemblies
            .Select(path => Path.GetFileName(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inputNames = inputPaths
            .Select(path => Path.GetFileName(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (inputDirectories.Length == inputPaths.Count)
        {
            var commonFiles = inputDirectories
                .Select(directory => Directory.EnumerateFiles(directory, "*.dll")
                    .Where(path => !inputNames.Contains(Path.GetFileName(path)))
                    .Where(path => !packNames.Contains(Path.GetFileName(path)))
                    .ToDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                .Aggregate((left, right) =>
                {
                    foreach (string name in left.Keys.ToArray())
                    {
                        if (!right.TryGetValue(name, out string? rightPath)
                            || !HashesEqual(left[name], rightPath))
                        {
                            left.Remove(name);
                        }

                    }
                    return left;
                });

            foreach (string path in commonFiles.Values)
                paths[Path.GetFullPath(path)] = path;
        }

        return [.. paths.Values.Select(path => MetadataReference.CreateFromFile(path))];
    }

    private static bool HashesEqual(string left, string right)
    {
        return SHA256.HashData(File.ReadAllBytes(left)).AsSpan().SequenceEqual(
            SHA256.HashData(File.ReadAllBytes(right)));
    }
}
