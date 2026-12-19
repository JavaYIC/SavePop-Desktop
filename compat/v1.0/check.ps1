[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$BuildDirectory,
    [Parameter(Mandatory)] [string]$PreviousArchive,
    [Parameter(Mandatory)] [string]$TestDirectory
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$sdk = Join-Path $repo '.local/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $sdk)) { $sdk = (Get-Command dotnet.exe).Source }
$output = [IO.Path]::GetFullPath($BuildDirectory)
$work = [IO.Path]::GetFullPath($TestDirectory)
if (Test-Path -LiteralPath $work) { throw 'Use an empty test location.' }
$original = (Resolve-Path -LiteralPath $PreviousArchive).Path
# The two independent v1.0 releases embed different update feeds.
switch ((Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash) {
    '878CFAAFA34D1EE7AFDF637AA9FADB61FD775586E1ED22D28CCBA1CA1BF42AD5' {
        $revision = '344911cb4e3b60238767ec893c6c89d16cd29da7'
        $feed = 'JavaYIC/SavePop-Desktop'
    }
    '2E7916D068F59D6B0D0DF431013E5D8CB4C6E29451916944B9EBC30C8E50CF28' {
        $revision = 'd23f51ed9437cf77074b4adb3887fbc430cc54fd'
        $feed = 'JavaYIC/SavePop'
    }
    default { throw 'Expected a verified official Windows v1.0 zip.' }
}
Write-Host "Checking $feed v1.0, revision $revision"
$null = [IO.Directory]::CreateDirectory($work)
$old = Join-Path $work 'v1'
[IO.Compression.ZipFile]::ExtractToDirectory($original, $old)
$code = git -C $repo show ("{0}:src/LuoDian.App/SavePopUpdateService.cs" -f $revision)
if ($LASTEXITCODE) { throw 'Need the original v1.0 Git commit for the updater test.' }
[IO.File]::WriteAllLines((Join-Path $work 'OriginalUpdateService.cs'), [string[]]$code)
[IO.File]::WriteAllText((Join-Path $work 'Feed.cs'), ('internal static class Feed { internal const string Name = "' + $feed + '"; }'))
# Verify both the initial handoff and the next launch against the shipping
# version of SavePop, independent of changes made in the current checkout.
foreach ($file in 'SavePop.Core/SavePopStorage.cs', 'SavePop.App/SavePopSettingsStore.cs') {
    $source = git -C $repo show ("7b6ad27a86e7a75999865b16f2a59d417adf1a61:src/{0}" -f $file)
    if ($LASTEXITCODE) { throw 'Need the v1.0.1 commit for profile checks.' }
    [IO.File]::WriteAllLines((Join-Path $work (Split-Path $file -Leaf)), [string[]]$source)
}
foreach ($name in 'Payload.cs', 'EdgeBridge.cs', 'Profile.cs', 'Checks.cs') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $work
}
$definition = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <EmbeddedResource Include="portable.zip" LogicalName="SavePop-portable-windows-x64.zip" />
  </ItemGroup>
</Project>
"@
$csproj = Join-Path $work 'Test.csproj'
[IO.File]::WriteAllText($csproj, $definition)
$portable = Join-Path $output 'SavePop-portable-windows-x64.zip'
$archive = Join-Path $output 'SavePop-windows-x64.zip'
Copy-Item -LiteralPath $portable -Destination (Join-Path $work 'portable.zip')
& $sdk restore $csproj --configfile (Join-Path $repo 'scripts/NuGet.Config')
if ($LASTEXITCODE) { throw 'Test restore failed.' }
& $sdk build $csproj -c Release --no-restore -warnaserror
if ($LASTEXITCODE) { throw 'Test build failed.' }
& $sdk (Join-Path $work 'bin/Release/net10.0-windows/Test.dll') offline $old $archive $portable
if ($LASTEXITCODE) { throw 'Compatibility test failed.' }
