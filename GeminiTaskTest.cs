using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;

namespace BigButton
{
    sealed partial class MainWindow
    {
        // Explicit diagnostic entry point. Uses the production model/tool loop,
        // never a scripted sequence of actions for a particular user task.
        internal async void RunGeminiTaskTest(string requestPath, string resultPath)
        {
            int exit = 1;
            try
            {
                if (!GeminiConfigured) throw new InvalidOperationException("Gemini is not configured.");
                string request = File.ReadAllText(requestPath);
                conversation = new CancellationTokenSource();
                conversationBusy = true;
                WindowState = WindowState.Minimized;
                string answer = await GeminiConverseAsync(new List<Dictionary<string, object>> {
                    new Dictionary<string, object> { { "role", "user" }, { "content", request } }
                }, conversation.Token);
                File.WriteAllText(resultPath, answer);
                if (geminiLastObservedFrame != null)
                    File.WriteAllBytes(resultPath + ".jpg", Convert.FromBase64String(geminiLastObservedFrame.Base64));
                // Exit zero means an answer was received, not task success.
                exit = 0;
            }
            catch (Exception ex) { File.WriteAllText(resultPath, ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                conversationBusy = false;
                EndConversation();
                Application.Current.Shutdown(exit);
            }
        }
    }
}
