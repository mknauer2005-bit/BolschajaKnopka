$tunnelId = Read-Host 'Enter your own OpenAI tunnel ID'
if ($tunnelId -notmatch '^tunnel_[0-9a-f]{24,}$') { throw 'Invalid tunnel ID' }
$ErrorActionPreference = 'Stop'
$client = Join-Path $PSScriptRoot 'tools\tunnel-client\tunnel-client.exe'
$logPath = Join-Path $PSScriptRoot 'tools\tunnel-client\bigbutton-runtime.log'
if (!(Test-Path -LiteralPath $client -PathType Leaf)) {
    throw 'The verified OpenAI tunnel-client executable was not found.'
}

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$dialog = [Windows.Forms.Form]::new()
$dialog.Text = 'BigButton - tunnel credentials'
$dialog.ClientSize = [Drawing.Size]::new(530, 194)
$dialog.StartPosition = 'CenterScreen'
$dialog.FormBorderStyle = 'FixedDialog'
$dialog.MaximizeBox = $false

$platformLabel = [Windows.Forms.Label]::new()
$platformLabel.SetBounds(14, 14, 500, 20)
$platformLabel.Text = 'OpenAI Platform restricted runtime key (Tunnels Read + Use)'
$platformField = [Windows.Forms.TextBox]::new()
$platformField.SetBounds(14, 36, 500, 24)
$platformField.UseSystemPasswordChar = $true

$localLabel = [Windows.Forms.Label]::new()
$localLabel.SetBounds(14, 70, 500, 20)
$localLabel.Text = 'BigButton local MCP token (64 hexadecimal characters)'
$localField = [Windows.Forms.TextBox]::new()
$localField.SetBounds(14, 92, 500, 24)
$localField.UseSystemPasswordChar = $true

$feedback = [Windows.Forms.Label]::new()
$feedback.SetBounds(14, 121, 500, 24)
$startButton = [Windows.Forms.Button]::new()
$startButton.SetBounds(404, 151, 110, 30)
$startButton.Text = 'Start tunnel'
$startButton.Add_Click({
    if ($platformField.Text.Trim() -notmatch '^sk-[A-Za-z0-9_-]+$') {
        $feedback.Text = 'Paste the full Platform runtime key in the first field.'
        return
    }
    if ($localField.Text.Trim() -notmatch '^[0-9a-f]{64}$') {
        $length = $localField.Text.Trim().Length
        $feedback.Text = "Local token: received $length characters. Paste the 64-character token."
        return
    }
    $dialog.DialogResult = [Windows.Forms.DialogResult]::OK
})
$dialog.Controls.AddRange(@($platformLabel, $platformField, $localLabel, $localField, $feedback, $startButton))
$dialog.AcceptButton = $startButton
$start = [Diagnostics.ProcessStartInfo]::new()
try {
    if ($dialog.ShowDialog() -ne [Windows.Forms.DialogResult]::OK) { return }
    $start.FileName = $client
    $start.WorkingDirectory = $PSScriptRoot
    $start.UseShellExecute = $false
    $start.Arguments = 'run --control-plane.tunnel-id ' + $tunnelId + ' --control-plane.api-key env:BIGBUTTON_TUNNEL_KEY --mcp-server-url http://127.0.0.1:8974/mcp --mcp.oauth-discovery disabled --mcp.extra-headers "Authorization: env:BIGBUTTON_MCP_HEADER" --mcp.discovery-extra-headers "Authorization: env:BIGBUTTON_MCP_HEADER" --health.listen-addr 127.0.0.1:8976 --log.http-raw-unsafe=false --log.level warn --log.file "' + $logPath + '"'
    $start.EnvironmentVariables['BIGBUTTON_TUNNEL_KEY'] = $platformField.Text.Trim()
    $start.EnvironmentVariables['BIGBUTTON_MCP_HEADER'] = 'Bearer ' + $localField.Text.Trim()
} finally {
    $platformField.Clear()
    $localField.Clear()
    $dialog.Dispose()
}

try {
    $process = [Diagnostics.Process]::Start($start)
} finally {
    $start.EnvironmentVariables.Remove('BIGBUTTON_TUNNEL_KEY')
    $start.EnvironmentVariables.Remove('BIGBUTTON_MCP_HEADER')
}
Write-Host 'Local readiness: http://127.0.0.1:8976/readyz'
try {
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "tunnel-client exited with code $($process.ExitCode)." }
} finally {
    if (!$process.HasExited) { $process.Kill() }
    $process.Dispose()
}
