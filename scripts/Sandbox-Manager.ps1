<#
.SYNOPSIS
    ImageManager2 沙盒隔离工作区管理脚本（默认启动 Release 产物）。

.DESCRIPTION
    通过命令行参数（--cache-dir / --models-dir / --runtime-dir / --sandbox-name）启动完全隔离的沙盒实例：
    - 沙盒独占 data.db、缩略图桶、media_v2、vectors 侧车、日志、search_temp 及自有 artist_store/character_store；
    - 自动只读解析 %LocalAppData%\ImageManager\config.json，共享主库的 models 与 runtimes（零复制、零软链）；
    - 不修改全局 config.json，严格禁止主库与沙盒双开；
    - 清理沙盒时带进程锁检查、危险路径黑名单与零软链校验，一键彻底清空且 0% 误删主库风险。

.EXAMPLE
    .\scripts\Sandbox-Manager.ps1
    .\scripts\Sandbox-Manager.ps1 -Action list
    .\scripts\Sandbox-Manager.ps1 -Action start -Name thesis-demo
    .\scripts\Sandbox-Manager.ps1 -Action start -Path "G:\ImageManagerSandbox\exp-01" -Build
    .\scripts\Sandbox-Manager.ps1 -Action clean -Name thesis-demo
#>
[CmdletBinding()]
param(
    [ValidateSet('menu', 'list', 'start', 'create', 'clean', 'build')]
    [string]$Action = 'menu',

    [string]$Name,
    [string]$Path,
    [string]$SandboxRoot = 'G:\ImageManagerSandbox',

    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [string]$ModelsDir,
    [string]$RuntimeDir,
    [string]$ExecutablePath,

    [switch]$Build,
    [switch]$Force,
    [switch]$Wait
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot
$AppProjectPath = Join-Path $RepoRoot 'src\ImageManager.App\ImageManager.App.csproj'
$GlobalConfigPath = Join-Path $env:LOCALAPPDATA 'ImageManager\config.json'

function Get-NormalizedFullPath {
    param([Parameter(Mandatory)][string]$RawPath)

    $expanded = [Environment]::ExpandEnvironmentVariables($RawPath.Trim().Trim('"'))
    if (-not [System.IO.Path]::IsPathRooted($expanded)) {
        throw "路径必须为完整绝对路径：$RawPath"
    }
    $full = [System.IO.Path]::GetFullPath($expanded)
    $root = [System.IO.Path]::GetPathRoot($full)
    if ($full.Length -gt $root.Length) {
        return $full.TrimEnd('\', '/')
    }
    return $full
}

function Test-IsSameOrDescendantPath {
    param(
        [Parameter(Mandatory)][string]$Candidate,
        [Parameter(Mandatory)][string]$BaseDir
    )

    $c = Get-NormalizedFullPath -RawPath $Candidate
    $b = Get-NormalizedFullPath -RawPath $BaseDir
    if ($c.Equals($b, [StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    $prefix = $b.TrimEnd('\', '/') + '\'
    return $c.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
}

function Format-ByteSize {
    param([long]$Bytes)

    if ($Bytes -ge 1GB) { return '{0:N2} GB' -f ($Bytes / 1GB) }
    if ($Bytes -ge 1MB) { return '{0:N1} MB' -f ($Bytes / 1MB) }
    if ($Bytes -ge 1KB) { return '{0:N1} KB' -f ($Bytes / 1KB) }
    return "$Bytes B"
}

function Get-DirectorySizeBytes {
    param([Parameter(Mandatory)][string]$DirPath)

    if (-not (Test-Path -LiteralPath $DirPath -PathType Container)) {
        return [long]0
    }
    [long]$sum = 0
    try {
        foreach ($file in [System.IO.Directory]::EnumerateFiles($DirPath, '*', [System.IO.SearchOption]::AllDirectories)) {
            try {
                $sum += ([System.IO.FileInfo]::new($file)).Length
            }
            catch {
                # 忽略瞬时不可读文件
            }
        }
    }
    catch {
        # 忽略遍历权限错误
    }
    return $sum
}

function Get-MainCacheDirectory {
    if (-not (Test-Path -LiteralPath $GlobalConfigPath -PathType Leaf)) {
        return $null
    }

    foreach ($line in (Get-Content -LiteralPath $GlobalConfigPath -ErrorAction SilentlyContinue)) {
        $idx = $line.IndexOf('=')
        if ($idx -lt 0) { continue }
        $key = $line.Substring(0, $idx).Trim()
        $val = $line.Substring($idx + 1).Trim()
        if ($key.Equals('CacheDirectory', [StringComparison]::OrdinalIgnoreCase) -and -not [string]::IsNullOrWhiteSpace($val)) {
            try {
                return Get-NormalizedFullPath -RawPath $val
            }
            catch {
                return $null
            }
        }
    }
    return $null
}

function Resolve-SharedResources {
    $mainCache = Get-MainCacheDirectory
    $resolvedModels = $null
    $resolvedRuntime = $null

    if (-not [string]::IsNullOrWhiteSpace($ModelsDir)) {
        $resolvedModels = Get-NormalizedFullPath -RawPath $ModelsDir
    }
    elseif ($null -ne $mainCache) {
        $candidate = Join-Path $mainCache 'models'
        if (Test-Path -LiteralPath $candidate -PathType Container) {
            $resolvedModels = $candidate
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($RuntimeDir)) {
        $resolvedRuntime = Get-NormalizedFullPath -RawPath $RuntimeDir
    }
    elseif ($null -ne $mainCache) {
        $candidate = Join-Path $mainCache 'runtimes'
        if (Test-Path -LiteralPath $candidate -PathType Container) {
            $resolvedRuntime = $candidate
        }
    }

    return [pscustomobject]@{
        MainCacheDirectory = $mainCache
        ModelsDirectory    = $resolvedModels
        RuntimeDirectory   = $resolvedRuntime
    }
}

function Get-RunningAppProcesses {
    return @(Get-Process -Name 'ImageManager.App' -ErrorAction SilentlyContinue)
}

function Assert-NoRunningAppProcess {
    param([Parameter(Mandatory)][string]$OperationLabel)

    $procs = @(Get-RunningAppProcesses)
    if ($procs.Count -gt 0) {
        $pids = ($procs | ForEach-Object { $_.Id }) -join ', '
        throw "检测到 ImageManager.App 正在运行（PID: $pids）。为防止双开抢占显存或数据库/侧车文件被占用，请先完全退出软件后再执行「$OperationLabel」。"
    }
}

function Resolve-AppExecutable {
    if (-not [string]::IsNullOrWhiteSpace($ExecutablePath)) {
        $customExe = Get-NormalizedFullPath -RawPath $ExecutablePath
        if (-not (Test-Path -LiteralPath $customExe -PathType Leaf)) {
            throw "指定的可执行文件不存在：$customExe"
        }
        return $customExe
    }

    $candidates = @(
        (Join-Path $RepoRoot "src\ImageManager.App\bin\$Configuration\net8.0\ImageManager.App.exe"),
        (Join-Path $RepoRoot "src\ImageManager.App\bin\$Configuration\net8.0\win-x64\ImageManager.App.exe")
    )

    $existing = @(
        $candidates |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
            ForEach-Object { Get-Item -LiteralPath $_ } |
            Sort-Object LastWriteTimeUtc -Descending
    )

    if ($existing.Count -gt 0) {
        return $existing[0].FullName
    }
    return $null
}

function Invoke-BuildApp {
    Write-Host ""
    Write-Host "正在编译 ImageManager.App ($Configuration)..." -ForegroundColor Cyan
    $global:LASTEXITCODE = 0
    & dotnet build $AppProjectPath --configuration $Configuration --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "编译 ImageManager.App ($Configuration) 失败（退出码 $LASTEXITCODE）。"
    }
    $exe = Resolve-AppExecutable
    if ($null -eq $exe) {
        throw "编译完成，但未找到 $Configuration 产物：ImageManager.App.exe"
    }
    Write-Host "编译成功：$exe" -ForegroundColor Green
    return $exe
}

function Test-ValidSandboxName {
    param([Parameter(Mandatory)][string]$CandidateName)

    $trimmed = $CandidateName.Trim()
    if ([string]::IsNullOrWhiteSpace($trimmed)) { return $false }
    if ($trimmed -eq '.' -or $trimmed -eq '..') { return $false }
    if ($trimmed.IndexOfAny([System.IO.Path]::GetInvalidFileNameChars()) -ge 0) { return $false }
    if ($trimmed.Contains('\') -or $trimmed.Contains('/')) { return $false }
    return $true
}

function Resolve-SandboxTarget {
    param(
        [string]$TargetName,
        [string]$TargetPath,
        [Parameter(Mandatory)][string]$RootDir
    )

    $normalizedRoot = Get-NormalizedFullPath -RawPath $RootDir

    if (-not [string]::IsNullOrWhiteSpace($TargetPath)) {
        $fullPath = Get-NormalizedFullPath -RawPath $TargetPath
        $pathRoot = [System.IO.Path]::GetPathRoot($fullPath)
        if ($fullPath.Equals($pathRoot, [StringComparison]::OrdinalIgnoreCase)) {
            throw "不允许将磁盘根目录作为沙盒目录：$fullPath"
        }
        $leaf = Split-Path -Leaf $fullPath
        $displayName = if ([string]::IsNullOrWhiteSpace($TargetName)) { $leaf } else { $TargetName.Trim() }
        return [pscustomobject]@{
            Name = $displayName
            Path = $fullPath
        }
    }

    if ([string]::IsNullOrWhiteSpace($TargetName)) {
        throw "请通过 -Name <沙盒名> 或 -Path <绝对路径> 指定沙盒。"
    }

    if (-not (Test-ValidSandboxName -CandidateName $TargetName)) {
        throw "沙盒名称无效：$TargetName（不能包含路径分隔符或非法文件名字符）。"
    }

    $cleanName = $TargetName.Trim()
    return [pscustomobject]@{
        Name = $cleanName
        Path = Join-Path $normalizedRoot $cleanName
    }
}

function Assert-SafeSandboxPath {
    param(
        [Parameter(Mandatory)][string]$TargetPath,
        [Parameter(Mandatory)][string]$RootDir,
        [string]$MainCacheDir,
        [switch]$ForDeletion
    )

    $full = Get-NormalizedFullPath -RawPath $TargetPath
    $root = Get-NormalizedFullPath -RawPath $RootDir
    $driveRoot = [System.IO.Path]::GetPathRoot($full)

    if ($full.Equals($driveRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "安全拦截：禁止操作磁盘根目录 $full"
    }

    if ($full.Equals($root, [StringComparison]::OrdinalIgnoreCase)) {
        throw "安全拦截：禁止将沙盒总目录本身作为单个沙盒操作：$full"
    }

    if (-not [string]::IsNullOrWhiteSpace($MainCacheDir)) {
        if ((Test-IsSameOrDescendantPath -Candidate $full -BaseDir $MainCacheDir) -or
            (Test-IsSameOrDescendantPath -Candidate $MainCacheDir -BaseDir $full)) {
            throw "安全拦截：目标路径与正式主库目录（$MainCacheDir）重叠，已拒绝操作：$full"
        }
    }

    if ((Test-IsSameOrDescendantPath -Candidate $full -BaseDir $RepoRoot) -or
        (Test-IsSameOrDescendantPath -Candidate $RepoRoot -BaseDir $full)) {
        throw "安全拦截：目标路径与源码仓库目录（$RepoRoot）重叠，已拒绝操作：$full"
    }

    $protectedRoots = @(
        $env:SystemRoot,
        $env:ProgramFiles,
        ${env:ProgramFiles(x86)},
        $env:LOCALAPPDATA,
        $env:APPDATA,
        $env:USERPROFILE
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }

    foreach ($p in $protectedRoots) {
        $normP = Get-NormalizedFullPath -RawPath $p
        if ($full.Equals($normP, [StringComparison]::OrdinalIgnoreCase) -or
            (Test-IsSameOrDescendantPath -Candidate $normP -BaseDir $full)) {
            throw "安全拦截：目标路径涉及系统/用户关键目录（$normP），已拒绝操作：$full"
        }
    }

    if ($ForDeletion) {
        if (-not (Test-Path -LiteralPath $full -PathType Container)) {
            throw "目标沙盒目录不存在：$full"
        }

        $rootItem = Get-Item -LiteralPath $full -Force
        if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "安全拦截：目标目录本身是软链接/目录联接（ReparsePoint），已拒绝删除：$full"
        }

        $reparseItem = Get-ChildItem -LiteralPath $full -Recurse -Force -ErrorAction SilentlyContinue |
            Where-Object { ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 } |
            Select-Object -First 1

        if ($null -ne $reparseItem) {
            throw "安全拦截：目标目录内检测到软链接/目录联接（$($reparseItem.FullName)），为防止误删外部文件已中止删除。"
        }
    }
}

function Get-SandboxEntries {
    param([Parameter(Mandatory)][string]$RootDir)

    $normalizedRoot = Get-NormalizedFullPath -RawPath $RootDir
    if (-not (Test-Path -LiteralPath $normalizedRoot -PathType Container)) {
        return @()
    }

    $entries = @()
    $dirs = @(Get-ChildItem -LiteralPath $normalizedRoot -Directory -ErrorAction SilentlyContinue | Sort-Object Name)
    foreach ($dir in $dirs) {
        $dbPath = Join-Path $dir.FullName 'data.db'
        $hasDb = Test-Path -LiteralPath $dbPath -PathType Leaf
        $sizeBytes = Get-DirectorySizeBytes -DirPath $dir.FullName
        $entries += [pscustomobject]@{
            Name          = $dir.Name
            Path          = $dir.FullName
            HasDatabase   = $hasDb
            SizeBytes     = $sizeBytes
            SizeText      = Format-ByteSize -Bytes $sizeBytes
            LastWriteTime = $dir.LastWriteTime
        }
    }
    return $entries
}

function Format-CliArgument {
    param([Parameter(Mandatory)][string]$Value)

    if ($Value -match '[\s"]') {
        $escaped = $Value.Replace('"', '\"')
        return '"' + $escaped + '"'
    }
    return $Value
}

function Show-EnvironmentSummary {
    $shared = Resolve-SharedResources
    $exe = Resolve-AppExecutable
    $normalizedRoot = Get-NormalizedFullPath -RawPath $SandboxRoot

    Write-Host "============================================================" -ForegroundColor DarkCyan
    Write-Host "  ImageManager2 沙盒工作区管理器 ($Configuration)" -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor DarkCyan
    Write-Host "  沙盒总目录 : $normalizedRoot"
    Write-Host ("  正式主库   : {0}" -f ($(if ($shared.MainCacheDirectory) { $shared.MainCacheDirectory } else { '（未在 config.json 检测到）' })))
    Write-Host ("  只读模型   : {0}" -f ($(if ($shared.ModelsDirectory) { $shared.ModelsDirectory } else { '（未检测到，将仅使用沙盒自有目录）' })))
    Write-Host ("  只读环境   : {0}" -f ($(if ($shared.RuntimeDirectory) { $shared.RuntimeDirectory } else { '（未检测到，将仅使用沙盒自有目录）' })))
    if ($null -ne $exe) {
        $item = Get-Item -LiteralPath $exe
        Write-Host ("  启动产物   : {0}  [{1}]" -f $exe, $item.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))
    }
    else {
        Write-Host "  启动产物   : （尚未编译 $Configuration 产物，可执行菜单 [4] 或传 -Build 编译）" -ForegroundColor Yellow
    }

    $running = @(Get-RunningAppProcesses)
    if ($running.Count -gt 0) {
        $pids = ($running | ForEach-Object { $_.Id }) -join ', '
        Write-Host "  运行状态   : ImageManager.App 正在运行 (PID: $pids) —— 启动/删库前请先关闭" -ForegroundColor Yellow
    }
    Write-Host ""
}

function Show-SandboxList {
    $entries = @(Get-SandboxEntries -RootDir $SandboxRoot)
    if ($entries.Count -eq 0) {
        Write-Host "  当前沙盒总目录下还没有任何沙盒。" -ForegroundColor DarkGray
        return $entries
    }

    Write-Host "  已有沙盒列表：" -ForegroundColor White
    for ($i = 0; $i -lt $entries.Count; $i++) {
        $e = $entries[$i]
        $status = if ($e.HasDatabase) { '已建库' } else { '空目录' }
        Write-Host ("    [{0}] {1,-22} {2,-6} {3,10}   {4}" -f ($i + 1), $e.Name, $status, $e.SizeText, $e.Path)
    }
    return $entries
}

function Start-Sandbox {
    param(
        [Parameter(Mandatory)][string]$TargetName,
        [Parameter(Mandatory)][string]$TargetPath
    )

    Assert-NoRunningAppProcess -OperationLabel '启动沙盒'
    $shared = Resolve-SharedResources
    Assert-SafeSandboxPath -TargetPath $TargetPath -RootDir $SandboxRoot -MainCacheDir $shared.MainCacheDirectory

    $exe = $null
    if ($Build) {
        $exe = Invoke-BuildApp
    }
    else {
        $exe = Resolve-AppExecutable
        if ($null -eq $exe) {
            throw "未找到 $Configuration 产物（ImageManager.App.exe）。请先执行 .\scripts\Sandbox-Manager.ps1 -Action build 或附加 -Build 参数。"
        }
    }

    if (-not (Test-Path -LiteralPath $TargetPath -PathType Container)) {
        New-Item -ItemType Directory -Path $TargetPath -Force | Out-Null
        Write-Host "已新建沙盒目录：$TargetPath" -ForegroundColor Green
    }

    $rawArgs = New-Object System.Collections.Generic.List[string]
    $rawArgs.Add('--cache-dir')
    $rawArgs.Add($TargetPath)
    $rawArgs.Add('--sandbox-name')
    $rawArgs.Add($TargetName)

    if (-not [string]::IsNullOrWhiteSpace($shared.ModelsDirectory)) {
        $rawArgs.Add('--models-dir')
        $rawArgs.Add($shared.ModelsDirectory)
    }
    if (-not [string]::IsNullOrWhiteSpace($shared.RuntimeDirectory)) {
        $rawArgs.Add('--runtime-dir')
        $rawArgs.Add($shared.RuntimeDirectory)
    }

    $formattedArgs = ($rawArgs | ForEach-Object { Format-CliArgument -Value $_ }) -join ' '

    Write-Host ""
    Write-Host "正在启动沙盒「$TargetName」..." -ForegroundColor Cyan
    Write-Host "  可执行文件 : $exe"
    Write-Host "  沙盒目录   : $TargetPath"
    if ($shared.ModelsDirectory) { Write-Host "  共享模型   : $($shared.ModelsDirectory) (只读)" }
    if ($shared.RuntimeDirectory) { Write-Host "  共享环境   : $($shared.RuntimeDirectory) (只读)" }

    $startParams = @{
        FilePath         = $exe
        ArgumentList     = $formattedArgs
        WorkingDirectory = (Split-Path -Parent $exe)
        PassThru         = $true
    }
    if ($Wait) {
        $startParams['Wait'] = $true
    }

    $proc = Start-Process @startParams
    if ($Wait) {
        Write-Host "沙盒进程已退出（退出码：$($proc.ExitCode)）。" -ForegroundColor Green
    }
    else {
        Write-Host "沙盒已启动（PID: $($proc.Id)）。全局 config.json 与正式主库未被改动。" -ForegroundColor Green
    }
}

function Remove-Sandbox {
    param(
        [Parameter(Mandatory)][string]$TargetName,
        [Parameter(Mandatory)][string]$TargetPath
    )

    Assert-NoRunningAppProcess -OperationLabel '彻底删除沙盒'
    $shared = Resolve-SharedResources
    Assert-SafeSandboxPath -TargetPath $TargetPath -RootDir $SandboxRoot -MainCacheDir $shared.MainCacheDirectory -ForDeletion

    $sizeBytes = Get-DirectorySizeBytes -DirPath $TargetPath
    $sizeText = Format-ByteSize -Bytes $sizeBytes

    Write-Host ""
    Write-Host "即将彻底删除以下沙盒目录（含 data.db、缩略图、vectors 侧车、日志及沙盒自有识别库）：" -ForegroundColor Yellow
    Write-Host "  沙盒名称 : $TargetName" -ForegroundColor Yellow
    Write-Host "  完整路径 : $TargetPath" -ForegroundColor Yellow
    Write-Host "  占用空间 : $sizeText" -ForegroundColor Yellow
    Write-Host "  （已校验：不涉及正式主库，且目录内无任何软链接/目录联接）" -ForegroundColor DarkGray

    if (-not $Force) {
        $confirmToken = Read-Host "请输入沙盒名称「$TargetName」确认删除（直接回车取消）"
        if (-not $confirmToken.Equals($TargetName, [StringComparison]::Ordinal)) {
            Write-Host "已取消删除。" -ForegroundColor DarkGray
            return
        }
    }

    Remove-Item -LiteralPath $TargetPath -Recurse -Force
    if (Test-Path -LiteralPath $TargetPath) {
        throw "删除未完全成功，目录仍存在（可能有文件被外部程序占用）：$TargetPath"
    }
    Write-Host "已彻底清空沙盒「$TargetName」（释放约 $sizeText）。" -ForegroundColor Green
}

function Invoke-InteractiveMenu {
    while ($true) {
        Show-EnvironmentSummary
        $entries = @(Show-SandboxList)
        Write-Host ""
        Write-Host "  操作菜单：" -ForegroundColor White
        Write-Host "    [1] 启动已有沙盒"
        Write-Host "    [2] 新建并启动沙盒（输入沙盒名或任意绝对路径）"
        Write-Host "    [3] 一键彻底删除指定沙盒"
        Write-Host "    [4] 重新编译 $Configuration 产物"
        Write-Host "    [5] 刷新状态"
        Write-Host "    [0] 退出"
        Write-Host ""

        $choice = (Read-Host "请选择操作 [0-5]").Trim()
        try {
            switch ($choice) {
                '1' {
                    if ($entries.Count -eq 0) {
                        Write-Host "当前没有已有沙盒，请先选择 [2] 新建。" -ForegroundColor Yellow
                        break
                    }
                    $pick = (Read-Host "请输入沙盒编号 [1-$($entries.Count)] 或沙盒名称（直接回车返回）").Trim()
                    if ([string]::IsNullOrWhiteSpace($pick)) { break }
                    $selected = $null
                    $idx = 0
                    if ([int]::TryParse($pick, [ref]$idx) -and $idx -ge 1 -and $idx -le $entries.Count) {
                        $selected = $entries[$idx - 1]
                    }
                    else {
                        $selected = $entries | Where-Object { $_.Name.Equals($pick, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
                    }
                    if ($null -eq $selected) {
                        Write-Host "未找到匹配的沙盒：$pick" -ForegroundColor Yellow
                        break
                    }
                    if ($null -eq (Resolve-AppExecutable)) {
                        $buildNow = (Read-Host "未找到 $Configuration 产物，是否立即编译？[Y/n]").Trim()
                        if ([string]::IsNullOrWhiteSpace($buildNow) -or $buildNow -match '^[Yy]') {
                            Invoke-BuildApp | Out-Null
                        }
                        else {
                            break
                        }
                    }
                    Start-Sandbox -TargetName $selected.Name -TargetPath $selected.Path
                }
                '2' {
                    $inputTarget = (Read-Host "请输入新沙盒名称（如 thesis-demo）或完整目录路径（如 G:\MyDemo，回车取消）").Trim()
                    if ([string]::IsNullOrWhiteSpace($inputTarget)) { break }
                    $resolved = if ([System.IO.Path]::IsPathRooted($inputTarget.Trim('"'))) {
                        Resolve-SandboxTarget -TargetPath $inputTarget -RootDir $SandboxRoot
                    }
                    else {
                        Resolve-SandboxTarget -TargetName $inputTarget -RootDir $SandboxRoot
                    }
                    if ($null -eq (Resolve-AppExecutable)) {
                        $buildNow = (Read-Host "未找到 $Configuration 产物，是否立即编译？[Y/n]").Trim()
                        if ([string]::IsNullOrWhiteSpace($buildNow) -or $buildNow -match '^[Yy]') {
                            Invoke-BuildApp | Out-Null
                        }
                        else {
                            break
                        }
                    }
                    Start-Sandbox -TargetName $resolved.Name -TargetPath $resolved.Path
                }
                '3' {
                    if ($entries.Count -eq 0) {
                        $customPath = (Read-Host "沙盒总目录下暂无沙盒。如需删除自定义路径沙盒，请输入完整路径（回车取消）").Trim()
                        if ([string]::IsNullOrWhiteSpace($customPath)) { break }
                        $resolved = Resolve-SandboxTarget -TargetPath $customPath -RootDir $SandboxRoot
                        Remove-Sandbox -TargetName $resolved.Name -TargetPath $resolved.Path
                        break
                    }
                    $pick = (Read-Host "请输入要彻底删除的沙盒编号 [1-$($entries.Count)]、名称或完整路径（回车取消）").Trim()
                    if ([string]::IsNullOrWhiteSpace($pick)) { break }
                    $target = $null
                    $idx = 0
                    if ([int]::TryParse($pick, [ref]$idx) -and $idx -ge 1 -and $idx -le $entries.Count) {
                        $target = $entries[$idx - 1]
                    }
                    elseif ([System.IO.Path]::IsPathRooted($pick.Trim('"'))) {
                        $target = Resolve-SandboxTarget -TargetPath $pick -RootDir $SandboxRoot
                    }
                    else {
                        $target = $entries | Where-Object { $_.Name.Equals($pick, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
                    }
                    if ($null -eq $target) {
                        Write-Host "未找到匹配的沙盒：$pick" -ForegroundColor Yellow
                        break
                    }
                    Remove-Sandbox -TargetName $target.Name -TargetPath $target.Path
                }
                '4' {
                    Invoke-BuildApp | Out-Null
                }
                '5' {
                    # 直接下一轮刷新
                }
                '0' {
                    return
                }
                default {
                    Write-Host "无效选项：$choice" -ForegroundColor Yellow
                }
            }
        }
        catch {
            Write-Host ""
            Write-Host "错误：$($_.Exception.Message)" -ForegroundColor Red
        }

        Write-Host ""
    }
}

switch ($Action) {
    'menu' {
        Invoke-InteractiveMenu
    }
    'list' {
        Show-EnvironmentSummary
        Show-SandboxList | Out-Null
    }
    'build' {
        Invoke-BuildApp | Out-Null
    }
    'create' {
        $target = Resolve-SandboxTarget -TargetName $Name -TargetPath $Path -RootDir $SandboxRoot
        $shared = Resolve-SharedResources
        Assert-SafeSandboxPath -TargetPath $target.Path -RootDir $SandboxRoot -MainCacheDir $shared.MainCacheDirectory
        if (-not (Test-Path -LiteralPath $target.Path -PathType Container)) {
            New-Item -ItemType Directory -Path $target.Path -Force | Out-Null
            Write-Host "已创建沙盒目录：$($target.Path)" -ForegroundColor Green
        }
        else {
            Write-Host "沙盒目录已存在：$($target.Path)" -ForegroundColor Yellow
        }
    }
    'start' {
        $target = Resolve-SandboxTarget -TargetName $Name -TargetPath $Path -RootDir $SandboxRoot
        Start-Sandbox -TargetName $target.Name -TargetPath $target.Path
    }
    'clean' {
        $target = Resolve-SandboxTarget -TargetName $Name -TargetPath $Path -RootDir $SandboxRoot
        Remove-Sandbox -TargetName $target.Name -TargetPath $target.Path
    }
}
