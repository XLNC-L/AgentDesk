<#
.SYNOPSIS
    向 AgentDesk.Host 发送一条 IPC 命令，用于手工调试与验收。

.DESCRIPTION
    端点信息由 Host 写入 %LOCALAPPDATA%\AgentDesk\host.endpoint（端口 + 令牌），
    本脚本读同一个文件，所以普通权限的 PowerShell 也能用。

    注意：PowerShell 的 $args 是保留变量，函数形参不要用这个名字。

.PARAMETER Command
    命令名，例如 status、agentStatus、agentCapture、watchMode、logoff。

.PARAMETER ArgumentsJson
    命令参数，JSON 对象字符串，可省略。

.EXAMPLE
    .\Invoke-AgentDesk.ps1 -Command status
    .\Invoke-AgentDesk.ps1 -Command watchMode -ArgumentsJson '{"enabled":true}'
    .\Invoke-AgentDesk.ps1 -Command agentClick -ArgumentsJson '{"x":640,"y":360}'
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Command,

    [string]$ArgumentsJson = ''
)

$endpointPath = Join-Path $env:LOCALAPPDATA 'AgentDesk\host.endpoint'
if (-not (Test-Path -LiteralPath $endpointPath)) {
    throw "找不到端点文件 $endpointPath，Host 可能没有运行。"
}

$endpoint = Get-Content -LiteralPath $endpointPath -Raw | ConvertFrom-Json
$request = [ordered]@{ token = $endpoint.token; command = $Command }
if ($ArgumentsJson) {
    $request.arguments = $ArgumentsJson | ConvertFrom-Json
}

$client = [System.Net.Sockets.TcpClient]::new('127.0.0.1', $endpoint.port)
$client.ReceiveTimeout = 8000
try {
    $stream = $client.GetStream()
    $writer = [System.IO.StreamWriter]::new($stream, [System.Text.UTF8Encoding]::new($false))
    $writer.NewLine = "`n"
    $writer.WriteLine(($request | ConvertTo-Json -Compress -Depth 6))
    $writer.Flush()

    $reader = [System.IO.StreamReader]::new($stream, [System.Text.UTF8Encoding]::new($false))
    $reader.ReadLine()
}
finally {
    $client.Dispose()
}
