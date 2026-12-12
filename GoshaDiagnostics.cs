using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace BigButton
{
    static class GoshaDiagnostics
    {
        static readonly object Gate = new object();
        internal static readonly string Folder = Path.Combine(TechnicalLog.Folder, "diagnostics");
        static readonly string Flag = Path.Combine(Folder, "enabled");
        internal static bool Enabled { get { return File.Exists(Flag); } }
        internal static void SetEnabled(bool enabled)
        {
            lock (Gate)
            {
                if (enabled) { Directory.CreateDirectory(Folder); File.WriteAllText(Flag, "1"); }
                else File.Delete(Flag);
            }
        }

        static string Clean(string text)
        {
            text = Regex.Replace(text, @"(?i)\b(AIza[A-Za-z0-9_-]{20,}|sk-[A-Za-z0-9_-]{16,}|Bearer\s+[A-Za-z0-9_.-]+|[0-9a-f]{64})\b", "[REDACTED]");
            text = Regex.Replace(text, @"(?i)(api[_ -]?key|password|token|пароль|секрет|ключ доступа|authorization)(.{0,300})", "$1 [REDACTED]");
            return text.Length > 24000 ? text.Substring(0,24000) + " [TRUNCATED]" : text;
        }

        internal static void Write(string kind, object data)
        {
            try
            {
                lock (Gate)
                {
                    if (!Enabled) return;
                    Directory.CreateDirectory(Folder);
                    // Keep opt-in diagnostic history for remote maintenance. Never
                    // overwrite an existing journal or stop at the daily size threshold.
                    // Archive files remain local; the owner can remove them manually.
                    string day = "Gosha-" + DateTime.Now.ToString("yyyy-MM-dd");
                    string path = Path.Combine(Folder, day + ".jsonl");
                    const long segmentLimit = 8L * 1024 * 1024;
                    int segment = 1;
                    while (File.Exists(path) && new FileInfo(path).Length >= segmentLimit)
                    {
                        segment++;
                        path = Path.Combine(Folder, day + "-" + segment.ToString("D3") + ".jsonl");
                    }
                    var json = new JavaScriptSerializer();
                    string safe = Clean(json.Serialize(data));
                    File.AppendAllText(path, json.Serialize(new { time = DateTimeOffset.Now.ToString("o"), kind = kind, data = safe }) + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }
}
