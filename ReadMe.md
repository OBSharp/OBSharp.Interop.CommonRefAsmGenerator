# OBSharp.Interop.CommonRefAsmGenerator

从多个 RID 构建的程序集生成一个 Reference Assembly，其中只包含这些程序集共同提供的 API。这样可以用同一份程序集引用来编译面向多个 RID 的代码。

生成的文件用于编译时引用，不包含可供应用程序运行的实现。

## 使用

将各 RID 下同一程序集的文件作为输入，并指定输出文件：

```powershell
OBSharp.Interop.CommonRefAsmGenerator `
  --input ./artifacts/linux-x64/MyLibrary.dll `
  --input ./artifacts/win-x64/MyLibrary.dll `
  --output ./ref/MyLibrary.dll
```

默认使用 `net11.0` Reference Pack；可以通过 `--tfm` 指定其他已安装的目标框架：

```powershell
OBSharp.Interop.CommonRefAsmGenerator `
  --tfm net11.0 `
  --input ./artifacts/linux-x64/MyLibrary.dll `
  --input ./artifacts/win-x64/MyLibrary.dll `
  --output ./ref/MyLibrary.dll
```

也可以在一个 `--input` 后提供多个路径：

```powershell
OBSharp.Interop.CommonRefAsmGenerator `
  --input ./artifacts/linux-x64/MyLibrary.dll ./artifacts/win-x64/MyLibrary.dll `
  --output ./ref/MyLibrary.dll `
  --assembly-name MyLibrary
```

`--assembly-name` 是可选的；省略时，工具使用输出文件名（不含扩展名）作为程序集名称。输出目录不存在时会自动创建。

在 Windows PowerShell 中，命令可以写成：

```powershell
OBSharp.Interop.CommonRefAsmGenerator `
  --input .\artifacts\win-x64\MyLibrary.dll `
  --input .\artifacts\win-arm64\MyLibrary.dll `
  --output .\ref\MyLibrary.dll
```

## 参数

| 参数 | 说明 |
| --- | --- |
| `--input <path>...` | 输入程序集。至少提供一个；可以重复指定，也可以在一个选项后列出多个路径。 |
| `--output <path>` | 必填。Reference Assembly 的输出路径。 |
| `--assembly-name <name>` | 可选。输出程序集名称，默认取输出文件名（不含扩展名）。 |
| `--tfm <tfm>` | 可选。使用对应 .NET Reference Pack 的目标框架，默认 `net11.0`。 |
| `--help` | 显示命令帮助。 |

工具仅保留每个输入程序集都提供的 API。请确保输入文件属于同一程序集，并对应要比较的不同 RID 构建。

## 从源码运行

克隆仓库后，可直接运行项目：

```powershell
dotnet run --project src/OBSharp.Interop.CommonRefAsmGenerator/OBSharp.Interop.CommonRefAsmGenerator.csproj -- `
  --input ./path/to/rid-a/MyLibrary.dll `
  --input ./path/to/rid-b/MyLibrary.dll `
  --output ./ref/MyLibrary.dll
```

查看 MIT 许可请参阅 [LICENSE](LICENSE)。
