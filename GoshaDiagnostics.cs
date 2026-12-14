using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace BigButton
{
    static class GoshaDiagnostics
    {
        static readonly object Gate = new object();
        internal static readonly string Folder = Path.Combine(TechnicalLog.Folder, "diagnostics");
        static readonly string Flag = Path.Combine(Folder, "enabled");
        static readonly string RunId = Guid.NewGuid().ToString("N");
        static string sessionId;
        internal static string LastError { get; private set; }
        internal static bool Enabled { get { return File.Exists(Flag); } }
        internal static void SetEnabled(bool enabled)
        {
            lock (Gate)
            {
                if (enabled) { Directory.CreateDirectory(Folder); File.WriteAllText(Flag, "1"); }
                else File.Delete(Flag);
            }
        }

        static readonly Regex SecretField = new Regex(@"^(?:password|passwd|passphrase|api[_-]?key|authorization|token|access[_-]?token|refresh[_-]?token|secret|credentials?|payment|paymentData|billing|bankAccount|creditCard|bankDetails|card[_-]?number|cvv|cvc|pin|iban|account[_-]?number)$", RegexOptions.IgnoreCase);
        static readonly Regex BinaryField = new Regex(@"^(?:audio|raw[_-]?audio|pcm|wav|screenshot|image|image_url|audio_url|base64|inlineData|inline_data)$", RegexOptions.IgnoreCase);

        static string Clean(string text)
        {
            text = Regex.Replace(text, @"(?i)\b(?:AIza[A-Za-z0-9_-]{20,}|sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|Bearer\s+[A-Za-z0-9_.-]+|[0-9a-f]{64})\b", "[REDACTED]");
            text = Regex.Replace(text, @"(?i)\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+", "[REDACTED]");
            text = Regex.Replace(text, @"(?is)-----BEGIN [^-]*PRIVATE KEY-----.*?-----END [^-]*PRIVATE KEY-----", "[REDACTED]");
            text = Regex.Replace(text, @"(?im)\b(api[_ -]?key|password|passphrase|secret|token|токен|парол[ьяь]|секрет|ключ (?:доступа|Gemini|API)|authorization|номер карты|банковск[а-я ]*сч[её]т|расч[её]тный сч[её]т|cvv|cvc|iban|бик)[^\r\n]*", "$1 [REDACTED]");
            text = Regex.Replace(text, @"(?i)\b[A-Z]{2}\d{2}(?:[ ]?[A-Z0-9]){11,30}\b", "[PAYMENT REDACTED]");
            // Deliberately redact all long digit sequences, including formatted cards.
            text = Regex.Replace(text, @"(?<!\d)(?:\d[ -]?){12,19}\d(?!\d)", "[PAYMENT REDACTED]");
            if (text.Length >= 128 && Regex.IsMatch(text, @"^[A-Za-z0-9+/\r\n]+={0,2}$")) return "[BINARY OMITTED]";
            return text;
        }
        internal static bool ContainsProtectedText(string text) { return !String.Equals(text, Clean(text), StringComparison.Ordinal); }

        static object Sanitize(object value)
        {
            var fields = value as Dictionary<string, object>;
            if (fields != null)
            {
                var safe = new Dictionary<string, object>();
                foreach (var field in fields)
                    safe[field.Key] = SecretField.IsMatch(field.Key) ? "[REDACTED]" :
                        BinaryField.IsMatch(field.Key) ? "[BINARY OMITTED]" : Sanitize(field.Value);
                return safe;
            }
            var text = value as string;
            if (text != null) return Clean(text);
            var items = value as object[];
            if (items != null)
            {
                bool binary = items.Length >= 128;
                foreach (var item in items) if (!(item is int) || (int)item < 0 || (int)item > 255) { binary = false; break; }
                if (binary) return "[BINARY OMITTED]";
                var safe = new object[items.Length];
                for (int i = 0; i < items.Length; i++) safe[i] = Sanitize(items[i]);
                return safe;
            }
            return value;
        }

        // Shared by the real writer and the isolated rotation/restart test.
        internal static void AppendRecord(string folder, string day, byte[] line, long segmentLimit)
        {
            Directory.CreateDirectory(folder);
            int segment = 1;
            string path = Path.Combine(folder, day + ".jsonl");
            while (File.Exists(path) && new FileInfo(path).Length > 0 && new FileInfo(path).Length + line.Length > segmentLimit)
            {
                segment++;
                path = Path.Combine(folder, day + "-" + segment.ToString("D3") + ".jsonl");
            }
            // Append never truncates. WriteThrough + Flush(true) requests immediate
            // durable storage; no process-exit buffer and no retention cleanup.
            bool needsNewline = false;
            if (File.Exists(path) && new FileInfo(path).Length > 0)
                using (var tail = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                { tail.Seek(-1, SeekOrigin.End); needsNewline = tail.ReadByte() != 10; }
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
            {
                if (needsNewline) stream.WriteByte(10);
                stream.Write(line, 0, line.Length);
                stream.Flush(true);
            }
        }

        internal static string Encode(string kind, object data)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
            string safe = json.Serialize(Sanitize(json.DeserializeObject(json.Serialize(data))));
            // Keep the existing data-as-JSON-string format for older readers.
            return json.Serialize(new { time = DateTimeOffset.Now.ToString("o"), runId = RunId,
                sessionId = sessionId, version = BuildInfo.Identity, kind = Clean(kind), data = safe }) + Environment.NewLine;
        }

        internal static void WriteReport(string path, string kind, object data)
        {
            // Explicit diagnostic task output uses the same privacy filter and
            // never replaces a previous report, even when its filename is reused.
            string target = path;
            if (File.Exists(target)) target = path + "." + Guid.NewGuid().ToString("N") + ".jsonl";
            byte[] line = Encoding.UTF8.GetBytes(Encode(kind, data));
            using (var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
            { stream.Write(line, 0, line.Length); stream.Flush(true); }
        }

        internal static void Write(string kind, object data)
        {
            try
            {
                lock (Gate)
                {
                    if (!Enabled) return;
                    if (kind == "conversation_start") sessionId = Guid.NewGuid().ToString("N");
                    using (var writerLock = new Mutex(false, @"Local\BigButtonDiagnosticJournal"))
                    {
                        try { writerLock.WaitOne(); } catch (AbandonedMutexException) { }
                        try { AppendRecord(Folder, "Gosha-" + DateTime.Now.ToString("yyyy-MM-dd"), Encoding.UTF8.GetBytes(Encode(kind, data)), 8L * 1024 * 1024); }
                        finally { writerLock.ReleaseMutex(); }
                    }
                    // Retain the last session context for late cancellation/error
                    // callbacks; the next conversation_start always gets a new ID.
                    LastError = null;
                }
            }
            catch (Exception ex) { LastError = ex.GetType().Name; }
        }
    }
}
