using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace BigButton
{
    static class SelfTest
    {
        internal static int Run()
        {
            try
            {
                if (OfficialChat.Home.AbsoluteUri != "https://chatgpt.com/") return 11;
                try { OfficialChat.Open(new Uri("https://api.openai.com/v1/responses")); return 12; }
                catch (InvalidOperationException) { }
                Uri validated;
                if (!WindowsTools.IsPublicUrl("https://example.org/", out validated)) return 13;
                if (WindowsTools.IsPublicUrl("http://example.org/", out validated)) return 14;
                if (WindowsTools.IsPublicUrl("https://127.0.0.1/", out validated)) return 15;
                if (WindowsTools.IsPublicUrl("https://someone:password@example.org/", out validated)) return 16;
                if (WindowsTools.IsPublicUrl("https://router.local/", out validated)) return 17;
                var tools = new WindowsTools(s => false, t => { throw new InvalidOperationException(); });
                var empty = new Dictionary<string, object>();
                if (!tools.Execute("windows_read_volume", empty, CancellationToken.None).Success) return 18;
                if (tools.Execute("windows_set_volume", new Dictionary<string, object> { { "percent", 101 } }, CancellationToken.None).Success) return 19;
                if (tools.Execute("windows_invoke", new Dictionary<string, object> { { "control", "old" } }, CancellationToken.None).Success) return 20;
                if (tools.Execute("windows_open_https", new Dictionary<string, object> { { "url", "https://example.org" } }, CancellationToken.None).Success) return 21;
                if (tools.Execute("powershell", empty, CancellationToken.None).Success) return 22;
                if (!tools.Execute("windows_apps", empty, CancellationToken.None).Success || !tools.Execute("windows_windows", empty, CancellationToken.None).Success) return 23;
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    try { tools.Execute("windows_read_volume", empty, cancelled.Token); return 24; }
                    catch (OperationCanceledException) { }
                }
                if (!CheckSpeechEndpoint()) return 25;
                return 0;
            }
            catch { return 1; }
        }

        static bool CheckSpeechEndpoint()
        {
            const int frameBytes = 3200;
            var silence = new byte[frameBytes];
            var speech = new byte[frameBytes];
            for (int i = 0; i < frameBytes; i += 4) speech[i + 1] = 4;
            int calls = 0;
            byte[] captured = null;
            using (var endpoint = new SpeechEndpoint((pcm, duration) => { calls++; captured = pcm; }, (_, __) => { }))
            {
                IntPtr frame = System.Runtime.InteropServices.Marshal.AllocHGlobal(frameBytes);
                try
                {
                    Action<byte[], int> push = (samples, count) =>
                    {
                        System.Runtime.InteropServices.Marshal.Copy(samples, 0, frame, frameBytes);
                        for (int i = 0; i < count; i++) endpoint.Push(frame, frameBytes);
                    };
                    push(silence, 25);
                    if (calls != 0) return false;
                    push(speech, 5);
                    push(silence, 12);
                    if (calls != 0) return false;
                    push(speech, 5);
                    push(silence, 18);
                    if (calls != 1 || captured.Length != (400 + 500 + 1200 + 500 + 350) * 32) return false;
                    if (captured[400 * 32 + 1] != 4 || captured[(400 + 500 + 1200) * 32 + 1] != 4) return false;
                    push(speech, 6);
                    endpoint.Reset();
                    push(silence, 25);
                    return calls == 1;
                }
                finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(frame); }
            }
        }

        internal static int CheckDesktop()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "desktop-tools-test.txt");
            var log = new List<string>();
            System.Diagnostics.Process notepad = null;
            var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    notepad = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        Path.Combine(Environment.SystemDirectory, "notepad.exe")) { UseShellExecute = false });
                    for (int retry = 0; retry < 20 && !notepad.HasExited; retry++)
                    {
                        notepad.Refresh();
                        if (notepad.MainWindowHandle != IntPtr.Zero) break;
                        await System.Threading.Tasks.Task.Delay(160);
                    }
                    if (notepad.MainWindowHandle == IntPtr.Zero) throw new InvalidOperationException("Notepad window did not appear.");
                    var root = System.Windows.Automation.AutomationElement.FromHandle(notepad.MainWindowHandle);
                    log.Add("Real Notepad opened: " + (root.Current.NativeWindowHandle != 0));
                    System.Windows.Window overlay = null;
                    var tools = new WindowsTools(question => question.Contains("notepad") || question == "Нажать «Справка»?" || question == "Нажать «Help»?", target => overlay = DesktopGuide.Show(target));
                    var args = new Dictionary<string, object>();
                    var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                    var windows = tools.Execute("windows_windows", args, CancellationToken.None);
                    var items = (object[])serializer.DeserializeObject(serializer.Serialize(windows.Data));
                    var note = items.OfType<Dictionary<string, object>>().FirstOrDefault(item =>
                        String.Equals(Convert.ToString(item["application"]), "notepad", StringComparison.OrdinalIgnoreCase) && (bool)item["foreground"]);
                    if (note == null) throw new InvalidOperationException("Foreground Notepad could not be enumerated.");
                    var inspection = tools.Execute("windows_inspect", new Dictionary<string, object> { { "window", note["window"] } }, CancellationToken.None);
                    if (!inspection.Success) throw new InvalidOperationException("The selected window was not inspectable.");
                    var controls = (object[])serializer.DeserializeObject(serializer.Serialize(inspection.Data));
                    log.Add("Controls discovered through UI Automation: " + controls.Length);
                    var targetControl = controls.OfType<Dictionary<string, object>>().FirstOrDefault(control =>
                        Convert.ToString(control["role"]).IndexOf("MenuItem", StringComparison.Ordinal) >= 0);
                    if (targetControl == null) throw new InvalidOperationException("No visible menu control was discovered.");
                    var hint = tools.Execute("windows_hint", new Dictionary<string, object> { { "control", targetControl["control"] } }, CancellationToken.None);
                    await System.Threading.Tasks.Task.Delay(500);
                    bool displayed = hint.Success && overlay != null && overlay.IsVisible;
                    log.Add("Real desktop crop and arrow visible: " + displayed);
                    if (overlay != null && overlay.IsVisible) overlay.Close();
                    var menu = controls.OfType<Dictionary<string, object>>().FirstOrDefault(control =>
                    {
                        string label = Convert.ToString(control["label"]);
                        return label == "Help" || label == "Справка";
                    });
                    if (menu != null)
                    {
                        var invoked = tools.Execute("windows_invoke", new Dictionary<string, object> { { "control", menu["control"] } }, CancellationToken.None);
                        log.Add("Notepad Help menu action accepted: " + invoked.Success);
                    }
                    app.Shutdown(displayed ? 0 : 1);
                }
                catch (Exception ex) { log.Add(ex.GetType().Name + ": " + ex.Message); app.Shutdown(1); }
                finally
                {
                    if (notepad != null)
                    {
                        if (!notepad.HasExited) notepad.CloseMainWindow();
                        notepad.Dispose();
                    }
                    File.WriteAllLines(path, log);
                }
            }));
            return app.Run();
        }

        internal static int CheckAgent()
        {
            string file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "agent-preflight.txt");
            try
            {
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    CodexGuide.CheckFeatures(deadline.Token).GetAwaiter().GetResult();
                File.WriteAllText(file, "Проверка отключения инструментов пройдена. Запрос к модели не выполнялся.");
                return 0;
            }
            catch (PlanException ex) { File.WriteAllText(file, ex.Message); return 2; }
            catch { File.WriteAllText(file, "Не удалось выполнить локальную проверку Codex."); return 1; }
        }
    }
}



