param([ValidatePattern('^[A-Za-z0-9][A-Za-z0-9.-]*\.exe$')][string]$OutputName = 'BigButton.exe', [switch]$SkipWhisper)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
    $speech = Get-ChildItem (Join-Path $env:windir 'Microsoft.NET\assembly\GAC_MSIL\System.Speech') -Recurse -Filter System.Speech.dll | Select-Object -First 1
    if (!$speech) { throw 'System.Speech is required.' }
    New-Item -ItemType Directory -Force release | Out-Null
    $refs = @('WindowsBase','PresentationCore','PresentationFramework','UIAutomationTypes','UIAutomationClient','WindowsFormsIntegration') | ForEach-Object { "/reference:$framework\WPF\$_.dll" }
    # Download the Russian male Piper voice once; keep the existing speech assets untouched.
    $voiceDir = Join-Path $PSScriptRoot 'release\speech'
    New-Item -ItemType Directory -Force $voiceDir | Out-Null
    $voiceBase = 'https://huggingface.co/rhasspy/piper-voices/resolve/664c651454f055ed34bd83f09e024ffbc0da09ac/ru/ru_RU/dmitri/medium/'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    foreach ($name in @('ru_RU-dmitri-medium.onnx','ru_RU-dmitri-medium.onnx.json')) {
        $dest = Join-Path $voiceDir $name
        if (!(Test-Path -LiteralPath $dest)) {
            Write-Host "Downloading Gosha voice: $name"
            $temp = $dest + '.download'
            try {
                Invoke-WebRequest -UseBasicParsing -Uri ($voiceBase + $name) -OutFile $temp
                if ((Get-Item -LiteralPath $temp).Length -lt 100) { throw 'Voice download incomplete.' }
                Move-Item -LiteralPath $temp -Destination $dest -Force
            } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force } }
        }
    }
    if (!$SkipWhisper) { & (Join-Path $PSScriptRoot 'Prepare-Speech.ps1') }
    # Commands.cs is retained as a stage-2 reference and is not part of this application.
    $revision = (& git rev-parse --short=12 HEAD).Trim()
    if ($LASTEXITCODE) { throw 'Cannot determine build revision.' }
    $dirty = & git status --porcelain --untracked-files=no
    if ($dirty) { $revision += '-dirty' }
    $identity = '2026.12.12.' + $revision
    $generated = Join-Path $PSScriptRoot 'release\BuildInfo.g.cs'
    [IO.File]::WriteAllText($generated, ('[assembly: System.Reflection.AssemblyFileVersion("2026.12.12.0")] [assembly: System.Reflection.AssemblyInformationalVersion("' + $identity + '")] namespace BigButton { static class BuildInfo { internal const string Identity = "' + $identity + '"; } }'))
    $sources = Get-ChildItem -File -Filter '*.cs' | Where-Object { $_.Name -notin @('Commands.cs','EmbeddedChat.cs') } | Select-Object -ExpandProperty FullName
    $sources = @($sources) + @($generated)
    & "$framework\csc.exe" /nologo /utf8output /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:release/$OutputName" @refs "/reference:$($speech.FullName)" /reference:System.Xaml.dll /reference:System.Web.dll /reference:System.Web.Extensions.dll /reference:System.Net.Http.dll /reference:System.Security.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll @sources
    if ($LASTEXITCODE) { throw "Compiler exited with $LASTEXITCODE" }
} finally { Pop-Location }








