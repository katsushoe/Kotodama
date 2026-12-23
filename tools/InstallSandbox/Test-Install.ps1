# Windows Sandboxの中だけで動く、MSIの導入・更新・削除の検証。Start-InstallSandbox.ps1が起動する。
$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'This script changes C:\Kotodama and runs only inside Windows Sandbox.' }

$out = 'C:\KotodamaTest\out'
$work = 'C:\KotodamaTest\work'
$root = 'C:\Kotodama'
$tray = Join-Path $root 'bin\Kotodama.Tray.exe'
$config = Join-Path $root 'config\kotodama.json'
$upgradeCode = '{D9BDF128-B0DA-4EA1-AB1D-D813A9EF976D}'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$options = Get-Content (Join-Path $PSScriptRoot 'options.json') -Raw | ConvertFrom-Json
$steps = New-Object System.Collections.ArrayList
$failure = $null

function Save-Result([bool]$Done) {
    $json = [ordered]@{ done = $Done; passed = ($Done -and -not $failure); error = $failure; steps = @($steps) } | ConvertTo-Json -Depth 4
    [IO.File]::WriteAllText((Join-Path $out 'result.json'), $json)
}
function Assert-Step([string]$Name, [bool]$Passed, [string]$Detail = '') {
    [void]$steps.Add([ordered]@{ name = $Name; passed = $Passed; detail = $Detail })
    Save-Result $false
    if (-not $Passed) { throw "Step failed: $Name $Detail" }
}
function Wait-Until([scriptblock]$Condition, [int]$Seconds) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt $Seconds) { if (& $Condition) { return $true }; Start-Sleep -Seconds 2 }
    return [bool](& $Condition)
}
function Get-HealthVersion {
    try { [string](Invoke-RestMethod 'http://127.0.0.1:39280/health' -TimeoutSec 5).version } catch { '' }
}
function Get-Products { @((New-Object -ComObject WindowsInstaller.Installer).RelatedProducts($upgradeCode)) }
function Get-RunEntry { (Get-ItemProperty $runKey -ErrorAction SilentlyContinue).Kotodama }
function Get-LogonTask { Get-ScheduledTask -TaskName "Kotodama Tray $sid" -ErrorAction SilentlyContinue }
function Get-MsiVersion([string]$Path) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.OpenDatabase($Path, 0)
    $view = $database.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property``='ProductVersion'")
    $null = $view.Execute()
    $view.Fetch().StringData(1)
}
function Invoke-Msi([string]$Name, [string[]]$Arguments) {
    $log = Join-Path $out "$Name.log"
    $process = Start-Process msiexec.exe -ArgumentList ($Arguments + @('/norestart', '/l*v', "`"$log`"")) -PassThru
    $null = $process.Handle
    if (-not $process.WaitForExit(900000)) { $process.Kill(); Assert-Step $Name $false 'timeout' }
    Assert-Step $Name ($process.ExitCode -in 0, 3010) "exit $($process.ExitCode)"
}

try {
    # MSIはローカルへ写してから使う（共有フォルダー越しの読み取りを避ける）。
    Copy-Item $PSScriptRoot $work -Recurse
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    & (Join-Path $work 'Initialize-UserInstall.ps1') -UserSid $sid -BackupDirectory (Join-Path $out 'initialize') | Out-Null
    Assert-Step 'initialize-folders' (Test-Path (Join-Path $root 'data'))

    $msi = Join-Path $work 'current.msi'
    $version = Get-MsiVersion $msi
    $previousMsi = Join-Path $work 'previous.msi'
    if (Test-Path $previousMsi) {
        $previous = Get-MsiVersion $previousMsi
        Invoke-Msi 'install-previous' @('/i', "`"$previousMsi`"", '/qn')
        # 利用者の編集が更新後も残ることを確かめるため、既定値から変えておく。
        $text = [IO.File]::ReadAllText($config) -replace '"dreamIntervalSeconds": \d+', '"dreamIntervalSeconds": 3601'
        [IO.File]::WriteAllText($config, $text)
        Start-Process $tray -ArgumentList '--skip-startup-update'
        Assert-Step 'previous-running' (Wait-Until { (Get-HealthVersion) -like "$previous*" } 180) (Get-HealthVersion)
    }

    # 画面ありの導入でだけトレイが自動起動するため、/qnを付けない。
    Invoke-Msi 'install-current' @('/i', "`"$msi`"")
    Assert-Step 'single-product' ((Get-Products).Count -eq 1) ((Get-Products) -join ',')
    Assert-Step 'file-version' ((Get-Item $tray).VersionInfo.FileVersion -like "$version*") (Get-Item $tray).VersionInfo.FileVersion
    Assert-Step 'tray-auto-started' (Wait-Until { (Get-HealthVersion) -like "$version*" } 180) (Get-HealthVersion)
    Assert-Step 'single-tray' (@(Get-Process Kotodama.Tray -ErrorAction SilentlyContinue).Count -eq 1)
    $task = Get-LogonTask
    Assert-Step 'logon-start-registered' ($task -and $task.State -ne 'Disabled' -and $task.Actions[0].Execute -eq $tray) "$($task.Actions[0].Execute)"
    Assert-Step 'logon-trigger' ($task.Triggers[0].CimClass.CimClassName -eq 'MSFT_TaskLogonTrigger' -and $task.Triggers[0].Enabled)
    Assert-Step 'run-entry-absent' (-not (Get-RunEntry)) (Get-RunEntry)
    Assert-Step 'user-path-registered' ([Environment]::GetEnvironmentVariable('Path', 'User') -like "*$(Join-Path $root 'bin')*")
    # サインインの代わりにタスクを実行し、タスクからトレイとサーバーが起動することを確かめる。
    $null = Start-Process $tray -ArgumentList '--stop' -Wait
    Assert-Step 'tray-stopped' (@(Get-Process Kotodama.Tray -ErrorAction SilentlyContinue).Count -eq 0)
    $task | Start-ScheduledTask
    Assert-Step 'task-starts-tray' (Wait-Until { (Get-HealthVersion) -like "$version*" } 180) (Get-HealthVersion)
    Assert-Step 'task-keeps-running' ([string](Get-LogonTask).State -eq 'Running') ([string](Get-LogonTask).State)
    if (Test-Path $previousMsi) {
        Assert-Step 'edited-config-kept' ([IO.File]::ReadAllText($config) -match '"dreamIntervalSeconds": 3601')
    }

    Invoke-Msi 'uninstall' @('/x', @(Get-Products)[0], '/qn')
    Assert-Step 'product-removed' ((Get-Products).Count -eq 0)
    Assert-Step 'processes-stopped' (Wait-Until { @(Get-Process Kotodama, Kotodama.Tray -ErrorAction SilentlyContinue).Count -eq 0 } 60)
    Assert-Step 'program-removed' (-not (Test-Path $tray))
    Assert-Step 'logon-start-removed' (-not (Get-LogonTask))
    Assert-Step 'config-and-database-kept' ((Test-Path $config) -and (Test-Path (Join-Path $root 'data\kotodama.db')))
}
catch { $failure = $_.Exception.Message }
finally {
    if (Test-Path (Join-Path $root 'logs')) { Copy-Item (Join-Path $root 'logs') (Join-Path $out 'logs') -Recurse -Force -ErrorAction SilentlyContinue }
    Save-Result $true
    if (-not $options.keepOpen) { Stop-Computer -Force }
}
