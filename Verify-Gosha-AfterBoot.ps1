param([switch]$Register)
$ErrorActionPreference = 'Stop'
$release = Join-Path $PSScriptRoot 'release'
$baselinePath = Join-Path $release 'reboot-baseline.json'
$reportPath = Join-Path $release 'post-reboot-check.json'
$exe = Join-Path $release 'BigButton.exe'
$boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime()
if ($Register) {
    [ordered]@{ BootTime=$boot.ToString('o'); ExpectedExe=$exe; ExpectedVersion=(Get-Item -LiteralPath $exe).VersionInfo.ProductVersion } |
        ConvertTo-Json | Set-Content -LiteralPath $baselinePath -Encoding UTF8
    $powershell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $command = '"' + $powershell + '" -NoProfile -WindowStyle Hidden -File "' + $PSCommandPath + '"'
    $runOnce = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce'
    New-Item -Path $runOnce -Force | Out-Null
    Set-ItemProperty -LiteralPath $runOnce -Name GoshaPostBootCheck -Value $command
    Write-Output 'One-time read-only post-boot verification registered. Windows was not restarted.'
    exit 0
}
try {
    $baseline = Get-Content -LiteralPath $baselinePath -Raw | ConvertFrom-Json
    for ($attempt=0; $attempt -lt 6; $attempt++) {
        $processes = @(Get-CimInstance Win32_Process | Where-Object { $_.Name -like 'BigButton*.exe' } | Select-Object Name,ProcessId,ExecutablePath)
        $diagnostics = Join-Path $env:LOCALAPPDATA ('BigButtonDemo\diagnostics\Gosha-' + (Get-Date -Format 'yyyy-MM-dd') + '.jsonl')
        $armed = $false
        if (Test-Path -LiteralPath $diagnostics) {
            foreach ($line in Get-Content -LiteralPath $diagnostics) {
                try { $row = $line | ConvertFrom-Json; if ($row.kind -eq 'wake_armed' -and [DateTimeOffset]::Parse($row.time).UtcDateTime -gt $boot -and ($row.data | ConvertFrom-Json).version -eq $baseline.ExpectedVersion) { $armed = $true } } catch { }
            }
        }
        if ($armed -and $processes.Count -eq 1) { break }
        Start-Sleep -Seconds 10
    }
    $startup = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name BigButtonDemo).BigButtonDemo
    $anydesk = Get-Service -Name AnyDesk -ErrorAction SilentlyContinue
    [ordered]@{
        CheckedAt=(Get-Date).ToString('o'); BootTime=$boot.ToString('o')
        RebootObserved=($boot -gt [DateTime]::Parse($baseline.BootTime).ToUniversalTime())
        ExpectedExe=$exe; Processes=$processes
        CorrectSingleProcess=($processes.Count -eq 1 -and $processes[0].ExecutablePath -eq $exe)
        Version=(Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
        VersionMatches=((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -eq $baseline.ExpectedVersion)
        ExpectedVersion=$baseline.ExpectedVersion
        StartupMatches=($startup -eq ('"' + $exe + '" --startup')); WakeArmed=$armed
        AnyDeskServiceRunning=($anydesk -and $anydesk.Status -eq 'Running')
        AnyDeskAutomatic=($anydesk -and $anydesk.StartType -eq 'Automatic')
        AnyDeskRemoteConnectionTested=$false
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $reportPath -Encoding UTF8
} catch {
    [ordered]@{ Error=$_.Exception.Message; CheckedAt=(Get-Date).ToString('o') } | ConvertTo-Json |
        Set-Content -LiteralPath $reportPath -Encoding UTF8
    exit 1
}
