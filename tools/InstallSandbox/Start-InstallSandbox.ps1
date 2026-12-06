<#
.SYNOPSIS
Windows SandboxでMSIの導入・更新・削除を検証します。このPCのKotodamaには触れません。
.EXAMPLE
.\tools\InstallSandbox\Start-InstallSandbox.ps1 -Msi <新しいMSI> -PreviousMsi <更新元のMSI>
#>
param(
    [Parameter(Mandatory)][string]$Msi,
    [string]$PreviousMsi,
    [switch]$KeepOpen,
    [switch]$PrepareOnly,
    [int]$TimeoutMinutes = 40
)
$ErrorActionPreference = 'Stop'
if (-not $PrepareOnly -and -not (Get-Command WindowsSandbox.exe -ErrorAction SilentlyContinue)) {
    throw 'Windows Sandbox is not enabled. Enable the Windows feature "Windows Sandbox" and restart the PC.'
}
$repository = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$run = Join-Path $repository ('artifacts\install-sandbox\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$in = Join-Path $run 'in'
$out = Join-Path $run 'out'
New-Item -ItemType Directory $in, $out -Force | Out-Null

Copy-Item -LiteralPath $Msi (Join-Path $in 'current.msi')
if ($PreviousMsi) { Copy-Item -LiteralPath $PreviousMsi (Join-Path $in 'previous.msi') }
Copy-Item (Join-Path $PSScriptRoot 'Test-Install.ps1'), (Join-Path $repository 'installer\Initialize-UserInstall.ps1') $in
[IO.File]::WriteAllText((Join-Path $in 'options.json'), (@{ keepOpen = [bool]$KeepOpen } | ConvertTo-Json))

# ネットワークは不要で、トレイの自動更新が結果に影響しないよう切っておく。
$escape = { [Security.SecurityElement]::Escape($args[0]) }
$wsb = Join-Path $run 'install-test.wsb'
[IO.File]::WriteAllText($wsb, @"
<Configuration>
  <Networking>Disable</Networking>
  <VGpu>Disable</VGpu>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <MemoryInMB>4096</MemoryInMB>
  <MappedFolders>
    <MappedFolder><HostFolder>$(& $escape $in)</HostFolder><SandboxFolder>C:\KotodamaTest\in</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$(& $escape $out)</HostFolder><SandboxFolder>C:\KotodamaTest\out</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\KotodamaTest\in\Test-Install.ps1</Command></LogonCommand>
</Configuration>
"@)
Write-Output "Prepared: $wsb"
if ($PrepareOnly) { return }

Start-Process WindowsSandbox.exe -ArgumentList "`"$wsb`""

$resultPath = Join-Path $out 'result.json'
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
$result = $null
while (-not $result.done) {
    if ((Get-Date) -gt $deadline) { throw "No final result within $TimeoutMinutes minutes. See $out" }
    Start-Sleep -Seconds 5
    # 書き込み途中のファイルは読めないことがあるため、次の周回で読み直す。
    try { $result = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json } catch { $result = $null }
}
$result.steps | ForEach-Object { '{0} {1} {2}' -f $(if ($_.passed) { 'PASS' } else { 'FAIL' }), $_.name, $_.detail }
Write-Output "Result: $resultPath"
if (-not $result.passed) { throw "Install test failed: $($result.error)" }
