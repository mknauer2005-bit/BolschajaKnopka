using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace BigButton
{
    static class DiagnosticsTest
    {
        // Explicit local self-test: no microphone, screenshots, Gemini or network.
        // Run twice with the same folder and different markers to test restart.
        internal static int Run(string folder, string marker)
        {
            var report = new List<string>();
            try
            {
                if (!GoshaDiagnostics.Enabled) throw new Exception("Logging setting was not retained");
                Directory.CreateDirectory(folder);
                var previous = Directory.GetFiles(folder, "*.jsonl").ToDictionary(p => p, p => File.ReadAllBytes(p));
                string sentinel = Path.Combine(folder, "history-2000-01-01.jsonl");
                if (!File.Exists(sentinel))
                {
                    using (var stream = new FileStream(sentinel, FileMode.CreateNew, FileAccess.Write))
                    { var bytes = Encoding.UTF8.GetBytes("{\"old_history\":true}\n"); stream.Write(bytes, 0, bytes.Length); }
                    File.SetLastWriteTimeUtc(sentinel, new DateTime(2000, 1, 1));
                }
                var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
                string secret = "AIza" + new string('Q', 35);
                string encoded = GoshaDiagnostics.Encode("privacy_test", new {
                    text = "Проверка. Мой пароль example-secret\nКарта 4111 1111 1111 1111",
                    api_key = secret, cvv = "123", screenshot = "RAW_IMAGE_TEST", audio = "RAW_AUDIO_TEST",
                    message = new string('Я', 30000) + "END_OF_LONG_EVENT"
                });
                foreach (string forbidden in new[] { secret, "example-secret", "4111 1111 1111 1111", "RAW_IMAGE_TEST", "RAW_AUDIO_TEST" })
                    if (encoded.Contains(forbidden)) throw new Exception("Sensitive data was not redacted");
                if (!encoded.Contains("END_OF_LONG_EVENT")) throw new Exception("Long event was truncated");
                report.Add("Secrets/payment/media omitted; long text preserved");
                for (int i = 0; i < 6; i++)
                {
                    byte[] line = Encoding.UTF8.GetBytes(GoshaDiagnostics.Encode("rotation_test", new { marker = marker, index = i, text = new string('Ж', 300) }));
                    GoshaDiagnostics.AppendRecord(folder, "rotation", line, 1200);
                }
                if (Directory.GetFiles(folder, "rotation*.jsonl").Length < 2) throw new Exception("Rotation did not continue");
                foreach (var old in previous)
                {
                    byte[] current = File.ReadAllBytes(old.Key);
                    if (current.Length < old.Value.Length || !current.Take(old.Value.Length).SequenceEqual(old.Value))
                        throw new Exception("Previous history was overwritten or deleted");
                }
                if (!File.Exists(sentinel)) throw new Exception("Old history was deleted");
                report.Add("Rotation continued; previous bytes and year-2000 journal retained");
                string torn = "torn-" + marker;
                using (var stream = new FileStream(Path.Combine(folder, torn + ".jsonl"), FileMode.CreateNew, FileAccess.Write))
                { var bytes = Encoding.UTF8.GetBytes("{partial"); stream.Write(bytes, 0, bytes.Length); }
                GoshaDiagnostics.AppendRecord(folder, torn, Encoding.UTF8.GetBytes("{\"recovered\":true}\n"), 1200);
                if (!File.ReadAllText(Path.Combine(folder, torn + ".jsonl")).Contains("{partial\n{\"recovered\":true}")) throw new Exception("Partial tail recovery failed");
                report.Add("Interrupted final line retained; next complete record readable");
                GoshaDiagnostics.Write("conversation_start", new { testMarker = marker, provider = "local_logging_self_test" });
                GoshaDiagnostics.Write("user_turn", new { testMarker = marker, text = "Техническая проверка записи журнала." });
                GoshaDiagnostics.Write("assistant_turn", new { testMarker = marker, text = "Тестовая запись, без голосового разговора." });
                GoshaDiagnostics.Write("recognition_error", new { testMarker = marker, reason = "injected_test" });
                GoshaDiagnostics.Write("tool_call", new { testMarker = marker, name = "local_test_no_action" });
                GoshaDiagnostics.Write("tool_result", new { testMarker = marker, success = false, reason = "injected_test" });
                GoshaDiagnostics.Write("turn_finished", new { testMarker = marker, elapsedMs = 12, cancelled = true });
                GoshaDiagnostics.Write("conversation_stop", new { testMarker = marker, stopped = true });
                if (GoshaDiagnostics.LastError != null) throw new Exception(GoshaDiagnostics.LastError);
                var records = Directory.GetFiles(GoshaDiagnostics.Folder, "Gosha-*.jsonl").SelectMany(File.ReadLines)
                    .Where(line => line.Contains(marker)).Select(line => json.Deserialize<Dictionary<string, object>>(line)).ToArray();
                if (records.Length != 8 || records.Any(r => String.IsNullOrEmpty(Convert.ToString(r["sessionId"]))) ||
                    records.Select(r => Convert.ToString(r["sessionId"])).Distinct().Count() != 1)
                    throw new Exception("Session history or identifier missing");
                report.Add("8 real journal events immediately readable with one unique session ID");
                report.Add("Session: " + records[0]["sessionId"] + "; run: " + records[0]["runId"]);
                using (var output = new StreamWriter(new FileStream(Path.Combine(folder, "report-" + marker + ".txt"), FileMode.CreateNew, FileAccess.Write)))
                    foreach (string line in report) output.WriteLine(line);
                return 0;
            }
            catch (Exception ex)
            {
                GoshaDiagnostics.Write("diagnostics_test_failure", new { marker = marker, error = ex.ToString() });
                return 1;
            }
        }
    }
}
