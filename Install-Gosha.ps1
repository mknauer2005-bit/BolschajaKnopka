param([ValidateSet('Audit','Install','Verify')][string]$Mode = 'Audit')
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'release\BigButton.exe'
$pattern = '(?i)BigButton|Gosha|Гоша|BolschajaKnopka'
$entries = [Collections.Generic.List[object]]::new()
function Add-Entry($location, $name, $command) {
    if ([string]$command -match $pattern) {
        $entries.Add([pscustomobject]@{ Location=$location; Name=$name; Command=[string]$command })
    }
}
foreach ($hive in @('HKCU:','HKLM:')) {
    foreach ($sub in @('Software\Microsoft\Windows\CurrentVersion\Run','Software\Microsoft\Windows\CurrentVersion\RunOnce',
        'Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run','Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce',
        'Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run','Software\Microsoft\Windows NT\CurrentVersion\Winlogon')) {
        $path = "$hive\$sub"
        if (Test-Path -LiteralPath $path) {
            $key = Get-Item -LiteralPath $path
            foreach ($name in $key.GetValueNames()) { Add-Entry $path $name ($key.GetValue($name) -join ' ') }
        }
    }
}
$shell = New-Object -ComObject WScript.Shell
try {
    foreach ($folder in @([Environment]::GetFolderPath('Startup'),[Environment]::GetFolderPath('CommonStartup'))) {
        foreach ($file in Get-ChildItem -LiteralPath $folder -File -Force) {
            if ($file.Extension -eq '.lnk') {
                $link = $shell.CreateShortcut($file.FullName)
                Add-Entry $folder $file.Name ($link.TargetPath + ' ' + $link.Arguments)
            } elseif ($file.Extension -in @('.bat','.cmd','.ps1','.vbs')) {
                Add-Entry $folder $file.Name ([IO.File]::ReadAllText($file.FullName))
            } else { Add-Entry $folder $file.Name $file.FullName }
        }
    }
} finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell) }
foreach ($task in Get-ScheduledTask) {
    foreach ($action in $task.Actions) { Add-Entry ('ScheduledTask:' + $task.TaskPath) $task.TaskName ($action.Execute + ' ' + $action.Arguments) }
}
foreach ($service in Get-CimInstance Win32_Service) { Add-Entry 'Service' $service.Name $service.PathName }
foreach ($consumer in Get-CimInstance -Namespace root\subscription -ClassName CommandLineEventConsumer) {
    Add-Entry 'WMI CommandLineEventConsumer' $consumer.Name ($consumer.ExecutablePath + ' ' + $consumer.CommandLineTemplate)
}
if ($Mode -eq 'Install') {
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Build release\BigButton.exe first.' }
    $running = @(Get-Process -Name 'BigButton*' -ErrorAction SilentlyContinue)
    if ($running.Count) { throw 'Close Gosha before installing; processes are never terminated by this script.' }
    $test = Start-Process -FilePath $exe -ArgumentList '--self-test' -WindowStyle Hidden -PassThru
    $test.WaitForExit()
    if ($test.ExitCode -ne 0) { throw "Self-test failed: $($test.ExitCode)" }
    $logging = Start-Process -FilePath $exe -ArgumentList '--enable-diagnostics' -WindowStyle Hidden -PassThru
    $logging.WaitForExit()
    if ($logging.ExitCode -ne 0) { throw 'Cannot persist diagnostic logging setting.' }
    $set = Start-Process -FilePath $exe -ArgumentList '--enable-startup' -WindowStyle Hidden -PassThru
    $set.WaitForExit()
    if ($set.ExitCode -ne 0) { throw 'Autostart update failed.' }
    $taskName = 'GoshaRestoreOnResume'
    $existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if ($existing -and @($existing.Actions | Where-Object { $_.Execute -ne $exe }).Count) { throw 'Recovery task name is used by another executable.' }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $exeXml = [Security.SecurityElement]::Escape($exe)
    $dirXml = [Security.SecurityElement]::Escape((Split-Path $exe))
    $xml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>Gosha: restore current user assistant after wake or unlock; respects owner maintenance pause.</Description></RegistrationInfo>
  <Triggers>
    <EventTrigger><Enabled>true</Enabled><Subscription>&lt;QueryList&gt;&lt;Query Id="0" Path="System"&gt;&lt;Select Path="System"&gt;*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription><Delay>PT3S</Delay></EventTrigger>
    <SessionStateChangeTrigger><Enabled>true</Enabled><UserId>$sid</UserId><Delay>PT3S</Delay><StateChange>SessionUnlock</StateChange></SessionStateChangeTrigger>
  </Triggers>
  <Principals><Principal id="User"><UserId>$sid</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>false</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable><RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable><Enabled>true</Enabled><Hidden>true</Hidden><WakeToRun>false</WakeToRun><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>
  <Actions Context="User"><Exec><Command>$exeXml</Command><Arguments>--startup</Arguments><WorkingDirectory>$dirXml</WorkingDirectory></Exec></Actions>
</Task>
"@
    Register-ScheduledTask -TaskName $taskName -Xml $xml -Force | Out-Null
}
$runPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$command = (Get-ItemProperty -LiteralPath $runPath -Name BigButtonDemo -ErrorAction SilentlyContinue).BigButtonDemo
$approvedPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$approved = (Get-ItemProperty -LiteralPath $approvedPath -Name BigButtonDemo -ErrorAction SilentlyContinue).BigButtonDemo
$report = [ordered]@{
    Computer=$env:COMPUTERNAME; Executable=$exe; Exists=(Test-Path -LiteralPath $exe)
    StartupPath=($runPath + '\BigButtonDemo'); StartupCommand=$command
    StartupMatches=($command -eq ('"' + $exe + '" --startup'))
    StartupDisabled=($approved -and $approved[0] -eq 3)
    Entries=@($entries.ToArray())
    AnyDesk=@(Get-Service -Name AnyDesk -ErrorAction SilentlyContinue | Select-Object Name,Status,StartType)
    ResumeTask=@(Get-ScheduledTask -TaskName GoshaRestoreOnResume -ErrorAction SilentlyContinue | Select-Object TaskName,State)
    BootTime=(Get-CimInstance Win32_OperatingSystem).LastBootUpTime
}
$report | ConvertTo-Json -Depth 6
if ($Mode -ne 'Audit' -and (!$report.StartupMatches -or $report.StartupDisabled)) { throw 'Autostart does not point to this build or is disabled in Windows.' }
