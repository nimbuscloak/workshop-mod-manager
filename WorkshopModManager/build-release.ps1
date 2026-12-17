param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$WorkDirectory = (Join-Path $PSScriptRoot 'obj/release'),
    [string]$Dotnet = 'dotnet',
    [string]$InnoCompiler,
    [string]$UpdateRepository
)

$ErrorActionPreference = 'Stop'
$output = New-Item -ItemType Directory -Force -Path $OutputDirectory
$work = New-Item -ItemType Directory -Force -Path (Join-Path $WorkDirectory ([guid]::NewGuid().ToString('N')))
$name = 'WorkshopModManager-Windows-x64'
$payload = Join-Path $work.FullName $name
$project = Join-Path $PSScriptRoot 'WorkshopModManager.csproj'

if ($UpdateRepository -and $UpdateRepository -notmatch '^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}$') {
    throw 'UpdateRepository must be in owner/repository format.'
}
# 每次构建使用独立中间目录，避免复用开发构建中不完整的 WPF 界面资源。
$artifacts = Join-Path $work.FullName 'build'
& $Dotnet publish $project -c Release -r win-x64 --self-contained true --artifacts-path $artifacts -p:DebugType=None "-p:UpdateRepository=$UpdateRepository" -o $payload
if ($LASTEXITCODE -ne 0) { throw 'Publishing the application failed.' }
$frameworkCompiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$updater = Join-Path $payload 'Updater.exe'
& $frameworkCompiler /nologo /target:winexe /optimize+ /codepage:65001 "/out:$updater" (Join-Path $PSScriptRoot 'Updater/Program.cs')
if ($LASTEXITCODE -ne 0) { throw 'Building the updater failed.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '使用说明.md') -Destination $payload
Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'LICENSE') -Destination $payload
foreach ($required in 'WorkshopModManager.exe', 'Updater.exe', 'coreclr.dll', 'PresentationFramework.Fluent.dll', '免责声明.md', 'LICENSE', 'THIRD-PARTY-NOTICES.txt', 'licenses/ValveResourceFormat.txt', 'licenses/SourceHanSans-OFL.txt') {
    if (!(Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) {
        throw "Missing file in the Windows release: $required"
    }
}

# 打包前用隔离数据启动最终 EXE。确认启动和界面资源通过验证后再生成压缩包。
$launch = [Diagnostics.ProcessStartInfo]::new((Join-Path $payload 'WorkshopModManager.exe'))
$launch.WorkingDirectory = $payload
$launch.UseShellExecute = $false
$launch.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$launch.Environment['WORKSHOP_MOD_DATA'] = Join-Path $work.FullName 'launch-smoke/state'
$launch.Environment['WORKSHOP_MOD_STEAM_ROOT'] = Join-Path $work.FullName 'launch-smoke/steam'
$launch.ArgumentList.Add('--verify-launch')
foreach ($xaml in Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.xaml' -File) {
    $launch.ArgumentList.Add("$($xaml.BaseName).baml")
}
$process = [Diagnostics.Process]::Start($launch)
try {
    if (!$process.WaitForExit(180000)) {
        $process.Kill()
        $process.WaitForExit()
        throw 'The published application did not finish its startup check.'
    }
    if ($process.ExitCode -ne 0) {
        throw "The published application failed its startup check (exit code $($process.ExitCode))."
    }
} finally { $process.Dispose() }

# 更新器依据这份清单判断哪些文件属于免安装版程序。
$programFiles = @(Get-ChildItem -LiteralPath $payload -Recurse -File | Where-Object Extension -ne '.pdb')
$listName = 'program-files.txt'
$relativePaths = $programFiles | ForEach-Object { [IO.Path]::GetRelativePath($payload, $_.FullName).Replace('\', '/') }
[IO.File]::WriteAllLines((Join-Path $payload $listName), [string[]](@($relativePaths) + $listName))

$portable = Join-Path $work.FullName ($name + '.zip')
$archive = [IO.Compression.ZipFile]::Open($portable, [IO.Compression.ZipArchiveMode]::Create)
try {
    $null = $archive.CreateEntry("$name/")
    foreach ($file in Get-ChildItem -LiteralPath $payload -Recurse -File | Where-Object Extension -ne '.pdb') {
        $relative = [IO.Path]::GetRelativePath($payload, $file.FullName).Replace('\', '/')
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive, $file.FullName, "$name/$relative", [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $archive.Dispose() }

if ($InnoCompiler) {
    $compiler = Get-Item -LiteralPath $InnoCompiler
    $license = Join-Path $compiler.DirectoryName 'license.txt'
    Copy-Item -LiteralPath $license -Destination (Join-Path $payload 'licenses/Inno-Setup.txt')
    [IO.File]::WriteAllText((Join-Path $payload 'installed-build.marker'), 'Inno Setup')
    $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $payload 'WorkshopModManager.exe'))
    $version = "$($versionInfo.FileMajorPart).$($versionInfo.FileMinorPart).$($versionInfo.FileBuildPart)"
    & $compiler.FullName /Qp ("/DPayloadDir=$payload") ("/DSetupOutput=$($work.FullName)") ("/DAppRelease=$version") (Join-Path $PSScriptRoot 'WorkshopModManager.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Building the installer failed.' }
    $setupName = 'WorkshopModManager-Setup-x64.exe'
    [IO.File]::Move((Join-Path $work.FullName $setupName), (Join-Path $output.FullName $setupName), $true)
}
[IO.File]::Move($portable, (Join-Path $output.FullName ($name + '.zip')), $true)
