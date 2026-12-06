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
        void ResetGeminiDesktop() { geminiDesktop = null; geminiCurrentTool = null; geminiFrame = null; }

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
            "windows_read_volume", "windows_set_volume", "windows_windows", "windows_inspect",
            "windows_invoke", "windows_set_text", "windows_scroll", "windows_hint",
            "windows_apps", "windows_launch", "windows_open_https"
        };

        object[] GeminiDeclarations(JavaScriptSerializer serializer)
        {
            return WindowsTools.Specs().Select(s => serializer.Deserialize<Dictionary<string, object>>(serializer.Serialize(s)))
                .Where(s => GeminiDesktopNames.Contains((string)s["name"]))
                .Select(s => {
                    var schema = (Dictionary<string, object>)s["inputSchema"];
                    schema.Remove("additionalProperties");
                    return (object)new { name = s["name"], description = s["description"], parametersJsonSchema = schema };
                }).Concat(new object[] {
                    new { name = "desktop_look", description = "Capture the actual foreground window image for the current task. Returns a frame ID and image. Look again before every visual action.", parametersJsonSchema = new { type = "object", properties = new Dictionary<string, object>() } },
                    VisualSpec("desktop_point", "Show an arrow at any visible text, word, paragraph, image or control on the last screenshot. No accessibility control ID is needed. Coordinates are normalized to 0..1000 from top-left to bottom-right of the screenshot, not the entire desktop. Use for teaching; never click when asked to show."),
                    VisualSpec("desktop_click", "Request a real left mouse click at a safe navigation button on the latest screenshot, normalized 0..1000. Unknown or unsafe controls are refused; offer a visual hint. Capture a fresh screenshot and verify after clicking.")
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
            if (name == "desktop_point" || name == "desktop_click")
            {
                object f, x, y;
                if (geminiFrame == null || args.Count != 3 || !args.TryGetValue("frame", out f) ||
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
                    return GeminiVision.Click(geminiFrame, (int)x, (int)y, token);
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
            try { return geminiDesktop.Execute(name, args, token); }
            finally { geminiCurrentTool = null; }
        }
    }
}
