using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;

namespace BigButton
{
    sealed partial class MainWindow
    {
        WindowsTools geminiDesktop;
        GeminiVision.Frame geminiFrame;
        string geminiCurrentTool;
        bool geminiOutcomeConfirmed;
        readonly Dictionary<string, DateTime> recentGeminiUrls = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        void ResetGeminiDesktop() { geminiDesktop = null; geminiCurrentTool = null; geminiFrame = null; geminiOutcomeConfirmed = false; }

        bool ConfirmGeminiDesktop(string question)
        {
            // Voice session authorizes routine desktop navigation. Never turn
            // an unknown click or write into an unrestricted permission.
            return conversation != null && conversationBusy &&
                (geminiCurrentTool == "windows_launch" ||
                 geminiCurrentTool == "windows_open_https" ||
                 geminiCurrentTool == "windows_inspect");
        }
        static readonly string[] GeminiDesktopNames = {
            "windows_read_volume", "windows_set_volume", "windows_windows", "windows_inspect", "windows_window_action",
            "windows_invoke", "windows_set_text", "windows_scroll", "windows_hint",
            "windows_apps", "windows_launch", "windows_open_https"
        };

        object[] GeminiDeclarations(JavaScriptSerializer serializer)
        {
            return WindowsTools.Specs().Concat(new[] { WindowsTools.WindowActionSpec() }).Select(s => serializer.Deserialize<Dictionary<string, object>>(serializer.Serialize(s)))
                .Where(s => GeminiDesktopNames.Contains((string)s["name"]))
                .Select(s => {
                    var schema = (Dictionary<string, object>)s["inputSchema"];
                    schema.Remove("additionalProperties");
                    return (object)new { name = s["name"], description = s["description"], parametersJsonSchema = schema };
                }).Concat(new object[] {
                    new { name = "desktop_confirm_result", description = "Assess whether the user's entire requested outcome is visibly achieved using the latest observation and Windows state. A screenshot or requested=true alone is insufficient. Supply concrete observed evidence and achieved=false if uncertain. Call before reporting completion.", parametersJsonSchema = new { type = "object", properties = new { frame = new { type = "string" }, achieved = new { type = "boolean" }, evidence = new { type = "string" } }, required = new[] { "frame", "achieved", "evidence" } } },
                    new { name = "camera_open", description = "Open the camera preview window only when Toma explicitly asks to use the camera or show a physical object. After opening, wait for her next spoken request before looking at the preview. Never start recording.", parametersJsonSchema = new { type = "object", properties = new Dictionary<string, object>() } },
                    new { name = "camera_close", description = "Close the camera preview window when Toma asks to finish using the camera. Does not close other windows.", parametersJsonSchema = new { type = "object", properties = new Dictionary<string, object>() } },
                    new { name = "desktop_look", description = "Capture the actual foreground window image for the current task. Returns a frame ID and image. Look again before every visual action.", parametersJsonSchema = new { type = "object", properties = new Dictionary<string, object>() } },
                    VisualSpec("desktop_point", "Show an arrow at any visible text, word, paragraph, image or control on the last screenshot. No accessibility control ID is needed. Coordinates are normalized to 0..1000 from top-left to bottom-right of the screenshot, not the entire desktop. Use for teaching; never click when asked to show."),
                    VisualSpec("desktop_click", "Request a real left mouse click at a safe navigation button on the latest screenshot, normalized 0..1000. Use for ordinary visible controls, including links, thumbnails and unnamed buttons. Never click protected, destructive or payment actions. Capture a fresh screenshot and verify after clicking."),
                    VisualSpec("desktop_double_click", "Double-click an ordinary target on the latest screenshot, for example to select a word. Capture again afterwards."),
                    VisualSpec("desktop_right_click", "Open the context menu of an ordinary visible object. Inspect the result before selecting a menu item."),
                    new { name = "desktop_drag", description = "Hold the left mouse button while dragging between two points in the same window and always release it. Use for text selection or ordinary drag and drop. Verify with a new screenshot.", parametersJsonSchema = new { type = "object", properties = new {
                        frame = new { type = "string" }, x = new { type = "integer", minimum = 0, maximum = 1000 }, y = new { type = "integer", minimum = 0, maximum = 1000 },
                        endX = new { type = "integer", minimum = 0, maximum = 1000 }, endY = new { type = "integer", minimum = 0, maximum = 1000 } }, required = new[] { "frame", "x", "y", "endX", "endY" } } },
                    VisualSpec("desktop_move", "Move the physical mouse pointer to a point on the fresh screenshot, without clicking."),
                    new { name = "desktop_scroll", description = "Move to the visible point and scroll the physical mouse wheel. Negative steps scroll down or left, positive scroll up or right. Use horizontal=true for the horizontal wheel. Capture a fresh screenshot afterwards.", parametersJsonSchema = new { type = "object", properties = new {
                        frame = new { type = "string" }, x = new { type = "integer", minimum = 0, maximum = 1000 }, y = new { type = "integer", minimum = 0, maximum = 1000 }, steps = new { type = "integer", minimum = -3, maximum = 3 }, horizontal = new { type = "boolean" } }, required = new[] { "frame", "x", "y", "steps" } } },
                    new { name = "desktop_key", description = "Press an ordinary key or chord in the active window. Supports letters A–Z, digits, F1–F12 subject to window context, TAB, ESC, BACKSPACE, INSERT, arrows, HOME, END, PAGEUP, PAGEDOWN, SPACE and ENTER. Combine CTRL and SHIFT for editing or tab navigation. Use ALT+TAB for switching applications, ALT+LEFT/RIGHT for browser history, CTRL+W or CTRL+F4 to close a requested tab or document, ALT+F4 for an ordinary window. Prefer windows_window_action for whole windows. Stop at unsaved-document prompts and ask the user what to do. Verify afterwards. Never use keys for protected or destructive operations.", parametersJsonSchema = new { type = "object", properties = new {
                        frame = new { type = "string" }, key = new { type = "string" } }, required = new[] { "frame", "key" } } },
                    new { name = "desktop_type", description = "Enter public, nonconfidential text into the currently focused editable field, without submitting. Requires fresh screenshot.", parametersJsonSchema = new { type = "object", properties = new {
                        frame = new { type = "string" }, text = new { type = "string" } }, required = new[] { "frame", "text" } } }
                }).ToArray();
        }

        static object VisualSpec(string name, string description)
        {
            return new { name = name, description = description, parametersJsonSchema = new {
                type = "object", properties = new { frame = new { type = "string" },
                    x = new { type = "integer", minimum = 0, maximum = 1000 },
                    y = new { type = "integer", minimum = 0, maximum = 1000 } },
                required = new[] { "frame", "x", "y" }
            } };
        }

        ToolResult ExecuteGeminiDesktop(string name, Dictionary<string, object> args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (conversation == null || !conversationBusy)
                return new ToolResult(false, new { reason = "Голосовая задача не активна." });
            if (name == "desktop_confirm_result")
            {
                object id, achieved, evidence;
                if (geminiFrame == null || !GeminiVision.Current(geminiFrame) ||
                    !args.TryGetValue("frame", out id) || !Equals(id, geminiFrame.Id) ||
                    !args.TryGetValue("achieved", out achieved) || !(achieved is bool) ||
                    !args.TryGetValue("evidence", out evidence) || !(evidence is string) || String.IsNullOrWhiteSpace((string)evidence))
                    return new ToolResult(false, new { reason = "Нужны актуальное наблюдение и конкретные признаки результата." });
                geminiOutcomeConfirmed = (bool)achieved;
                GoshaDiagnostics.Write("task_state", new { state = geminiOutcomeConfirmed ? "result_confirmed_by_model" : "not_completed" });
                return new ToolResult(true, new { confirmed = geminiOutcomeConfirmed });
            }
            geminiOutcomeConfirmed = false;
            if (name == "camera_open" || name == "camera_close")
            {
                if (args.Count != 0) return new ToolResult(false, new { reason = "Камера не принимает параметров." });
                geminiFrame = null;
                CloseHint();
                return name == "camera_open" ? GeminiVision.OpenCamera(token) : GeminiVision.CloseCamera(token);
            }
            if (name == "desktop_key" || name == "desktop_type")
            {
                object f, value;
                if (geminiFrame == null || args.Count != 2 || !args.TryGetValue("frame", out f) ||
                    !String.Equals(f as string, geminiFrame.Id, StringComparison.Ordinal) ||
                    !args.TryGetValue(name == "desktop_key" ? "key" : "text", out value) || !(value is string))
                    return new ToolResult(false, new { reason = "Получите свежий снимок и передайте его ID и нужное значение." });
                try
                {
                    CloseHint();
                    return name == "desktop_key" ? GeminiVision.PressKey(geminiFrame, (string)value, token) :
                        GeminiVision.TypeText(geminiFrame, (string)value, token);
                }
                catch (OperationCanceledException) { throw; }
                catch { return new ToolResult(false, new { reason = "Ввод не выполнен." }); }
                finally { geminiFrame = null; }
            }
            if (name == "desktop_point" || name == "desktop_click" || name == "desktop_double_click" || name == "desktop_move" || name == "desktop_scroll" || name == "desktop_drag" || name == "desktop_right_click")
            {
                object f, x, y;
                if (geminiFrame == null || args.Count != (name == "desktop_drag" ? 5 : name == "desktop_scroll" ? (args.ContainsKey("horizontal") ? 5 : 4) : 3) || !args.TryGetValue("frame", out f) ||
                    !args.TryGetValue("x", out x) || !args.TryGetValue("y", out y) ||
                    !String.Equals(f as string, geminiFrame.Id, StringComparison.Ordinal) || !(x is int) || !(y is int))
                    return new ToolResult(false, new { reason = "Сначала получите свежий снимок и укажите его ID и координаты." });
                try
                {
                    if (name == "desktop_point")
                    {
                        ShowHint(GeminiVision.Hint(geminiFrame, (int)x, (int)y));
                        return new ToolResult(true, new { shown = true, x = x, y = y });
                    }
                    CloseHint();
                    if (name == "desktop_move") return GeminiVision.MoveOrScroll(geminiFrame, (int)x, (int)y, 0, token);
                    if (name == "desktop_drag")
                    {
                        object endX, endY;
                        if (!args.TryGetValue("endX", out endX) || !args.TryGetValue("endY", out endY) || !(endX is int) || !(endY is int))
                            return new ToolResult(false, new { reason = "Укажите конечные координаты перетаскивания." });
                        return GeminiVision.Drag(geminiFrame, (int)x, (int)y, (int)endX, (int)endY, token);
                    }
                    if (name == "desktop_scroll")
                    {
                        object steps;
                        if (!args.TryGetValue("steps", out steps) || !(steps is int) || (int)steps == 0)
                            return new ToolResult(false, new { reason = "Укажите ненулевое число шагов прокрутки от -3 до 3." });
                        object horizontal;
                        if (args.TryGetValue("horizontal", out horizontal) && !(horizontal is bool))
                            return new ToolResult(false, new { reason = "Укажите горизонтальную прокрутку как логическое значение." });
                        return GeminiVision.MoveOrScroll(geminiFrame, (int)x, (int)y, (int)steps, token, horizontal is bool && (bool)horizontal);
                    }
                    return GeminiVision.Click(geminiFrame, (int)x, (int)y, token, name == "desktop_double_click" ? 2 : 1, name == "desktop_right_click");
                }
                catch (OperationCanceledException) { throw; }
                catch (InvalidOperationException ex) { return new ToolResult(false, new { reason = ex.Message }); }
                catch { return new ToolResult(false, new { reason = "Не удалось выполнить действие по изображению." }); }
                finally { geminiFrame = null; }
            }
            if (!GeminiDesktopNames.Contains(name)) return new ToolResult(false, new { reason = "Инструмент недоступен." });
            if (name != "windows_read_volume" && name != "windows_windows" && name != "windows_apps") geminiFrame = null;
            if (geminiDesktop == null) geminiDesktop = new WindowsTools(ConfirmGeminiDesktop, ShowHint, true);
            geminiCurrentTool = name;
            try
            {
                if (name == "windows_window_action")
                {
                    CloseHint();
                    return geminiDesktop.WindowAction(args, token);
                }
                if (name == "windows_open_https")
                {
                    object value;
                    Uri url;
                    if (!args.TryGetValue("url", out value) || !(value is string) || !WindowsTools.IsPublicUrl((string)value, out url))
                        return new ToolResult(false, new { reason = "Нужен обычный общедоступный адрес сайта." });
                    var now = DateTime.UtcNow;
                    foreach (var old in recentGeminiUrls.Where(p => (now - p.Value).TotalMinutes > 2).Select(p => p.Key).ToArray())
                        recentGeminiUrls.Remove(old);
                    if (recentGeminiUrls.ContainsKey(url.AbsoluteUri))
                        return new ToolResult(false, new { reason = "Этот адрес недавно уже открывался. Не создавайте ещё одну вкладку. Проверьте уже открытое окно.", duplicate = true });
                    var opened = geminiDesktop.Execute(name, args, token);
                    if (opened.Success) recentGeminiUrls[url.AbsoluteUri] = now;
                    return opened;
                }
                return geminiDesktop.Execute(name, args, token);
            }
            finally { geminiCurrentTool = null; }
        }
    }
}
