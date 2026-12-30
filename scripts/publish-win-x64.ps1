param(
    [string]$Version = "",
    [string]$OutputRoot = "$PSScriptRoot\..\dist",
    [switch]$Force,
    [string]$TestProject = ""
)

$ErrorActionPreference = "Stop"

function Assert-NoReparsePoint {
    param([Parameter(Mandatory = $true)][string]$Path)

    $full = [System.IO.Path]::GetFullPath($Path)
    $root = [System.IO.Path]::GetPathRoot($full)
    $current = $full
    while (-not [string]::IsNullOrEmpty($current)) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                throw "Filesystem redirection (reparse point) detected and refused: $current"
            }
        }
        if ($current.Equals($root, [System.StringComparison]::OrdinalIgnoreCase)) {
            break
        }
        $parent = Split-Path -Path $current -Parent
        if ([string]::IsNullOrEmpty($parent) -or $parent.Equals($current, [System.StringComparison]::OrdinalIgnoreCase)) {
            break
        }
        $current = $parent
    }
}

function Assert-StrictDescendant {
    param(
        [Parameter(Mandatory = $true)][string]$ParentPath,
        [Parameter(Mandatory = $true)][string]$ChildPath
    )

    $parentFull = [System.IO.Path]::GetFullPath($ParentPath).TrimEnd('\', '/')
    $childFull = [System.IO.Path]::GetFullPath($ChildPath).TrimEnd('\', '/')
    $prefix = $parentFull + [System.IO.Path]::DirectorySeparatorChar
    if (-not $childFull.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Path '$childFull' must be a strict descendant of '$parentFull'."
    }
}

function Get-RepoVersion {
    param([Parameter(Mandatory = $true)][string]$PropsPath)

    if (-not (Test-Path -LiteralPath $PropsPath)) {
        throw "Directory.Build.props not found at: $PropsPath"
    }
    [xml]$props = Get-Content -LiteralPath $PropsPath -Raw
    $ver = $props.Project.PropertyGroup.Version
    if ($ver -is [System.Array]) { $ver = $ver | Select-Object -First 1 }
    if ([string]::IsNullOrWhiteSpace($ver)) {
        throw "Version element not found in Directory.Build.props."
    }
    return $ver.Trim()
}

function Assert-ValidVersion {
    param([Parameter(Mandatory = $true)][string]$Value)

    if ($Value -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
        throw "Invalid version '$Value'. Expected SemVer format like '0.1.0' or '0.1.0-rc.1'."
    }
}

function Get-ForbiddenEntries {
    param(
        [Parameter(Mandatory = $true)][string]$RootDir,
        [switch]$AllowKnownReleaseOnly
    )

    $forbidden = [System.Collections.Generic.List[string]]::new()
    if (-not (Test-Path -LiteralPath $RootDir)) { return $forbidden }

    $rootPrefixLen = $RootDir.TrimEnd('\', '/').Length + 1
    $items = Get-ChildItem -LiteralPath $RootDir -Recurse -Force
    foreach ($item in $items) {
        $rel = $item.FullName.Substring($rootPrefixLen)
        $name = $item.Name
        if ($item.PSIsContainer) {
            if ($name -ieq "vault-data" -or $name -ieq "vaults") {
                $forbidden.Add("vault directory: $rel")
            }
            continue
        }

        if ($name -imatch '\.(ps1|cmd|bat|sh)$') {
            $forbidden.Add("maintenance script: $rel")
            continue
        }
        if ($name -imatch '\.log$') {
            $forbidden.Add("log file: $rel")
            continue
        }
        if ($name -imatch '^vault\.(db|db-wal|db-shm|db-journal|migrating\.db.*|pre-migration\.db.*|meta\.json.*|lock)$' -or
            $name -ieq 'migration.state.json' -or
            $name -imatch '\.(mdvault|mdvault\.zip|bkp|lock|upgrading\.tmp)$' -or
            $name -imatch '-(wal|shm|journal)$' -or
            $name -imatch '^\.write-probe-.*\.tmp$') {
            $forbidden.Add("vault artifact: $rel")
            continue
        }
        if ($name -imatch '^(credentials|token|client_secret.*)\.json$' -or
            $name -imatch '\.(env|pfx|p12|key|pem)$' -or
            $name -imatch '(client_secret|oauth.*token)') {
            $forbidden.Add("credential/secret artifact: $rel")
            continue
        }
    }
    return $forbidden
}

function Assert-ValidPackageDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$PackageDir,
        [Parameter(Mandatory = $true)][string]$ExpectedSqlCipherHash,
        [Parameter(Mandatory = $true)][string]$ExpectedVersion
    )

    $required = @(
        "MeridianDesk.exe",
        "e_sqlcipher.dll",
        "LICENSE",
        "THIRD-PARTY-NOTICES.txt"
    )
    foreach ($file in $required) {
        $path = Join-Path $PackageDir $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Required package file missing: $file in $PackageDir"
        }
    }

    $dllHash = (Get-FileHash -LiteralPath (Join-Path $PackageDir "e_sqlcipher.dll") -Algorithm SHA256).Hash
    if (-not $dllHash.Equals($ExpectedSqlCipherHash, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "e_sqlcipher.dll SHA-256 mismatch in package. Expected $ExpectedSqlCipherHash, got $dllHash"
    }

    $forbidden = Get-ForbiddenEntries -RootDir $PackageDir
    if ($forbidden.Count -gt 0) {
        throw "Package inventory rejected due to forbidden files:`n - $($forbidden -join "`n - ")"
    }

    $pdbFiles = Get-ChildItem -LiteralPath $PackageDir -Recurse -Filter "*.pdb" -Force
    if ($pdbFiles.Count -gt 0) {
        throw "Package inventory rejected due to debug symbols (.pdb): $($pdbFiles.Name -join ', ')"
    }

    $exeInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $PackageDir "MeridianDesk.exe"))
    if (-not ($exeInfo.ProductVersion -and $exeInfo.ProductVersion.StartsWith($ExpectedVersion, [System.StringComparison]::OrdinalIgnoreCase))) {
        throw "MeridianDesk.exe ProductVersion '$($exeInfo.ProductVersion)' does not match expected version '$ExpectedVersion'."
    }
}

function Assert-ExistingDestinationSafeForReplacement {
    param([Parameter(Mandatory = $true)][string]$TargetDir)

    if (-not (Test-Path -LiteralPath $TargetDir)) { return }

    Assert-NoReparsePoint -Path $TargetDir
    $forbidden = Get-ForbiddenEntries -RootDir $TargetDir
    if ($forbidden.Count -gt 0) {
        throw "Refusing to modify '$TargetDir' because it contains protected vault/log/script/credential files:`n - $($forbidden -join "`n - ")"
    }

    $topEntries = Get-ChildItem -LiteralPath $TargetDir -Force
    $looksLikeMeridianPackage = (Test-Path -LiteralPath (Join-Path $TargetDir "MeridianDesk.exe")) -or ($topEntries.Count -eq 0)
    if (-not $looksLikeMeridianPackage) {
        throw "Refusing to modify '$TargetDir' because it contains unrecognized foreign content."
    }
}

$RepoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
Assert-NoReparsePoint -Path $RepoRoot

$PropsPath = Join-Path $RepoRoot "Directory.Build.props"
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Get-RepoVersion -PropsPath $PropsPath
}
Assert-ValidVersion -Value $Version

$NumericPart = ($Version -split '-', 2)[0]
$AssemblyVersion = "$NumericPart.0"

$OutputRootCanonical = [System.IO.Path]::GetFullPath($OutputRoot)
$DriveRoot = [System.IO.Path]::GetPathRoot($OutputRootCanonical).TrimEnd('\', '/')
if ($OutputRootCanonical.TrimEnd('\', '/').Equals($RepoRoot.TrimEnd('\', '/'), [System.StringComparison]::OrdinalIgnoreCase) -or
    $OutputRootCanonical.TrimEnd('\', '/').Equals($DriveRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Invalid OutputRoot '$OutputRootCanonical'. Cannot be repository root or drive root."
}
Assert-NoReparsePoint -Path $OutputRootCanonical

$PackageName = "MeridianDesk-$Version-win-x64"
$PublishDir = [System.IO.Path]::GetFullPath((Join-Path $OutputRootCanonical $PackageName))
$ZipPath = [System.IO.Path]::GetFullPath((Join-Path $OutputRootCanonical "$PackageName.zip"))
$ChecksumPath = "$ZipPath.sha256"

Assert-StrictDescendant -ParentPath $OutputRootCanonical -ChildPath $PublishDir
Assert-StrictDescendant -ParentPath $OutputRootCanonical -ChildPath $ZipPath
Assert-NoReparsePoint -Path $PublishDir
Assert-NoReparsePoint -Path $ZipPath
Assert-NoReparsePoint -Path $ChecksumPath

$HasExistingOutput = (Test-Path -LiteralPath $PublishDir) -or (Test-Path -LiteralPath $ZipPath) -or (Test-Path -LiteralPath $ChecksumPath)
if ($HasExistingOutput) {
    if (-not $Force) {
        throw "Destination already exists ('$PublishDir' or '$ZipPath'). Refusing collision by default to preserve previous outputs."
    }
    Assert-ExistingDestinationSafeForReplacement -TargetDir $PublishDir
}

# Verify source notices and expected native SQLCipher hash
$LicensePath = Join-Path $RepoRoot "LICENSE"
$NoticesPath = Join-Path $RepoRoot "THIRD-PARTY-NOTICES.txt"
$NativeDllPath = Join-Path $RepoRoot "native\sqlcipher\win-x64\e_sqlcipher.dll"
$NativeHashPath = Join-Path $RepoRoot "native\sqlcipher\win-x64\e_sqlcipher.dll.sha256"

foreach ($req in @($LicensePath, $NoticesPath, $NativeDllPath, $NativeHashPath)) {
    if (-not (Test-Path -LiteralPath $req -PathType Leaf)) {
        throw "Required build input missing: $req"
    }
}

$ExpectedSqlCipherHash = ((Get-Content -LiteralPath $NativeHashPath -Raw).Trim() -split '\s+')[0]
$ActualNativeHash = (Get-FileHash -LiteralPath $NativeDllPath -Algorithm SHA256).Hash
if (-not $ActualNativeHash.Equals($ExpectedSqlCipherHash, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Source e_sqlcipher.dll hash mismatch. Expected $ExpectedSqlCipherHash, got $ActualNativeHash"
}

# Run full test suite BEFORE creating/modifying any output artifacts
Write-Host "Restoring dependencies (locked mode)..."
$SolutionPath = Join-Path $RepoRoot "MeridianDesk.slnx"
dotnet restore $SolutionPath --locked-mode
if ($LASTEXITCODE -ne 0) { throw "Locked restore failed." }

Write-Host "Running test suite..."
$TestTarget = if ([string]::IsNullOrWhiteSpace($TestProject)) {
    $SolutionPath
} else {
    $TestProject
}
$TestArgs = @("test", $TestTarget, "-c", "Release")
if ([string]::IsNullOrWhiteSpace($TestProject)) {
    $TestArgs += "--no-restore"
}
& dotnet @TestArgs
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

# Exclusive staging outside Temp to avoid false-positive AV heuristics on Temp executables
$StagingRoot = Join-Path $OutputRootCanonical (".staging-" + [System.Guid]::NewGuid().ToString("N"))
$StagingPublishDir = Join-Path $StagingRoot "stage\$PackageName"
$StagingZipPath = Join-Path $StagingRoot "$PackageName.zip"
$StagingChecksumPath = "$StagingZipPath.sha256"
$SmokeDir = Join-Path $StagingRoot "smoke"
$BackupDir = Join-Path $StagingRoot "backup"

try {
    New-Item -ItemType Directory -Force -Path $StagingPublishDir, $SmokeDir | Out-Null

    Write-Host "Publishing single-file self-contained win-x64 portable package (no %TEMP% native self-extraction)..."
    dotnet publish (Join-Path $RepoRoot "src\MeridianDesk.App\MeridianDesk.App.csproj") `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:NuGetLockFilePath="$StagingRoot\publish.lock.json" `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=false `
        -p:EnableCompressionInSingleFile=false `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -p:Version=$Version `
        -p:AssemblyVersion=$AssemblyVersion `
        -p:FileVersion=$AssemblyVersion `
        -o $StagingPublishDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    Copy-Item -LiteralPath $LicensePath -Destination $StagingPublishDir -Force
    Copy-Item -LiteralPath $NoticesPath -Destination $StagingPublishDir -Force

    Assert-ValidPackageDirectory -PackageDir $StagingPublishDir -ExpectedSqlCipherHash $ExpectedSqlCipherHash -ExpectedVersion $Version

    Compress-Archive -Path "$StagingPublishDir\*" -DestinationPath $StagingZipPath -Force
    $hash = (Get-FileHash -LiteralPath $StagingZipPath -Algorithm SHA256).Hash
    "$hash  $PackageName.zip" | Set-Content -LiteralPath $StagingChecksumPath -Encoding ASCII

    # Smoke check extracted ZIP outside staging publish folder
    Write-Host "Validating extracted ZIP smoke..."
    Expand-Archive -LiteralPath $StagingZipPath -DestinationPath $SmokeDir -Force
    Assert-ValidPackageDirectory -PackageDir $SmokeDir -ExpectedSqlCipherHash $ExpectedSqlCipherHash -ExpectedVersion $Version

    $smokeExe = Join-Path $SmokeDir "MeridianDesk.exe"
    $smokeProc = Start-Process -FilePath $smokeExe -ArgumentList "--smoke" -WorkingDirectory $SmokeDir -PassThru -Wait
    if ($smokeProc.ExitCode -ne 0) {
        throw "Extracted package smoke execution failed with exit code $($smokeProc.ExitCode)."
    }
    $smokeForbidden = Get-ForbiddenEntries -RootDir $SmokeDir
    if ($smokeForbidden.Count -gt 0) {
        throw "Smoke run left unexpected files in extracted package:`n - $($smokeForbidden -join "`n - ")"
    }

    # Promote validated outputs to OutputRoot
    New-Item -ItemType Directory -Force -Path $OutputRootCanonical | Out-Null

    $collisionNow = (Test-Path -LiteralPath $PublishDir) -or (Test-Path -LiteralPath $ZipPath) -or (Test-Path -LiteralPath $ChecksumPath)
    if ($collisionNow -and -not $Force) {
        throw "Destination became occupied during publish. Refusing collision."
    }

    if ($Force -and $collisionNow) {
        Assert-ExistingDestinationSafeForReplacement -TargetDir $PublishDir
        New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null
        if (Test-Path -LiteralPath $PublishDir) { Move-Item -LiteralPath $PublishDir -Destination (Join-Path $BackupDir "dir") }
        if (Test-Path -LiteralPath $ZipPath) { Move-Item -LiteralPath $ZipPath -Destination (Join-Path $BackupDir "zip") }
        if (Test-Path -LiteralPath $ChecksumPath) { Move-Item -LiteralPath $ChecksumPath -Destination (Join-Path $BackupDir "sha") }
    }

    try {
        Move-Item -LiteralPath $StagingZipPath -Destination $ZipPath
        Move-Item -LiteralPath $StagingChecksumPath -Destination $ChecksumPath
    }
    catch {
        if (Test-Path -LiteralPath (Join-Path $BackupDir "zip") -and -not (Test-Path -LiteralPath $ZipPath)) {
            Move-Item -LiteralPath (Join-Path $BackupDir "zip") -Destination $ZipPath
        }
        if (Test-Path -LiteralPath (Join-Path $BackupDir "sha") -and -not (Test-Path -LiteralPath $ChecksumPath)) {
            Move-Item -LiteralPath (Join-Path $BackupDir "sha") -Destination $ChecksumPath
        }
        throw
    }

    $sizeMb = [Math]::Round((Get-Item -LiteralPath $ZipPath).Length / 1MB, 2)
    Write-Host "Package ready: $ZipPath ($sizeMb MB)"
    Write-Host "SHA256: $hash"
    Write-Host "Checksum file: $ChecksumPath"
}
finally {
    if (Test-Path -LiteralPath $StagingRoot) {
        Remove-Item -LiteralPath $StagingRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
