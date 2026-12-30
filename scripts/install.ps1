[CmdletBinding()]
param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'Programs\CodexTaskManager'),
    [switch]$NoShortcut
)

$ErrorActionPreference = 'Stop'
$source = [System.IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
$target = [System.IO.Path]::GetFullPath($Destination).TrimEnd('\')
$executable = Join-Path $source 'CodexTaskManager.exe'
if (!(Test-Path -LiteralPath $executable -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $source 'wwwroot/index.html') -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $source 'cli/CodexTaskManager.Cli.exe') -PathType Leaf)) {
    throw '请先完整解压自包含发布包，再运行安装脚本。'
}
if ($target -eq $source -or $target.StartsWith("$source\", [StringComparison]::OrdinalIgnoreCase)) {
    throw '请将安装目录设在解压目录之外。'
}
if ((Test-Path -LiteralPath $target) -and
    (Get-ChildItem -LiteralPath $target -Force | Select-Object -First 1)) {
    throw "安装目录已有文件，请选择新的安装目录：$target"
}
$probe = Start-Process -FilePath $executable -ArgumentList '--check-webview2' -WindowStyle Hidden -Wait -PassThru
if ($probe.ExitCode -ne 0) {
    throw '需要 Microsoft Edge WebView2 Evergreen Runtime。请安装后重试。'
}
New-Item -ItemType Directory -Force -Path $target | Out-Null
Get-ChildItem -LiteralPath $source -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $target -Recurse
}
if (!$NoShortcut) {
    $programs = [Environment]::GetFolderPath('Programs')
    $shortcutPath = Join-Path $programs 'Codex 任务管理器.lnk'
    if (!(Test-Path -LiteralPath $shortcutPath)) {
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        $shortcut.TargetPath = Join-Path $target 'CodexTaskManager.exe'
        $shortcut.WorkingDirectory = $target
        $shortcut.Save()
    }
}
Write-Host (Join-Path $target 'CodexTaskManager.exe')
