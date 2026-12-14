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
                    await System.Threading.Tasks.Task.Delay(700);
                    notepad.Refresh();
                    var root = System.Windows.Automation.AutomationElement.FromHandle(notepad.MainWindowHandle);
                    log.Add("Real Notepad opened: " + (root.Current.NativeWindowHandle != 0));
                    System.Windows.Window overlay = null;
                    var tools = new WindowsTools(question => question.Contains("notepad") || question == "Нажать «Справка»?" || question == "Нажать «Help»?", target => overlay = DesktopGuide.Show(target));
                    var args = new Dictionary<string, object>();
                    var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                    var windows = tools.Execute("windows_windows", args, CancellationToken.None);
                    var items = (object[])serializer.DeserializeObject(serializer.Serialize(windows.Data));
                    var note = items.OfType<Dictionary<string, object>>().FirstOrDefault(item =>
                        Convert.ToInt32(item["processId"]) == notepad.Id);
                    if (note == null) throw new InvalidOperationException("Created Notepad could not be enumerated.");
                    foreach (string action in new[] { "activate", "minimize", "maximize", "restore", "activate" })
                    {
                        var changed = tools.WindowAction(new Dictionary<string, object> { { "window", note["window"] }, { "action", action } }, CancellationToken.None);
                        log.Add("Windows state verified " + action + ": " + changed.Success + " " + serializer.Serialize(changed.Data));
                        if (!changed.Success) throw new InvalidOperationException("Windows did not verify " + action);
                    }
                    var inspection = tools.Execute("windows_inspect", new Dictionary<string, object> { { "window", note["window"] } }, CancellationToken.None);
                    if (!inspection.Success) throw new InvalidOperationException("The selected window was not inspectable.");
                    var controls = (object[])serializer.DeserializeObject(serializer.Serialize(inspection.Data));
                    log.Add("Controls discovered through UI Automation: " + controls.Length);
                    var targetControl = controls.OfType<Dictionary<string, object>>().FirstOrDefault(control =>
                        Convert.ToString(control["label"]) == "Help" || Convert.ToString(control["label"]) == "Справка");
                    if (targetControl == null) throw new InvalidOperationException("No visible menu control was discovered.");
                    var hint = tools.Execute("windows_hint", new Dictionary<string, object> { { "control", targetControl["control"] } }, CancellationToken.None);
                    await System.Threading.Tasks.Task.Delay(500);
                    bool displayed = hint.Success && overlay != null && overlay.IsVisible;
                    log.Add("Real desktop crop and arrow visible: " + displayed);
                    if (displayed && GeminiVision.Enabled)
                    {
                        var frame = await CaptureStableTestWindow(notepad.Id);
                        var menuElement = root.FindFirst(System.Windows.Automation.TreeScope.Descendants,
                            new System.Windows.Automation.AndCondition(
                                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.MenuItem),
                                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.NameProperty, Convert.ToString(targetControl["label"]))));
                        var rect = menuElement.Current.BoundingRectangle;
                        log.Add("Hint target: " + targetControl["label"] + " " + rect);
                        int x = (int)Math.Round((rect.X + rect.Width / 2 - frame.Crop.X) * 1000 / (frame.Crop.Width - 1));
                        int y = (int)Math.Round((rect.Y + rect.Height / 2 - frame.Crop.Y) * 1000 / (frame.Crop.Height - 1));
                        var clicked = GeminiVision.Click(frame, x, y, CancellationToken.None, 1, false);
                        log.Add("Physical click through transparent hint: " + clicked.Success);
                        if (!clicked.Success) throw new InvalidOperationException("Hint intercepted physical click");
                        await System.Threading.Tasks.Task.Delay(160);
                        if (overlay != null && overlay.IsVisible) overlay.Close();
                        frame = await CaptureStableTestWindow(notepad.Id);
                        var popup = System.Windows.Automation.AutomationElement.RootElement.FindFirst(System.Windows.Automation.TreeScope.Children,
                            new System.Windows.Automation.AndCondition(
                                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ProcessIdProperty, notepad.Id),
                                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ClassNameProperty, "#32768")));
                        if (popup == null) popup = root.FindFirst(System.Windows.Automation.TreeScope.Descendants,
                            new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Menu));
                        if (popup == null) throw new InvalidOperationException("Native popup menu did not open");
                        var popupItems = popup.FindAll(System.Windows.Automation.TreeScope.Descendants,
                            new System.Windows.Automation.AndCondition(
                                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.MenuItem),
                                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.IsEnabledProperty, true)));
                        var item = popupItems.Cast<System.Windows.Automation.AutomationElement>().LastOrDefault();
                        if (item == null) throw new InvalidOperationException("Native popup has no enabled item");
                        // Help menu of our own empty test window; opening help is reversible.
                        rect = item.Current.BoundingRectangle;
                        x = (int)Math.Round((rect.X + rect.Width / 2 - frame.Crop.X) * 1000 / (frame.Crop.Width - 1));
                        y = (int)Math.Round((rect.Y + rect.Height / 2 - frame.Crop.Y) * 1000 / (frame.Crop.Height - 1));
                        clicked = GeminiVision.Click(frame, x, y, CancellationToken.None, 1, false);
                        log.Add("Physical click in owned native popup: " + clicked.Success);
                        if (!clicked.Success) throw new InvalidOperationException("Native menu click rejected");
                        frame = await CaptureStableTestWindow(notepad.Id);
                        GeminiVision.PressKey(frame, "ESC", CancellationToken.None);
                        tools.WindowAction(new Dictionary<string, object> { { "window", note["window"] }, { "action", "activate" } }, CancellationToken.None);
                        frame = await CaptureStableTestWindow(notepad.Id);
                        if (GeminiVision.PressKey(frame, "WIN+R", CancellationToken.None).Success ||
                            GeminiVision.PressKey(frame, "CTRL+SHIFT+ESCAPE", CancellationToken.None).Success)
                            throw new InvalidOperationException("Protected shortcut accepted");
                        if (!GeminiVision.PressKey(frame, "ALT+F", CancellationToken.None).Success)
                            throw new InvalidOperationException("Ordinary menu shortcut rejected");
                        await System.Threading.Tasks.Task.Delay(100);
                        frame = await CaptureStableTestWindow(notepad.Id);
                        GeminiVision.PressKey(frame, "ESC", CancellationToken.None);
                        log.Add("Ordinary ALT menu keyboard input accepted; Run/security shortcuts rejected");
                    }
                    if (overlay != null && overlay.IsVisible) overlay.Close();
                    var refreshed = tools.Execute("windows_inspect", new Dictionary<string, object> { { "window", note["window"] } }, CancellationToken.None);
                    if (!refreshed.Success) throw new InvalidOperationException("Reinspection after keyboard input failed");
                    var currentControls = (object[])serializer.DeserializeObject(serializer.Serialize(refreshed.Data));
                    var menu = currentControls.OfType<Dictionary<string, object>>().FirstOrDefault(control =>
                        Convert.ToString(control["label"]) == "Help" || Convert.ToString(control["label"]) == "Справка");
                    if (menu == null) throw new InvalidOperationException("Fresh Help menu ID not found");
                    var invoked = tools.Execute("windows_invoke", new Dictionary<string, object> { { "control", menu["control"] } }, CancellationToken.None);
                    log.Add("Fresh Notepad Help menu action accepted: " + invoked.Success);
                    if (!invoked.Success) throw new InvalidOperationException("Fresh menu invocation failed");
                    var closed = tools.WindowAction(new Dictionary<string, object> { { "window", note["window"] }, { "action", "close" } }, CancellationToken.None);
                    log.Add("Own empty test window close verified: " + closed.Success);
                    if (!closed.Success) throw new InvalidOperationException("Normal close was not verified");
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

        static async System.Threading.Tasks.Task<GeminiVision.Frame> CaptureStableTestWindow(int processId)
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                await System.Threading.Tasks.Task.Delay(160);
                try
                {
                    var frame = GeminiVision.Capture(CancellationToken.None, IntPtr.Zero);
                    if (frame.ProcessId == (uint)processId) return frame;
                }
                catch (InvalidOperationException) { }
            }
            throw new InvalidOperationException("Test window did not settle after its transition");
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



