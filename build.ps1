param([ValidatePattern('^[A-Za-z0-9][A-Za-z0-9.-]*\.exe$')][string]$OutputName = 'BigButton.exe')
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
    $speech = Get-ChildItem (Join-Path $env:windir 'Microsoft.NET\assembly\GAC_MSIL\System.Speech') -Recurse -Filter System.Speech.dll | Select-Object -First 1
    if (!$speech) { throw 'System.Speech is required.' }
    New-Item -ItemType Directory -Force release | Out-Null
    $refs = @('WindowsBase','PresentationCore','PresentationFramework','UIAutomationTypes','UIAutomationClient') | ForEach-Object { "/reference:$framework\WPF\$_.dll" }
    # Restore a pinned Microsoft WebView2 SDK from NuGet, outside tracked source.
    $version = '1.0.4370.26'
    $cache = Join-Path $PSScriptRoot "tools\webview2-$version"
    $sdk = Join-Path $cache 'lib\net462'
    if (!(Test-Path (Join-Path $sdk 'Microsoft.Web.WebView2.Wpf.dll')) -and !(Test-Path (Join-Path $cache 'lib\net45\Microsoft.Web.WebView2.Wpf.dll'))) {
        $temp = Join-Path $env:TEMP ('BigButton-WebView2-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force $temp | Out-Null
        try {
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            $zip = Join-Path $temp 'sdk.zip'
            Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/microsoft.web.webview2.$version.nupkg" -OutFile $zip
            Expand-Archive -LiteralPath $zip -DestinationPath $cache -Force
        } finally { Remove-Item -LiteralPath $temp -Recurse -Force }
    }
    # The SDK uses net462 or net45 for .NET Framework, depending on package version.
    if (!(Test-Path (Join-Path $sdk 'Microsoft.Web.WebView2.Wpf.dll'))) { $sdk = Join-Path $cache 'lib\net45' }
    foreach ($dll in @('Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.Wpf.dll')) {
        $source = Join-Path $sdk $dll
        if (!(Test-Path $source)) { throw "WebView2 SDK missing: $dll" }
        $refs += "/reference:$source"
        Copy-Item -LiteralPath $source -Destination release -Force
    }
    $loader = Join-Path $cache 'runtimes\win-x64\native\WebView2Loader.dll'
    if (!(Test-Path $loader)) { $loader = Join-Path $cache 'build\native\x64\WebView2Loader.dll' }
    if (!(Test-Path $loader)) { throw 'WebView2 x64 loader missing.' }
    Copy-Item -LiteralPath $loader -Destination release -Force
    # Commands.cs is retained as a stage-2 reference and is not part of this application.
    $sources = Get-ChildItem -File -Filter '*.cs' | Where-Object Name -ne 'Commands.cs' | Select-Object -ExpandProperty FullName
    & "$framework\csc.exe" /nologo /utf8output /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:release/$OutputName" @refs "/reference:$($speech.FullName)" /reference:System.Xaml.dll /reference:System.Web.dll /reference:System.Web.Extensions.dll /reference:System.Net.Http.dll /reference:System.Security.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll @sources
    if ($LASTEXITCODE) { throw "Compiler exited with $LASTEXITCODE" }
} finally { Pop-Location }








