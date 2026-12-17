# 构建与发行：Windows x64

需要 Windows、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell)。依赖通过 NuGet 还原，也可使用已准备好的包缓存。源码不附带这些工具，也无需安装 Visual Studio。包完成后通过实际 EXE 的隔离启动检查，不需要 Steam、游戏目录或真实 Mod。

便携版和安装版共用构建脚本；编译更新器还需要本机 64 位 .NET Framework 的 `csc.exe`（脚本检查 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`）。生成安装版时另外安装 [Inno Setup](https://jrsoftware.org/inno-setup/) 并传入本机 `ISCC.exe` 的绝对路径。自取工具，并遵照各自许可。

## 构建和正常验收

```powershell
dotnet build .\WorkshopModManager.sln -c Release
$testRoot = Join-Path $env:TEMP ("WorkshopModManager-tests-" + [guid]::NewGuid().ToString("N"))
dotnet run --project .\WorkshopModManager.Tests\WorkshopModManager.Tests.csproj -c Release --no-build -- --formal-smoke $testRoot
```

正式版检查使用生成的临时文件和内存中的版本元数据，涵盖数据目录切换、旧版已有目录及设置保留、版本比较和测试 Mod 装卸。常规完整测试可把 `--formal-smoke $testRoot` 改为 `$testRoot`。不要把真实用户目录或游戏文件当成测试输入。

## 本地打包

```powershell
.\WorkshopModManager\build-release.ps1 -OutputDirectory .\release
.\WorkshopModManager\build-release.ps1 -OutputDirectory .\release -InnoCompiler $env:INNO_SETUP_COMPILER
```

第二条仅在已把 `INNO_SETUP_COMPILER` 设为本机 `ISCC.exe` 路径时使用，可同时生成便携 ZIP 与安装 EXE。打包不等于安装；需要测试安装和卸载时，独立的 AppId、两条独立临时路径及安装器内的路径守卫缺一不可。不要让测试运行正式标识的安装程序。

## GitHub Releases 资产约定

如由维护者发行，正式版标签使用 `v1.0.0`。为兼容旧版的更新检查，两个 Windows 资产名称必须保持不带版本后缀的本地基础名：

- `WorkshopModManager-Setup-x64.exe`
- `WorkshopModManager-Windows-x64.zip`

另附 `WorkshopModManager-1.0.0-Source.zip`、`SHA256SUMS.txt` 和发行说明。应用依赖 [GitHub Release API 资产中的 SHA-256 摘要](https://docs.github.com/rest/releases/assets)；仅有一个同名的压缩包、重定向链接或另一个校验文件，不能替代这一条资产记录。源码与默认构建不指定更新仓库；维护者明确选择项目仓库后才需要设置。如果下载界面给文件名加了版本标记，上架时请恢复上述两条基础名。

Windows EXE 目前未经 Authenticode 签名。让使用者核对可信来源及发布摘要；摘要只验证文件内容。不要把未验证的机器产物、证书、日志、私有路径或用户数据混入发布资产。

