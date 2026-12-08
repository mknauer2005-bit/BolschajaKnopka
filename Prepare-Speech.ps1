[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot 'release/speech/whisper-v1.7.6'
New-Item -ItemType Directory -Force $root | Out-Null
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Get-VerifiedFile($url, $destination, $sha256) {
    if ((Test-Path -LiteralPath $destination) -and (Get-FileHash -LiteralPath $destination).Hash -eq $sha256) { return }
    $temp = $destination + '.' + [guid]::NewGuid().ToString('N') + '.download'
    try {
        Write-Host "Downloading $(Split-Path -Leaf $destination)"
        & curl.exe -fLsS --retry 2 $url -o $temp
        if ($LASTEXITCODE -or (Get-FileHash -LiteralPath $temp).Hash -ne $sha256) { throw "Download verification failed: $url" }
        Move-Item -LiteralPath $temp -Destination $destination -Force
    } finally { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue }
}

$server = Join-Path $root 'runtime/Release/whisper-server.exe'
if (!(Test-Path -LiteralPath $server)) {
    $archive = Join-Path $root 'whisper.zip'
    Get-VerifiedFile 'https://github.com/ggml-org/whisper.cpp/releases/download/v1.7.6/whisper-bin-x64.zip' $archive '0d2eca299c248f965bd0341bcb219db4b433c7f0c0ce2200d4df85765e8156a9'
    Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $root 'runtime') -Force
    if (!(Test-Path -LiteralPath $server)) { throw 'whisper-server.exe is missing from the archive.' }
}
$models = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/'
Get-VerifiedFile ($models + 'ggml-base-q5_1.bin') (Join-Path $root 'ggml-base-q5_1.bin') '422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898'
Get-VerifiedFile ($models + 'ggml-small-q5_1.bin') (Join-Path $root 'ggml-small-q5_1.bin') 'ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb'
Get-VerifiedFile 'https://huggingface.co/ggml-org/whisper-vad/resolve/main/ggml-silero-v5.1.2.bin' (Join-Path $root 'ggml-silero-v5.1.2.bin') '29940d98d42b91fbd05ce489f3ecf7c72f0a42f027e4875919a28fb4c04ea2cf'
