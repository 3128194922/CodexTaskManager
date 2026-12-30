[CmdletBinding()]
param([string]$StateDirectory)

$ErrorActionPreference = 'Stop'
$cli = Join-Path $PSScriptRoot 'cli/CodexTaskManager.Cli.exe'
if (!(Test-Path -LiteralPath $cli -PathType Leaf)) {
    throw '请从自包含发布目录运行此脚本。'
}
$cliArgs = @('scheduler', 'uninstall')
if ($StateDirectory) { $cliArgs += @('--state-dir', $StateDirectory) }
& $cli @cliArgs
exit $LASTEXITCODE
