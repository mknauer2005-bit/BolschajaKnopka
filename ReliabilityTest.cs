using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace BigButton
{
    sealed partial class MainWindow
    {
        sealed class FaultHandler : HttpMessageHandler
        {
            internal int Calls;
            internal Func<int, HttpResponseMessage> Respond;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(Respond(++Calls));
            }
        }

        internal async void RunReliabilityTests()
        {
            var log = new List<string>();
            int exit = 1;
            Func<TimeSpan, CancellationToken, Task> immediate = (delay, ct) => { ct.ThrowIfCancellationRequested(); return Task.FromResult(true); };
            try
            {
                using (var handler = new FaultHandler { Respond = n => {
                    if (n == 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (n == 2) throw new HttpRequestException("injected transport error");
                    return new HttpResponseMessage(HttpStatusCode.OK);
                } })
                using (var client = new HttpClient(handler))
                using (var response = await GeminiSendWithRetry("{}", "test-placeholder", CancellationToken.None, client, immediate))
                {
                    if (response.StatusCode != HttpStatusCode.OK || handler.Calls != 3) throw new Exception("Recovery failed");
                    log.Add("503 + transport failure -> recovered on request 3");
                }
                using (var handler = new FaultHandler { Respond = n => { throw new TaskCanceledException("injected timeout"); } })
                using (var client = new HttpClient(handler))
                {
                    try { await GeminiSendWithRetry("{}", "test-placeholder", CancellationToken.None, client, immediate); throw new Exception("No timeout limit"); }
                    catch (PlanException) { if (handler.Calls != 4) throw; }
                    log.Add("Persistent timeout stopped after 4 requests, no success");
                }
                using (var handler = new FaultHandler { Respond = n => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) })
                using (var client = new HttpClient(handler))
                using (var response = await GeminiSendWithRetry("{}", "test-placeholder", CancellationToken.None, client, immediate))
                {
                    if (handler.Calls != 3 || response.IsSuccessStatusCode) throw new Exception("HTTP retry limit failed");
                    log.Add("Persistent 503 stopped after 3 requests, no success");
                }
                using (var cancellation = new CancellationTokenSource())
                using (var handler = new FaultHandler { Respond = n => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) })
                using (var client = new HttpClient(handler))
                {
                    Func<TimeSpan, CancellationToken, Task> cancelDelay = (delay, ct) => { cancellation.Cancel(); ct.ThrowIfCancellationRequested(); return Task.FromResult(true); };
                    try { await GeminiSendWithRetry("{}", "test-placeholder", cancellation.Token, client, cancelDelay); throw new Exception("Cancellation ignored"); }
                    catch (OperationCanceledException) { if (handler.Calls != 1) throw; }
                    log.Add("User cancellation stopped retry before request 2");
                }
                using (var handler = new FaultHandler { Respond = n => new HttpResponseMessage(n == 1 ? (HttpStatusCode)429 : HttpStatusCode.OK) {
                    Content = new StringContent(n == 1 ? "{\"error\":{\"details\":[{\"retryDelay\":\"42s\"}]}}" : "{}") } })
                using (var client = new HttpClient(handler))
                {
                    TimeSpan requestedDelay = TimeSpan.Zero;
                    Func<TimeSpan, CancellationToken, Task> recordDelay = (delay, ct) => { requestedDelay = delay; return Task.FromResult(true); };
                    using (var response = await GeminiSendWithRetry("{}", "test-placeholder", CancellationToken.None, client, recordDelay))
                        if (!response.IsSuccessStatusCode || handler.Calls != 2 || requestedDelay.TotalSeconds < 42) throw new Exception("429 RetryInfo ignored");
                    log.Add("429 JSON RetryInfo respected before recovery");
                }
                conversation = new CancellationTokenSource();
                conversationBusy = true;
                conversationSpeaking = true;
                QueueConversationSpeech(conversation, "продолжай работать");
                QueueConversationSpeech(conversation, "гоша");
                if (pendingSpeech.Length != 0 || conversation.IsCancellationRequested) throw new Exception("Assistant echo interrupted work");
                conversationSpeaking = false;
                QueueConversationSpeech(conversation, "посторонний разговор рядом");
                QueueConversationSpeech(conversation, "стоп");
                if (pendingSpeech.Length != 0) throw new Exception("Background speech queued while busy");
                conversationTurn = new CancellationTokenSource();
                QueueConversationSpeech(conversation, "гоша подожди");
                if (!conversationTurn.IsCancellationRequested) throw new Exception("Explicit stop ignored");
                log.Add("Busy/speaking ignored background and name-only echo; explicit pause cancelled task");
                exit = 0;
            }
            catch (Exception ex) { log.Add(ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                EndConversation();
                File.WriteAllLines(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability-test.txt"), log);
                Application.Current.Shutdown(exit);
            }
        }
    }
}
