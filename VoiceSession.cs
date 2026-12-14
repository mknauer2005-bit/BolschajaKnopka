using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace BigButton
{
    // Local, opt-in transcript archive. DPAPI binds each record to this Windows user.
    static class GoshaMemory
    {
        static readonly string Folder = System.IO.Path.Combine(TechnicalLog.Folder, "memory");
        static readonly string Flag = System.IO.Path.Combine(Folder, "enabled");
        static readonly string Archive = System.IO.Path.Combine(Folder, "history.dpapi");
        static readonly object Gate = new object();
        static readonly System.Web.Script.Serialization.JavaScriptSerializer Json = new System.Web.Script.Serialization.JavaScriptSerializer();
        static readonly System.Text.RegularExpressions.Regex Sensitive = new System.Text.RegularExpressions.Regex(
            @"(?i)password|passwort|api.?key|secret|парол|секрет|ключ доступа|AIza[A-Za-z0-9_-]{20,}|sk-[A-Za-z0-9_-]{16,}|\b\d{13,19}\b");
        public static bool Enabled { get { return System.IO.File.Exists(Flag); } }
        public static void SetEnabled(bool value)
        {
            lock (Gate) {
                if (value) { System.IO.Directory.CreateDirectory(Folder); System.IO.File.WriteAllText(Flag, "1"); }
                else System.IO.File.Delete(Flag);
            }
        }
        public static void Clear()
        {
            lock (Gate) System.IO.File.Delete(Archive);
        }
        public sealed class Entry
        {
            public string utc { get; set; }
            public string user { get; set; }
            public string assistant { get; set; }
        }
        public static void Save(string user, string answer)
        {
            if (!Enabled || String.IsNullOrWhiteSpace(user) || String.IsNullOrWhiteSpace(answer) ||
                Sensitive.IsMatch(user) || Sensitive.IsMatch(answer)) return;
            try {
                lock (Gate) {
                    if (!Enabled) return;
                    System.IO.Directory.CreateDirectory(Folder);
                    byte[] plain = System.Text.Encoding.UTF8.GetBytes(Json.Serialize(new Entry { utc = DateTime.UtcNow.ToString("o"), user = user, assistant = answer }));
                    try {
                        byte[] cipher = System.Security.Cryptography.ProtectedData.Protect(plain, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                        System.IO.File.AppendAllText(Archive, Convert.ToBase64String(cipher) + Environment.NewLine);
                    } finally { Array.Clear(plain,0,plain.Length); }
                }
            } catch { GoshaDiagnostics.Write("memory_error", new { operation = "save" }); }
        }
        static List<Entry> Read()
        {
            var entries = new List<Entry>();
            if (!Enabled) return entries;
            try {
                lock (Gate) {
                    if (!Enabled || !System.IO.File.Exists(Archive)) return entries;
                    foreach (string line in System.IO.File.ReadLines(Archive)) {
                        try {
                            byte[] plain = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(line), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                            try {
                                var entry = Json.Deserialize<Entry>(System.Text.Encoding.UTF8.GetString(plain));
                                if (entry != null && !String.IsNullOrEmpty(entry.user) && !String.IsNullOrEmpty(entry.assistant)) entries.Add(entry);
                            } finally { Array.Clear(plain,0,plain.Length); }
                        } catch { /* An incomplete record must not block other records. */ }
                    }
                }
            } catch { GoshaDiagnostics.Write("memory_error", new { operation = "read" }); }
            return entries;
        }
        static string Limit(string text, int length) { return text.Length <= length ? text : text.Substring(0,length); }
        public static List<Dictionary<string, object>> Recent()
        {
            var result = new List<Dictionary<string, object>>();
            var entries = Read();
            for (int i = Math.Max(0,entries.Count - 10); i < entries.Count; i++) {
                result.Add(new Dictionary<string, object> { {"role","user"}, {"content",Limit(entries[i].user,4000)} });
                result.Add(new Dictionary<string, object> { {"role","assistant"}, {"content",Limit(entries[i].assistant,4000)} });
            }
            return result;
        }
        static HashSet<string> Words(string value)
        {
            var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(value ?? "", @"[\p{L}\p{N}]{4,}"))
                words.Add(m.Value);
            return words;
        }
        public static string Recall(string query)
        {
            if (!Enabled || Sensitive.IsMatch(query ?? "")) return "";
            var wanted = Words(query);
            if (wanted.Count == 0) return "";
            var entries = Read();
            var matches = new List<KeyValuePair<int,Entry>>();
            for (int i = 0; i < Math.Max(0,entries.Count - 10); i++) {
                var words = Words(entries[i].user + " " + entries[i].assistant);
                words.IntersectWith(wanted);
                if (words.Count > 0) matches.Add(new KeyValuePair<int,Entry>(words.Count,entries[i]));
            }
            matches.Sort((a,b) => b.Key.CompareTo(a.Key));
            var result = new System.Text.StringBuilder();
            for (int i=0; i<Math.Min(5,matches.Count); i++) {
                var e=matches[i].Value;
                result.AppendLine(e.utc + " Пользователь: " + Limit(e.user,1500));
                result.AppendLine("Гоша: " + Limit(e.assistant,1500));
            }
            return result.ToString();
        }
    }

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
            if (closing || wakeArmed || conversation != null || connectionOpening || IsTaskActive) return;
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
                    if (wakeArmed && generation == wakeGeneration && !closing)
                        GoshaDiagnostics.Write("wake_recognition", new { text = words, confidence = confidence });
                    if (!wakeArmed || generation != wakeGeneration || closing || confidence < .45f) return;
                    string phrase = (words ?? "").Trim().TrimEnd('.', '!', '?', ',').Trim();
                    if (!System.Text.RegularExpressions.Regex.IsMatch(phrase, @"^(?:эй\s+|слушай\s+)?гоша[!,.?]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return;
                    GoshaDiagnostics.Write("wake_detected", new { local = true, confidence = confidence });
                    DisarmWakeWord();
                    if (hiddenForToma) RestoreMain();
                    await OpenChat();
                })), () => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (wakeArmed && generation == wakeGeneration) { DisarmWakeWord(); status.Text = "Микрофон недоступен."; }
                })));
                if (wakeArmed && generation == wakeGeneration)
                    GoshaDiagnostics.Write("wake_armed", new { localMicrophone = true, version = BuildInfo.Identity });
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
        const string InterruptGrammar = "[\"гоша стоп\",\"гоша подожди\",\"гоша остановись\",\"стоп\",\"остановись\",\"[unk]\"]";
        bool pendingUncertain;
        WhisperSpeech whisper;
        SpeechEndpoint speechEndpoint;
        SpeechEngine conversationEngine;
        long playbackUntilTicks;
        int playbackEpoch;
        int whisperBusy;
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
        bool historyNoticeSpoken;
        string NextGreeting()
        {
            int index;
            do { index = greetingRandom.Next(GoshaGreetings.Length); } while (index == lastGreeting);
            lastGreeting = index;
            string greeting = GoshaGreetings[index];
            if (GoshaDiagnostics.Enabled && !historyNoticeSpoken)
            {
                historyNoticeSpoken = true;
                greeting += " История наших разговоров и действий сохраняется на этом компьютере, чтобы владелец мог обслуживать помощника.";
            }
            return greeting;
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
            if (GeminiConfigured && GoshaMemory.Enabled) conversationHistory.AddRange(GoshaMemory.Recent());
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
                conversationEngine = WhisperSpeech.Selected;
                if (conversationEngine != SpeechEngine.Vosk && portable.Available)
                {
                    var recognizer = new WhisperSpeech();
                    whisper = recognizer;
                    status.Text = "Готовлю распознавание...";
                    try { await recognizer.StartAsync(conversationEngine, session.Token, true); }
                    catch (Exception ex)
                    {
                        if (conversation != session) return;
                        GoshaDiagnostics.Write("recognition_error", new { model = WhisperSpeech.ModelName(conversationEngine),
                            durationMs = 0, text = "", processingMs = 0, reason = "startup_error", error = ex.Message });
                        whisper = null;
                        recognizer.Dispose();
                        conversationEngine = SpeechEngine.Vosk;
                    }
                }
                else conversationEngine = SpeechEngine.Vosk;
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
            Action<string, float, int?, long?> recognized = (words, confidence, durationMs, processingMs) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (conversation != session) return;
                bool echo = IsSpeechEcho(words);
                string recognizedCommand = EchoNormalize(words);
                recognizedCommand = System.Text.RegularExpressions.Regex.Replace(recognizedCommand, @"^(?:и|ну|эй)\s+(?=гоша\s)", "");
                bool stopCommand = recognizedCommand == "гоша стоп" || recognizedCommand == "гоша подожди" || recognizedCommand == "гоша остановись";
                stopCommand = stopCommand || (!conversationSpeaking &&
                    (recognizedCommand == "стоп" || recognizedCommand == "остановись"));
                if (whisper != null && !stopCommand) return;
                if (whisper != null && (recognizedCommand == "стоп" || recognizedCommand == "остановись") &&
                    (conversationSpeaking || DateTime.UtcNow <= echoUntil)) return;
                bool accepted = confidence >= .60f && !echo && ((!conversationBusy && !conversationSpeaking && DateTime.UtcNow > echoUntil) || stopCommand);
                bool uncertain = confidence < .60f && !echo && !conversationSpeaking &&
                    !conversationBusy && DateTime.UtcNow > echoUntil && !String.IsNullOrWhiteSpace(words);
                GoshaDiagnostics.Write("recognition", new { model = portable.Available ? WhisperSpeech.ModelName(SpeechEngine.Vosk) : "system-speech", durationMs, processingMs, error = (string)null, text = words, confidence = confidence, speaking = conversationSpeaking, echo = echo, accepted = accepted, uncertain = uncertain, reason = accepted ? null : echo ? "playback_echo" : uncertain ? "low_confidence" : "playback_or_low_confidence" });
                if (accepted) QueueConversationSpeech(session, stopCommand ? recognizedCommand : words);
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
            if (portable.Available)
            {
                Action<IntPtr, int> audio = null;
                if (whisper != null)
                {
                    var recognizer = whisper;
                    var engine = conversationEngine;
                    int captureEpoch = Volatile.Read(ref playbackEpoch);
                    var endpoint = new SpeechEndpoint((pcm, duration) =>
                    {
                        int epoch = captureEpoch;
                        Dispatcher.BeginInvoke(new Action(() => DecodeConversation(session, recognizer, engine, pcm, duration, epoch)));
                    }, (reason, duration) =>
                    {
                        LogWhisper(engine, "", duration, 0, reason, null);
                        if (reason == "phrase_too_long")
                            Dispatcher.BeginInvoke(new Action(() => { if (conversation == session) ClarifySpeech(session, ""); }));
                    });
                    speechEndpoint = endpoint;
                    audio = (data, length) =>
                    {
                        int next = Volatile.Read(ref playbackEpoch);
                        if (next != captureEpoch || DateTime.UtcNow.Ticks <= Interlocked.Read(ref playbackUntilTicks))
                        {
                            endpoint.Reset();
                            captureEpoch = next;
                            return;
                        }
                        endpoint.Push(data, length);
                    };
                }
                await portable.StartAsync(null, failed, whisper == null ? activity : null, audio,
                    (words, confidence, duration, elapsed) => recognized(words, confidence, duration, elapsed),
                    whisper == null ? null : InterruptGrammar);
            }
            else if (!fallbackSpeech.Start((words, confidence) => recognized(words, confidence, null, null), failed)) { EndConversation(); status.Text = "Микрофон недоступен."; return; }
            if (conversation != session) return;
            conversationTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            conversationTimer.Tick += (s,e) =>
            {
                if (conversation != session || conversationBusy || whisperBusy != 0 || (pendingSpeech.Length == 0 && !pendingUncertain)) return;
                if ((DateTime.UtcNow - lastSpeech).TotalMilliseconds < 2200) return;
                string phrase = pendingSpeech;
                bool uncertain = pendingUncertain;
                pendingSpeech = ""; pendingUncertain = false;
                if (uncertain) ClarifySpeech(session, phrase); else ConversationSpeech(session, phrase);
            };
            conversationTimer.Start();
        }

        static void LogWhisper(SpeechEngine engine, string text, int durationMs, long processingMs, string reason, string error)
        {
            GoshaDiagnostics.Write("recognition", new { model = WhisperSpeech.ModelName(engine), text = text,
                durationMs = durationMs, processingMs = processingMs, reason = reason, error = error });
        }

        async void DecodeConversation(CancellationTokenSource session, WhisperSpeech recognizer, SpeechEngine engine,
            byte[] pcm, int duration, int epoch)
        {
            if (conversation != session) return;
            if (epoch != Volatile.Read(ref playbackEpoch) || conversationSpeaking || DateTime.UtcNow <= echoUntil)
            {
                LogWhisper(engine, "", duration, 0, "playback_guard", null);
                return;
            }
            if (whisperBusy != 0)
            {
                LogWhisper(engine, "", duration, 0, "recognizer_busy", null);
                pendingUncertain = true;
                lastSpeech = DateTime.UtcNow;
                return;
            }
            whisperBusy++;
            const string decoding = "Распознаю речь...";
            if (!conversationBusy) status.Text = decoding;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = await recognizer.RecognizeAsync(WhisperSpeech.Wave(pcm), duration, session.Token);
                if (conversation != session) return;
                string reason = result.Reason;
                if (epoch != Volatile.Read(ref playbackEpoch) || IsSpeechEcho(result.Text) || conversationSpeaking)
                    reason = "playback_guard";
                LogWhisper(engine, result.Text, duration, result.ProcessingMs, reason, null);
                if (reason == "low_confidence")
                {
                    pendingUncertain = true;
                    lastSpeech = DateTime.UtcNow.AddMilliseconds(-2200);
                }
                else if (reason == null)
                {
                    QueueConversationSpeech(session, result.Text);
                    lastSpeech = DateTime.UtcNow.AddMilliseconds(-2200);
                }
            }
            catch (Exception ex)
            {
                if (conversation == session)
                {
                    LogWhisper(engine, "", duration, elapsed.ElapsedMilliseconds, "recognizer_error", ex.GetType().Name);
                    pendingUncertain = true;
                    lastSpeech = DateTime.UtcNow.AddMilliseconds(-2200);
                }
            }
            finally
            {
                if (conversation == session)
                {
                    whisperBusy--;
                    if (!conversationBusy && status.Text == decoding) status.Text = "Я слушаю...";
                }
            }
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
            string command = System.Text.RegularExpressions.Regex.Replace(phrase.ToLowerInvariant(), @"^(?:и|ну|эй)\s+(?=гоша\s)", "");
            if (command == "гоша стоп" || (!conversationSpeaking && !conversationBusy && (command == "стоп" || command == "остановись")))
            {
                GoshaDiagnostics.Write("cancel_source", new { source = "recognized_stop", speaking = conversationSpeaking, busy = conversationBusy });
                EndConversation(); StopMcp(); CloseHint(); status.Text = "Разговор остановлен.";
                ResumeWakeWord();
                return;
            }
            if (command == "гоша подожди" || command == "гоша остановись" || (conversationSpeaking && command == "гоша"))
            {
                pendingSpeech = "";
                if (conversationBusy && command == "гоша") return;
                GoshaDiagnostics.Write("cancel_source", new { source = "recognized_pause", speaking = conversationSpeaking, busy = conversationBusy });
                if (conversationTurn != null) conversationTurn.Cancel();
                status.Text = "Я слушаю...";
                return;
            }
            // With loudspeakers and no acoustic echo cancellation, do not interpret
            // the assistant's own voice as a new task. Explicit name/stop can interrupt.
            if (conversationSpeaking) return;
            if (DateTime.UtcNow < echoUntil) { GoshaDiagnostics.Write("recognition_guard", new { reason = "playback_tail", text = phrase }); return; }
            if (conversationBusy) { GoshaDiagnostics.Write("recognition_guard", new { reason = "busy" }); return; }
            if (pendingSpeech.Length + phrase.Length > 4000) return;
            pendingSpeech = (pendingSpeech + " " + phrase).Trim();
            lastSpeech = DateTime.UtcNow;
            status.Text = "Я слушаю...\n" + pendingSpeech;
        }

        bool conversationActing;

        async void ConversationSpeech(CancellationTokenSource session, string phrase)
        {
            if (conversation != session || conversationBusy) return;
            conversationBusy = true;
            conversationActing = false;
            var turn = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            conversationTurn = turn;
            var token = turn.Token;
            var turnWatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                GoshaDiagnostics.Write("user_turn", new { text = phrase, provider = GeminiConfigured ? "Gemini" : "ChatGPT" });
                status.Text = "Я думаю — подождите.";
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
                if (GeminiConfigured && failure == null) GoshaMemory.Save(phrase, answer);
                conversationHistory.Add(request[request.Count - 1]);
                conversationHistory.Add(new Dictionary<string, object> { {"role", "assistant"}, {"content", answer} });
                while (conversationHistory.Count > 20) conversationHistory.RemoveRange(0, 2);
                status.Text = "Я говорю.\n" + answer;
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
                GoshaDiagnostics.Write("turn_finished", new { elapsedMs = turnWatch.ElapsedMilliseconds, cancelled = turn.IsCancellationRequested });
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

        async void CloseSpeechEndpoint(SpeechEndpoint endpoint)
        {
            try { await portable.StopAsync(); }
            finally { endpoint.Dispose(); }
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
            if (whisper != null) { whisper.Dispose(); whisper = null; }
            whisperBusy = 0;
            if (speechEndpoint != null)
            {
                var endpoint = speechEndpoint;
                speechEndpoint = null;
                CloseSpeechEndpoint(endpoint);
            }
        }

        async void ResumeWakeWord()
        {
            int generation = wakeGeneration;
            await Task.Delay(1300);
            if (generation == wakeGeneration) await ArmWakeWord();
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
            DisarmWakeWord();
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
            Interlocked.Exchange(ref playbackUntilTicks, long.MaxValue);
            Interlocked.Increment(ref playbackEpoch);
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
                Interlocked.Exchange(ref playbackUntilTicks, echoUntil.Ticks);
                Interlocked.Increment(ref playbackEpoch);
                portable.ResetRecognition();
                // Clear any decoder state accumulated during the speaker tail.
                awaitResetRecognition();
                GoshaDiagnostics.Write("speech_output_done", new { cancelled = token.IsCancellationRequested });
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



