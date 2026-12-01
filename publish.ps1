# Construiește agentul pentru prieteni: un singur Poe2Frens.exe care nu cere .NET instalat.
# Rezultatul: agent\publish\Poe2Frens-<versiune>-win-x64.zip
$project = Join-Path $PSScriptRoot 'Poe2Frens.Agent'
$output = Join-Path $PSScriptRoot 'publish\win-x64'
Remove-Item $output -Recurse -Force -ErrorAction SilentlyContinue

dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:AllowedReferenceRelatedFileExtensions=none `
    -o $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$version = ([xml](Get-Content (Join-Path $project 'Poe2Frens.Agent.csproj'))).Project.PropertyGroup.Version | Select-Object -First 1
$zip = Join-Path $PSScriptRoot "publish\Poe2Frens-$version-win-x64.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $output '*') -DestinationPath $zip
Write-Host "Gata: $zip"
