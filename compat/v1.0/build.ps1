[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$PortableArchive,
    [Parameter(Mandatory)] [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$portable = (Resolve-Path -LiteralPath $PortableArchive).Path
$hash = '860D69489DBDF539223810897B12DE548D3D198922B01742D48383AB20AC653F'
if ((Get-FileHash -LiteralPath $portable -Algorithm SHA256).Hash -cne $hash) {
    throw 'Expected the original SavePop-Desktop v1.0.1 Windows archive.'
}
$localSdk = Join-Path $repo '.local/dotnet/dotnet.exe'
$sdk = if (Test-Path -LiteralPath $localSdk) { $localSdk } else { (Get-Command dotnet.exe).Source }
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose an unused output directory.' }
$null = [IO.Directory]::CreateDirectory($output)
$work = Join-Path $output 'build'
$launch = Join-Path $work 'launcher'
$staged = Join-Path $work 'v1-layout'
$canonical = Join-Path $work 'portable'
$null = [IO.Directory]::CreateDirectory($staged)
[IO.Compression.ZipFile]::ExtractToDirectory($portable, $canonical)
$project = Join-Path $PSScriptRoot 'SavePop.Migration.csproj'
& $sdk restore $project --configfile (Join-Path $repo 'scripts/NuGet.Config') "-p:PortableArchive=$portable"
if ($LASTEXITCODE) { throw 'Restore failed.' }
& $sdk publish $project --no-restore --no-self-contained -c Release -warnaserror "-p:PortableArchive=$portable" -o $launch
if ($LASTEXITCODE) { throw 'Launcher publish failed.' }

# v1.0 has a fixed eleven-file allowlist and one optional registration helper.
foreach ($suffix in 'exe','dll','runtimeconfig.json','deps.json') {
    Copy-Item -LiteralPath (Join-Path $launch "LuoDian.App.$suffix") -Destination $staged
}
foreach ($suffix in 'Host.exe','Host.dll','Host.deps.json','Host.runtimeconfig.json','Core.dll','Protocol.dll') {
    # The official host apphost still resolves SavePop.Host.dll. Keep the
    # previous executable path working for existing Edge registrations.
    Copy-Item -LiteralPath (Join-Path $canonical "SavePop.$suffix") -Destination (Join-Path $staged "LuoDian.$suffix")
}
foreach ($name in 'apply-update.ps1','register-edge.ps1') {
    Copy-Item -LiteralPath (Join-Path $canonical $name) -Destination $staged
}
$assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $staged 'LuoDian.App.dll')).Version
if ($assemblyVersion -ne [version]'1.0.1.0' -or @(Get-ChildItem -LiteralPath $staged -File).Count -ne 12) {
    throw 'Invalid migration package.'
}
$destination = Join-Path $output 'SavePop-windows-x64.zip'
# Stable file order and timestamps make it possible to reproduce this ZIP.
$archive = [IO.Compression.ZipFile]::Open($destination, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem -LiteralPath $staged -File | Sort-Object Name) {
        $entry = $archive.CreateEntry($file.Name, [IO.Compression.CompressionLevel]::Optimal)
        $entry.LastWriteTime = [DateTimeOffset]::new(2026, 12, 17, 0, 0, 0, [TimeSpan]::Zero)
        $dest = $entry.Open()
        try {
            $source = $file.OpenRead()
            try { $source.CopyTo($dest) } finally { $source.Dispose() }
        } finally { $dest.Dispose() }
    }
} finally { $archive.Dispose() }
Copy-Item -LiteralPath $portable -Destination (Join-Path $output 'SavePop-portable-windows-x64.zip')
Get-FileHash -LiteralPath $destination -Algorithm SHA256
