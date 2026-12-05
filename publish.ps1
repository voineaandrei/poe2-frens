# Builds the agent for friends: a single Poe2Frens.exe that doesn't need .NET installed.
# Output: agent\publish\Poe2Frens-<version>-win-x64.zip
$project = Join-Path $PSScriptRoot 'Poe2Frens.Agent'
$output = Join-Path $PSScriptRoot 'publish\win-x64'
Remove-Item $output -Recurse -Force -ErrorAction SilentlyContinue

# No EnableCompressionInSingleFile: a compressed exe is half the size on disk, but .NET has to unpack its libraries
# into private memory (~67 MB instead of ~22 MB for an agent that runs all day). The zip is compressed anyway.
dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -p:AllowedReferenceRelatedFileExtensions=none `
    -o $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# The drop watcher service, next to the agent in the same zip (the agent installs it to Program Files when the user
# approves). Trimmed (see its csproj): ~21 MB.
dotnet publish (Join-Path $PSScriptRoot 'Poe2Frens.DropWatcher') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -p:AllowedReferenceRelatedFileExtensions=none `
    -o $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$version = ([xml](Get-Content (Join-Path $project 'Poe2Frens.Agent.csproj'))).Project.PropertyGroup.Version | Select-Object -First 1
$zip = Join-Path $PSScriptRoot "publish\Poe2Frens-$version-win-x64.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $output '*') -DestinationPath $zip
Write-Host "Done: $zip"
