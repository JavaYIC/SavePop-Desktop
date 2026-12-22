[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [ValidateSet('All', 'Desktop', 'Extension')]
    [string]$Target = 'All'
)

$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$local = Join-Path $projectDirectory '.local'
$version = & (Join-Path $PSScriptRoot 'release-version.ps1')
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $local "release/v$version"
}
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$archives = [ordered]@{}
if ($Target -ne 'Extension') { $archives.Desktop = 'SavePop-windows-x64.zip' }
if ($Target -ne 'Desktop') { $archives.Extension = 'SavePop-edge-extension.zip' }
foreach ($name in $archives.Values) {
    if (Test-Path -LiteralPath (Join-Path $output $name)) {
        throw "Archive $name already exists. Choose another output directory."
    }
}

function Assert-X64Executable([string]$Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        $reader.BaseStream.Position = 0x3C
        $header = $reader.ReadInt32()
        $reader.BaseStream.Position = $header
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw 'Build the Windows x64 package using the x64 .NET 10 SDK on Windows.'
        }
    } finally {
        $reader.Dispose()
    }
}

function Publish-SavePopDesktop([string]$Destination, [string]$WorkDirectory) {
    $fileVersion = if ($version.Split('.').Count -eq 2) { "$version.0.0" } else { "$version.0" }
    $portableSdk = Join-Path $local 'dotnet\dotnet.exe'
    $dotnet = if (Test-Path -LiteralPath $portableSdk) {
        $portableSdk
    } else {
        (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    }
    $publish = (New-Item -ItemType Directory -Path (Join-Path $WorkDirectory 'publish')).FullName
    $settings = @{
        DOTNET_CLI_HOME = Join-Path $local 'dotnet-home'
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        DOTNET_NOLOGO = '1'
        APPDATA = Join-Path $local 'build-appdata'
        AppHostDotNetSearch = 'AppRelative;EnvironmentVariable;Global'
        AppHostRelativeDotNet = '../dotnet'
    }
    $previous = @{}
    try {
        foreach ($name in $settings.Keys) {
            $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
            [Environment]::SetEnvironmentVariable($name, $settings[$name], 'Process')
        }
        if ((& $dotnet --version) -notmatch '^10\.') {
            throw '.NET 10 SDK is required.'
        }
        $assemblies = [ordered]@{ 'SavePop.App' = 'SavePop'; 'SavePop.Host' = 'SavePop.Host' }
        foreach ($component in $assemblies.Keys) {
            $project = Join-Path $projectDirectory "src/$component/$component.csproj"
            & $dotnet restore $project --configfile (Join-Path $PSScriptRoot 'NuGet.Config')
            if ($LASTEXITCODE -ne 0) { throw "Restore failed for $component." }
            & $dotnet publish $project -c Release --no-self-contained --no-restore -o $publish
            if ($LASTEXITCODE -ne 0) { throw "Publish failed for $component." }
            $assembly = $assemblies[$component]
            Assert-X64Executable (Join-Path $publish "$assembly.exe")
            $assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $publish "$assembly.dll")).Version
            if ($assemblyVersion -ne [version]$fileVersion) {
                throw "Assembly version for $component differs from VERSION."
            }
        }

        $files = 'SavePop.exe', 'SavePop.dll', 'SavePop.deps.json', 'SavePop.runtimeconfig.json',
            'SavePop.Host.exe', 'SavePop.Host.dll', 'SavePop.Host.deps.json', 'SavePop.Host.runtimeconfig.json',
            'SavePop.Core.dll', 'SavePop.Protocol.dll', 'apply-update.ps1'
        foreach ($file in $files) {
            Copy-Item -LiteralPath (Join-Path $publish $file) -Destination $Destination
        }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'register-edge.ps1') -Destination $Destination
    } finally {
        foreach ($name in $previous.Keys) {
            [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
        }
    }
}

function Copy-SavePopExtension([string]$Destination) {
    # An unpacked extension is a working directory. Only ship the known runtime files.
    $root = Join-Path $projectDirectory 'extension'
    foreach ($folder in $root, (Join-Path $root 'icons')) {
        if ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unexpected redirected extension directory: $folder"
        }
    }
    $null = New-Item -ItemType Directory -Path (Join-Path $Destination 'icons')
    # Both forms of distribution must use the same explicit file list.
    [xml]$project = [IO.File]::ReadAllText((Join-Path $projectDirectory 'src/SavePop.App/SavePop.App.csproj'))
    $edgeFiles = @($project.SelectNodes("//EmbeddedResource[starts-with(@LogicalName,'SavePop.Edge/')]") |
        ForEach-Object {
            $name = $_.LogicalName.Substring('SavePop.Edge/'.Length)
            if ($name -cnotmatch '^(icons/)?[a-zA-Z0-9_-]+\.[a-z]+$' -or $_.Include -cne "../../extension/$name") {
                throw "Invalid embedded extension resource: $name"
            }
            $name
        })
    if ($edgeFiles.Count -lt 1) { throw 'Missing embedded extension resources.' }
    foreach ($name in $edgeFiles) {
        $source = Join-Path $root $name
        $item = Get-Item -LiteralPath $source -Force
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected extension file: $name"
        }
        Copy-Item -LiteralPath $source -Destination (Join-Path $Destination $name)
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$scratch = Join-Path $local ("release-package-" + [Guid]::NewGuid().ToString('N'))
try {
    foreach ($part in $archives.Keys) {
        $stage = (New-Item -ItemType Directory -Path (Join-Path $scratch $part) -Force).FullName
        if ($part -eq 'Desktop') {
            Publish-SavePopDesktop -Destination $stage -WorkDirectory $scratch
        } else {
            Copy-SavePopExtension -Destination $stage
        }
        [IO.Compression.ZipFile]::CreateFromDirectory($stage, (Join-Path $scratch $archives[$part]))
    }

    # Finish all requested builds before exposing any of their archives.
    foreach ($name in $archives.Values) {
        $destination = Join-Path $output $name
        [IO.File]::Move((Join-Path $scratch $name), $destination)
        Get-FileHash -LiteralPath $destination -Algorithm SHA256
    }
} finally {
    if ((Split-Path -Parent $scratch) -eq $local -and
        (Split-Path -Leaf $scratch) -match '^release-package-[a-f0-9]{32}$' -and
        (Test-Path -LiteralPath $scratch -PathType Container) -and
        !((Get-Item -LiteralPath $scratch -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}
