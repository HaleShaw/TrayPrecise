[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repository = Split-Path -Parent $PSScriptRoot
$versionFile = Join-Path $repository 'Directory.Build.props'
[xml]$buildProperties = Get-Content -LiteralPath $versionFile -Raw
$version = $buildProperties.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Expected a three-part release version in $versionFile."
}

$manifestPath = Join-Path $repository 'src/TrayPrecise.UI/app.manifest'
[xml]$manifest = Get-Content -LiteralPath $manifestPath -Raw
$manifestVersion = $manifest.SelectSingleNode("/*[local-name()='assembly']/*[local-name()='assemblyIdentity']/@version").Value
if ($manifestVersion -ne "$version.0") {
    throw "The Windows manifest version must be $version.0."
}

$runtime = 'win-x64'
$project = Join-Path $repository 'src/TrayPrecise.UI/TrayPrecise.UI.csproj'
$publishDirectory = Join-Path $repository 'obj/release-win-x64'
$outputDirectory = Join-Path $repository 'artifacts'

Push-Location -LiteralPath $repository
try {
    $publishOptions = @(
        'publish', $project, '-c', 'Release', '-r', $runtime, '--self-contained', 'false',
        '-p:PublishSingleFile=true', '-p:EnableSingleFileAnalyzer=false',
        '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $publishDirectory
    )
    dotnet @publishOptions
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $executable = Get-Item -LiteralPath (Join-Path $publishDirectory 'TrayPrecise.UI.exe')
    if ($executable.VersionInfo.FileVersion -ne "$version.0" -or $executable.VersionInfo.ProductVersion -ne $version) {
        throw "Expected file version $version.0 and product version $version."
    }

    [void][IO.Directory]::CreateDirectory($outputDirectory)
    $artifact = Join-Path $outputDirectory 'TrayPrecise.exe'
    Copy-Item -LiteralPath $executable.FullName -Destination $artifact -Force
    Write-Output $artifact
}
finally {
    Pop-Location
}
