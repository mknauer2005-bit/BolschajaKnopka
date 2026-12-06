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
                }).ToArray();
        }

        ToolResult ExecuteGeminiDesktop(string name, Dictionary<string, object> args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!GeminiDesktopNames.Contains(name)) return new ToolResult(false, new { reason = "Инструмент недоступен." });
            if (geminiDesktop == null)
                geminiDesktop = new WindowsTools(question => MessageBox.Show(this, question, "Гоша",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes, ShowHint);
            return geminiDesktop.Execute(name, args, token);
        }
    }
}
