param(
    [ValidateSet('all', 'windows', 'macos')]
    [string]$Target = 'all',
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]*$')]
    [string]$OutputGroup,
    [string]$MacSigningIdentity,
    [string]$MacNotaryProfile
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'macos/package-app.ps1')

if ($MacSigningIdentity -or $MacNotaryProfile) {
    if (!$IsMacOS -or $Target -eq 'windows' -or !$MacSigningIdentity -or !$MacNotaryProfile) {
        throw 'Developer ID distribution requires a macOS host, the macOS target, a signing identity and a notarytool profile.'
    }
}
if ($Target -ne 'windows' -and !$IsMacOS -and !$IsWindows) {
    throw 'Building the macOS application bundle requires a macOS or Windows host.'
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$workspaceRoot = Split-Path -Parent $projectRoot
$project = Join-Path $projectRoot 'src/KeyLink.Desktop/KeyLink.Desktop.csproj'
$artifactsRoot = Join-Path $workspaceRoot 'artifacts'
if ($OutputGroup) {
    $artifactsRoot = Join-Path $artifactsRoot $OutputGroup
}

if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
    throw "Desktop project was not found at '$project'."
}

$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnetCommand) {
    $dotnet = $dotnetCommand.Source
} elseif ($env:LOCALAPPDATA) {
    $localDotnet = Join-Path $env:LOCALAPPDATA 'KeyLink/SDK/dotnet.exe'
    if (Test-Path -LiteralPath $localDotnet -PathType Leaf) {
        $dotnet = $localDotnet
    } else {
        throw 'The .NET 10 SDK was not found on PATH or in the KeyLink local SDK directory.'
    }
} else {
    throw 'The .NET 10 SDK was not found on PATH.'
}

$version = (& $dotnet --version).Trim()
if ($LASTEXITCODE -ne 0 -or $version -notmatch '^10\.') {
    throw "The publish script requires the .NET 10 SDK. Found '$version'."
}

$targets = switch ($Target) {
    'windows' { @(@{ Rid = 'win-x64'; Directory = 'win-x64-single'; File = 'KeyLink.exe' }) }
    'macos' { @(@{ Rid = 'osx-arm64'; Directory = 'osx-arm64-app'; File = 'KeyLink' }) }
    default {
        @(
            @{ Rid = 'win-x64'; Directory = 'win-x64-single'; File = 'KeyLink.exe' },
            @{ Rid = 'osx-arm64'; Directory = 'osx-arm64-app'; File = 'KeyLink' }
        )
    }
}

foreach ($item in $targets) {
    $outputDirectory = Join-Path $artifactsRoot $item.Directory
    $resolvedOutput = [System.IO.Path]::GetFullPath($outputDirectory)
    $resolvedArtifacts = [System.IO.Path]::GetFullPath($artifactsRoot) + [System.IO.Path]::DirectorySeparatorChar
    if (-not $resolvedOutput.StartsWith($resolvedArtifacts, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to publish outside the artifacts directory: '$resolvedOutput'."
    }

    $staging = [IO.Directory]::CreateTempSubdirectory('keylink-publish-')
    try {
        $publishDirectory = Join-Path $staging.FullName 'publish'
        Write-Host "Publishing $($item.Rid) to $outputDirectory"
        & $dotnet publish $project `
            --configuration Release `
            --runtime $item.Rid `
            --self-contained true `
            --output $publishDirectory `
            '-p:PublishSingleFile=true' `
            '-p:IncludeNativeLibrariesForSelfExtract=true' `
            '-p:CopyOutputSymbolsToPublishDirectory=false' `
            '-p:PublishReadyToRun=false' `
            '-p:PublishTrimmed=false' `
            '-p:UseAppHost=true'

        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed for $($item.Rid) with exit code $LASTEXITCODE."
        }

        $publishedFiles = @(Get-ChildItem -LiteralPath $publishDirectory -File -Recurse)
        if ($publishedFiles.Count -ne 1 -or $publishedFiles[0].Name -ne $item.File) {
            $fileList = ($publishedFiles | ForEach-Object { $_.FullName }) -join ', '
            throw "Expected one executable named '$($item.File)' in '$publishDirectory'. Found: $fileList"
        }

        if ($item.Rid -eq 'osx-arm64') {
            Publish-MacApp -Executable $publishedFiles[0].FullName -OutputDirectory $resolvedOutput `
                -IconSource (Join-Path $projectRoot 'src/KeyLink.Desktop/Assets/KeyLink.png') `
                -SigningIdentity $MacSigningIdentity -NotaryProfile $MacNotaryProfile
        } else {
            New-Item -ItemType Directory -Path $resolvedOutput -Force | Out-Null
            $release = Join-Path $resolvedOutput $item.File
            Move-Item -LiteralPath $publishedFiles[0].FullName -Destination $release -Force
            Write-Host "Published $release ($([math]::Round($publishedFiles[0].Length / 1MB, 1)) MB)"
        }
    } finally {
        $resolvedStaging = [IO.Path]::GetFullPath($staging.FullName)
        $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
        if ([IO.Path]::GetDirectoryName($resolvedStaging) -ceq $tempRoot -and
            [IO.Path]::GetFileName($resolvedStaging) -like 'keylink-publish-*') {
            Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
        }
    }
}
