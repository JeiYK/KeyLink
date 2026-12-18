function Invoke-MacPackagingTool {
    param([string]$Tool, [string[]]$Arguments)
    & $Tool @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "$Tool exited with code $LASTEXITCODE."
    }
}

function Get-WindowsMacSigner {
    $version = '0.29.0'
    $release = "apple-codesign-$version-x86_64-pc-windows-msvc"
    $hash = '54BB500E2DA7A8DE02FCAE0F331D1CAC6E6D7173B4281042FF9C528BA3159AAA'
    $cache = Join-Path ([IO.Path]::GetTempPath()) "keylink-mac-signing-$version"
    New-Item -ItemType Directory -Path $cache -Force | Out-Null
    $download = Join-Path $cache 'rcodesign.zip'
    if (!(Test-Path -LiteralPath $download) -or (Get-FileHash -LiteralPath $download).Hash -ne $hash) {
        $temporary = "$download.$([Guid]::NewGuid().ToString('N')).tmp"
        try {
            Invoke-WebRequest "https://github.com/indygreg/apple-platform-rs/releases/download/apple-codesign/$version/$release.zip" -OutFile $temporary
            if ((Get-FileHash -LiteralPath $temporary).Hash -ne $hash) {
                throw 'The macOS signing tool does not match the pinned SHA-256 hash.'
            }
            Move-Item -LiteralPath $temporary -Destination $download -Force
        } finally {
            if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
        }
    }
    Expand-Archive -LiteralPath $download -DestinationPath $cache -Force
    return Join-Path $cache "$release/rcodesign.exe"
}

function New-MacAppIcon {
    param([string]$PngPath, [string]$IconPath)
    $png = [IO.File]::ReadAllBytes($PngPath)
    if ([Convert]::ToHexString($png[16..23]) -ne '0000010000000100') {
        throw 'The KeyLink app icon source must be a 256 by 256 PNG.'
    }
    # An ICNS ic08 element stores a 256 by 256 PNG. ICNS chunk lengths are big endian.
    $stream = [IO.File]::Create($IconPath)
    try {
        $stream.Write([Text.Encoding]::ASCII.GetBytes('icns'))
        $stream.Write([BitConverter]::GetBytes([Net.IPAddress]::HostToNetworkOrder([int]($png.Length + 16))))
        $stream.Write([Text.Encoding]::ASCII.GetBytes('ic08'))
        $stream.Write([BitConverter]::GetBytes([Net.IPAddress]::HostToNetworkOrder([int]($png.Length + 8))))
        $stream.Write($png)
    } finally {
        $stream.Dispose()
    }
}

function Compress-CrossPublishedMacApp {
    param([string]$App, [string]$Destination)
    $files = @(Get-ChildItem -LiteralPath $App -File -Recurse)
    $stream = [IO.File]::Create($Destination)
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($file in $files) {
            $relative = [IO.Path]::GetRelativePath($App, $file.FullName).Replace('\', '/')
            $entry = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, $file.FullName, "KeyLink.app/$relative", [IO.Compression.CompressionLevel]::Optimal)
            $mode = if ($relative -ceq 'Contents/MacOS/KeyLink') { 0x81ED } else { 0x81A4 }
            $entry.ExternalAttributes = $mode -shl 16
        }
    } finally {
        $archive.Dispose()
        $stream.Dispose()
    }

    # The .NET writer tags entries with the build OS. Set the central directory origin to Unix
    # so Finder extracts the main executable with the recorded 0755 mode.
    $stream = [IO.File]::Open($Destination, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        $stream.Position = $stream.Length - 22
        if ($reader.ReadUInt32() -ne 0x06054B50) { throw 'Expected a ZIP without a trailing comment.' }
        $stream.Position += 12
        $offset = $reader.ReadUInt32()
        foreach ($file in $files) {
            $stream.Position = $offset
            if ($reader.ReadUInt32() -ne 0x02014B50) { throw 'Invalid ZIP central directory.' }
            $stream.Position = $offset + 5
            $stream.WriteByte(3)
            $stream.Position = $offset + 28
            $nameLength = $reader.ReadUInt16()
            $extraLength = $reader.ReadUInt16()
            $commentLength = $reader.ReadUInt16()
            $offset += 46 + $nameLength + $extraLength + $commentLength
        }
    } finally {
        $reader.Dispose()
    }
}

function Publish-MacApp {
    param(
        [string]$Executable,
        [string]$OutputDirectory,
        [string]$IconSource,
        [string]$SigningIdentity,
        [string]$NotaryProfile
    )
    $staging = Split-Path -Parent (Split-Path -Parent $Executable)
    $app = Join-Path $staging 'KeyLink.app'
    $contents = Join-Path $app 'Contents'
    $macos = Join-Path $contents 'MacOS'
    $resources = Join-Path $contents 'Resources'
    New-Item -ItemType Directory -Path $macos, $resources | Out-Null
    $appBinary = Join-Path $macos 'KeyLink'
    Copy-Item -LiteralPath $Executable -Destination $appBinary
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Info.plist') -Destination $contents
    New-MacAppIcon -PngPath $IconSource -IconPath (Join-Path $resources 'KeyLink.icns')

    $archive = Join-Path $staging 'KeyLink-macOS-arm64.zip'
    if ($IsMacOS) {
        Invoke-MacPackagingTool '/bin/chmod' @('755', $appBinary)
        Invoke-MacPackagingTool '/usr/bin/plutil' @('-lint', (Join-Path $contents 'Info.plist'))
        if ($SigningIdentity) {
            $entitlements = Join-Path $PSScriptRoot 'KeyLink.entitlements.plist'
            Invoke-MacPackagingTool '/usr/bin/codesign' @('--force', '--sign', $SigningIdentity, '--timestamp',
                '--options', 'runtime', '--entitlements', $entitlements, $app)
        } else {
            Invoke-MacPackagingTool '/usr/bin/codesign' @('--force', '--sign', '-', $app)
        }
        Invoke-MacPackagingTool '/usr/bin/codesign' @('--verify', '--strict', '--verbose=2', $app)
        if ($NotaryProfile) {
            $submission = Join-Path $staging 'notary-submission.zip'
            Invoke-MacPackagingTool '/usr/bin/ditto' @('-c', '-k', '--keepParent', $app, $submission)
            Invoke-MacPackagingTool '/usr/bin/xcrun' @('notarytool', 'submit', $submission,
                '--keychain-profile', $NotaryProfile, '--wait')
            Invoke-MacPackagingTool '/usr/bin/xcrun' @('stapler', 'staple', $app)
            Invoke-MacPackagingTool '/usr/bin/xcrun' @('stapler', 'validate', $app)
        }
        Invoke-MacPackagingTool '/usr/bin/ditto' @('-c', '-k', '--keepParent', $app, $archive)
    } else {
        $signer = Get-WindowsMacSigner
        Invoke-MacPackagingTool $signer @('sign', $app)
        Compress-CrossPublishedMacApp -App $app -Destination $archive
    }

    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $release = Join-Path $OutputDirectory ([IO.Path]::GetFileName($archive))
    Move-Item -LiteralPath $archive -Destination $release -Force
    Write-Host "Published $release"
    if (!$NotaryProfile) {
        Write-Host 'The macOS app uses ad-hoc signing. Gatekeeper may require first-launch approval.'
    }
}
