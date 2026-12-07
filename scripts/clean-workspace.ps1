<#
.SYNOPSIS
    Limpa residuos locais de desenvolvimento, testes temporarios, dumps e caches de build
    do repositorio Meridian Desk sem afetar codigo-fonte, DLL nativa ou cofres reais.

.DESCRIPTION
    Projetado para ser executado apos iteracoes de manutencao, testes visuais ou geracao
    de pacotes. Inclui travas de seguranca que bloqueiam a remocao de qualquer diretorio
    caso detecte arquivos de cofre real (*.mdvault, *.mdvault.bkp, vault.db, vault.meta.json,
    *.mdvault.zip).

.PARAMETER DryRun
    Simula a limpeza e exibe quais itens seriam removidos e o espaco que seria liberado,
    sem apagar nenhum arquivo.

.PARAMETER IncludeBuildOutputs
    Tambem remove pastas bin/ e obj/ dentro de src/ e tests/.

.PARAMETER IncludeNativeWork
    Remove o cache temporario de compilacao C++ em native/sqlcipher/.work (ativo por padrao).

.PARAMETER ForceRemoveTestVaults
    Permite remover tambem diretorios descartaveis que contenham cofres sinteticos de teste
    (ex.: samples/ui-review/output/vault-*). Desligado por padrao para maxima protecao.

.EXAMPLE
    .\scripts\clean-workspace.ps1 -DryRun

.EXAMPLE
    .\scripts\clean-workspace.ps1

.EXAMPLE
    .\scripts\clean-workspace.ps1 -IncludeBuildOutputs
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$IncludeBuildOutputs,
    [bool]$IncludeNativeWork = $true,
    [switch]$ForceRemoveTestVaults
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

# Validacao basica para garantir execucao dentro do repositorio correto
if (-not (Test-Path (Join-Path $repoRoot 'MeridianDesk.slnx'))) {
    throw "Raiz do repositorio invalida: 'MeridianDesk.slnx' nao encontrado em '$repoRoot'."
}

$vaultSentinelPatterns = @(
    '*.mdvault',
    '*.mdvault.bkp',
    '*.mdvault.zip',
    'vault.db',
    'vault.meta.json'
)

function Test-ContainsVaultData {
    param([Parameter(Mandatory = $true)][string]$TargetPath)

    if (-not (Test-Path $TargetPath)) {
        return $false
    }

    $item = Get-Item -LiteralPath $TargetPath -Force
    if (-not $item.PSIsContainer) {
        foreach ($pattern in $vaultSentinelPatterns) {
            if ($item.Name -like $pattern) {
                return $true
            }
        }
        return $false
    }

    foreach ($pattern in $vaultSentinelPatterns) {
        $match = Get-ChildItem -LiteralPath $TargetPath -Recurse -File -Force -Filter $pattern -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $match) {
            return $true
        }
    }

    return $false
}

function Assert-InsideRepo {
    param([Parameter(Mandatory = $true)][string]$CandidatePath)

    $fullRepo = [System.IO.Path]::GetFullPath($repoRoot).TrimEnd('\') + '\'
    $fullCandidate = [System.IO.Path]::GetFullPath($CandidatePath)
    if (-not $fullCandidate.StartsWith($fullRepo, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Operacao bloqueada: caminho fora da raiz do repositorio ($fullCandidate)."
    }
}

function Get-PathStats {
    param([Parameter(Mandatory = $true)][string]$TargetPath)

    $item = Get-Item -LiteralPath $TargetPath -Force
    if (-not $item.PSIsContainer) {
        return [PSCustomObject]@{ Files = 1; Bytes = [int64]$item.Length }
    }

    $files = @(Get-ChildItem -LiteralPath $TargetPath -Recurse -File -Force -ErrorAction SilentlyContinue)
    $bytes = [int64]0
    foreach ($f in $files) {
        $bytes += $f.Length
    }
    return [PSCustomObject]@{ Files = $files.Count; Bytes = $bytes }
}

# Lista canonica de alvos descartaveis de manutencao
$targets = [System.Collections.Generic.List[string]]::new()

$staticRelativeTargets = @(
    'rever',
    'artifacts',
    'dist',
    'samples',
    '.ignore',
    'TestResults',
    'meridian-diagnostics.log',
    'transfer-diagnostics.log'
)

if ($IncludeNativeWork) {
    $staticRelativeTargets += 'native\sqlcipher\.work'
}

foreach ($rel in $staticRelativeTargets) {
    $full = Join-Path $repoRoot $rel
    if (Test-Path -LiteralPath $full) {
        $targets.Add($full)
    }
}

# Logs .binlog e .trx soltos na raiz ou em tests/TestResults
foreach ($pattern in @('*.binlog', '*.trx')) {
    Get-ChildItem -LiteralPath $repoRoot -File -Force -Filter $pattern -ErrorAction SilentlyContinue | ForEach-Object {
        $targets.Add($_.FullName)
    }
}

Get-ChildItem -Path (Join-Path $repoRoot 'tests') -Directory -Recurse -Force -Filter 'TestResults' -ErrorAction SilentlyContinue | ForEach-Object {
    $targets.Add($_.FullName)
}

if ($IncludeBuildOutputs) {
    foreach ($rootDir in @('src', 'tests')) {
        $searchRoot = Join-Path $repoRoot $rootDir
        if (Test-Path -LiteralPath $searchRoot) {
            Get-ChildItem -LiteralPath $searchRoot -Directory -Recurse -Force -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -in @('bin', 'obj') } |
                ForEach-Object { $targets.Add($_.FullName) }
        }
    }
}

# Deduplica preservando ordem
$uniqueTargets = $targets | Select-Object -Unique

if (-not $uniqueTargets -or @($uniqueTargets).Count -eq 0) {
    Write-Host 'Workspace ja esta limpo. Nenhum residuo encontrado.' -ForegroundColor Green
    exit 0
}

$modeLabel = if ($DryRun) { 'DRY-RUN (simulacao)' } else { 'EXECUCAO REAL' }
Write-Host "=== Meridian Desk — Limpeza do Workspace [$modeLabel] ===" -ForegroundColor Cyan

$totalFiles = 0
$totalBytes = [int64]0
$removedCount = 0
$skippedCount = 0

foreach ($target in $uniqueTargets) {
    Assert-InsideRepo -CandidatePath $target
    $relative = $target.Substring($repoRoot.Length).TrimStart('\')

    if (-not $ForceRemoveTestVaults -and (Test-ContainsVaultData -TargetPath $target)) {
        Write-Warning "BLOQUEADO [$relative]: arquivo de cofre detectado dentro do alvo. Use -ForceRemoveTestVaults somente se confirmar que sao cofres sinteticos de teste."
        $skippedCount++
        continue
    }

    $stats = Get-PathStats -TargetPath $target
    $sizeMB = [math]::Round($stats.Bytes / 1MB, 2)

    if ($DryRun) {
        Write-Host ("  [SIMULACAO] Removeria: {0} ({1} arquivos, {2:N2} MB)" -f $relative, $stats.Files, $sizeMB) -ForegroundColor Yellow
    }
    else {
        Remove-Item -LiteralPath $target -Recurse -Force
        Write-Host ("  [REMOVIDO]  {0} ({1} arquivos, {2:N2} MB)" -f $relative, $stats.Files, $sizeMB) -ForegroundColor Green
    }

    $totalFiles += $stats.Files
    $totalBytes += $stats.Bytes
    $removedCount++
}

$totalMB = [math]::Round($totalBytes / 1MB, 2)
Write-Host ''
if ($DryRun) {
    Write-Host ("Resumo (Dry-Run): {0} alvos elegiveis, {1} arquivos (~{2:N2} MB seriam liberados). Bloqueados: {3}." -f $removedCount, $totalFiles, $totalMB, $skippedCount) -ForegroundColor Cyan
}
else {
    Write-Host ("Resumo: {0} alvos removidos, {1} arquivos (~{2:N2} MB liberados). Bloqueados: {3}." -f $removedCount, $totalFiles, $totalMB, $skippedCount) -ForegroundColor Green
}
