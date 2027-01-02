#requires -Version 7.0
<#
简压 v2027.1.2-rc2 一键编译脚本（源码包根目录）
功能：编译原生桥 JianYa.Native.dll → 编译 WPF 应用 → 自包含发布绿色版目录；
      可选运行冒烟测试 / 压力测试、生成安装包。
所有临时文件、缓存、产物均落在源码目录内（不写 C 盘）。
#>
[CmdletBinding()]
param(
    [string]$OutputDir = '',
    [string]$DotnetExe = '',
    [string]$GppExe = '',
    [string]$IsccExe = '',
    [string]$SevenZipExe = '',
    [switch]$RunSmoke,
    [switch]$RunStress,
    [switch]$WithInstaller,
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
$version = '2027.1.2-rc2'
$root = $PSScriptRoot

function Find-Tool {
    param([string]$Explicit, [string]$EnvName, [string[]]$Candidates, [string]$CommandName)
    $list = New-Object System.Collections.Generic.List[string]
    if ($Explicit) { $list.Add($Explicit) }
    if ($EnvName) {
        $envValue = [Environment]::GetEnvironmentVariable($EnvName)
        if ($envValue) { $list.Add($envValue) }
    }
    foreach ($c in $Candidates) { if ($c) { $list.Add($c) } }
    foreach ($c in $list) {
        if (Test-Path -LiteralPath $c) { return (Resolve-Path -LiteralPath $c).Path }
    }
    $cmd = Get-Command $CommandName -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    return $null
}

function Invoke-Checked {
    param([string]$FilePath, [string[]]$Arguments, [string]$What)
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$What 失败（退出码 $LASTEXITCODE）" }
}

Write-Host "== 简压 v$version 一键编译 =="
Write-Host "源码根目录：$root"

if ($CheckOnly) {
    Write-Host '== 校验版本与必需文件 =='
    $versionFile = Join-Path $root 'VERSION.txt'
    if (-not (Test-Path -LiteralPath $versionFile)) { throw '缺少 VERSION.txt' }
    $versionText = Get-Content -LiteralPath $versionFile -Raw -Encoding utf8
    if ($versionText -notmatch [regex]::Escape($version)) { throw "VERSION.txt 中找不到版本号 $version" }
    $required = @(
        'README.md', '编译指南.md', 'THIRD-PARTY-NOTICES.md', 'VERSION.txt', 'LICENSE', 'build.ps1', '.gitignore',
        'src\JianYa.sln',
        'src\native\src\bridge.cpp',
        'src\installer\default-settings.json',
        'src\installer\JianYa.iss',
        'src\src\JianYa.App\JianYa.App.csproj',
        'src\src\JianYa.Core\JianYa.Core.csproj',
        'vendor\7z\x64\7z.dll',
        'vendor\7z\x64\License.txt',
        'vendor\7z\LICENSE-LGPL-2.1.txt',
        'tests\JianYa.Smoke\JianYa.Smoke.csproj',
        'tests\JianYa.Stress\JianYa.Stress.csproj'
    )
    $missing = @($required | Where-Object { -not (Test-Path -LiteralPath (Join-Path $root $_)) })
    if ($missing.Count -gt 0) { throw ('缺少必需文件：' + ($missing -join '、')) }
    foreach ($proj in @('src\src\JianYa.App\JianYa.App.csproj', 'src\src\JianYa.Core\JianYa.Core.csproj')) {
        $projText = Get-Content -LiteralPath (Join-Path $root $proj) -Raw -Encoding utf8
        if ($projText -notmatch ("<Version>" + [regex]::Escape($version) + "</Version>")) {
            throw "版本号不一致：$proj（期望 $version）"
        }
    }
    Write-Host "版本检查：VERSION.txt / JianYa.App / JianYa.Core = $version"
    Write-Host 'CheckOnly 通过：版本号与必需文件完整。'
    exit 0
}

# ---- 构建环境全部指向源码目录内的 _build，避免写 C 盘 ----
$buildDir = Join-Path $root '_build'
$tmpDir = Join-Path $buildDir 'tmp'
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
$env:TEMP = $tmpDir
$env:TMP = $tmpDir
$env:DOTNET_CLI_HOME = Join-Path $buildDir 'cache\dotnet'
$env:NUGET_PACKAGES = Join-Path $buildDir 'cache\nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_NOLOGO = '1'

$dotnet = Find-Tool -Explicit $DotnetExe -EnvName 'DOTNET_EXE' -CommandName 'dotnet' -Candidates @(
    (Join-Path $root '_work\dotnet\dotnet.exe')
)
if (-not $dotnet) { throw '找不到 dotnet（需要 .NET 8 SDK，x64）。可安装 .NET 8 SDK 或用 -DotnetExe 指定路径。' }

$gpp = Find-Tool -Explicit $GppExe -EnvName 'GPP_EXE' -CommandName 'g++' -Candidates @(
    (Join-Path $root '_work\toolchain\w64devkit\w64devkit\bin\g++.exe')
)

# ---- 1. 原生桥 ----
$nativeOutDir = Join-Path $root 'src\artifacts'
New-Item -ItemType Directory -Force -Path $nativeOutDir | Out-Null
$nativeDll = Join-Path $nativeOutDir 'JianYa.Native.dll'
if ($gpp) {
    Write-Host "== [1/4] 编译原生桥（g++：$gpp） =="
    $oldPath = $env:PATH
    try {
        $env:PATH = (Split-Path -Parent $gpp) + ';' + $env:PATH
        $nativeArgs = @(
            '-std=c++17', '-O2', '-shared', '-DUNICODE', '-D_UNICODE',
            '-I', (Join-Path $root 'src\native\include'),
            (Join-Path $root 'src\native\src\bridge.cpp'),
            '-o', $nativeDll,
            '-lole32', '-loleaut32', '-ladvapi32',
            '-static', '-Wl,--strip-all'
        )
        Invoke-Checked -FilePath $gpp -Arguments $nativeArgs -What '编译原生桥'
    }
    finally { $env:PATH = $oldPath }
    Write-Host "已生成 $nativeDll"
}
elseif ($env:VSCMD_VER -and (Test-Path -LiteralPath (Join-Path $root 'src\native\build.cmd'))) {
    Write-Host '== [1/4] 编译原生桥（VS x64 Native Tools） =='
    & cmd.exe /c (Join-Path $root 'src\native\build.cmd')
    if ($LASTEXITCODE -ne 0) { throw '编译原生桥失败' }
}
elseif (Test-Path -LiteralPath $nativeDll) {
    Write-Host "== [1/4] 未找到 C++ 编译器，沿用已有原生桥：$nativeDll =="
}
else {
    throw '找不到 C++17 编译器（g++ / VS x64 Native Tools）。请安装 w64devkit 或 VS 2022 生成工具，或用 -GppExe 指定 g++.exe；详见 编译指南.md。'
}

# ---- 2. 编译应用 ----
Write-Host '== [2/4] 编译简压（Release x64） =='
Invoke-Checked -FilePath $dotnet -Arguments @(
    'build', (Join-Path $root 'src\src\JianYa.App\JianYa.App.csproj'),
    '-c', 'Release', '-p:Platform=x64'
) -What '编译 JianYa.App'

# ---- 3. 自包含发布绿色版 ----
if (-not $OutputDir) { $OutputDir = Join-Path $root ("dist\简压_v${version}_绿色版") }
if ($WithInstaller) {
    $defaultDist = [IO.Path]::GetFullPath((Join-Path $root ("dist\简压_v${version}_绿色版")))
    if ([IO.Path]::GetFullPath($OutputDir) -ne $defaultDist) {
        throw "使用 -WithInstaller 时输出目录必须是默认目录：$defaultDist"
    }
}
Write-Host "== [3/4] 自包含发布（win-x64，输出：$OutputDir） =="
if (Test-Path -LiteralPath $OutputDir) { Remove-Item -LiteralPath $OutputDir -Recurse -Force }
Invoke-Checked -FilePath $dotnet -Arguments @(
    'publish', (Join-Path $root 'src\src\JianYa.App\JianYa.App.csproj'),
    '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:Platform=x64', '-p:DebugType=none', '-o', $OutputDir
) -What '发布简压'

New-Item -ItemType Directory -Force -Path (Join-Path $OutputDir 'config') | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'src\installer\default-settings.json') -Destination (Join-Path $OutputDir 'config\settings.json') -Force
Copy-Item -LiteralPath (Join-Path $root 'VERSION.txt') -Destination (Join-Path $OutputDir 'VERSION.txt') -Force
$exePath = Join-Path $OutputDir '简压.exe'
if (-not (Test-Path -LiteralPath $exePath)) { throw "发布失败：未生成 $exePath" }
Write-Host "绿色版已就绪：$exePath"

# ---- 4. 可选：测试与安装包 ----
if ($RunSmoke -or $RunStress) {
    $sevenZip = Find-Tool -Explicit $SevenZipExe -EnvName 'JIANYA_7Z_EXE' -CommandName '7z' -Candidates @(
        (Join-Path $root '_work\dl\7z2606\7z.exe'),
        'C:\Program Files\7-Zip\7z.exe'
    )
    $env:JIANYA_ROOT = $root
    if ($sevenZip) { $env:JIANYA_7Z_EXE = $sevenZip }
    if ($RunSmoke) {
        if (-not $sevenZip) { throw '运行冒烟测试需要 7z.exe（用于校验生成的压缩包）。请用 -SevenZipExe 指定，或设置环境变量 JIANYA_7Z_EXE。' }
        Write-Host "== [测试] 冒烟测试（7z.exe：$sevenZip；注意会清空 $root\testdata） =="
        Invoke-Checked -FilePath $dotnet -Arguments @('run', '--project', (Join-Path $root 'tests\JianYa.Smoke\JianYa.Smoke.csproj'), '-c', 'Release') -What '冒烟测试'
    }
    if ($RunStress) {
        Write-Host '== [测试] 压力测试（约 4 分钟） =='
        Invoke-Checked -FilePath $dotnet -Arguments @('run', '--project', (Join-Path $root 'tests\JianYa.Stress\JianYa.Stress.csproj'), '-c', 'Release') -What '压力测试'
    }
}

if ($WithInstaller) {
    $iscc = Find-Tool -Explicit $IsccExe -EnvName 'ISCC_EXE' -CommandName 'ISCC' -Candidates @(
        (Join-Path $root '_work\tools\innosetup7\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe',
        'C:\Program Files (x86)\Inno Setup 7\ISCC.exe',
        'C:\Program Files\Inno Setup 7\ISCC.exe'
    )
    if (-not $iscc) { throw '找不到 ISCC.exe（Inno Setup 7）。请安装 Inno Setup 7 或用 -IsccExe 指定路径。' }
    Write-Host "== [4/4] 生成安装包（ISCC：$iscc） =="
    Invoke-Checked -FilePath $iscc -Arguments @('/Qp', (Join-Path $root 'src\installer\JianYa.iss')) -What '生成安装包'
    $installer = Join-Path $root ("releases\简压_v${version}_安装包.exe")
    if (-not (Test-Path -LiteralPath $installer)) { throw "安装包未生成：$installer" }
    Write-Host "安装包已就绪：$installer"
}

Write-Host ''
Write-Host "构建完成：$exePath"
Write-Host '（可用 -RunSmoke / -RunStress 运行测试；-WithInstaller 生成安装包；详见 编译指南.md）'