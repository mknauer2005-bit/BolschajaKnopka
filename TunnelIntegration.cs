using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace BigButton
{
    sealed partial class MainWindow
    {
        Process ownedTunnel;
        static readonly string TunnelLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BigButtonDemo", "tunnel-diagnostic.log");

        // Store only fixed diagnostic categories, never raw client output or credentials.
        static void RecordTunnelDiagnostic(string line)
        {
            if (String.IsNullOrEmpty(line)) return;
            string lower = line.ToLowerInvariant();
            string category = null;
            if (lower.Contains("unauthorized") || lower.Contains("401") || lower.Contains("invalid api key") || lower.Contains("expired")) category = "AUTH_OR_EXPIRED_KEY";
            else if (lower.Contains("forbidden") || lower.Contains("403") || lower.Contains("permission denied")) category = "PERMISSION_DENIED";
            else if (lower.Contains("unknown flag") || lower.Contains("unknown command") || lower.Contains("flag provided but not defined")) category = "CLI_ARGUMENT_ERROR";
            else if (lower.Contains("address already in use") || lower.Contains("only one usage") || lower.Contains("bind:")) category = "PORT_CONFLICT";
            else if (lower.Contains("certificate") || lower.Contains("x509") || lower.Contains("tls")) category = "TLS_ERROR";
            else if (lower.Contains("timeout") || lower.Contains("dial") || lower.Contains("connection refused") || lower.Contains("no such host")) category = "NETWORK_ERROR";
            else if (lower.Contains("error") || lower.Contains("failed") || lower.Contains("fatal")) category = "OTHER_CLIENT_ERROR";
            if (category == null) category = "UNCLASSIFIED_OUTPUT";
            try { File.AppendAllText(TunnelLogPath, DateTime.Now.ToString("s") + " " + category + Environment.NewLine); }
            catch { }
        }
        string tunnelFailure = "Причина не определена";
        static readonly string TunnelSettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BigButtonDemo", "tunnel-settings.dpapi");

        sealed class TunnelSettings
        {
            public string Id, Key, Client;
        }

        static bool ValidTunnelSettings(TunnelSettings s)
        {
            return s != null && Regex.IsMatch(s.Id ?? "", @"^tunnel_[0-9a-f]{24,}$") &&
                Regex.IsMatch(s.Key ?? "", @"^sk-[A-Za-z0-9_-]+$") &&
                !String.IsNullOrEmpty(s.Client) && Path.IsPathRooted(s.Client) &&
                String.Equals(Path.GetFileName(s.Client), "tunnel-client.exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(s.Client);
        }

        static TunnelSettings LoadTunnelSettings()
        {
            if (!File.Exists(TunnelSettingsPath)) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(TunnelSettingsPath), null, DataProtectionScope.CurrentUser);
            try
            {
                var fields = Encoding.UTF8.GetString(plain).Split('\n');
                if (fields.Length != 3) throw new InvalidDataException();
                var result = new TunnelSettings { Id = fields[0], Key = fields[1], Client = fields[2] };
                if (!ValidTunnelSettings(result)) throw new InvalidDataException();
                return result;
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        static void SaveTunnelSettings(TunnelSettings s)
        {
            byte[] plain = Encoding.UTF8.GetBytes(s.Id + "\n" + s.Key + "\n" + s.Client);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TunnelSettingsPath));
                var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                string temp = TunnelSettingsPath + ".tmp";
                File.WriteAllBytes(temp, encrypted);
                if (File.Exists(TunnelSettingsPath)) File.Replace(temp, TunnelSettingsPath, null);
                else File.Move(temp, TunnelSettingsPath);
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        void ConfigureTunnel()
        {
            var panel = new StackPanel { Margin = new Thickness(18) };
            var window = new Window { Owner = this, Title = "Настройка защищённого подключения",
                Width = 650, SizeToContent = SizeToContent.Height, Content = panel,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            panel.Children.Add(new TextBlock { Text = "Ключ будет храниться только в защищённом хранилище текущего пользователя Windows. При нажатии большой кнопки доступ к пяти MCP-инструментам открывается на 30 минут. Подтверждение анализа окна сохраняется. Escape или кнопка остановки отключают доступ.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) });
            panel.Children.Add(new TextBlock { Text = "Идентификатор своего туннеля" });
            var id = new TextBox(); panel.Children.Add(id);
            panel.Children.Add(new TextBlock { Text = "Ключ Platform с Tunnels Read + Use" });
            var key = new PasswordBox(); panel.Children.Add(key);
            panel.Children.Add(new TextBlock { Text = "Путь к ранее проверенному tunnel-client.exe" });
            var client = new TextBox { IsReadOnly = true, Text = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\tools\tunnel-client\tunnel-client.exe")) };
            panel.Children.Add(client);
            try { var saved = LoadTunnelSettings(); if (saved != null) { id.Text = saved.Id; client.Text = saved.Client; } }
            catch { }
            var browse = new Button { Content = "Выбрать tunnel-client.exe", Margin = new Thickness(0,6,0,6) };
            browse.Click += (s,e) => {
                var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Tunnel client (tunnel-client.exe)|tunnel-client.exe", CheckFileExists = true };
                if (picker.ShowDialog(window) == true) client.Text = picker.FileName;
            };
            panel.Children.Add(browse);
            var info = new TextBlock { TextWrapping = TextWrapping.Wrap }; panel.Children.Add(info);
            var save = new Button { Content = "Сохранить и разрешить запуск по большой кнопке", Margin = new Thickness(0,8,0,0) };
            save.Click += (s,e) => {
                var settings = new TunnelSettings { Id = id.Text.Trim(), Key = key.Password.Trim(), Client = client.Text };
                if (!ValidTunnelSettings(settings)) { info.Text = "Проверьте ID, ключ и путь к клиенту."; return; }
                try { StopMcp(); SaveTunnelSettings(settings); key.Clear(); window.Close(); status.Text = "Подключение настроено. Нажмите большую кнопку."; }
                catch { info.Text = "Не удалось сохранить защищённые настройки."; }
            };
            panel.Children.Add(save);
            var forget = new Button { Content = "Удалить сохранённое подключение", Margin = new Thickness(0,6,0,0) };
            forget.Click += (s,e) => {
                try { StopMcp(); File.Delete(TunnelSettingsPath); key.Clear(); window.Close(); status.Text = "Подключение удалено."; }
                catch { info.Text = "Не удалось удалить настройки."; }
            };
            panel.Children.Add(forget);
            try { window.ShowDialog(); } finally { key.Clear(); }
        }

        bool StartOwnedTunnel(TunnelSettings settings, string token)
        {
            if (ownedTunnel != null) { tunnelFailure = "Клиент уже запущен"; return false; }
            string nativeLog = Path.Combine(Path.GetDirectoryName(TunnelLogPath), "tunnel-client-native.log");
            Directory.CreateDirectory(Path.GetDirectoryName(nativeLog));
            if (File.Exists(nativeLog)) File.Delete(nativeLog);
            var start = new ProcessStartInfo(settings.Client) {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true,
                WorkingDirectory = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(settings.Client))),
                Arguments = "run --control-plane.tunnel-id " + settings.Id +
                    " --control-plane.api-key env:BIGBUTTON_TUNNEL_KEY --mcp-server-url http://127.0.0.1:8974/mcp" +
                    " --mcp.oauth-discovery disabled --mcp.extra-headers \"Authorization: env:BIGBUTTON_MCP_HEADER\"" +
                    " --mcp.discovery-extra-headers \"Authorization: env:BIGBUTTON_MCP_HEADER\"" +
                    " --health.listen-addr 127.0.0.1:8976 --log.http-raw-unsafe=false --log.level warn --log.file \"" + nativeLog + "\""
            };
            start.EnvironmentVariables["BIGBUTTON_TUNNEL_KEY"] = settings.Key;
            start.EnvironmentVariables["BIGBUTTON_MCP_HEADER"] = "Bearer " + token;
            try
            {
                if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Any(endpoint => endpoint.Port == 8976)) { tunnelFailure = "Порт 8976 занят"; return false; }
                try { File.WriteAllText(TunnelLogPath, "Tunnel startup diagnostics (categories only)" + Environment.NewLine); } catch { }
                ownedTunnel = new Process { StartInfo = start };
                ownedTunnel.ErrorDataReceived += (sender, args) => RecordTunnelDiagnostic(args.Data);
                ownedTunnel.OutputDataReceived += (sender, args) => RecordTunnelDiagnostic(args.Data);
                if (!ownedTunnel.Start()) { StopOwnedTunnel(); tunnelFailure = "Не создан процесс клиента"; return false; }
                ownedTunnel.BeginErrorReadLine();
                ownedTunnel.BeginOutputReadLine();
                if (ownedTunnel == null) { tunnelFailure = "Не создан процесс клиента"; return false; }
                var process = ownedTunnel;
                process.Exited += (s,e) => Dispatcher.BeginInvoke(new Action(() => {
                    if (ownedTunnel != process) return;
                    tunnelFailure = "Клиент завершился, код " + process.ExitCode;
                    TechnicalLog.Write("tunnel_exit_" + process.ExitCode);
                    StopMcp();
                    status.Text = tunnelFailure;
                }));
                process.EnableRaisingEvents = true;
                if (process.HasExited) { tunnelFailure = "Клиент завершился, код " + process.ExitCode; StopOwnedTunnel(); return false; }
                return true;
            }
            catch (Exception ex) { tunnelFailure = "Ошибка запуска: " + ex.GetType().Name; StopOwnedTunnel(); return false; }
            finally {
                start.EnvironmentVariables.Remove("BIGBUTTON_TUNNEL_KEY");
                start.EnvironmentVariables.Remove("BIGBUTTON_MCP_HEADER");
            }
        }

        void StopOwnedTunnel()
        {
            var process = ownedTunnel;
            ownedTunnel = null;
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(); process.WaitForExit(2000); if (process.HasExited) process.WaitForExit(); } catch { }
            finally {
                process.Dispose();
                try {
                    string nativeLog = Path.Combine(Path.GetDirectoryName(TunnelLogPath), "tunnel-client-native.log");
                    if (File.Exists(nativeLog))
                    {
                        foreach (string line in File.ReadLines(nativeLog).Take(200)) RecordTunnelDiagnostic(line);
                        File.Delete(nativeLog);
                    }
                } catch { }
            }
        }

        async Task<bool> WaitForConfiguredTunnel()
        {
            if (!File.Exists(TunnelSettingsPath)) return true;
            var expected = ownedTunnel;
            if (expected == null) return false;
            using (var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false }))
            {
                http.Timeout = TimeSpan.FromSeconds(2);
                tunnelFailure = "Клиент не подтвердил готовность";
                for (int attempt = 0; attempt < 60; attempt++)
                {
                    if (ownedTunnel != expected || mcp == null) return false;
                    try
                    {
                        if (expected.HasExited) return false;
                        using (var response = await http.GetAsync("http://127.0.0.1:8976/readyz"))
                        {
                            if (response.IsSuccessStatusCode &&
                                (await response.Content.ReadAsStringAsync()).Trim() == "ready" &&
                                ownedTunnel == expected && !expected.HasExited)
                            {
                                TechnicalLog.Write("tunnel_ready_local");
                                return true;
                            }
                        }
                    }
                    catch { }
                    await Task.Delay(500);
                }
            }
            return false;
        }

        bool StartConfiguredConnection()
        {
            if (!File.Exists(TunnelSettingsPath)) return true;
            if (mcp != null && ownedTunnel != null) return true;
            try
            {
                var settings = LoadTunnelSettings();
                StopMcp();
                string token = McpServer.GenerateToken();
                if (!StartMcpCore(token)) { tunnelFailure = "Локальный MCP не запустился (порт 8974)"; return false; }
                if (!StartOwnedTunnel(settings, token)) { StopMcp(); return false; }
                TechnicalLog.Write("tunnel_started_owned");
                return true;
            }
            catch (Exception ex) { tunnelFailure = "Ошибка настроек: " + ex.GetType().Name; StopMcp(); return false; }
        }
    }
}
