param(
    [string]$SqlCipherTag = "v4.6.1",
    [string]$SqlCipherCommit = "c5bd336ece77922433aaf6d6fe8cf203b0c299d5",
    [string]$LibTomCryptTag = "v1.18.2",
    [string]$LibTomCryptCommit = "7e7eb695d581782f04b24dc444cbfde86af59853",
    [string]$LibTomMathTag = "v1.3.0",
    [string]$LibTomMathCommit = "95d80fd8229d05dd6cb4ec88bc8d4f5377ff00ef",
    [string]$IronTclUrl = "https://www.irontcl.com/downloads/irontcl-amd64-8.6.7.zip",
    [string]$IronTclSha256 = "3A78F9A47CCF682FF7BBB55609EC8FFD5E864ACB0CE5A0AA4D2A69227089DEB3",
    [string]$WorkDir = "$PSScriptRoot\.work",
    [string]$OutDir = "$PSScriptRoot\win-x64"
)

$ErrorActionPreference = "Stop"

function Find-VsDevCmd {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $installPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1
        if ($installPath) {
            $vcvars = Join-Path $installPath "VC\Auxiliary\Build\vcvars64.bat"
            if (Test-Path $vcvars) { return $vcvars }
        }
    }
    throw "MSVC x64 build tools (vcvars64.bat) not found."
}

function Ensure-PinnedGitRepo {
    param(
        [string]$CacheRoot,
        [string]$Name,
        [string]$Url,
        [string]$Tag,
        [string]$ExpectedCommit
    )

    $dir = Join-Path $CacheRoot $Name
    if (-not (Test-Path $dir)) {
        Write-Host "Cloning $Name ($Tag @ $ExpectedCommit)..."
        git clone --depth 1 --branch $Tag $Url $dir
        if ($LASTEXITCODE -ne 0) { throw "Failed to clone $Name" }
    } else {
        git -C $dir fetch --depth 1 origin $Tag
        if ($LASTEXITCODE -ne 0) { throw "Failed to fetch $Name ($Tag)" }
        git -C $dir checkout --force $ExpectedCommit
        if ($LASTEXITCODE -ne 0) { throw "Failed to checkout $Name ($ExpectedCommit)" }
    }

    $actualCommit = (git -C $dir rev-parse HEAD).Trim()
    if (-not $actualCommit.Equals($ExpectedCommit, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Commit mismatch for $Name ($Tag): expected $ExpectedCommit, got $actualCommit"
    }
    return $dir
}

$CacheDir = Join-Path $WorkDir "cache"
$BuildDir = Join-Path $WorkDir "build"
New-Item -ItemType Directory -Force -Path $CacheDir, $OutDir | Out-Null
if (Test-Path $BuildDir) { Remove-Item -Recurse -Force $BuildDir }
New-Item -ItemType Directory -Force -Path $BuildDir | Out-Null

# 1. Portable Tcl for generating sqlite3.c amalgamation (verified by SHA-256)
$tclZip = Join-Path $CacheDir "irontcl-amd64-8.6.7.zip"
if (-not (Test-Path $tclZip)) {
    Write-Host "Downloading IronTcl portable..."
    Invoke-WebRequest -Uri $IronTclUrl -OutFile $tclZip
}
$actualTclHash = (Get-FileHash -LiteralPath $tclZip -Algorithm SHA256).Hash
if (-not $actualTclHash.Equals($IronTclSha256, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "IronTcl archive SHA-256 mismatch. Expected $IronTclSha256, got $actualTclHash"
}

$tclDir = Join-Path $BuildDir "tcl"
Expand-Archive -Path $tclZip -DestinationPath $tclDir -Force
$tclsh = Get-ChildItem -Path $tclDir -Filter "tclsh*.exe" -Recurse | Select-Object -First 1
if (-not $tclsh) { throw "tclsh.exe not found after extracting IronTcl." }
$tclBinDir = $tclsh.DirectoryName
$tclshCanonical = Join-Path $tclBinDir "tclsh.exe"
if (-not (Test-Path $tclshCanonical)) {
    Copy-Item $tclsh.FullName $tclshCanonical -Force
}

# 2. Clone/verify pinned repositories in cache and copy clean sources into build directory
$cachedSqlCipher = Ensure-PinnedGitRepo $CacheDir "sqlcipher" "https://github.com/sqlcipher/sqlcipher.git" $SqlCipherTag $SqlCipherCommit
$cachedLtc = Ensure-PinnedGitRepo $CacheDir "libtomcrypt" "https://github.com/libtom/libtomcrypt.git" $LibTomCryptTag $LibTomCryptCommit
$cachedLtm = Ensure-PinnedGitRepo $CacheDir "libtommath" "https://github.com/libtom/libtommath.git" $LibTomMathTag $LibTomMathCommit

$sqlcipherDir = Join-Path $BuildDir "sqlcipher"
$ltcDir = Join-Path $BuildDir "libtomcrypt"
$ltmDir = Join-Path $BuildDir "libtommath"
Copy-Item -Path $cachedSqlCipher -Destination $sqlcipherDir -Recurse -Force
Copy-Item -Path $cachedLtc -Destination $ltcDir -Recurse -Force
Copy-Item -Path $cachedLtm -Destination $ltmDir -Recurse -Force

$vcvars = Find-VsDevCmd
Write-Host "Using vcvars64: $vcvars"

$libCflags = "/Ox /MT"
$sqlCipherOpts = "-DSQLITE_HAS_CODEC -DSQLCIPHER_CRYPTO_LIBTOMCRYPT -DLTM_DESC -DUSE_LTM -DSQLITE_ENABLE_FTS3=1 -DSQLITE_ENABLE_FTS4=1 -DSQLITE_ENABLE_FTS5=1 -DSQLITE_ENABLE_RTREE=1 -DSQLITE_ENABLE_JSON1=1 -DSQLITE_ENABLE_COLUMN_METADATA=1 -DSQLITE_TEMP_STORE=2"

# 3. Build tommath.lib, tomcrypt.lib, and e_sqlcipher.dll via cmd with vcvars64
$cmdScript = Join-Path $BuildDir "run-build.cmd"
$cmdContent = @"
@echo off
call "$vcvars"
if errorlevel 1 exit /b 1
set PATH=$tclBinDir;%PATH%

echo === Compiler ===
where cl.exe
cl.exe 2>&1

pushd "$ltmDir"
nmake /f makefile.msvc CFLAGS="$libCflags" tommath.lib
if errorlevel 1 exit /b 1
popd

pushd "$ltcDir"
nmake /f makefile.msvc CFLAGS="$libCflags /DUSE_LTM /DLTM_DESC /I\"$ltmDir\"" EXTRALIBS="\"$ltmDir\tommath.lib\"" tomcrypt.lib
if errorlevel 1 exit /b 1
popd

mkdir "$BuildDir\bld_sqlcipher" 2>nul
pushd "$BuildDir\bld_sqlcipher"
nmake /f "$sqlcipherDir\Makefile.msc" TOP="$sqlcipherDir" USE_NATIVE_LIBPATHS=1 "OPTS=$sqlCipherOpts -I\"$ltmDir\" -I\"$ltcDir\src\headers\"" "LTLIBS=\"$ltcDir\tomcrypt.lib\" \"$ltmDir\tommath.lib\" advapi32.lib bcrypt.lib" sqlite3.dll
if errorlevel 1 exit /b 1
copy /Y sqlite3.dll "$OutDir\e_sqlcipher.dll"
popd
"@

Set-Content -Path $cmdScript -Value $cmdContent -Encoding ASCII
Write-Host "Running MSVC build with flags: $libCflags | $sqlCipherOpts"
cmd.exe /c "`"$cmdScript`""
if ($LASTEXITCODE -ne 0) {
    throw "SQLCipher native build failed with exit code $LASTEXITCODE"
}

$outDll = Join-Path $OutDir "e_sqlcipher.dll"
$outHash = (Get-FileHash -LiteralPath $outDll -Algorithm SHA256).Hash
Write-Host "Built $outDll successfully."
Write-Host "Pinned inputs: sqlcipher=$SqlCipherTag($SqlCipherCommit), libtomcrypt=$LibTomCryptTag($LibTomCryptCommit), libtommath=$LibTomMathTag($LibTomMathCommit), irontcl=$IronTclSha256"
Write-Host "Flags: $libCflags | $sqlCipherOpts"
Write-Host "SHA256: $outHash"
"$outHash  e_sqlcipher.dll" | Set-Content -LiteralPath "$outDll.sha256" -Encoding ASCII
