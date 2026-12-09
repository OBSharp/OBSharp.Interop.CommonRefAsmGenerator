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

Option<string?> assemblyNameOption = new("--assembly-name")
{
    Description = "输出程序集名称；默认使用输出文件名（不含扩展名）。",
    DefaultValueFactory = _ => null
};

RootCommand root = new("从多个 RID 程序集中提取公共 API 并生成 Reference Assembly。")
{
    Options =
    {
        inputOption,
        outputOption,
        assemblyNameOption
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

    string? assemblyName = parseResult.GetValue(assemblyNameOption);
    if (string.IsNullOrWhiteSpace(assemblyName))
        assemblyName = Path.GetFileNameWithoutExtension(output.Name);
    if (string.IsNullOrWhiteSpace(assemblyName))
    {
        Console.Error.WriteLine("无法从输出路径确定程序集名称，请通过 --assembly-name 指定。");
        return 1;
    }

    try
    {
        string[] inputPaths = [.. inputs
            .Select(input => Path.GetFullPath(input.FullName))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

        var assemblies = inputPaths
            .ToDictionary(
                path => path,
                ApiCollector.Collect,
                StringComparer.OrdinalIgnoreCase);
        var commonIds = assemblies
            .Values
            .Select(assembly => assembly
                .Symbols
                .Select(DocumentationCommentId.CreateDeclarationId)
                .Where(id => id is not null)
                .ToHashSet(StringComparer.Ordinal))
            .Aggregate((left, right) =>
            {
                left.IntersectWith(right);
                return left;
            });

        var (symbols, references) = assemblies.Values.First();
        var commonApis = symbols
            .Where(symbol =>
                DocumentationCommentId.CreateDeclarationId(symbol) is { } id
                && commonIds.Contains(id))
            .ToArray();

        var compilation = CSharpDeclarationWriter.CreateCompilation(
            assemblyName,
            commonApis,
            references
                .Where(reference =>
                    reference is not PortableExecutableReference portableReference
                    || portableReference.FilePath is null
                    || !inputPaths.Contains(
                        Path.GetFullPath(portableReference.FilePath),
                        StringComparer.OrdinalIgnoreCase)));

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
