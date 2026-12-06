using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace BigButton
{
    sealed partial class MainWindow
    {
        readonly ChatGptPlan plan = new ChatGptPlan();
        readonly PortableSpeech portable = new PortableSpeech();
        readonly LocalSpeech fallbackSpeech = new LocalSpeech();
        CancellationTokenSource taskSession;
        bool submitted;
        bool connecting;
        Window hint;

        CancellationTokenSource conversation;
        bool conversationBusy;
        bool wakeArmed;
        int wakeGeneration;

        async Task ArmWakeWord()
        {
            if (closing || wakeArmed || conversation != null || connectionOpening) return;
            if (!portable.Available) { status.Text = "Микрофон Гоши недоступен. Нажмите красную кнопку."; return; }
            int generation = ++wakeGeneration;
            wakeArmed = true;
            status.Text = "Скажите «Гоша» или нажмите красную кнопку. Микрофон включён локально.";
            try
            {
                await portable.StopAsync();
                if (!wakeArmed || generation != wakeGeneration || closing) return;
                await portable.StartAsync((words, confidence) => Dispatcher.BeginInvoke(new Action(async () =>
                {
                    if (!wakeArmed || generation != wakeGeneration || closing || confidence < .60f) return;
                    string phrase = (words ?? "").Trim().TrimEnd('.', '!', '?', ',').Trim();
                    if (!String.Equals(phrase, "гоша", StringComparison.OrdinalIgnoreCase)) return;
                    DisarmWakeWord();
                    await OpenChat();
                })), () => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (wakeArmed && generation == wakeGeneration) { DisarmWakeWord(); status.Text = "Микрофон недоступен."; }
                })));
            }
            catch { if (generation == wakeGeneration) { DisarmWakeWord(); status.Text = "Не удалось включить ожидание имени Гоша."; } }
        }

        void DisarmWakeWord()
        {
            if (!wakeArmed) return;
            wakeArmed = false;
            wakeGeneration++;
            portable.Stop();
        }
        readonly List<Dictionary<string, object>> conversationHistory = new List<Dictionary<string, object>>();

        CancellationTokenSource conversationTurn;
        System.Windows.Threading.DispatcherTimer conversationTimer;
        string pendingSpeech = "";
        DateTime lastSpeech;
        bool conversationSpeaking;
        bool pendingUncertain;
        static readonly string[] GoshaGreetings = {
            "Привет, Тома! Я тебя слушаю.",
            "Здравствуй, Тома! Я на связи.",
            "Тома, привет! Рассказывай, что у тебя.",
            "Рад тебя слышать, Тома!",
            "Привет, Тома! Я рядом.",
            "Тома, добрый день! Слушаю тебя."
        };
        readonly Random greetingRandom = new Random();
        int lastGreeting = -1;
        string NextGreeting()
        {
            int index;
            do { index = greetingRandom.Next(GoshaGreetings.Length); } while (index == lastGreeting);
            lastGreeting = index;
            return GoshaGreetings[index];
        }
        DateTime echoUntil = DateTime.MinValue;
        string lastSpoken = "";
        static string EchoNormalize(string value) { return System.Text.RegularExpressions.Regex.Replace((value ?? "").ToLowerInvariant().Replace('ё','е'), @"[^\p{L}\p{N}]+", " ").Trim(); }
        bool IsSpeechEcho(string words)
        {
            if (DateTime.UtcNow > echoUntil && !conversationSpeaking) return false;
            string phrase = EchoNormalize(words), spoken = EchoNormalize(lastSpoken);
            if (phrase.Length < 3 || spoken.Length == 0) return false;
            if (spoken.Contains(phrase)) return true;
            var expected = new HashSet<string>(spoken.Split(' '));
            var actual = phrase.Split(' ');
            int matched = 0, count = 0;
            foreach (string word in actual) if (word.Length >= 3) { count++; if (expected.Contains(word)) matched++; }
            return count >= 2 && matched >= Math.Ceiling(count * .60);
        }

        async Task BeginConversation()
        {
            if (conversation != null) return;
            if (!GeminiConfigured && !plan.Connected)
            {
                status.Text = "Подключите Gemini или ChatGPT в настройках владельца.";
                await SpeakAsync(status.Text, CancellationToken.None);
                return;
            }
            if (!portable.Available && !fallbackSpeech.HasVoice)
            {
                status.Text = "Локальные голосовые компоненты недоступны.";
                return;
            }
            conversationHistory.Clear();
            lastDesktopDraft = ""; lastDesktopDraftStatus = "";
            GoshaDiagnostics.Write("conversation_start", new { provider = GeminiConfigured ? "Gemini" : "ChatGPT", vision = GeminiVision.Enabled });
            var session = new CancellationTokenSource();
            conversation = session;
            conversationBusy = false;
            conversationSpeaking = false;
            pendingSpeech = "";
            lastSpoken = ""; echoUntil = DateTime.MinValue; pendingUncertain = false;
            try
            {
                await portable.StopAsync();
                if (conversation != session) return;
                await ListenConversation(session);
                if (conversation != session) return;
                conversationBusy = true;
                conversationSpeaking = true;
                var greeting = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                conversationTurn = greeting;
                try { await SpeakAsync(NextGreeting(), greeting.Token); }
                catch (OperationCanceledException) { }
                finally
                {
                    if (conversationTurn == greeting) conversationTurn = null;
                    greeting.Dispose();
                    if (conversation == session)
                    {
                        conversationSpeaking = false;
                        conversationBusy = false;
                        status.Text = "Я слушаю...";
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch { if (conversation == session) { EndConversation(); status.Text = "Не удалось запустить микрофон."; } }
        }

        async Task ListenConversation(CancellationTokenSource session)
        {
            if (conversation != session) return;
            status.Text = "Я слушаю...";
            Action<string, float> recognized = (words, confidence) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (conversation != session) return;
                bool echo = IsSpeechEcho(words);
                string recognizedCommand = EchoNormalize(words);
                bool stopCommand = recognizedCommand == "гоша стоп" || recognizedCommand == "гоша подожди" || recognizedCommand == "гоша остановись";
                bool accepted = confidence >= .60f && !echo && ((!conversationSpeaking && DateTime.UtcNow > echoUntil) || stopCommand);
                bool uncertain = confidence < .60f && !echo && !conversationSpeaking &&
                    !conversationBusy && DateTime.UtcNow > echoUntil && !String.IsNullOrWhiteSpace(words);
                GoshaDiagnostics.Write("recognition", new { text = words, confidence = confidence, speaking = conversationSpeaking, echo = echo, accepted = accepted, uncertain = uncertain });
                if (accepted) QueueConversationSpeech(session, words);
                else if (uncertain)
                {
                    pendingUncertain = true;
                    lastSpeech = DateTime.UtcNow;
                    status.Text = "Не всё расслышал. Продолжайте говорить.";
                }
            }));
            Action failed = () => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (conversation == session) { EndConversation(); status.Text = "Микрофон недоступен."; }
            }));
            Action activity = () => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (conversation == session && !conversationSpeaking && DateTime.UtcNow > echoUntil) lastSpeech = DateTime.UtcNow;
            }));
            if (portable.Available) await portable.StartAsync(recognized, failed, activity);
            else if (!fallbackSpeech.Start(recognized, failed)) { EndConversation(); status.Text = "Микрофон недоступен."; return; }
            if (conversation != session) return;
            conversationTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            conversationTimer.Tick += (s,e) =>
            {
                if (conversation != session || conversationBusy || (pendingSpeech.Length == 0 && !pendingUncertain)) return;
                if ((DateTime.UtcNow - lastSpeech).TotalMilliseconds < 2200) return;
                string phrase = pendingSpeech;
                bool uncertain = pendingUncertain;
                pendingSpeech = ""; pendingUncertain = false;
                if (uncertain) ClarifySpeech(session, phrase); else ConversationSpeech(session, phrase);
            };
            conversationTimer.Start();
        }

        async void ClarifySpeech(CancellationTokenSource session, string heard)
        {
            if (conversation != session || conversationBusy) return;
            conversationBusy = true;
            conversationSpeaking = true;
            var turn = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            conversationTurn = turn;
            try
            {
                string message = String.IsNullOrWhiteSpace(heard) ?
                    "Тома, я плохо расслышал. Повтори, пожалуйста." :
                    "Тома, я расслышал только часть фразы. Повтори просьбу целиком, пожалуйста.";
                GoshaDiagnostics.Write("speech_clarification", new { heard = heard, reason = "low_confidence" });
                status.Text = message;
                await SpeakAsync(message, turn.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { GoshaDiagnostics.Write("clarification_error", new { type = ex.GetType().Name }); }
            finally
            {
                if (conversationTurn == turn) conversationTurn = null;
                turn.Dispose();
                if (conversation == session)
                {
                    conversationSpeaking = false; conversationBusy = false;
                    lastSpeech = DateTime.UtcNow; status.Text = "Я слушаю...";
                }
            }
        }

        void QueueConversationSpeech(CancellationTokenSource session, string words)
        {
            string phrase = (words ?? "").Trim().TrimEnd('.', '!', '?', ',').Trim();
            if (phrase.Length < 2 || conversation != session) return;
            string command = phrase.ToLowerInvariant();
            if (command == "гоша стоп" || (!conversationSpeaking && (command == "стоп" || command == "остановись")))
            {
                EndConversation(); StopMcp(); CloseHint(); status.Text = "Разговор остановлен."; return;
            }
            if (command == "гоша подожди" || command == "гоша остановись" || (conversationSpeaking && command == "гоша"))
            {
                pendingSpeech = "";
                if (conversationTurn != null) conversationTurn.Cancel();
                status.Text = "Я слушаю...";
                return;
            }
            // With loudspeakers and no acoustic echo cancellation, do not interpret
            // the assistant's own voice as a new task. Explicit name/stop can interrupt.
            if (conversationSpeaking) return;
            if (DateTime.UtcNow < echoUntil) { GoshaDiagnostics.Write("recognition_guard", new { reason = "playback_tail", text = phrase }); return; }
            if (conversationBusy && conversationTurn != null) conversationTurn.Cancel();
            if (pendingSpeech.Length + phrase.Length > 4000) return;
            pendingSpeech = (pendingSpeech + " " + phrase).Trim();
            lastSpeech = DateTime.UtcNow;
            status.Text = "Я слушаю...\n" + pendingSpeech;
        }

        async void ConversationSpeech(CancellationTokenSource session, string phrase)
        {
            if (conversation != session || conversationBusy) return;
            conversationBusy = true;
            var turn = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            conversationTurn = turn;
            var token = turn.Token;
            try
            {
                GoshaDiagnostics.Write("user_turn", new { text = phrase, provider = GeminiConfigured ? "Gemini" : "ChatGPT" });
                status.Text = "Вы: " + phrase + "\nДумаю...";
                var request = new List<Dictionary<string, object>>(conversationHistory);
                request.Add(new Dictionary<string, object> { {"role", "user"}, {"content", phrase} });
                string answer = null;
                string failure = null;
                try { answer = GeminiConfigured ? await GeminiConverseAsync(request, token) : await plan.ConverseAsync(request, token); }
                catch (PlanException ex) { failure = ex.Message; }
                token.ThrowIfCancellationRequested();
                if (conversation != session) return;
                if (failure != null) { GoshaDiagnostics.Write("model_error", new { message = failure }); answer = failure; }
                GoshaDiagnostics.Write("assistant_turn", new { text = answer });
                conversationHistory.Add(request[request.Count - 1]);
                conversationHistory.Add(new Dictionary<string, object> { {"role", "assistant"}, {"content", answer} });
                while (conversationHistory.Count > 20) conversationHistory.RemoveRange(0, 2);
                status.Text = answer;
                conversationSpeaking = true;
                await SpeakAsync(answer, token);
            }
            catch (OperationCanceledException)
            {
                GoshaDiagnostics.Write("turn_cancelled", new { userCancelled = turn.IsCancellationRequested });
                if (conversation == session && !turn.IsCancellationRequested)
                    status.Text = "Время ответа истекло. Скажите, продолжать ли.";
            }
            catch (Exception ex)
            {
                GoshaDiagnostics.Write("turn_exception", new { type = ex.GetType().FullName, hresult = ex.HResult });
                if (conversation == session) status.Text = "Не удалось продолжить разговор. Попробуйте ещё раз.";
            }
            finally
            {
                if (conversationTurn == turn) conversationTurn = null;
                turn.Dispose();
                if (conversation == session)
                {
                    conversationSpeaking = false;
                    conversationBusy = false;
                    lastSpeech = DateTime.UtcNow;
                    if (pendingSpeech.Length > 0) status.Text = "Я слушаю...\n" + pendingSpeech;
                    else status.Text = "Я слушаю...";
                }
            }
        }

        void EndConversation()
        {
            var session = conversation;
            conversation = null;
            conversationBusy = false;
            conversationSpeaking = false;
            pendingSpeech = ""; pendingUncertain = false;
            if (conversationTimer != null) { conversationTimer.Stop(); conversationTimer = null; }
            if (conversationTurn != null) conversationTurn.Cancel();
            conversationHistory.Clear();
            if (session != null) { GoshaDiagnostics.Write("conversation_stop", new { stopped = true }); session.Cancel(); session.Dispose(); StopInput(); }
        }

        bool IsTaskActive { get { return taskSession != null; } }

        async void TaskButtonPressed()
        {
            if (IsTaskActive) { StopTask(); return; }
            if (connecting) return;
            if (!plan.Connected)
            {
                status.Text = "Владелец ещё не подключил подписку для задач.";
                return;
            }
            if (!CodexGuide.IsEnabled)
            {
                status.Text = "Владелец ещё не указал установленный Codex.";
                return;
            }
            var session = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            taskSession = session;
            var token = session.Token;
            token.Register(() => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (session == taskSession) FinishTask(session, "Время выполнения задачи вышло.");
            })));
            taskButton.Content = "Стоп";
            submitted = false;
            status.Text = "Проверяю возможность выполнить задачу.";
            try
            {
                await CodexGuide.CheckFeatures(token);
                status.Text = "Скажите, что нужно сделать.";
                await portable.StopAsync();
                await SpeakAsync(status.Text, token);
                if (session != taskSession || session.IsCancellationRequested) return;
                Action<string, float> recognized = (utterance, confidence) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (session == taskSession && confidence >= .60f) OnTaskSpeech(session, utterance);
                }));
                Action failed = () => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (session == taskSession && !submitted) ShowTaskText(session);
                }));
                if (portable.Available)
                {
                    try { await portable.StartAsync(recognized, failed); }
                    catch (OperationCanceledException) { throw; }
                    catch
                    { if (session == taskSession) ShowTaskText(session); }
                }
                else if (!fallbackSpeech.Start(recognized, failed)) ShowTaskText(session);
            }
            catch (PlanException)
            {
                TechnicalLog.Write("codex_action_preflight_blocked");
                FinishTask(session, "Не могу безопасно поручить эту задачу. Попросите владельца проверить настройки.");
            }
            catch (OperationCanceledException) { FinishTask(session, "Задача остановлена."); }
            catch { FinishTask(session, "Не получилось подготовить управляющего помощника."); }
        }

        void ShowTaskText(CancellationTokenSource session)
        {
            if (session != taskSession || submitted) return;
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock { Text = "Микрофон недоступен. Напишите одну задачу.", FontSize = 21 });
            var text = new TextBox { MaxLength = 800, TextWrapping = TextWrapping.Wrap, FontSize = 21, MinHeight = 75, Margin = new Thickness(0, 10, 0, 10) };
            panel.Children.Add(text);
            var button = new Button { Content = "Поручить", IsDefault = true, Padding = new Thickness(10) };
            panel.Children.Add(button);
            var dialog = new Window { Title = "Поручить задачу", Owner = this, Width = 530,
                SizeToContent = SizeToContent.Height, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            button.Click += (s, e) => { if (!String.IsNullOrWhiteSpace(text.Text)) { dialog.DialogResult = true; } };
            dialog.Loaded += (s, e) => text.Focus();
            if (dialog.ShowDialog() == true) OnTaskSpeech(session, text.Text);
            else FinishTask(session, "Задача отменена.");
        }

        async void OnTaskSpeech(CancellationTokenSource session, string words)
        {
            if (session != taskSession || session.IsCancellationRequested) return;
            string task = (words ?? "").Trim().TrimEnd('.', '!', '?').Trim();
            if (String.Equals(task, "Стоп", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(task, "Остановись", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(task, "Отмена", StringComparison.OrdinalIgnoreCase)) { StopTask(); return; }
            if (submitted || task.Length < 3) return;
            submitted = true;
            var token = session.Token;
            status.Text = "Выполняю задачу. Можно сказать «Стоп».";
            var tools = new WindowsTools(
                question => MessageBox.Show(this, question, "Большая кнопка", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes,
                ShowHint);
            string result;
            try
            {
                result = await Task.Run(() => CodexGuide.RunTaskAsync(plan, task,
                    (name, args, ct) => Dispatcher.InvokeAsync(() => tools.Execute(name, args, ct), System.Windows.Threading.DispatcherPriority.Normal, ct).Task,
                    token));
            }
            catch (PlanException ex) { result = ex.Message; }
            catch (OperationCanceledException) { result = "Задача остановлена."; }
            catch
            {
                TechnicalLog.Write("codex_action_failed");
                result = "Не получилось выполнить или проверить задачу.";
            }
            if (session != taskSession) return;
            StopInput();
            status.Text = result;
            try
            {
                await portable.StopAsync();
                await SpeakAsync(result, token);
            }
            catch (OperationCanceledException) { }
            catch { TechnicalLog.Write("voice_output_failed"); }
            FinishTask(session, result);
        }

        async Task SpeakAsync(string words, CancellationToken token)
        {
            GoshaDiagnostics.Write("speech_output", new { text = words });
            lastSpoken = words;
            portable.ResetRecognition();
            echoUntil = DateTime.UtcNow.AddSeconds(3);
            try
            {
            if (portable.HasVoice)
                await portable.SpeakAsync(words.Length <= 800 ? words : words.Substring(0, 800), token);
            else if (fallbackSpeech.HasVoice)
                await fallbackSpeech.SpeakToEndAsync(words, token);
            }
            finally
            {
                echoUntil = DateTime.UtcNow.AddMilliseconds(1000);
                portable.ResetRecognition();
                // Clear any decoder state accumulated during the speaker tail.
                awaitResetRecognition();
            }
        }

        async void awaitResetRecognition()
        {
            var session = conversation;
            if (session == null) return;
            DateTime boundary = echoUntil;
            await Task.Delay(1000);
            if (conversation == session && echoUntil == boundary && !conversationSpeaking)
                portable.ResetRecognition();
        }

        void StopInput()
        {
            portable.Stop();
            fallbackSpeech.Stop();
            fallbackSpeech.Quiet();
        }

        void FinishTask(CancellationTokenSource session, string message)
        {
            if (session != taskSession) return;
            CancelTask();
            if (!closing) status.Text = message;
        }

        void CancelTask()
        {
            var active = taskSession;
            taskSession = null;
            submitted = false;
            if (active != null) { active.Cancel(); active.Dispose(); }
            StopInput();
            taskButton.Content = "Поручить задачу";
        }

        void StopTask()
        {
            CancelTask();
            CloseHint();
            status.Text = "Задача остановлена.";
            TechnicalLog.Write("local_stop");
        }

        void ShowHint(DesktopGuide.Target target)
        {
            CloseHint();
            hint = DesktopGuide.Show(target);
            if (hint == null) throw new InvalidOperationException();
            hint.Closed += (s, e) => hint = null;
            TechnicalLog.Write("desktop_hint_shown");
        }

        void CloseHint()
        {
            if (hint != null) hint.Close();
        }

        async void ConnectTaskAccount()
        {
            if (connecting || IsTaskActive) return;
            if (MessageBox.Show(this, "Голосовой тест и отдельные управляющие задачи расходуют общий лимит Work и Codex. Подключить аккаунт?",
                "Подписка для задач", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            connecting = true;
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4)))
                    await plan.ConnectAsync(timeout.Token);
                status.Text = "Подписка для управляющих задач подключена.";
                TechnicalLog.Write("plan_connected_actions_only");
            }
            catch (PlanException ex) { status.Text = ex.Message; }
            catch { status.Text = "Не получилось подключить подписку для задач."; }
            finally { connecting = false; RestoreMain(); }
        }
    }
}



