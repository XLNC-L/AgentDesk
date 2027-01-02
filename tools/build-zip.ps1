# 打免安装 zip 包：publish 五个项目 → 组装目录 → 压成 zip
# 用法： pwsh tools\build-zip.ps1                 # 版本号读 Directory.Build.props
#        pwsh tools\build-zip.ps1 -SkipPublish    # 复用已有 publish 产物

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

# --- 2. 组装包目录 ------------------------------------------------------------
Step '组装包目录'
$pkg = Join-Path $repo "artifacts\pkg\AgentDesk-$Version-win-x64"
if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
New-Item -ItemType Directory "$pkg\app", "$pkg\tools" -Force | Out-Null

foreach ($p in $projects) {
    $src = Join-Path $pubRoot "publish\$p\release_win-x64"
    if (-not (Test-Path $src)) { throw "缺 publish 目录：$src" }
    robocopy $src "$pkg\app" /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy 失败（$p，退出码 $LASTEXITCODE）" }
}

# 脚本：tools\ 下全放一份，安装/卸载入口在包根也放一份
foreach ($f in '安装.cmd', 'setup.ps1', '卸载.cmd', '卸载.ps1') {
    $s = Join-Path $repo "tools\$f"
    if (-not (Test-Path $s)) { throw "缺文件：$s" }
    Copy-Item $s "$pkg\tools\$f" -Force
}
Copy-Item (Join-Path $repo 'tools\安装.cmd') "$pkg\安装.cmd" -Force
Copy-Item (Join-Path $repo 'tools\卸载.cmd') "$pkg\卸载.cmd" -Force

# 文档：README 里的 {{VERSION}} 换成实际版本
$readme = (Get-Content (Join-Path $repo 'docs\README-portable.txt') -Raw -Encoding UTF8) -replace '{{VERSION}}', $Version
[IO.File]::WriteAllText("$pkg\README.txt", $readme, (New-Object Text.UTF8Encoding($true)))
Copy-Item (Join-Path $repo 'CHANGELOG.md') "$pkg\CHANGELOG.md" -Force
if (Test-Path (Join-Path $repo 'LICENSE')) { Copy-Item (Join-Path $repo 'LICENSE') "$pkg\LICENSE" -Force }

$count = (Get-ChildItem "$pkg\app" -Recurse -File).Count
Ok "app $count 个文件"

# --- 3. 压缩 ------------------------------------------------------------------
Step '压缩'
$zip = Join-Path $repo "artifacts\AgentDesk-$Version-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($pkg, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
$z = Get-Item $zip
Ok ("zip {0} · {1:N1} MB" -f $z.Name, ($z.Length / 1MB))

# --- 4. 结果 ------------------------------------------------------------------
Step '结果'
Write-Host "  文件：$zip"
Write-Host "  大小：$($z.Length) 字节"
Write-Host "  sha256：$((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())"
