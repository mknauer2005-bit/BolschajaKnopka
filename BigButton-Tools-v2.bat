@echo off
setlocal
set "BB_SELF=%~f0"
powershell.exe -NoProfile -Command "$s=[IO.File]::ReadAllText($env:BB_SELF); $m=':__POWERSHELL_PAYLOAD__'; & ([scriptblock]::Create($s.Substring($s.LastIndexOf($m)+$m.Length)))"
if errorlevel 1 pause
exit /b
:__POWERSHELL_PAYLOAD__
$ErrorActionPreference = 'Stop'
$source = 'F:\GameDev\BigButton'
$work = 'F:\GameDev\BolschajaKnopka'
$remote = 'https://github.com/mknauer2005-bit/BolschajaKnopka.git'
$utf8 = New-Object System.Text.UTF8Encoding($true)
$files = @('ChatGptPlan.cs','CodexGuide.cs','DesktopGuide.cs','LocalServices.cs','McpIntegration.cs','McpServer.cs','McpTest.cs','OfficialChat.cs','PortableSpeech.cs','Program.cs','SelfTest.cs','VoiceSession.cs','WindowsTools.cs','build.ps1','Start-TunnelTest.ps1')
function Git { & $script:gitExe -C $work @args; if ($LASTEXITCODE -ne 0) { throw "Git error: $LASTEXITCODE" } }
function Ready {
    if (!(Test-Path -LiteralPath (Join-Path $work '.git') -PathType Container)) { throw 'First run option 1.' }
    $url = (Git remote get-url origin | Out-String).Trim()
    if ($url -ne $remote) { throw 'Unexpected origin. No changes made.' }
}
function Clean {
    if ((Git status --porcelain | Out-String).Trim()) { throw 'Working copy has changes. Review in VS Code; nothing overwritten.' }
}
function Review-Publish {
    if ((Git branch --show-current | Out-String).Trim() -ne 'main') { throw 'Expected main branch.' }
    $names = @(Git diff --cached --name-only)
    if (!$names.Count) { throw 'Nothing staged.' }
    $patterns = @('sk-(?:proj-|svcacct-|admin-)?[A-Za-z0-9_-]{20,}','gh[pousr]_[A-Za-z0-9_]{20,}','github_pat_[A-Za-z0-9_]{20,}','tunnel_[0-9a-f]{24,}','-----BEGIN [A-Z ]*PRIVATE KEY-----','(?i)\bBearer\s+[A-Za-z0-9_-]{32,}','(?i)\b[A-F0-9]{64}\b','(?i)["''](?:password|api[_-]?key|client[_-]?secret|access[_-]?token|refresh[_-]?token)["'']\s*[:=]\s*["''][^"'']{8,}')
    foreach ($n in $names) {
        if ($n -notin ($files + @('.gitignore'))) { throw "Unexpected staged file: $n" }
        $body = (Git show ":$n" | Out-String)
        foreach ($p in $patterns) { if ($body -match $p) { throw "Possible secret or checksum in $n. Review locally. No upload." } }
    }
    Git diff --cached --stat
    Write-Host 'Репозиторий ПУБЛИЧНЫЙ. Автопроверка не гарантирует отсутствие секретов. Проверь подготовленные файлы.' -ForegroundColor Yellow
    Write-Host 'Для просмотра содержимого файлов в VS Code введи REVIEW. Для загрузки без дополнительного просмотра оставь поле пустым.'
    if ((Read-Host 'REVIEW или Enter') -eq 'REVIEW') { Open-Code; Write-Host 'После проверки запусти пункт 6.'; return }
    if ((Read-Host 'Введи PUBLISH для публичной загрузки или Enter для отмены') -ne 'PUBLISH') { Write-Host 'Отменено. Файлы остались на компьютере.'; return }
    $author = & $script:gitExe -C $work config --get user.name
    if (!$author) { $author = Read-Host 'Имя автора коммитов (публичное)'; if (!$author.Trim()) { throw 'Author name required.' }; Git config --local user.name $author }
    $email = & $script:gitExe -C $work config --get user.email
    if (!$email) { $email = Read-Host 'Email автора (лучше GitHub noreply из Settings > Emails)'; if ($email -notmatch '^[^\s@]+@[^\s@]+$') { throw 'Invalid email.' }; Git config --local user.email $email }
    Write-Host "Автор: $author <$email> (будет виден в публичном коммите)"
    if ((Read-Host 'Подтверди имя и email: YES') -ne 'YES') { return }
    Git commit -m 'Import reviewed Big Button prototype source'
    Git push -u origin main
    Write-Host 'Загрузка завершена. Теперь можно выбрать пункт 2.' -ForegroundColor Green
}
function Import-Source {
    if (!(Test-Path -LiteralPath $source -PathType Container)) { throw "Source not found: $source" }
    foreach ($n in $files) { if (!(Test-Path -LiteralPath (Join-Path $source $n) -PathType Leaf)) { throw "Missing source: $n" } }
    if (!(Test-Path -LiteralPath $work)) {
        & $script:gitExe clone $remote $work
        if ($LASTEXITCODE -ne 0) { throw 'Clone failed.' }
    }
    Ready; Clean
    if ((Git branch --show-current | Out-String).Trim() -ne 'main') { throw 'Expected main branch.' }
    Git pull --ff-only origin main
    foreach ($n in $files) { if (Test-Path -LiteralPath (Join-Path $work $n)) { throw 'Source already imported. Use options 2-5.' } }
    if (Test-Path -LiteralPath (Join-Path $work '.gitignore')) { throw 'Existing .gitignore requires review; not overwritten.' }
    $tunnel = [IO.File]::ReadAllText((Join-Path $source 'Start-TunnelTest.ps1'))
    $pattern = '--control-plane\.tunnel-id tunnel_[0-9a-f]{24,}'
    if ([regex]::Matches($tunnel,$pattern).Count -ne 1) { throw 'Tunnel script changed; manual review required.' }
    $tunnel = [regex]::Replace($tunnel,$pattern, "--control-plane.tunnel-id ' + `$tunnelId + '")
    $tunnel = "`$tunnelId = Read-Host 'Enter your own OpenAI tunnel ID'`r`nif (`$tunnelId -notmatch '^tunnel_[0-9a-f]{24,}$') { throw 'Invalid tunnel ID' }`r`n" + $tunnel
    $ignore = @'
# Default deny: only reviewed source and documentation are tracked.
/*
!/.gitignore
!/README.md
!/ROADMAP.md
!/CHANGELOG.md
!/LICENSE
!/*.cs
!/build.ps1
!/Start-TunnelTest.ps1
/Commands.cs
'@
    [IO.File]::WriteAllText((Join-Path $work '.gitignore'),$ignore + "`r`n",$utf8)
    foreach ($n in $files) {
        $dst = Join-Path $work $n
        if ($n -eq 'Start-TunnelTest.ps1') { [IO.File]::WriteAllText($dst,$tunnel,$utf8) }
        else { Copy-Item -LiteralPath (Join-Path $source $n) -Destination $dst }
    }
    Git add -- .gitignore @files
    Review-Publish
}
function Open-Code {
    Ready
    $code = Get-Command code.cmd -ErrorAction SilentlyContinue
    if ($code) { & $code.Source $work; return }
    foreach ($p in @("$env:LOCALAPPDATA\Programs\Microsoft VS Code\Code.exe","$env:ProgramFiles\Microsoft VS Code\Code.exe")) {
        if (Test-Path -LiteralPath $p) { Start-Process -FilePath $p -ArgumentList ('"'+$work+'"'); return }
    }
    throw 'VS Code not found. Open the working folder manually.'
}
function Build-App {
    Ready
    if (!(Test-Path -LiteralPath (Join-Path $work 'build.ps1'))) { throw 'Source not imported.' }
    & (Join-Path $work 'build.ps1')
    $speech = Join-Path $source 'release\speech'
    $dest = Join-Path $work 'release\speech'
    if ((Test-Path -LiteralPath $speech) -and !(Test-Path -LiteralPath $dest)) { Copy-Item -LiteralPath $speech -Destination $dest -Recurse }
    & (Join-Path $work 'Install-Gosha.ps1') -Mode Install
    Write-Host 'Гоша собран, проверен и установлен в автозапуск.' -ForegroundColor Green
}
function Stop-BigButton {
    $roots = @($source, $work)
    $allowed = @($roots | ForEach-Object {
        Join-Path $_ 'release\BigButton.exe'
        Join-Path $_ 'tools\tunnel-client\tunnel-client.exe'
    })
    $targets = @(Get-Process -Name BigButton,tunnel-client -ErrorAction SilentlyContinue)
    foreach ($p in $targets) {
        $path = $null
        try { $path = $p.Path } catch { }
        if (!$path -or $path -notin $allowed) {
            Write-Host "Пропущен посторонний или недоступный процесс: $($p.ProcessName) (PID $($p.Id))" -ForegroundColor Yellow
            continue
        }
        if ($p.ProcessName -eq 'BigButton') {
            $stopper = Start-Process -FilePath $path -ArgumentList '--exit-for-maintenance' -WindowStyle Hidden -PassThru
            $stopper.WaitForExit()
            if ($p.WaitForExit(5000)) { continue }
            if ($p.CloseMainWindow() -and $p.WaitForExit(5000)) { continue }
            throw 'Gosha did not exit for maintenance; no forced termination.'
        }
        if (!$p.HasExited) { Stop-Process -Id $p.Id -ErrorAction Stop; if (!$p.WaitForExit(5000)) { throw 'Process did not stop.' } }
    }
    $remaining = @(Get-Process -Name BigButton,tunnel-client -ErrorAction SilentlyContinue | Where-Object { $_.Path -in $allowed })
    if ($remaining.Count) { throw 'Project processes are still running.' }
    Write-Host 'Процессы проекта остановлены. Остальные программы не закрывались.' -ForegroundColor Green
}
function Pull-App {
    Ready; Clean
    if ((Git branch --show-current | Out-String).Trim() -ne 'main') { throw 'Expected main branch.' }
    Git pull --ff-only origin main
}
function Run-App {
    Ready
    $exe = Join-Path $work 'release\BigButton.exe'
    if (!(Test-Path -LiteralPath $exe)) { throw 'Build first (4).' }
    if (Get-Process BigButton -ErrorAction SilentlyContinue) { throw 'Close existing BigButton before testing the new build.' }
    Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -WindowStyle Hidden
    Write-Host 'Тестовое приложение запущено. Туннель пока включается отдельно.'
}
$g = Get-Command git.exe -ErrorAction SilentlyContinue
if (!$g) { foreach ($p in @("$env:ProgramFiles\Git\cmd\git.exe","$env:LOCALAPPDATA\Programs\Git\cmd\git.exe")) { if (Test-Path -LiteralPath $p) { $script:gitExe=$p; break } } } else { $script:gitExe=$g.Source }
if (!$script:gitExe) { Write-Host 'Git не найден. Установи с https://git-scm.com/download/win'; Read-Host 'Нажми Enter'; exit 1 }
while ($true) {
    Write-Host "`nБОЛЬШАЯ КНОПКА — ИНСТРУМЕНТЫ РАЗРАБОТКИ" -ForegroundColor Cyan
    Write-Host "Исходный проект: $source`nРабочая копия Git: $work"
    Write-Host '1 - Первая загрузка исходников на GitHub'
    Write-Host '2 - Открыть проект в VS Code'
    Write-Host '3 - Скачать обновления с GitHub'
    Write-Host '4 - Собрать тестовый EXE'
    Write-Host '5 - Запустить тестовый EXE'
    Write-Host '6 - Продолжить ранее начатую загрузку'
    Write-Host '7 - Остановить приложение и туннель'
    Write-Host '8 - Остановить, скачать обновления, собрать и запустить'
    Write-Host '0 - Выход'
    try {
        switch (Read-Host 'Выбери пункт') {
            '1' { Import-Source }
            '2' { Open-Code }
            '3' { Pull-App }
            '4' { Build-App }
            '5' { Run-App }
            '6' { Ready; Review-Publish }
            '7' { Stop-BigButton }
            '8' { Ready; Clean; Stop-BigButton; Pull-App; Build-App; Run-App }
            '0' { exit 0 }
            default { Write-Host 'Неизвестный пункт.' }
        }
    } catch { Write-Host $_.Exception.Message -ForegroundColor Red }
    Read-Host 'Нажми Enter для возврата в меню' | Out-Null
}
