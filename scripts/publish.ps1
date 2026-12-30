[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Architecture = 'win-x64',
    [string]$OutputDirectory = '',
    [switch]$SkipNpmInstall,
    [switch]$NoArchive
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $repo "artifacts/release/CodexTaskManager-$Architecture"
}
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $OutputDirectory) -and
    (Get-ChildItem -LiteralPath $OutputDirectory -Force | Select-Object -First 1)) {
    throw "发布目录已有文件，请为本次发布选择空目录：$OutputDirectory"
}
$archive = "$OutputDirectory.zip"
if (!$NoArchive -and (Test-Path -LiteralPath $archive)) {
    throw "压缩包已存在，请指定新输出目录：$archive"
}

Push-Location (Join-Path $repo 'web')
try {
    if (!$SkipNpmInstall) {
        npm.cmd ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'npm ci 失败。' }
    }
    npm.cmd run build
    if ($LASTEXITCODE -ne 0) { throw '前端构建失败。' }
}
finally { Pop-Location }

$hostProject = Join-Path $repo 'src/CodexTaskManager/CodexTaskManager.csproj'
dotnet publish $hostProject -c Release -r $Architecture --self-contained true -o $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw 'WPF 发布失败。' }
$cliProject = Join-Path $repo 'src/CodexTaskManager.Cli/CodexTaskManager.Cli.csproj'
dotnet publish $cliProject -c Release -r $Architecture --self-contained true -o (Join-Path $OutputDirectory 'cli')
if ($LASTEXITCODE -ne 0) { throw 'CLI 发布失败。' }

Copy-Item -LiteralPath (Join-Path $repo 'README.md') -Destination $OutputDirectory
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $OutputDirectory
Copy-Item -LiteralPath @((Join-Path $PSScriptRoot 'install.ps1'), (Join-Path $PSScriptRoot 'uninstall-tasks.ps1')) -Destination $OutputDirectory
if (Test-Path -LiteralPath (Join-Path $repo 'docs/acceptance.md')) {
    $docs = Join-Path $OutputDirectory 'docs'
    New-Item -ItemType Directory -Path $docs | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo 'docs/acceptance.md') -Destination $docs
}
if (!$NoArchive) {
    Compress-Archive -Path $OutputDirectory -DestinationPath $archive -CompressionLevel Optimal
    Write-Host $archive
}
Write-Host $OutputDirectory
