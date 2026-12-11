using System.CommandLine;

using Microsoft.CodeAnalysis;

using OBSharp.Interop.CommonRefAsmGenerator;

Option<FileInfo[]> inputOption = new("--input")
{
    Description = "输入一个或多个 RID 程序集；可以重复指定 --input，也可以在一个选项后给出多个路径。",
    Arity = ArgumentArity.ZeroOrMore,
    AllowMultipleArgumentsPerToken = true,
    DefaultValueFactory = _ => []
};

Option<FileInfo?> outputOption = new("--output")
{
    Description = "生成的 Reference Assembly 文件路径。",
    Required = true
};

Option<string> tfmOption = new("--tfm")
{
    Description = "用于解析输入程序集和生成 Reference Assembly 的目标框架。",
    DefaultValueFactory = _ => "net11.0"
};

RootCommand root = new("从多个 RID 程序集中提取公共 API 并生成 Reference Assembly。")
{
    Options =
    {
        inputOption,
        outputOption,
        tfmOption
    }
};

root.SetAction(parseResult =>
{
    var inputs = parseResult.GetValue(inputOption) ?? [];
    var output = parseResult.GetValue(outputOption);
    if (inputs.Length == 0)
    {
        Console.Error.WriteLine("必须至少指定一个 --input 程序集路径。");
        return 1;
    }

    var missingInputs = inputs
        .Where(input => !input.Exists)
        .ToArray();
    if (missingInputs.Length > 0)
    {
        foreach (var input in missingInputs)
            Console.Error.WriteLine($"输入程序集不存在：{input.FullName}");
        return 1;
    }

    if (output is null)
    {
        Console.Error.WriteLine("必须通过 --output 指定 Reference Assembly 输出路径。");
        return 1;
    }

    try
    {
        string[] inputPaths = [.. inputs
            .Select(input => Path.GetFullPath(input.FullName))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

        string targetFramework = parseResult.GetValue(tfmOption) ?? throw new InvalidOperationException("未指定目标框架。");
        var referencePackAssemblies = ReferencePackResolver.Resolve(targetFramework);

        var assemblies = inputPaths
            .ToDictionary(
                path => path,
                path => ApiCollector.Collect(path, referencePackAssemblies),
                StringComparer.OrdinalIgnoreCase);

        var assemblyNameGroups = assemblies
            .GroupBy(pair => pair.Value.AssemblyName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (assemblyNameGroups.Length != 1)
        {
            throw new InvalidOperationException(
                "--input 指定的程序集名称必须相同：" + Environment.NewLine +
                string.Join(Environment.NewLine, assemblyNameGroups.Select(group =>
                    $"  {group.Key}: {string.Join(", ", group.Select(item => GetInputLabel(item.Key)))}")));
        }

        string assemblyName = assemblyNameGroups[0].Key;
        var symbolMaps = assemblies.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Symbols
                .Select(symbol => (Symbol: symbol, Id: DocumentationCommentId.CreateDeclarationId(symbol)))
                .Where(item => item.Id is not null)
                .ToDictionary(item => item.Id!, item => item.Symbol, StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase);

        var commonIds = symbolMaps.Values.Select(map => map.Keys.ToHashSet(StringComparer.Ordinal))
            .Aggregate((left, right) =>
            {
                left.IntersectWith(right);
                return left;
            });

        List<string> signatureConflicts = [];
        HashSet<string> conflictingIds = [with(StringComparer.Ordinal)];
        foreach (string id in commonIds)
        {
            var signatures = symbolMaps.Select(pair => (Path: pair.Key, Signature: ApiSignature.Create(pair.Value[id])))
                .ToArray();
            if (signatures.Select(item => item.Signature).Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                conflictingIds.Add(id);
                var groups = signatures.GroupBy(item => item.Signature, StringComparer.Ordinal);
                signatureConflicts.Add($"API 签名冲突，已从输出中排除：{id}" + Environment.NewLine +
                    string.Join(Environment.NewLine, groups.Select(group =>
                        $"  {string.Join(", ", group.Select(item => GetInputLabel(item.Path)))}: {ShortSignature(group.Key)}")));
            }
        }

        foreach (string conflict in signatureConflicts)
            Console.Error.WriteLine(conflict);

        var firstSymbols = assemblies.Values.First().Symbols;
        var commonApis = firstSymbols
            .Where(symbol => DocumentationCommentId.CreateDeclarationId(symbol) is { } id
                && commonIds.Contains(id)
                && !conflictingIds.Contains(id))
            .ToArray();

        var compilation = CSharpDeclarationWriter.CreateCompilation(
            assemblyName,
            commonApis,
            ReferenceResolver.CreateOutputReferences(inputPaths, referencePackAssemblies));

        output.Directory?.Create();
        using var stream = output.Create();
        var emitResult = compilation.Emit(stream, options: new(metadataOnly: true));
        foreach (var diagnostic in emitResult.Diagnostics)
        {
            if (diagnostic.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
                Console.Error.WriteLine(diagnostic);
        }

        return emitResult.Success ? 0 : 1;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine(exception);
        return 1;
    }
});

return root
    .Parse(args)
    .Invoke();

static string ShortSignature(string signature) => signature.Length <= 240
    ? signature
    : signature[..237] + "...";

static string GetInputLabel(string inputPath)
{
    DirectoryInfo? directory = new(Path.GetDirectoryName(inputPath)!);
    for (int i = 0; i < 3 && directory?.Parent is not null; i++)
        directory = directory.Parent;
    return directory?.Name ?? Path.GetFileName(inputPath);
}
