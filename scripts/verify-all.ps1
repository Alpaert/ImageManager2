<#
.SYNOPSIS
    ImageManager2 统一本地/CI 全量自动化验证入口（与 .github/workflows/ci.yml 对齐）。

.DESCRIPTION
    依次执行：
      1. 解决方案编译（dotnet build）
      2. 全部 xUnit 工程测试（含架构门禁、UI 线程安全静态门禁、XAML ReflectionBinding 校验、Avalonia.Headless 无头 UI 测试，以及合并后的 TagSearchEngine / DisplayFilters / FolderOperationScope / AutoTagPreparation 回归用例）
      3. DisplayFilterIntegration.Tests 集成回归程序
      4. ContinuousDisplay.Tests 原生窗口回归主流程及 6 个确定性 --*-only 原生子模块
      5. （可选 -IncludeInteractiveNative）依赖交互桌面 SetCursorPos / 可运行 ffmpeg 的原生子模块
      6. （可选 -IncludeCoverage）通过 coverlet.collector 生成 Cobertura 覆盖率报告并打印汇总
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',

    [switch]$SkipBuild,
    [switch]$SkipRestore,
    [switch]$SkipNative,
    [switch]$IncludeInteractiveNative,
    [switch]$IncludeCoverage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
$results = New-Object System.Collections.Generic.List[object]

function Invoke-Step {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Action
    )

    Write-Host ""
    Write-Host "=== [$Name] ===" -ForegroundColor Cyan
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    & $Action
    $code = if ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 0 }
    $sw.Stop()

    if ($code -ne 0) {
        $results.Add([pscustomobject]@{ Step = $Name; Status = 'FAIL'; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1) })
        throw "Verification step failed ($code): $Name"
    }

    $results.Add([pscustomobject]@{ Step = $Name; Status = 'PASS'; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1) })
    Write-Host "PASS [$Name] ($($sw.Elapsed.TotalSeconds.ToString('F1'))s)" -ForegroundColor Green
}

try {
    if (-not $SkipBuild) {
        Invoke-Step "Build ($Configuration)" {
            $buildArgs = @('build', 'ImageManager2.sln', '--configuration', $Configuration, '--nologo')
            if ($SkipRestore) { $buildArgs += '--no-restore' }
            & dotnet @buildArgs
        }
    }

    $coverageDir = Join-Path $repoRoot 'TestResults\coverage'
    Invoke-Step "xUnit Test Suite ($Configuration)" {
        $testArgs = @('test', 'ImageManager2.sln', '--no-build', '--configuration', $Configuration, '--nologo', '--verbosity', 'minimal')
        if ($IncludeCoverage) {
            if (Test-Path $coverageDir) { Remove-Item -Recurse -Force $coverageDir }
            New-Item -ItemType Directory -Path $coverageDir -Force | Out-Null
            $testArgs += @('--collect:XPlat Code Coverage', '--results-directory', $coverageDir)
        }
        & dotnet @testArgs
    }

    if ($IncludeCoverage -and (Test-Path $coverageDir)) {
        $coberturaFiles = @(Get-ChildItem -Path $coverageDir -Recurse -Filter 'coverage.cobertura.xml')
        if ($coberturaFiles.Count -gt 0) {
            Write-Host ""
            Write-Host "=== [Coverage Summary (Cobertura)] ===" -ForegroundColor Cyan
            $pkgStats = @{}
            foreach ($file in $coberturaFiles) {
                [xml]$xml = Get-Content -Path $file.FullName -Raw
                foreach ($pkg in $xml.SelectNodes('//packages/package')) {
                    $name = [string]$pkg.GetAttribute('name')
                    if (-not $name.StartsWith('ImageManager.')) { continue }
                    if (-not $pkgStats.ContainsKey($name)) {
                        $pkgStats[$name] = @{ Covered = New-Object 'System.Collections.Generic.HashSet[string]'; Valid = New-Object 'System.Collections.Generic.HashSet[string]' }
                    }
                    foreach ($cls in $pkg.SelectNodes('classes/class')) {
                        $srcFile = [string]$cls.GetAttribute('filename')
                        foreach ($line in $cls.SelectNodes('lines/line')) {
                            $key = "$srcFile`:$($line.GetAttribute('number'))"
                            [void]$pkgStats[$name].Valid.Add($key)
                            if ([int]$line.GetAttribute('hits') -gt 0) {
                                [void]$pkgStats[$name].Covered.Add($key)
                            }
                        }
                    }
                }
            }
            $totalValid = 0
            $totalCovered = 0
            foreach ($name in ($pkgStats.Keys | Sort-Object)) {
                $v = $pkgStats[$name].Valid.Count
                $c = $pkgStats[$name].Covered.Count
                $totalValid += $v
                $totalCovered += $c
                $pct = if ($v -gt 0) { [math]::Round($c * 100.0 / $v, 2) } else { 0.0 }
                Write-Host ("  {0,-32} {1,6}/{2,-6} lines ({3:F2}%)" -f $name, $c, $v, $pct)
            }
            if ($totalValid -gt 0) {
                $totalPct = [math]::Round($totalCovered * 100.0 / $totalValid, 2)
                Write-Host ("  {0,-32} {1,6}/{2,-6} lines ({3:F2}%)" -f 'TOTAL', $totalCovered, $totalValid, $totalPct) -ForegroundColor Yellow
            }
            Write-Host "  Reports: $coverageDir"
        }
    }

    Invoke-Step 'DisplayFilterIntegration.Tests' {
        & dotnet run --project 'tests/DisplayFilterIntegration.Tests/DisplayFilterIntegration.Tests.csproj' --no-build --configuration $Configuration --nologo
    }

    if (-not $SkipNative) {
        $nativeSuites = @(
            @{ Label = 'ContinuousDisplay.Tests (default)'; Arg = '' },
            @{ Label = 'ContinuousDisplay.Tests (--scrollbar-lane-only)'; Arg = '--scrollbar-lane-only' },
            @{ Label = 'ContinuousDisplay.Tests (--folder-navigation-shortcuts-only)'; Arg = '--folder-navigation-shortcuts-only' },
            @{ Label = 'ContinuousDisplay.Tests (--virtual-folders-only)'; Arg = '--virtual-folders-only' },
            @{ Label = 'ContinuousDisplay.Tests (--personal-rating-only)'; Arg = '--personal-rating-only' },
            @{ Label = 'ContinuousDisplay.Tests (--region-search-responsiveness-only)'; Arg = '--region-search-responsiveness-only' },
            @{ Label = 'ContinuousDisplay.Tests (--region-publish-only)'; Arg = '--region-publish-only' }
        )

        if ($IncludeInteractiveNative) {
            $nativeSuites += @(
                @{ Label = 'ContinuousDisplay.Tests (--region-search-only)'; Arg = '--region-search-only' },
                @{ Label = 'ContinuousDisplay.Tests (--folder-covers-only)'; Arg = '--folder-covers-only' }
            )
        }

        foreach ($suite in $nativeSuites) {
            Invoke-Step $suite.Label {
                if ([string]::IsNullOrEmpty($suite.Arg)) {
                    & dotnet run --project 'tests/ContinuousDisplay.Tests/ContinuousDisplay.Tests.csproj' --no-build --configuration $Configuration --nologo
                }
                else {
                    & dotnet run --project 'tests/ContinuousDisplay.Tests/ContinuousDisplay.Tests.csproj' --no-build --configuration $Configuration --nologo -- $suite.Arg
                }
            }
        }
    }

    Write-Host ""
    Write-Host "=== Verification Summary ===" -ForegroundColor Green
    $results | Format-Table -AutoSize
}
finally {
    Pop-Location
}
