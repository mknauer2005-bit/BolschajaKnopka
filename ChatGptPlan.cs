using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;

namespace BigButton
{
    sealed class PlanException : Exception
    {
        public PlanException(string message) : base(message) { }
    }

    sealed class ChatGptPlan
    {
        const string Auth = "https://auth.openai.com";
        const string Api = "https://api.openai.com/v1";
        const string Permission = "chatgpt.tokens.use.direct";
        const string Scopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
        readonly HttpClient http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        readonly JavaScriptSerializer json = new JavaScriptSerializer();

        readonly string file = Path.Combine(TechnicalLog.Folder, "chatgpt-plan.dpapi");
        Credentials saved;
        string model;

        public sealed class Credentials
        {
            public string Client { get; set; }
            public string Subject { get; set; }
            public string Access { get; set; }
            public string Refresh { get; set; }
            public string Id { get; set; }
            public string Scope { get; set; }
            public long Expires { get; set; }
        }

        static ChatGptPlan() { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }

        public ChatGptPlan()
        {
            try
            {
                if (File.Exists(file))
                    saved = json.Deserialize<Credentials>(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser)));
            }
            catch { TechnicalLog.Write("plan_session_unreadable"); }
        }

        public bool Connected { get { return saved != null && Granted(saved.Scope); } }


        string HostId()
        {
            Directory.CreateDirectory(TechnicalLog.Folder);
            string path = Path.Combine(TechnicalLog.Folder, "oauth-host.txt");
            Guid id;
            if (File.Exists(path) && Guid.TryParse(File.ReadAllText(path), out id)) return "urn:uuid:" + id;
            id = Guid.NewGuid();
            File.WriteAllText(path, id.ToString());
            return "urn:uuid:" + id;
        }

        public async Task ConnectAsync(CancellationToken token)
        {
            string verifier = Secret();
            string nonce = Secret();
            string state = Secret();
            string challenge;
            using (var sha = SHA256.Create()) challenge = Encode(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            Credentials previous = saved;
            string client = previous == null ? "dynamic_agent_client" : previous.Client;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                string callback = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/auth/callback";
                var arguments = new Dictionary<string, string> {
                    {"client_id", client}, {"ext_agent_host_id", HostId()}, {"response_type", "code"},
                    {"redirect_uri", callback}, {"scope", Scopes}, {"resource", Api}, {"state", state},
                    {"nonce", nonce}, {"code_challenge_method", "S256"}, {"code_challenge", challenge}
                };
                if (previous == null) arguments.Add("agent_name_hint", "Большая кнопка");
                string url = Auth + "/api/accounts/authorize?" + String.Join("&", arguments.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                TechnicalLog.Write("plan_browser_started");
                using (token.Register(listener.Stop))
                using (TcpClient caller = await listener.AcceptTcpClientAsync())
                {
                    TechnicalLog.Write("plan_callback_connected");
                    caller.ReceiveTimeout = 4000;
                    using (var stream = caller.GetStream())
                    {
                        string request = await Task.Run(() => ReadRequest(stream), token);
                        string[] parts = request.Split(' ');
                        var local = new Uri(callback);
                        Uri target;
                        if (parts.Length != 3 || parts[0] != "GET" || !parts[1].StartsWith("/auth/callback?", StringComparison.Ordinal) ||
                            !Uri.TryCreate(local, parts[1], out target) || target.AbsolutePath != local.AbsolutePath)
                            throw new PlanException("Не получено подтверждение входа.");
                        TechnicalLog.Write("plan_callback_received");
                        var result = HttpUtility.ParseQueryString(target.Query);
                        if (result["state"] != state || result["error"] != null) throw new PlanException("Вход не подтверждён.");
                        string issued = result["client_id"] ?? (previous == null ? null : client);
                        if (String.IsNullOrEmpty(issued) || issued == "dynamic_agent_client" || String.IsNullOrEmpty(result["code"]) ||
                            (previous != null && issued != previous.Client)) throw new PlanException("Не получено подтверждение входа.");
                        using (var form = new FormUrlEncodedContent(new Dictionary<string, string> {
                            {"grant_type","authorization_code"}, {"client_id", issued}, {"code", result["code"]},
                            {"code_verifier", verifier}, {"redirect_uri", callback}, {"resource", Api}
                        }))
                        {
                            TechnicalLog.Write("plan_exchange_start");
                            var response = await Exchange(form, token);
                            TechnicalLog.Write("plan_exchange_received");
                            string identity = Text(response, "id_token");
                            string subject = await ValidateIdentity(identity, issued, nonce, token);
                            if (previous != null && previous.Subject != subject) throw new PlanException("Выбран другой аккаунт.");
                            TechnicalLog.Write("plan_identity_verified");
                            Save(NewCredentials(response, issued, subject, identity, null));
                        }
                        byte[] body = Encoding.UTF8.GetBytes("Вход завершён. Вернитесь в «Большую кнопку».");
                        byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n");
                        await stream.WriteAsync(headers, 0, headers.Length, token);
                        await stream.WriteAsync(body, 0, body.Length, token);
                    }
                }
            }
            finally { listener.Stop(); }
        }

        static string ReadRequest(Stream stream)
        {
            var line = new StringBuilder();
            while (line.Length < 15000)
            {
                int next = stream.ReadByte();
                if (next == '\r') return line.ToString();
                if (next < 32 || next > 126) break;
                line.Append((char)next);
            }
            throw new PlanException("Не получено подтверждение входа.");
        }

        async Task<Dictionary<string, object>> Exchange(HttpContent body, CancellationToken token)
        {
            using (var response = await http.PostAsync(Auth + "/api/accounts/oauth/token", body, token))
            {
                if (!response.IsSuccessStatusCode) { TechnicalLog.Write("plan_token_http_" + (int)response.StatusCode); throw new PlanException("Вход в ChatGPT не завершён. Подключите аккаунт снова."); }
                return Parse(await response.Content.ReadAsStringAsync());
            }
        }

        Credentials NewCredentials(Dictionary<string, object> response, string client, string subject, string id, Credentials previous)
        {
            string scope = Text(response, "scope") ?? (previous == null ? null : previous.Scope);
            long expiry;
            string access = Text(response, "access_token");
            string refresh = Text(response, "refresh_token") ?? (previous == null ? null : previous.Refresh);
            if (!Granted(scope) || String.IsNullOrEmpty(access) || String.IsNullOrEmpty(refresh) ||
                !String.Equals(Text(response, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
                !Int64.TryParse(Text(response, "expires_in"), out expiry) || expiry < 1 || expiry > 604800)
                throw new PlanException("Аккаунт не разрешил использовать подписку в приложении.");
            return new Credentials { Client = client, Subject = subject, Id = id, Scope = scope, Access = access,
                Refresh = refresh, Expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + expiry };
        }

        void Save(Credentials account)
        {
            string temp = file + ".tmp";
            File.WriteAllBytes(temp, ProtectedData.Protect(Encoding.UTF8.GetBytes(json.Serialize(account)), null, DataProtectionScope.CurrentUser));
            if (File.Exists(file)) File.Replace(temp, file, null);
            else File.Move(temp, file);
            saved = account;
        }

        internal async Task<string> AccessAsync(CancellationToken token)
        {
            if (!Connected) throw new PlanException("Попросите владельца подключить ChatGPT.");
            var current = saved;
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60 >= current.Expires)
            {
                using (var form = new FormUrlEncodedContent(new Dictionary<string, string> {
                    {"grant_type","refresh_token"}, {"client_id", current.Client}, {"refresh_token",current.Refresh}, {"resource",Api}
                }))
                {
                    var response = await Exchange(form, token);
                    Save(NewCredentials(response, current.Client, current.Subject, current.Id, current));
                }
            }
            return saved.Access;
        }

        async Task<string> ValidateIdentity(string jwt, string client, string nonce, CancellationToken token)
        {
            string[] parts = (jwt ?? "").Split('.');
            if (parts.Length != 3) throw new PlanException("Проверка входа не прошла.");
            var header = Parse(Encoding.UTF8.GetString(Decode(parts[0])));
            if (Text(header, "alg") != "RS256") throw new PlanException("Проверка входа не прошла.");
            using (var response = await http.GetAsync(Auth + "/.well-known/jwks.json", token))
            {
                response.EnsureSuccessStatusCode();
                var keys = ((System.Collections.IEnumerable)Parse(await response.Content.ReadAsStringAsync())["keys"]).Cast<object>();
                var key = keys.OfType<Dictionary<string, object>>().Single(k => Text(k, "kid") == Text(header, "kid") && Text(k, "kty") == "RSA");
                using (var rsa = new RSACryptoServiceProvider(new CspParameters(24)))
                {
                    rsa.ImportParameters(new RSAParameters { Modulus = Decode(Text(key, "n")), Exponent = Decode(Text(key, "e")) });
                    if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), "SHA256", Decode(parts[2])))
                        throw new PlanException("Подпись входа не прошла проверку.");
                }
            }
            var claims = Parse(Encoding.UTF8.GetString(Decode(parts[1])));
            object audience;
            long expiry;
            string subject = Text(claims, "sub");
            if (Text(claims, "iss") != Auth || Text(claims, "nonce") != nonce || String.IsNullOrWhiteSpace(subject) ||
                !claims.TryGetValue("aud", out audience) || !AudienceMatches(audience, client) ||
                !Int64.TryParse(Text(claims, "exp"), out expiry) || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new PlanException("Проверка входа не прошла.");
            return subject;
        }

        static bool AudienceMatches(object audience, string client)
        {
            var single = audience as string;
            if (single != null) return single == client;
            var list = audience as System.Collections.IEnumerable;
            return list != null && list.Cast<object>().SequenceEqual(new object[] { client });
        }

        internal async Task<string> ModelAsync(string access, CancellationToken token)
        {
            if (model != null) return model;
            using (var request = Authorized(HttpMethod.Get, "/models", access))
            using (var response = await http.SendAsync(request, token))
            {
                if (!response.IsSuccessStatusCode) throw await Failure(response);
                var catalog = Parse(await response.Content.ReadAsStringAsync());
                var models = ((System.Collections.IEnumerable)catalog["models"]).OfType<Dictionary<string, object>>()
                    .Where(m => Text(m, "visibility") == "list").Select(m => Text(m, "slug")).Where(m => !String.IsNullOrEmpty(m)).ToArray();
                model = models.FirstOrDefault(m => m.StartsWith("gpt-", StringComparison.Ordinal) &&
                    !m.Contains("codex") && !m.Contains("live") && !m.Contains("image"));
                if (model == null) throw new PlanException("Для этого аккаунта не найдена разговорная модель.");
                return model;
            }
        }

        internal async Task<string> ConverseAsync(List<Dictionary<string, object>> history, CancellationToken token)
        {
            string access = await AccessAsync(token);
            string selected = await ModelAsync(access, token);
            var body = new Dictionary<string, object> {
                {"model", selected}, {"input", history}, {"store", false}, {"stream", true},
                {"instructions", "Тебя зовут Гоша. Ты доброжелательный русскоязычный голосовой помощник пожилого человека. Говори о себе в мужском роде. Отвечай коротко, понятно, без Markdown. Не утверждай, что выполнил действие на компьютере: в этом тесте доступен только разговор."}
            };
            using (var request = Authorized(HttpMethod.Post, "/responses", access))
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                request.Content = new StringContent(json.Serialize(body), Encoding.UTF8, "application/json");
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))
                {
                    if (!response.IsSuccessStatusCode) throw await Failure(response);
                    var answer = new StringBuilder();
                    bool completed = false;
                    using (var stream = await response.Content.ReadAsStreamAsync())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    using (token.Register(() => { try { stream.Dispose(); } catch { } }))
                    {
                        string line;
                        while ((line = await reader.ReadLineAsync()) != null)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                            string payload = line.Substring(5).Trim();
                            if (payload == "[DONE]") break;
                            if (IsLimit(payload)) throw new PlanException("Лимит подписки исчерпан или временно недоступен.");
                            var evt = Parse(payload);
                            string type = Text(evt, "type");
                            if (type == "response.output_text.delta") answer.Append(Text(evt, "delta"));
                            if (type == "response.failed" || type == "error" || type == "response.incomplete")
                            {
                                TechnicalLog.Write("plan_stream_" + type);
                                throw new PlanException("ChatGPT не завершил ответ: " + type);
                            }
                            if (type == "response.completed") { completed = true; break; }
                        }
                    }
                    if (!completed || answer.Length == 0) throw new PlanException("ChatGPT не вернул завершённый текст ответа.");
                    return answer.ToString().Trim();
                }
            }
        }

        static HttpRequestMessage Authorized(HttpMethod method, string path, string access)
        {
            var request = new HttpRequestMessage(method, Api + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            return request;
        }

        static async Task<PlanException> Failure(HttpResponseMessage response)
        {
            string body = await response.Content.ReadAsStringAsync();
            if ((int)response.StatusCode == 429 || IsLimit(body)) return new PlanException("Лимит подписки исчерпан или временно недоступен.");
            if ((int)response.StatusCode == 403) return new PlanException("ChatGPT отклонил доступ для этого подключения.");
            if ((int)response.StatusCode == 401) return new PlanException("Попросите владельца повторно подключить ChatGPT.");
            string detail = "HTTP " + (int)response.StatusCode;
            try
            {
                var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(body);
                object raw;
                if (parsed.TryGetValue("error", out raw))
                {
                    var error = raw as Dictionary<string, object>;
                    if (error != null)
                    {
                        foreach (string field in new[] { "code", "type", "param" })
                        {
                            string value = Text(error, field);
                            if (!String.IsNullOrEmpty(value) && value.Length <= 80 &&
                                System.Text.RegularExpressions.Regex.IsMatch(value, @"^[a-zA-Z0-9_.\[\]-]+$") &&
                                !value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase))
                                detail += " " + field + "=" + value;
                        }
                    }
                }
            }
            catch { }
            TechnicalLog.Write("plan_request_failure " + detail);
            return new PlanException("ChatGPT отклонил запрос. " + detail);
        }

        static bool IsLimit(string value) { return value.Contains("subscription_sharing_usage_limit_exceeded") || value.Contains("subscription_sharing_usage_unavailable"); }
        static bool Granted(string scopes) { return (scopes ?? "").Split(' ').Contains(Permission); }
        Dictionary<string, object> Parse(string value) { return json.Deserialize<Dictionary<string, object>>(value); }
        static string Text(Dictionary<string, object> value, string key) { object item; return value.TryGetValue(key, out item) ? Convert.ToString(item) : null; }
        static string Secret() { byte[] bytes = new byte[32]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes); return Encode(bytes); }
        static string Encode(byte[] value) { return Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
        static byte[] Decode(string value) { value = value.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(value.PadRight((value.Length + 3) / 4 * 4, '=')); }
    }
}






