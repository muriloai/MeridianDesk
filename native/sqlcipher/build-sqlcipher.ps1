param(
    [string]$SqlCipherTag = "v4.6.1",
    [string]$LibTomCryptTag = "v1.18.2",
    [string]$LibTomMathTag = "v1.3.0",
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

New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# 1. Portable Tcl for generating sqlite3.c amalgamation
$tclDir = Join-Path $WorkDir "tcl"
$tclsh = Get-ChildItem -Path $tclDir -Filter "tclsh*.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $tclsh) {
    Write-Host "Downloading IronTcl portable..."
    $tclZip = Join-Path $WorkDir "irontcl.zip"
    Invoke-WebRequest -Uri "https://www.irontcl.com/downloads/irontcl-amd64-8.6.7.zip" -OutFile $tclZip
    Expand-Archive -Path $tclZip -DestinationPath $tclDir -Force
    $tclsh = Get-ChildItem -Path $tclDir -Filter "tclsh*.exe" -Recurse | Select-Object -First 1
    if (-not $tclsh) { throw "tclsh.exe not found after extracting IronTcl." }
}
$tclBinDir = $tclsh.DirectoryName
$tclshCanonical = Join-Path $tclBinDir "tclsh.exe"
if (-not (Test-Path $tclshCanonical)) {
    Copy-Item $tclsh.FullName $tclshCanonical -Force
}

# 2. Clone pinned repositories
function Ensure-GitRepo($name, $url, $tag) {
    $dir = Join-Path $WorkDir $name
    if (-not (Test-Path $dir)) {
        Write-Host "Cloning $name ($tag)..."
        git clone --depth 1 --branch $tag $url $dir
        if ($LASTEXITCODE -ne 0) { throw "Failed to clone $name" }
    }
    return $dir
}

$sqlcipherDir = Ensure-GitRepo "sqlcipher" "https://github.com/sqlcipher/sqlcipher.git" $SqlCipherTag
$ltcDir = Ensure-GitRepo "libtomcrypt" "https://github.com/libtom/libtomcrypt.git" $LibTomCryptTag
$ltmDir = Ensure-GitRepo "libtommath" "https://github.com/libtom/libtommath.git" $LibTomMathTag

$vcvars = Find-VsDevCmd
Write-Host "Using vcvars64: $vcvars"

# 3. Build tommath.lib, tomcrypt.lib, and e_sqlcipher.dll via cmd with vcvars64
$cmdScript = Join-Path $WorkDir "run-build.cmd"
$cmdContent = @"
@echo off
call "$vcvars"
if errorlevel 1 exit /b 1
set PATH=$tclBinDir;%PATH%

pushd "$ltmDir"
nmake /f makefile.msvc CFLAGS="/Ox /MT" tommath.lib
if errorlevel 1 exit /b 1
popd

pushd "$ltcDir"
nmake /f makefile.msvc CFLAGS="/Ox /MT /DUSE_LTM /DLTM_DESC /I\"$ltmDir\"" EXTRALIBS="\"$ltmDir\tommath.lib\"" tomcrypt.lib
if errorlevel 1 exit /b 1
popd

mkdir "$WorkDir\bld_sqlcipher" 2>nul
pushd "$WorkDir\bld_sqlcipher"
nmake /f "$sqlcipherDir\Makefile.msc" TOP="$sqlcipherDir" USE_NATIVE_LIBPATHS=1 "OPTS=-DSQLITE_HAS_CODEC -DSQLCIPHER_CRYPTO_LIBTOMCRYPT -DLTM_DESC -DUSE_LTM -DSQLITE_ENABLE_FTS3=1 -DSQLITE_ENABLE_FTS4=1 -DSQLITE_ENABLE_FTS5=1 -DSQLITE_ENABLE_RTREE=1 -DSQLITE_ENABLE_JSON1=1 -DSQLITE_ENABLE_COLUMN_METADATA=1 -DSQLITE_TEMP_STORE=2 -I\"$ltmDir\" -I\"$ltcDir\src\headers\"" "LTLIBS=\"$ltcDir\tomcrypt.lib\" \"$ltmDir\tommath.lib\" advapi32.lib bcrypt.lib" sqlite3.dll
if errorlevel 1 exit /b 1
copy /Y sqlite3.dll "$OutDir\e_sqlcipher.dll"
popd
"@

Set-Content -Path $cmdScript -Value $cmdContent -Encoding ASCII
Write-Host "Running MSVC build..."
cmd.exe /c "`"$cmdScript`""
if ($LASTEXITCODE -ne 0) {
    throw "SQLCipher native build failed with exit code $LASTEXITCODE"
}

Write-Host "Built $OutDir\e_sqlcipher.dll successfully."
Get-FileHash "$OutDir\e_sqlcipher.dll" -Algorithm SHA256
