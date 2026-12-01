<#
.SYNOPSIS
    把 agentdesk-cli 装到 %LOCALAPPDATA%\AgentDesk\bin，并加进当前用户的 PATH。

.DESCRIPTION
    装的是 Release 产物，不全局 CI 目录、不写系统 PATH、不要管理员权限：
    改的是 HKCU 的 Path，只影响当前用户。

    重复运行是安全的：每次都覆盖 bin 下的 exe，PATH 里已有就跳过。

.PARAMETER Source
    指定已经打好的 agentdesk-cli.exe。不给就先跑 dotnet publish 打一个单文件出来。

.PARAMETER Uninstall
    从 PATH 里摘掉这个目录，并删除装进去的文件。

.EXAMPLE
    .\install-cli.ps1
    .\install-cli.ps1 -Uninstall
#>
param(
    [string]$Source,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$targetDirectory = Join-Path $env:LOCALAPPDATA 'AgentDesk\bin'
$exeName = 'agentdesk-cli.exe'

function Get-UserPath {
    $key = 'HKCU:\Environment'
    (Get-ItemProperty -Path $key -Name Path -ErrorAction SilentlyContinue).Path
}

function Set-UserPath([string]$value) {
    [Environment]::SetEnvironmentVariable('Path', $value, 'User')
}

if ($Uninstall) {
    $current = Get-UserPath
    if ($current) {
        $parts = $current -split ';' | Where-Object { $_ -and $_.TrimEnd('\') -ne $targetDirectory.TrimEnd('\') }
        Set-UserPath ($parts -join ';')
        Write-Host "已从 PATH 移除：$targetDirectory"
    }

    $installed = Join-Path $targetDirectory $exeName
    if (Test-Path $installed) {
        Remove-Item $installed -Force
        Write-Host "已删除：$installed"
    }

    return
}

if (-not $Source) {
    # 先打成单文件：命令行工具得是一个 exe，扔到 PATH 的任何位置都能跑，
    # 不能像 bin 目录那样拖着一堆 dll 和 runtimeconfig 走。
    $root = Split-Path -Parent $PSScriptRoot
    $project = Join-Path $root 'src\AgentDesk.Cli\AgentDesk.Cli.csproj'
    if (-not (Test-Path $project)) {
        throw "找不到 CLI 工程：$project"
    }

    $staging = Join-Path $env:TEMP ('agentdesk-cli-publish-' + [Guid]::NewGuid().ToString('N'))
    Write-Host "正在发布单文件到 $staging …"
    & dotnet publish $project -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -o $staging -v q
    if ($LASTEXITCODE -ne 0) {
        throw "发布失败（退出码 $LASTEXITCODE）"
    }

    $Source = Join-Path $staging $exeName
}

if (-not (Test-Path $Source)) {
    throw "找不到 $exeName：$Source`n先跑 dotnet build AgentDesk.sln -c Release"
}

New-Item -ItemType Directory -Path $targetDirectory -Force | Out-Null
Copy-Item $Source (Join-Path $targetDirectory $exeName) -Force
Write-Host "已安装：$(Join-Path $targetDirectory $exeName)"

$current = Get-UserPath
$parts = @()
if ($current) {
    $parts = $current -split ';' | Where-Object { $_ }
}

if ($parts | Where-Object { $_.TrimEnd('\') -eq $targetDirectory.TrimEnd('\') }) {
    Write-Host "PATH 里已经有这个目录，跳过。"
}
else {
    Set-UserPath ((@($parts) + $targetDirectory) -join ';')
    Write-Host "已加入用户 PATH（新开的终端生效，当前窗口要重新打开）。"
}

# 顺手验一下能不能用：这时候 Host 可能没开，只要能读到版本/用法就算通。
$installedExe = Join-Path $targetDirectory $exeName
$probe = & $installedExe help 2>&1 | Select-Object -First 1
Write-Host "自检：$probe"

# MCP 服务：一个 stdio 程序，MCP 客户端按路径直接拉起，不用进 PATH，但放在一起好找。
$mcpName = 'agentdesk-mcp.exe'
$mcpProject = Join-Path $root 'src\AgentDesk.Mcp\AgentDesk.Mcp.csproj'
if (Test-Path $mcpProject) {
    $mcpStaging = Join-Path $env:TEMP ('agentdesk-mcp-publish-' + [Guid]::NewGuid().ToString('N'))
    Write-Host "正在发布 MCP 服务到 $mcpStaging …"
    & dotnet publish $mcpProject -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -o $mcpStaging -v q
    if ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $mcpStaging $mcpName))) {
        Copy-Item (Join-Path $mcpStaging $mcpName) (Join-Path $targetDirectory $mcpName) -Force
        Write-Host "已安装：$(Join-Path $targetDirectory $mcpName)"
        Write-Host "MCP 客户端配置：{ ""mcpServers"": { ""agentdesk"": { ""command"": ""$(Join-Path $targetDirectory $mcpName)"" } } }"
    }
    else {
        Write-Host "MCP 服务发布失败，跳过（命令行的安装不受影响）。"
    }
}
