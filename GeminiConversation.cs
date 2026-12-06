using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace BigButton
{
    sealed partial class MainWindow
    {
        static readonly string GeminiPath = Path.Combine(TechnicalLog.Folder, "gemini-key.dpapi");
        static readonly HttpClient GeminiHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) };
        const string GeminiModel = "gemini-3.5-flash-lite";
        bool GeminiConfigured { get { return File.Exists(GeminiPath); } }

        void ConfigureGemini()
        {
            DisarmWakeWord();
            EndConversation();
            StopMcp();
            var panel = new StackPanel { Margin = new Thickness(18) };
            var dialog = new Window { Owner = this, Title = "Гоша — Gemini", Width = 600, SizeToContent = SizeToContent.Height, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            panel.Children.Add(new TextBlock { Text = "Используйте ключ проекта с тарифом Free Tier и без подключённого платного биллинга. Приложение не может самостоятельно проверить тариф. Текст разговора передаётся Google. Не сообщайте пароли и конфиденциальные данные.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,10) });
            var key = new PasswordBox();
            panel.Children.Add(key);
            var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var save = new Button { Content = "Сохранить ключ и выбрать Gemini", Margin = new Thickness(0,10,0,5) };
            save.Click += async (s,e) => {
                string value = key.Password.Trim().Trim('\uFEFF', '\u200B', '\u200E', '\u200F').Trim();
                if (value.Length >= 2 && ((value[0] == '"' && value[value.Length - 1] == '"') ||
                    (value[0] == '\'' && value[value.Length - 1] == '\'')))
                    value = value.Substring(1, value.Length - 2).Trim();
                if (value.Length == 0) { result.Text = "Поле ключа пустое. Скопируйте сам ключ в Google AI Studio."; return; }
                if (value.Length > 4096 || value.Any(c => c < 33 || c > 126))
                { result.Text = "Вставлен не один ключ. Скопируйте полный ключ без пробелов, названия проекта и других строк. Получено символов: " + value.Length; return; }
                save.IsEnabled = false;
                result.Text = "Проверяю ключ в Google...";
                byte[] plain = Encoding.UTF8.GetBytes(value);
                try {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models/" + GeminiModel))
                    {
                        request.Headers.Add("x-goog-api-key", value);
                        using (var response = await GeminiHttp.SendAsync(request))
                        {
                            if (!response.IsSuccessStatusCode)
                            {
                                result.Text = "Google не подтвердил доступ к модели. HTTP " + (int)response.StatusCode + ". Получено символов: " + value.Length;
                                return;
                            }
                        }
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(GeminiPath));
                    string temp = GeminiPath + ".tmp";
                    File.WriteAllBytes(temp, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
                    if (File.Exists(GeminiPath)) File.Replace(temp, GeminiPath, null); else File.Move(temp, GeminiPath);
                    key.Clear();
                    dialog.Close();
                    status.Text = "Gemini выбран. Нажмите красную кнопку.";
                } catch { result.Text = "Не удалось проверить или сохранить ключ. Проверьте подключение к интернету."; }
                finally { Array.Clear(plain,0,plain.Length); save.IsEnabled = true; }
            };
            panel.Children.Add(save);
            var remove = new Button { Content = "Удалить ключ Gemini и вернуться к ChatGPT" };
            remove.Click += (s,e) => { try { File.Delete(GeminiPath); key.Clear(); dialog.Close(); status.Text = "Выбран ChatGPT."; } catch { result.Text = "Не удалось удалить ключ."; } };
            panel.Children.Add(remove);
            panel.Children.Add(result);
            try { dialog.ShowDialog(); } finally { key.Clear(); }
        }

        async Task<string> GeminiConverseAsync(List<Dictionary<string, object>> history, CancellationToken token)
        {
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(GeminiPath), null, DataProtectionScope.CurrentUser);
            try
            {
                var serializer = new JavaScriptSerializer();
                var contents = history.Select(m => new {
                    role = Convert.ToString(m["role"]) == "assistant" ? "model" : "user",
                    parts = new[] { new { text = Convert.ToString(m["content"]) } }
                }).ToArray();
                var body = new {
                    system_instruction = new { parts = new[] { new { text = "Тебя зовут Гоша. Говори по-русски, в мужском роде, коротко и понятно пожилому человеку. Не утверждай, что управляешь компьютером: этот тест поддерживает только разговор." } } },
                    contents = contents,
                    generationConfig = new { maxOutputTokens = 512 }
                };
                using (var request = new HttpRequestMessage(HttpMethod.Post, "https://generativelanguage.googleapis.com/v1beta/models/" + GeminiModel + ":generateContent"))
                {
                    request.Headers.Add("x-goog-api-key", Encoding.UTF8.GetString(plain));
                    request.Content = new StringContent(serializer.Serialize(body), Encoding.UTF8, "application/json");
                    using (var response = await GeminiHttp.SendAsync(request, token))
                    {
                        int code = (int)response.StatusCode;
                        if (code == 429) throw new PlanException("Лимит Gemini исчерпан. Попробуйте позже.");
                        if (code == 401 || code == 403) throw new PlanException("Gemini отклонил ключ или доступ.");
                        if (code == 404) throw new PlanException("Gemini: модель " + GeminiModel + " недоступна для этого ключа. HTTP 404.");
                        if (!response.IsSuccessStatusCode) throw new PlanException("Gemini отклонил запрос. HTTP " + code);
                        var data = serializer.Deserialize<Dictionary<string, object>>(await response.Content.ReadAsStringAsync());
                        object candidates;
                        if (!data.TryGetValue("candidates", out candidates)) throw new PlanException("Gemini не вернул ответ.");
                        var candidate = ((System.Collections.IEnumerable)candidates).OfType<Dictionary<string, object>>().FirstOrDefault();
                        if (candidate == null || !candidate.ContainsKey("content")) throw new PlanException("Gemini не вернул текст.");
                        var content = (Dictionary<string, object>)candidate["content"];
                        var answer = new StringBuilder();
                        foreach (var part in ((System.Collections.IEnumerable)content["parts"]).OfType<Dictionary<string, object>>())
                        {
                            object text, thought;
                            if (part.TryGetValue("thought", out thought) && Object.Equals(thought, true)) continue;
                            if (part.TryGetValue("text", out text)) answer.Append(Convert.ToString(text));
                        }
                        if (answer.Length == 0) throw new PlanException("Gemini не вернул текст.");
                        return answer.ToString().Trim();
                    }
                }
            }
            finally { Array.Clear(plain,0,plain.Length); }
        }
    }
}
