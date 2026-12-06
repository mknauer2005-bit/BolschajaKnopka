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
        bool geminiTaskApproved;
        string geminiCurrentTool;
        void ResetGeminiDesktop() { geminiDesktop = null; geminiTaskApproved = false; geminiCurrentTool = null; }

        bool ConfirmGeminiDesktop(string question)
        {
            // Window disclosure and arbitrary button presses/text are separate boundaries.
            // A task grant covers routine opening of public sites and registered apps only.
            if (geminiTaskApproved && (geminiCurrentTool == "windows_launch" || geminiCurrentTool == "windows_open_https")) return true;
            return MessageBox.Show(this, question, "Гоша", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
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
                }).ToArray();
        }

        ToolResult ExecuteGeminiDesktop(string name, Dictionary<string, object> args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!GeminiDesktopNames.Contains(name)) return new ToolResult(false, new { reason = "Инструмент недоступен." });
            if (name == "windows_read_volume" || name == "windows_windows" || name == "windows_apps")
            {
                if (geminiDesktop == null) geminiDesktop = new WindowsTools(ConfirmGeminiDesktop, ShowHint, true);
                return geminiDesktop.Execute(name, args, token);
            }
            if (!geminiTaskApproved)
            {
                geminiTaskApproved = MessageBox.Show(this,
                    "Разрешить Гоше выполнять текущую просьбу: открывать общедоступные сайты и программы, менять громкость и показывать подсказки? Доступ к содержимому окна и потенциально опасные действия потребуют отдельного разрешения. Кнопка Стоп отменяет задачу.",
                    "Гоша — разрешение на задачу", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
                token.ThrowIfCancellationRequested();
                if (!geminiTaskApproved) return new ToolResult(false, new { reason = "Пользователь не разрешил задачу." });
            }
            if (geminiDesktop == null) geminiDesktop = new WindowsTools(ConfirmGeminiDesktop, ShowHint, true);
            geminiCurrentTool = name;
            try { return geminiDesktop.Execute(name, args, token); }
            finally { geminiCurrentTool = null; }
        }
    }
}
