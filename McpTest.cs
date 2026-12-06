using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;

namespace BigButton
{
    static class McpTest
    {
        const int Port = McpServer.Port + 1;
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr handle);
        static readonly string Address = "http://127.0.0.1:" + Port + McpServer.Path;

        internal static int Run()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var log = new List<string>();
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                string key = McpServer.GenerateToken();
                Process testWindow = null;
                Window overlay = null;
                int restore = -1;
                int exit = 1;
                try
                {
                    var tools = new WindowsTools(question => question.Contains("notepad"), target => overlay = DesktopGuide.Show(target));
                    using (var server = new McpServer(Port, key, (name, args, ct) =>
                        app.Dispatcher.InvokeAsync(() => MainWindow.ExecuteMcp(tools, name, args, ct),
                            System.Windows.Threading.DispatcherPriority.Normal, ct).Task))
                    using (var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) })
                    {
                        var rpc = new Client(client);
                        var missingAuth = await rpc.Status("ping", null, null, null);
                        Require(missingAuth == HttpStatusCode.Unauthorized, "unauthenticated call rejected (HTTP " + (int)missingAuth + ")");
                        Require(await rpc.Status("ping", null, new string('0', 64), null) == HttpStatusCode.Unauthorized, "wrong secret rejected");
                        Require(await rpc.Status("ping", null, key, "https://example.org") == HttpStatusCode.Forbidden, "browser Origin rejected");
                        var init = await rpc.Request("initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "BigButton-test", version = "1" } }, key);
                        Require(Convert.ToString(Dict(init["result"])["protocolVersion"]) == "2025-11-25", "MCP negotiation");
                        Require(await rpc.NotifyInitialized(key) == HttpStatusCode.Accepted, "initialization notification accepted");
                        var specs = await rpc.Request("tools/list", new { }, key);
                        var list = Items(Dict(specs["result"])["tools"]).Select(item => Convert.ToString(item["name"])).ToArray();
                        Require(list.Length == 5 && !list.Contains("windows_invoke"), "only five tools exposed");
                        var bad = await rpc.Request("tools/call", new { name = "windows_invoke", arguments = new { } }, key);
                        Require(bad.ContainsKey("error"), "unlisted write tool rejected");
                        log.Add("Authentication, negotiation, five-tool scope and rejected operations verified.");

                        var volume = await rpc.Call("windows_read_volume", new { }, key);
                        restore = Convert.ToInt32(Dict(volume.Data)["percent"]);
                        int targetVolume = restore <= 94 ? restore + 3 : restore - 3;
                        var write = await rpc.Call("windows_set_volume", new { percent = targetVolume }, key);
                        Require(write.Success, "volume mutation");
                        var observed = await rpc.Call("windows_read_volume", new { }, key);
                        Require(Convert.ToInt32(Dict(observed.Data)["percent"]) == targetVolume, "actual Windows volume readback");
                        Require((await rpc.Call("windows_set_volume", new { percent = restore }, key)).Success, "volume restoration through MCP");
                        Require(Audio.Change(0) == restore, "restored physical volume");
                        log.Add("Windows volume via MCP: " + restore + " -> " + targetVolume + " -> " + restore + ".");
                        restore = -1;

                        testWindow = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { UseShellExecute = false });
                        for (int attempt = 0; attempt < 30 && !testWindow.HasExited; attempt++)
                        {
                            testWindow.Refresh();
                            if (testWindow.MainWindowHandle != IntPtr.Zero) break;
                            await Task.Delay(150);
                        }
                        Require(testWindow.MainWindowHandle != IntPtr.Zero, "actual Notepad window");
                        SetForegroundWindow(testWindow.MainWindowHandle);
                        await Task.Delay(350);
                        var windows = await rpc.Call("windows_windows", new { }, key);
                        var notes = Items(windows.Data).Where(item => String.Equals(item["application"] as string, "notepad", StringComparison.OrdinalIgnoreCase)).ToArray();
                        Require(notes.Length > 0, "test Notepad listed");
                        if (!notes.Any(item => (bool)item["foreground"]) && notes.Length == 1)
                        {
                            tools.Execute("windows_inspect", new Dictionary<string, object> { { "window", notes[0]["window"] } }, CancellationToken.None);
                        }
                        var inspected = await rpc.Call("windows_inspect_active", new { }, key);
                        Require(inspected.Success, "foreground controls leaked no values and approved");
                        var controls = Items(inspected.Data);
                        var selected = controls.FirstOrDefault(c => (c["role"] as string).EndsWith("MenuItem", StringComparison.Ordinal));
                        Require(selected != null, "dynamic menu target");
                        var shown = await rpc.Call("windows_hint", new { control = selected["control"] }, key);
                        Require(shown.Success && overlay != null && overlay.IsVisible, "real overlay after MCP call");
                        log.Add("Actual foreground Notepad inspected: " + controls.Length + " actionable controls.");
                        log.Add("MCP requested a visible arrow with a crop from the real desktop.");
                        exit = 0;
                    }
                }
                catch (Exception ex) { log.Add(ex.GetType().Name + ": " + ex.Message); }
                finally
                {
                    if (restore >= 0)
                    {
                        try { Audio.SetPercent(restore); }
                        catch { log.Add("Could not restore volume."); }
                    }
                    if (overlay != null && overlay.IsVisible) overlay.Close();
                    if (testWindow != null)
                    {
                        if (!testWindow.HasExited) testWindow.CloseMainWindow();
                        testWindow.Dispose();
                    }
                    File.WriteAllLines(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mcp-test.txt"), log);
                    app.Shutdown(exit);
                }
            }));
            return app.Run();
        }

        static void Require(bool condition, string stage)
        { if (!condition) throw new InvalidOperationException("Failed at: " + stage); }

        static Dictionary<string, object> Dict(object value) { return (Dictionary<string, object>)value; }
        static Dictionary<string, object>[] Items(object value)
        { return ((System.Collections.IEnumerable)value).Cast<object>().Select(Dict).ToArray(); }

        sealed class Client
        {
            readonly HttpClient http;
            readonly JavaScriptSerializer json = new JavaScriptSerializer();
            int id;
            internal Client(HttpClient http) { this.http = http; }

            internal async Task<HttpStatusCode> Status(string method, object parameters, string key, string origin)
            {
                using (var response = await Post(new { jsonrpc = "2.0", id = ++id, method = method, @params = parameters }, key, origin))
                    return response.StatusCode;
            }

            internal async Task<HttpStatusCode> NotifyInitialized(string key)
            {
                using (var response = await Post(new { jsonrpc = "2.0", method = "notifications/initialized" }, key, null))
                    return response.StatusCode;
            }

            internal async Task<Dictionary<string, object>> Request(string method, object parameters, string key)
            {
                using (var response = await Post(new { jsonrpc = "2.0", id = ++id, method = method, @params = parameters }, key, null))
                {
                    response.EnsureSuccessStatusCode();
                    return Dict(json.DeserializeObject(await response.Content.ReadAsStringAsync()));
                }
            }

            internal async Task<ToolResult> Call(string name, object arguments, string key)
            {
                var response = await Request("tools/call", new { name = name, arguments = arguments }, key);
                var result = Dict(response["result"]);
                string text = Items(result["content"])[0]["text"] as string;
                return new ToolResult(!(bool)result["isError"], json.DeserializeObject(text));
            }

            async Task<HttpResponseMessage> Post(object body, string key, string origin)
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, Address))
                {
                    if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    if (origin != null) request.Headers.Add("Origin", origin);
                    request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
                    request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                    request.Content = new StringContent(json.Serialize(body), Encoding.UTF8, "application/json");
                    return await http.SendAsync(request);
                }
            }
        }
    }
}


