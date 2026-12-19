[CmdletBinding()]
param([string]$Ffmpeg, [string]$Node)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$null = & (Join-Path $PSScriptRoot 'release-version.ps1')
$local = Join-Path $project '.local'
function Resolve-SavePopTool([string]$Relative, [string]$Name) {
    $binary = Join-Path $local $Relative
    if (Test-Path -LiteralPath $binary -PathType Leaf) { return $binary }
    return (Get-Command $Name -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
}
function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program failed with exit code $LASTEXITCODE." }
}
$sdk = Resolve-SavePopTool 'dotnet/dotnet.exe' 'dotnet.exe'
if (!$Ffmpeg) { $Ffmpeg = Resolve-SavePopTool 'app/tools/ffmpeg.exe' 'ffmpeg.exe' }
if (!$Node) { $Node = Resolve-SavePopTool 'app/tools/node.exe' 'node.exe' }
$settings = @{
    DOTNET_CLI_HOME = Join-Path $local 'dotnet-home'
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_NOLOGO = '1'
    APPDATA = Join-Path $local 'build-appdata'
}
$previous = @{}
Push-Location -LiteralPath $project
try {
    foreach ($name in $settings.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $settings[$name], 'Process')
    }
    $out = New-Item -ItemType Directory -Path (Join-Path $local 'qa/desktop') -Force
    Invoke-Checked $sdk @('restore', 'SavePop.slnx', '--configfile', 'scripts/NuGet.Config')
    Invoke-Checked $sdk @('format', 'SavePop.slnx', '--verify-no-changes', '--no-restore')
    Invoke-Checked $sdk @('build', 'SavePop.slnx', '-c', 'Release', '--no-restore', '-warnaserror')
    foreach ($test in 'BridgeChecks', 'QueueChecks', 'MediaChecks', 'DesktopChecks') {
        $arguments = @('run', '--project', "tests/$test", '--no-build', '-c', 'Release')
        if ($test -eq 'MediaChecks') { $arguments += @('--', $Ffmpeg) }
        if ($test -eq 'DesktopChecks') { $arguments += @('--', $out.FullName, $Ffmpeg) }
        Invoke-Checked $sdk $arguments
    }
    foreach ($file in Get-ChildItem -Path 'extension/*.js', 'tests/*.mjs' -File) {
        Invoke-Checked $Node @('--check', $file.FullName)
    }
    Invoke-Checked $Node @('--test', 'tests/extension-checks.mjs')
} finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
    }
    Pop-Location
}
