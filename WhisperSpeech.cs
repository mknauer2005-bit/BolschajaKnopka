using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace BigButton
{
    enum SpeechEngine { Vosk, Base, Small }

    sealed class WhisperSpeech : IDisposable
    {
        static readonly string Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "speech", "whisper-v1.7.6");
        static readonly string Runtime = Path.Combine(Root, "runtime", "Release");
        static readonly string Server = Path.Combine(Runtime, "whisper-server.exe");
        const string VadModel = "ggml-silero-v5.1.2.bin";
        static readonly string Preference = Path.Combine(TechnicalLog.Folder, "speech-engine");
        HttpClient client;
        readonly object vadGate = new object();
        IntPtr vadContext;
        Process process;
        string endpoint;

        internal sealed class Result
        {
            public string Text = "";
            public string Reason;
            public double Confidence;
            public long ProcessingMs;
            public int DurationMs;
        }

        internal static SpeechEngine Selected
        {
            get
            {
                try
                {
                    if (File.Exists(Preference))
                    {
                        SpeechEngine engine;
                        if (Enum.TryParse(File.ReadAllText(Preference), out engine) && Enum.IsDefined(typeof(SpeechEngine), engine))
                            return engine;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return SpeechEngine.Vosk;
            }
        }

        internal static void Save(SpeechEngine engine)
        {
            Directory.CreateDirectory(TechnicalLog.Folder);
            File.WriteAllText(Preference, engine.ToString());
        }

        internal static string ModelName(SpeechEngine engine)
        {
            switch (engine)
            {
                case SpeechEngine.Base: return "ggml-base-q5_1";
                case SpeechEngine.Small: return "ggml-small-q5_1";
                default: return "vosk-model-small-ru-0.22";
            }
        }

        internal static bool Available(SpeechEngine engine)
        {
            return File.Exists(Server) && File.Exists(Path.Combine(Root, VadModel)) && File.Exists(Path.Combine(Root, ModelName(engine) + ".bin"));
        }

        internal async Task StartAsync(SpeechEngine engine, CancellationToken token, bool live = false)
        {
            if (!Available(engine)) throw new FileNotFoundException(ModelName(engine));
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            string requestPath = "/" + Guid.NewGuid().ToString("N");
            endpoint = "http://127.0.0.1:" + port + requestPath;
            client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(75)
            };
            if (live) StartVad();
            process = Process.Start(new ProcessStartInfo(Server,
                "--host 127.0.0.1 --port " + port + " --request-path " + requestPath +
                " --public no-public-content -l ru -t 2 -ng -nc -nf -bs 1 -bo 1 -sns -m ../../" + ModelName(engine) + ".bin")
            {
                WorkingDirectory = Runtime, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            });
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                startup.CancelAfter(TimeSpan.FromSeconds(20));
                while (true)
                {
                    startup.Token.ThrowIfCancellationRequested();
                    if (process.HasExited)
                        throw new InvalidOperationException("whisper-server exit 0x" + process.ExitCode.ToString("X8"));
                    try
                    {
                        using (var response = await client.GetAsync(endpoint + "/health", startup.Token).ConfigureAwait(false))
                            if (response.IsSuccessStatusCode) return;
                    }
                    catch (HttpRequestException) { }
                    await Task.Delay(150, startup.Token).ConfigureAwait(false);
                }
            }
        }

        internal Process Worker { get { return process; } }

        internal async Task<Result> RecognizeAsync(byte[] wav, int durationMs, CancellationToken token)
        {
            var elapsed = Stopwatch.StartNew();
            if (durationMs > 0 && !await Task.Run(() => ContainsSpeech(wav), token).ConfigureAwait(false))
                return new Result { Reason = "no_speech", DurationMs = durationMs, ProcessingMs = elapsed.ElapsedMilliseconds };
            using (var input = new MultipartFormDataContent())
            {
                input.Add(new ByteArrayContent(wav), "file", "phrase.wav");
                input.Add(new StringContent("verbose_json"), "response_format");
                // Each encoder frame spans 20 ms. Leave room for silence after the last word.
                int frames = (Math.Max(0, wav.Length - 44) / 640 + 128 + 127) / 128 * 128;
                int context = Math.Min(1500, Math.Max(512, frames));
                input.Add(new StringContent(context.ToString(CultureInfo.InvariantCulture)), "audio_ctx");
                using (var response = await client.PostAsync(endpoint + "/inference", input, token).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                        await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if (json.ContainsKey("error")) throw new InvalidDataException("Whisper inference failed");
                    // The server inserts a line separator after each segment, even inside words.
                    var result = new Result { Text = ((string)json["text"]).Replace("\n", "").Trim(), DurationMs = durationMs,
                        ProcessingMs = elapsed.ElapsedMilliseconds };
                    result.Confidence = 1;
                    bool hasSpeech = false;
                    bool hasNoise = false;
                    foreach (Dictionary<string, object> segment in (IEnumerable)json["segments"])
                    {
                        double noSpeech = Convert.ToDouble(segment["no_speech_prob"]);
                        if (noSpeech >= 0.6) { hasNoise = true; continue; }
                        hasSpeech = true;
                        double logProbability = 0;
                        int tokenCount = 0;
                        object words;
                        if (segment.TryGetValue("words", out words))
                            foreach (Dictionary<string, object> word in (IEnumerable)words)
                            {
                                logProbability += Math.Log(Math.Max(0.00001, Convert.ToDouble(word["probability"])));
                                tokenCount++;
                            }
                        result.Confidence = Math.Min(result.Confidence, tokenCount == 0 ? 0 : Math.Exp(logProbability / tokenCount));
                    }
                    if (!hasSpeech || result.Text.Length == 0) result.Reason = "no_speech";
                    else if (durationMs > 0 && result.Text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length >
                        (Math.Max(500, durationMs) / 1000.0) * 9) result.Reason = "implausible_transcript";
                    else if (hasNoise || result.Confidence < .60) result.Reason = "low_confidence";
                    return result;
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct VadParameters
        {
            public int Threads;
            [MarshalAs(UnmanagedType.I1)] public bool UseGpu;
            public int Device;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
        [DllImport("whisper.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_vad_init_from_file_with_params")]
        static extern IntPtr InitVad(byte[] model, VadParameters parameters);
        [DllImport("whisper.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_vad_detect_speech")]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool DetectSpeech(IntPtr context, float[] samples, int length);
        [DllImport("whisper.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_vad_n_probs")]
        static extern int ProbabilityCount(IntPtr context);
        [DllImport("whisper.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_vad_probs")]
        static extern IntPtr Probabilities(IntPtr context);
        [DllImport("whisper.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_vad_free")]
        static extern void FreeVad(IntPtr context);
        static IntPtr library;

        void StartVad()
        {
            if (library == IntPtr.Zero)
                library = LoadLibraryEx(Path.Combine(Runtime, "whisper.dll"), IntPtr.Zero, 0x1100);
            if (library == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            byte[] path = System.Text.Encoding.UTF8.GetBytes(Path.Combine(Root, VadModel) + "\0");
            vadContext = InitVad(path, new VadParameters { Threads = 1 });
            if (vadContext == IntPtr.Zero) throw new InvalidOperationException("Silero VAD initialization failed");
        }

        bool ContainsSpeech(byte[] wav)
        {
            // Live capture builds a canonical PCM16 WAV. Use Silero only as a gate, keeping the original waveform.
            var samples = new float[(wav.Length - 44) / 2];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = BitConverter.ToInt16(wav, 44 + 2 * i) / 32768f;
            lock (vadGate)
            {
                if (vadContext == IntPtr.Zero) throw new ObjectDisposedException("Silero VAD");
                if (!DetectSpeech(vadContext, samples, samples.Length))
                    throw new InvalidOperationException("Silero VAD inference failed");
                var probabilities = new float[ProbabilityCount(vadContext)];
                Marshal.Copy(Probabilities(vadContext), probabilities, 0, probabilities.Length);
                int voiced = 0;
                foreach (float probability in probabilities)
                {
                    voiced = probability >= .5f ? voiced + 1 : 0;
                    if (voiced >= 5) return true;
                }
                return false;
            }
        }

        public void Dispose()
        {
            lock (vadGate)
            {
                if (vadContext != IntPtr.Zero) { FreeVad(vadContext); vadContext = IntPtr.Zero; }
            }
            StopWorker();
        }

        internal void StopWorker()
        {
            if (client != null) { client.Dispose(); client = null; }
            if (process == null) return;
            try { if (!process.HasExited) { process.Kill(); process.WaitForExit(2000); } }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); process = null; }
        }

        internal static byte[] Wave(byte[] pcm)
        {
            using (var stream = new MemoryStream(44 + pcm.Length))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(0x46464952); writer.Write(36 + pcm.Length); writer.Write(0x45564157);
                writer.Write(0x20746d66); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
                writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
                writer.Write(0x61746164); writer.Write(pcm.Length); writer.Write(pcm);
                return stream.ToArray();
            }
        }
    }

    sealed class SpeechEndpoint : IDisposable
    {
        const int BytesPerMs = 32;
        const int LeadMs = 400;
        const int PauseMs = 1800;
        const int TailMs = 350;
        const int LimitMs = 45000;
        readonly Queue<byte[]> lead = new Queue<byte[]>();
        readonly MemoryStream phrase = new MemoryStream();
        readonly Action<byte[], int> completed;
        readonly Action<string, int> rejected;
        int leadBytes, quietBytes, voicedBytes;
        bool active, overLimit;
        double noise = 45;

        internal SpeechEndpoint(Action<byte[], int> completed, Action<string, int> rejected)
        {
            this.completed = completed;
            this.rejected = rejected;
        }

        internal void Push(IntPtr data, int length)
        {
            var frame = new byte[length];
            Marshal.Copy(data, frame, 0, length);
            double squares = 0, sum = 0;
            for (int i = 0; i < length; i += 2)
            {
                int sample = (short)(frame[i] | frame[i + 1] << 8);
                sum += sample;
                squares += (double)sample * sample;
            }
            int samples = length / 2;
            double mean = sum / samples;
            double rms = Math.Sqrt(Math.Max(0, squares / samples - mean * mean));
            bool voiced = rms >= Math.Max(105, noise * 2.8);
            if (!active && !voiced) noise = noise * .96 + Math.Min(rms, 250) * .04;
            if (!active && !voiced)
            {
                lead.Enqueue(frame);
                leadBytes += length;
                while (leadBytes > LeadMs * BytesPerMs && lead.Count > 1) leadBytes -= lead.Dequeue().Length;
                return;
            }
            if (!active)
            {
                active = true;
                foreach (var previous in lead) phrase.Write(previous, 0, previous.Length);
                lead.Clear();
            }
            if (!overLimit) phrase.Write(frame, 0, length);
            if (voiced) { voicedBytes += length; quietBytes = 0; }
            else quietBytes += length;
            if (phrase.Length > LimitMs * BytesPerMs) overLimit = true;
            if (quietBytes < PauseMs * BytesPerMs) return;

            int lengthMs = (int)(Math.Max(0, phrase.Length - quietBytes - leadBytes)) / BytesPerMs;
            if (overLimit) rejected("phrase_too_long", LimitMs);
            else if (voicedBytes < 200 * BytesPerMs) rejected("short_sound", lengthMs);
            else
            {
                phrase.SetLength(phrase.Length - quietBytes + TailMs * BytesPerMs);
                completed(phrase.ToArray(), lengthMs);
            }
            Reset();
        }

        internal void Reset()
        {
            lead.Clear();
            leadBytes = quietBytes = voicedBytes = 0;
            phrase.SetLength(0);
            active = overLimit = false;
        }

        public void Dispose() { phrase.Dispose(); }
    }
}
