using System.Text.RegularExpressions;

namespace OBSharp.Interop.CommonRefAsmGenerator;

public static partial class ReferencePackResolver
{
    public static IReadOnlyList<string> Resolve(string targetFramework)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFramework);
        string packName = targetFramework.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase)
            ? "NETStandard.Library.Ref"
            : "Microsoft.NETCore.App.Ref";
        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var roots = new[]
        {
            dotnetRoot,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet")
        }.Where(root => !string.IsNullOrWhiteSpace(root)).Distinct(StringComparer.OrdinalIgnoreCase)!;

        var candidates = roots
            .Select(root => Path.Combine(root!, "packs", packName))
            .Where(Directory.Exists)
            .SelectMany(Directory.EnumerateDirectories)
            .Select(directory => new { Directory = directory, Version = ParseVersion(Path.GetFileName(directory)) })
            .Where(candidate => candidate.Version is not null && IsCompatibleFramework(targetFramework, candidate.Directory))
            .OrderByDescending(candidate => candidate.Version)
            .ToArray();

        foreach (var candidate in candidates)
        {
            string referenceDirectory = Path.Combine(candidate.Directory, "ref", targetFramework);
            if (Directory.Exists(referenceDirectory))
            {
                string[] references = [.. Directory.EnumerateFiles(referenceDirectory, "*.dll")];
                if (references.Length > 0)
                    return references;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not find a .NET reference pack for target framework '{targetFramework}'. " +
            $"Install the matching targeting pack or use --tfm with an installed framework.");
    }

    private static Version? ParseVersion(string value) => Version.TryParse(value, out var version) ? version : null;

    private static bool IsCompatibleFramework(string targetFramework, string packDirectory)
    {
        string refRoot = Path.Combine(packDirectory, "ref");
        if (Directory.Exists(Path.Combine(refRoot, targetFramework)))
            return true;

        // For patch-level target frameworks, use the installed reference surface with
        // the same major/minor TFM (for example net11.0 -> ref/net11.0).
        string normalized = NormalizeTargetFramework(targetFramework);
        return Directory.Exists(Path.Combine(refRoot, normalized));
    }

    private static string NormalizeTargetFramework(string targetFramework)
    {
        var match = TargetFrameworkVersionRegex().Match(targetFramework);
        return match.Success ? match.Groups[1].Value : targetFramework;
    }

    [GeneratedRegex("^(net\\d+\\.\\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TargetFrameworkVersionRegex();
}
