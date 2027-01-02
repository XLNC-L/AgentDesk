# 打 Windows 安装包：publish 五个项目 → 暂存 → Inno Setup 编译 →（有证书就）签名
# 用法： pwsh tools\build-installer.ps1            # 版本号读 Directory.Build.props
#        pwsh tools\build-installer.ps1 -SkipPublish   # 复用已有 publish 产物，只重编译安装器

param(
    [string]$Version,
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$projects = 'AgentDesk.Host', 'AgentDesk.Agent', 'AgentDesk.Cli', 'AgentDesk.Mcp', 'AgentDesk.Desktop'

function Step($t) { Write-Host "`n=== $t ===" -ForegroundColor Cyan }
function Ok($t)   { Write-Host "  [完成] $t" -ForegroundColor Green }

# --- 0. 版本号 ----------------------------------------------------------------
if (-not $Version) {
    [xml]$props = Get-Content (Join-Path $repo 'Directory.Build.props') -Encoding UTF8
    $Version = $props.Project.PropertyGroup.Version
}
if (-not $Version) { throw '拿不到版本号：Directory.Build.props 里没有 <Version>' }
Ok "版本 $Version"

# --- 1. publish ---------------------------------------------------------------
$pubRoot = Join-Path $repo "artifacts\pubout-$Version"
if (-not $SkipPublish) {
    Step '发布五个项目'
    foreach ($p in $projects) {
        Write-Host "  $p"
        & dotnet publish (Join-Path $repo "src\$p\$p.csproj") `
            -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=false -p:ArtifactsPath="$pubRoot"
        if ($LASTEXITCODE -ne 0) { throw "发布 $p 失败，退出码 $LASTEXITCODE" }
    }
    Ok "产物在 $pubRoot\publish"
} else {
    if (-not (Test-Path "$pubRoot\publish")) { throw "没有现成的 publish 产物：$pubRoot\publish" }
    Ok '跳过 publish，复用现有产物'
}

# --- 2. 暂存 ------------------------------------------------------------------
Step '暂存安装内容'
$stage = Join-Path $repo "artifacts\stage-setup-$Version"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory "$stage\app" -Force | Out-Null
foreach ($p in $projects) {
    $src = Join-Path $pubRoot "publish\$p\release_win-x64"
    if (-not (Test-Path $src)) { throw "缺 publish 目录：$src" }
    robocopy $src "$stage\app" /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy 失败（$p，退出码 $LASTEXITCODE）" }
}
Copy-Item (Join-Path $repo 'installer\README.txt') "$stage\README.txt" -Force
Copy-Item (Join-Path $repo 'CHANGELOG.md') "$stage\CHANGELOG.md" -Force
if (Test-Path (Join-Path $repo 'LICENSE')) { Copy-Item (Join-Path $repo 'LICENSE') "$stage\LICENSE" -Force }
Copy-Item (Join-Path $repo 'installer\revert-rules.ps1') "$stage\revert-rules.ps1" -Force
$count = (Get-ChildItem "$stage\app" -Recurse -File).Count
Ok "app $count 个文件"

# --- 3. 编译安装器 ------------------------------------------------------------
Step 'Inno Setup 编译'
$iscc = @(
    'C:\Program Files\Inno Setup 7\ISCC.exe',
    'C:\Program Files (x86)\Inno Setup 7\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe',
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw '找不到 ISCC.exe：先装 Inno Setup（https://jrsoftware.org/isdl.php）' }
Ok "编译器 $iscc"

New-Item -ItemType Directory (Join-Path $repo 'dist') -Force | Out-Null
& $iscc "/DMyAppVersion=$Version" "/DStageDir=$stage" (Join-Path $repo 'installer\AgentDesk.iss') 2>&1 |
    Tee-Object -Variable isccOut | Select-String 'error|Error|警告|Warning|Successful' | ForEach-Object { Write-Host "  $_" }
if ($LASTEXITCODE -ne 0) { throw "ISCC 编译失败（退出码 $LASTEXITCODE）" }

$setup = Join-Path $repo "dist\AgentDesk-$Version-setup.exe"
if (-not (Test-Path $setup)) { throw "编译成功但没找到 $setup" }
$f = Get-Item $setup
Ok ("安装器 {0} · {1:N1} MB" -f $f.Name, ($f.Length / 1MB))

# --- 4. 签名（有证书才签，没有就跳过）----------------------------------------
Step '代码签名'
$signCert = $env:AGENTDESK_SIGN_CERT      # 证书指纹，或 .pfx 路径
$signPass = $env:AGENTDESK_SIGN_PASSWORD
$signtool = @(
    'C:\Program Files (x86)\Windows Kits\10\bin\x64\signtool.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $signCert) {
    Write-Host '  未配置 AGENTDESK_SIGN_CERT，跳过（未签名安装包会触发 SmartScreen 提示）' -ForegroundColor Yellow
} elseif (-not $signtool) {
    Write-Host '  找不到 signtool.exe，跳过签名（装 Windows SDK 后再试）' -ForegroundColor Yellow
} else {
    $args = @('sign', '/fd', 'sha256', '/tr', 'http://timestamp.digicert.com', '/td', 'sha256')
    if ($signCert -like '*.pfx') { $args += @('/f', $signCert, '/p', $signPass) } else { $args += @('/sha1', $signCert) }
    $args += $setup
    & $signtool @args
    if ($LASTEXITCODE -ne 0) { throw '签名失败' }
    Ok '已签名'
}

# --- 5. 结果 ------------------------------------------------------------------
Step '结果'
$sha = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
Write-Host "  文件：$setup"
Write-Host "  大小：$($f.Length) 字节"
Write-Host "  sha256：$sha"
$sig = Get-AuthenticodeSignature $setup
Write-Host "  签名：$($sig.Status)"
