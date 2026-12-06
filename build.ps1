param([ValidatePattern('^[A-Za-z0-9][A-Za-z0-9.-]*\.exe$')][string]$OutputName = 'BigButton.exe')
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
    $speech = Get-ChildItem (Join-Path $env:windir 'Microsoft.NET\assembly\GAC_MSIL\System.Speech') -Recurse -Filter System.Speech.dll | Select-Object -First 1
    if (!$speech) { throw 'System.Speech is required.' }
    New-Item -ItemType Directory -Force release | Out-Null
    $refs = @('WindowsBase','PresentationCore','PresentationFramework','UIAutomationTypes','UIAutomationClient') | ForEach-Object { "/reference:$framework\WPF\$_.dll" }
    # Commands.cs is retained as a stage-2 reference and is not part of this application.
    $sources = Get-ChildItem -File -Filter '*.cs' | Where-Object { $_.Name -notin @('Commands.cs','EmbeddedChat.cs') } | Select-Object -ExpandProperty FullName
    & "$framework\csc.exe" /nologo /utf8output /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:release/$OutputName" @refs "/reference:$($speech.FullName)" /reference:System.Xaml.dll /reference:System.Web.dll /reference:System.Web.Extensions.dll /reference:System.Net.Http.dll /reference:System.Security.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll @sources
    if ($LASTEXITCODE) { throw "Compiler exited with $LASTEXITCODE" }
} finally { Pop-Location }








