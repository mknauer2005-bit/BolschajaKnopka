using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace BigButton
{
    static class SpeechBenchmark
    {
        internal static int Run(string name, string audioFolder, string manifest, string output)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
            try
            {
                SpeechEngine engine;
                if (!Enum.TryParse(name, true, out engine) || !Enum.IsDefined(typeof(SpeechEngine), engine))
                    throw new ArgumentException("Expected Vosk, Base or Small.");
                var entries = File.ReadLines(manifest, Encoding.UTF8).Select(line => line.Split('\t')).ToArray();
                if (entries.Length < 2) throw new ArgumentException("Expected a warm-up WAV followed by measured WAVs.");
                using (var watchdog = new CancellationTokenSource(TimeSpan.FromMinutes(45)))
                using (var vosk = new PortableSpeech())
                using (var whisper = new WhisperSpeech())
                using (var app = Process.GetCurrentProcess())
                {
                    var startup = Stopwatch.StartNew();
                    if (engine != SpeechEngine.Vosk) whisper.StartAsync(engine, watchdog.Token).GetAwaiter().GetResult();
                    var worker = engine == SpeechEngine.Vosk ? app : whisper.Worker;
                    var results = new List<object>();
                    long startupMs = 0;
                    for (int i = 0; i < entries.Length; i++)
                    {
                        var entry = entries[i];
                        if (entry.Length != 2) throw new InvalidDataException("Expected WAV filename and reference separated by a tab.");
                        string path = Path.Combine(audioFolder, entry[0]);
                        var watch = Stopwatch.StartNew();
                        worker.Refresh();
                        TimeSpan cpu = worker.TotalProcessorTime;
                        long peak = worker.WorkingSet64;
                        string text = "", reason = null;
                        bool timedOut = false;
                        using (var sampling = new CancellationTokenSource())
                        {
                            var sampler = Task.Run(() =>
                            {
                                using (var sample = Process.GetProcessById(worker.Id))
                                {
                                    while (!sampling.IsCancellationRequested)
                                    {
                                        sample.Refresh();
                                        peak = Math.Max(peak, sample.WorkingSet64);
                                        if (sampling.Token.WaitHandle.WaitOne(25)) break;
                                    }
                                }
                            });
                            try
                            {
                                if (engine == SpeechEngine.Vosk) text = vosk.RecognizeWave(path);
                                else
                                {
                                    var result = whisper.RecognizeAsync(File.ReadAllBytes(path), 0, watchdog.Token).GetAwaiter().GetResult();
                                    text = result.Text;
                                    reason = result.Reason;
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                watchdog.Token.ThrowIfCancellationRequested();
                                reason = "timeout";
                                timedOut = true;
                            }
                            finally { sampling.Cancel(); sampler.GetAwaiter().GetResult(); }
                        }
                        watch.Stop();
                        worker.Refresh();
                        double cpuMs = (worker.TotalProcessorTime - cpu).TotalMilliseconds;
                        if (i == 0) startupMs = startup.ElapsedMilliseconds;
                        else
                        {
                            string[] reference = Words(entry[1]), actual = Words(text);
                            results.Add(new { wav = entry[0], reference = entry[1], text, reason,
                                referenceWords = reference.Length, errors = Distance(reference, actual),
                                processingMs = watch.Elapsed.TotalMilliseconds, cpuMs,
                                cpuPercent = 100 * cpuMs / Math.Max(1, watch.Elapsed.TotalMilliseconds) / Environment.ProcessorCount,
                                workingSetMiB = Math.Max(peak, worker.WorkingSet64) / 1048576.0 });
                            File.WriteAllText(output, json.Serialize(new { model = WhisperSpeech.ModelName(engine), startupMs, results }), Encoding.UTF8);
                        }
                        if (timedOut && i + 1 < entries.Length)
                        {
                            whisper.StopWorker();
                            whisper.StartAsync(engine, watchdog.Token).GetAwaiter().GetResult();
                            worker = whisper.Worker;
                        }

                    }
                }
                return 0;
            }
            catch (Exception ex) { File.WriteAllText(output, json.Serialize(new { error = ex.ToString() }), Encoding.UTF8); return 1; }
        }

        static string[] Words(string value)
        {
            return Regex.Matches(value.ToLowerInvariant().Replace('ё', 'е'), @"[\p{L}\p{Nd}]+")
                .Cast<Match>().Select(match => match.Value).ToArray();
        }

        static int Distance(string[] reference, string[] actual)
        {
            var previous = Enumerable.Range(0, actual.Length + 1).ToArray();
            var current = new int[actual.Length + 1];
            for (int i = 1; i <= reference.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= actual.Length; j++)
                    current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1),
                        previous[j - 1] + (reference[i - 1] == actual[j - 1] ? 0 : 1));
                var swap = previous;
                previous = current;
                current = swap;
            }
            return previous[actual.Length];
        }
    }
}
