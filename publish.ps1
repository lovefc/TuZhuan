#Requires -Version 5.1
<#
    图转 (TuZhuan) - 一键打包脚本（绿色版）
    ------------------------------------------------------------
    产出 publish\ 目录，双击 TuZhuan.exe 即可用：
        publish\TuZhuan.exe        <- 目标机只需 .NET Framework 4.8（Win10 1809+/Win11 自带）
        publish\TuZhuan.exe.config <- 高 DPI / 长路径配置，必须随 exe 一起分发
        publish\gm\                <- 内置图片处理引擎（由 runtime\gm 复制而来）
        publish\README.md          <- 从仓库根目录复制

    环境要求（脚本会自检，缺 .NET SDK 时自动下载安装到用户目录，不需要管理员）：
        .NET SDK 8.x                 编译用
        .NET Framework 4.8 引用程序集  由 SDK 在还原阶段自动拉取 NuGet 包

    用法：
        powershell -NoProfile -ExecutionPolicy Bypass -File ".\publish.ps1"
        或直接双击 publish.bat
#>
[CmdletBinding()]
param(
    # 只编译 exe，不复制引擎运行时（调试用，产物不可直接分发）
    [switch]$SkipRuntime
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root    = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj    = Join-Path $root 'src\TuZhuan\TuZhuan.csproj'
$outDir  = Join-Path $root 'publish'
$gmSrc   = Join-Path $root 'runtime\gm'

function Write-Step([string]$text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Write-Ok([string]$text)   { Write-Host "    $text" -ForegroundColor DarkGray }

# ------------------------------------------------------------------
# 1. 找 dotnet：PATH -> 常规安装位置 -> 用户目录 -> 自动下载
# ------------------------------------------------------------------
function Resolve-DotNet {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @(
        (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'),
        (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe')
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) { return $c }
    }
    return $null
}

function Install-DotNet {
    Write-Step '未找到 .NET SDK，开始自动下载安装（仅当前用户，无需管理员）'

    $installer = Join-Path $env:TEMP 'dotnet-install.ps1'
    $urls = @(
        'https://dot.net/v1/dotnet-install.ps1',
        'https://raw.githubusercontent.com/dotnet/install-scripts/main/src/dotnet-install.ps1'
    )

    $downloaded = $false
    foreach ($u in $urls) {
        try {
            Write-Ok "下载 $u"
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            Invoke-WebRequest -Uri $u -OutFile $installer -UseBasicParsing -TimeoutSec 60
            $downloaded = $true
            break
        } catch {
            Write-Ok "失败：$($_.Exception.Message)"
        }
    }

    $installDir = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
    if ($downloaded) {
        Write-Ok "安装到 $installDir"
        & powershell -NoProfile -ExecutionPolicy Bypass -File $installer -Channel '8.0' -InstallDir $installDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet-install.ps1 执行失败（退出码 $LASTEXITCODE）" }
        $exe = Join-Path $installDir 'dotnet.exe'
        if (Test-Path -LiteralPath $exe) { return $exe }
        throw "安装脚本已执行，但未在 $installDir 找到 dotnet.exe"
    }

    throw @'
无法自动获取 .NET SDK 安装脚本（网络被拦截？）。请任选一种方式手动安装后重试：
  1) winget install Microsoft.DotNet.SDK.8
  2) 浏览器打开 https://dotnet.microsoft.com/download/dotnet/8.0 下载安装
'@
}

Write-Step '检查编译环境'
$LASTEXITCODE = 0
$dotnetExe = Resolve-DotNet
if (-not $dotnetExe) { $dotnetExe = Install-DotNet }
$verLine = (& $dotnetExe --version) 2>$null
if ($LASTEXITCODE -ne 0) { throw "dotnet 无法运行：$dotnetExe" }
Write-Ok "dotnet $verLine ($dotnetExe)"

if (-not (Test-Path -LiteralPath $proj)) { throw "未找到项目文件：$proj" }

# ------------------------------------------------------------------
# 2. 清掉上一轮的产物（保留用户配置 config.json 与 logs\）
# ------------------------------------------------------------------
Write-Step '清理旧的发布产物'
if (Test-Path -LiteralPath $outDir) {
    $keep = @('config.json', 'logs')
    Get-ChildItem -LiteralPath $outDir -Force | Where-Object { $keep -notcontains $_.Name } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
}
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
Write-Ok "输出目录：$outDir"

# ------------------------------------------------------------------
# 3. 编译
# ------------------------------------------------------------------
Write-Step '编译 Release（net48）'
& $dotnetExe build $proj -c Release -o $outDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw @"
dotnet build 失败（退出码 $LASTEXITCODE）。
若报 MSB3644 / 找不到 .NETFramework,Version=v4.8 引用程序集，说明还原时拿不到
Microsoft.NETFramework.ReferenceAssemblies 包：检查网络或 NuGet 源，或安装
.NET Framework 4.8 Developer Pack 后重试。
"@
}

$exe = Join-Path $outDir 'TuZhuan.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "编译结束但未找到 $exe" }

# ------------------------------------------------------------------
# 4. 复制内置引擎运行时 + 说明文档
# ------------------------------------------------------------------
if (-not $SkipRuntime) {
    Write-Step '复制图片处理引擎运行时'
    $gmExeSrc = Join-Path $gmSrc 'gm.exe'
    if (-not (Test-Path -LiteralPath $gmExeSrc)) {
        throw "缺少引擎运行时：$gmExeSrc（该目录随仓库一起分发，不要删除）"
    }
    $gmDst = Join-Path $outDir 'gm'
    New-Item -ItemType Directory -Force -Path $gmDst | Out-Null
    Copy-Item -Path (Join-Path $gmSrc '*') -Destination $gmDst -Recurse -Force
    Write-Ok "runtime\gm -> publish\gm"
}

Write-Step '复制说明文档'
$readme = Join-Path $root 'README.md'
if (Test-Path -LiteralPath $readme) { Copy-Item -LiteralPath $readme -Destination $outDir -Force }

# ------------------------------------------------------------------
# 5. 结果自检
# ------------------------------------------------------------------
Write-Step '自检'
$exeKB = [math]::Round((Get-Item -LiteralPath $exe).Length / 1KB, 1)
$totalMB = [math]::Round(((Get-ChildItem -LiteralPath $outDir -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
$hasGm = Test-Path -LiteralPath (Join-Path $outDir 'gm\gm.exe')
$hasCfg = Test-Path -LiteralPath (Join-Path $outDir 'TuZhuan.exe.config')

if (-not $hasGm -and -not $SkipRuntime) { throw '自检失败：publish\gm\gm.exe 不存在' }
if (-not $hasCfg) { throw '自检失败：publish\TuZhuan.exe.config 不存在（高 DPI / 长路径配置随 exe 分发）' }

Write-Host ''
Write-Host '====================================================' -ForegroundColor Green
Write-Host " 打包完成：$exe"
Write-Host " 主程序 $exeKB KB ｜ 整包约 $totalMB MB ｜ 引擎运行时 $(if ($hasGm) { '已就位' } else { '已跳过' })"
Write-Host ''
Write-Host ' 下一步：'
Write-Host '   1. 双击 publish\TuZhuan.exe 直接使用（Win10 1809+/Win11 自带 .NET Framework 4.8）'
Write-Host '   2. 右键菜单：程序内设置面板勾选“启用”，或执行 TuZhuan.exe --register'
Write-Host '   3. 分发时整个 publish\ 目录打包压缩即可，不要只拷贝 exe'
Write-Host '====================================================' -ForegroundColor Green
exit 0
