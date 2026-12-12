using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace BigButton
{
    sealed class PortableSpeech : IDisposable
    {
        static readonly string Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "speech");
        static readonly string ModelPath = Path.Combine(Root, "vosk-model-small-ru-0.22");
        static readonly string PiperPath = Path.Combine(Root, "piper", "piper.exe");
        const int SampleRate = 16000;
        IntPtr model;
        int recognitionEpoch;
        internal void ResetRecognition() { Interlocked.Increment(ref recognitionEpoch); }
        CancellationTokenSource listening;
        Task capture = Task.FromResult(true);

        public bool Available { get { return File.Exists(Path.Combine(Root, "libvosk.dll")) && Directory.Exists(ModelPath); } }
        public bool HasVoice { get { return File.Exists(PiperPath) && File.Exists(VoicePath) && File.Exists(VoicePath + ".json"); } }
        static string VoicePath { get { return Path.Combine(Root, "ru_RU-dmitri-medium.onnx"); } }

        public Task StartAsync(Action<string, float> result, Action failure, Action activity = null, Action<IntPtr, int> audio = null, Action<string, float, int, long> detailed = null, string grammar = null)
        {
            Stop();
            var cancellation = new CancellationTokenSource();
            listening = cancellation;
            var ready = new TaskCompletionSource<bool>();
            capture = Task.Run(() =>
            {
                try
                {
                    if (model == IntPtr.Zero)
                    {
                        Vosk.Initialize(Path.Combine(Root, "libvosk.dll"));
                        Vosk.SetLogLevel(-1);
                        model = Vosk.NewModel(Utf8(ModelPath));
                        if (model == IntPtr.Zero) throw new InvalidOperationException();
                    }
                    cancellation.Token.ThrowIfCancellationRequested();
                    using (var microphone = new Microphone())
                    {
                    IntPtr recognizer = CreateRecognizer(grammar);
                    if (recognizer == IntPtr.Zero) throw new InvalidOperationException();
                    Vosk.SetWords(recognizer, 1);
                    int epoch = Volatile.Read(ref recognitionEpoch);
                    long ticks = 0;
                    try
                    {
                        {
                            ready.TrySetResult(true);
                            while (!cancellation.IsCancellationRequested)
                            {
                                microphone.Pump((data, length) =>
                                {
                                    if (audio != null) audio(data, length);
                                    int nextEpoch = Volatile.Read(ref recognitionEpoch);
                                    if (nextEpoch != epoch)
                                    {
                                        Vosk.FreeRecognizer(recognizer);
                                        recognizer = IntPtr.Zero;
                                        recognizer = CreateRecognizer(grammar);
                                        if (recognizer == IntPtr.Zero) throw new InvalidOperationException();
                                        Vosk.SetWords(recognizer, 1);
                                        epoch = nextEpoch;
                                        ticks = 0;
                                        return;
                                    }
                                    long start = Stopwatch.GetTimestamp();
                                    bool complete = Vosk.AcceptWaveform(recognizer, data, length) != 0;
                                    ticks += Stopwatch.GetTimestamp() - start;
                                    if (complete)
                                    {
                                        long processingMs = ticks * 1000 / Stopwatch.Frequency;
                                        ticks = 0;
                                        ReadResult(Vosk.Result(recognizer), result, detailed, processingMs);
                                    }
                                    else if (activity != null && HasPartial(Vosk.PartialResult(recognizer))) activity();
                                });
                                if (cancellation.Token.WaitHandle.WaitOne(15)) break;
                            }
                        }
                    }
                    finally { if (recognizer != IntPtr.Zero) Vosk.FreeRecognizer(recognizer); }
                    }
                }
                catch (Exception ex)
                {
                    GoshaDiagnostics.Write("recognition_error", new { model = WhisperSpeech.ModelName(SpeechEngine.Vosk), durationMs = 0, text = "",
                        processingMs = 0, reason = "capture_error", error = ex.Message });
                    if (!ready.TrySetException(ex) && !cancellation.IsCancellationRequested) failure();
                }
            });
            return ready.Task;
        }

        public void Stop()
        {
            var current = listening;
            if (current != null) current.Cancel();
        }

        public async Task StopAsync()
        {
            var current = listening;
            Stop();
            listening = null;
            await capture;
            if (current != null) current.Dispose();
        }

        internal async Task SpeakAsync(string words, CancellationToken token, Action<string> trace = null)
        {
            using (var output = new MemoryStream())
            using (var process = Process.Start(new ProcessStartInfo(PiperPath, "--model \"" + VoicePath + "\" --output_raw --length_scale 1.12")
            {
                WorkingDirectory = Path.GetDirectoryName(PiperPath), UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            }))
            using (token.Register(() => { try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } }))
            {
                if (trace != null) trace("piper_started");
                var drain = process.StandardError.ReadToEndAsync();
                var capture = process.StandardOutput.BaseStream.CopyToAsync(output);
                byte[] input = Encoding.UTF8.GetBytes(words.Replace('\r', ' ').Replace('\n', ' ') + "\n");
                await process.StandardInput.BaseStream.WriteAsync(input, 0, input.Length, token);
                process.StandardInput.BaseStream.Close();
                if (trace != null) trace("piper_input_sent");
                await capture;
                await drain;
                if (trace != null) trace("piper_output_captured");
                process.WaitForExit();
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0 || output.Length < 100) throw new InvalidOperationException();
                using (var wav = new MemoryStream())
                using (var writer = new BinaryWriter(wav))
                {
                    byte[] pcm = output.ToArray();
                    writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                    writer.Write(36 + pcm.Length);
                    writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                    writer.Write(16); writer.Write((short)1); writer.Write((short)1);
                    writer.Write(22050); writer.Write(44100); writer.Write((short)2); writer.Write((short)16);
                    writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(pcm.Length); writer.Write(pcm); writer.Flush();
                    wav.Position = 0;
                    using (var player = new SoundPlayer(wav))
                    {
                        token.ThrowIfCancellationRequested();
                        using (token.Register(player.Stop))
                        {
                            if (trace != null) trace("playback_started");
                            await Task.Run(() => player.PlaySync(), token);
                            if (trace != null) trace("playback_finished");
                            await Task.Delay(250, token);
                        }
                    }
                }
            }
        }

        IntPtr CreateRecognizer(string grammar)
        {
            return grammar == null ? Vosk.NewRecognizer(model, SampleRate) :
                Vosk.NewGrammarRecognizer(model, SampleRate, Utf8(grammar));
        }

        void LoadModel()
        {
            if (model != IntPtr.Zero) return;
            Vosk.Initialize(Path.Combine(Root, "libvosk.dll"));
            Vosk.SetLogLevel(-1);
            model = Vosk.NewModel(Utf8(ModelPath));
            if (model == IntPtr.Zero) throw new InvalidOperationException();
        }

        internal static string RecognizeFile(string path)
        {
            using (var speech = new PortableSpeech()) return speech.RecognizeWave(path);
        }

        internal string RecognizeWave(string path, string grammar = null)
        {
            LoadModel();
            IntPtr recognizer = CreateRecognizer(grammar);
            if (recognizer == IntPtr.Zero) throw new InvalidOperationException();
            Vosk.SetWords(recognizer, 1);
            try
            {
                var words = new List<string>();
                Action<string, float> add = (text, confidence) => { words.Add(text); GoshaDiagnostics.Write("speech_file_result", new { text = text, confidence = confidence, keywordGrammar = grammar != null }); };
                using (var input = new BinaryReader(File.OpenRead(path)))
                {
                    if (Encoding.ASCII.GetString(input.ReadBytes(4)) != "RIFF") throw new InvalidDataException();
                    input.ReadInt32();
                    if (Encoding.ASCII.GetString(input.ReadBytes(4)) != "WAVE") throw new InvalidDataException();
                    bool formatOk = false;
                    while (input.BaseStream.Position + 8 <= input.BaseStream.Length)
                    {
                        string chunk = Encoding.ASCII.GetString(input.ReadBytes(4));
                        int size = input.ReadInt32();
                        if (size < 0 || size > input.BaseStream.Length - input.BaseStream.Position) throw new InvalidDataException();
                        long end = input.BaseStream.Position + size + (size & 1);
                        if (chunk == "fmt " && size >= 16)
                        {
                            short format = input.ReadInt16(), channels = input.ReadInt16();
                            int rate = input.ReadInt32();
                            input.ReadInt32(); input.ReadInt16();
                            formatOk = format == 1 && channels == 1 && rate == SampleRate && input.ReadInt16() == 16;
                        }
                        if (chunk == "data")
                        {
                            if (!formatOk || size % 2 != 0) throw new InvalidDataException("Expected 16 kHz 16-bit mono PCM.");
                            while (size > 0)
                            {
                                byte[] samples = input.ReadBytes(Math.Min(4000, size));
                                size -= samples.Length;
                                var pin = GCHandle.Alloc(samples, GCHandleType.Pinned);
                                try { if (Vosk.AcceptWaveform(recognizer, pin.AddrOfPinnedObject(), samples.Length) != 0) ReadResult(Vosk.Result(recognizer), add); }
                                finally { pin.Free(); }
                            }
                            break;
                        }
                        input.BaseStream.Position = end;
                    }
                }
                ReadResult(Vosk.FinalResult(recognizer), add);
                return String.Join(" ", words);
            }
            finally { Vosk.FreeRecognizer(recognizer); }
        }

        static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes(value + "\0"); }

        static bool HasPartial(IntPtr result)
        {
            if (result == IntPtr.Zero) return false;
            var bytes = new List<byte>();
            byte value;
            while (bytes.Count < 65536 && (value = Marshal.ReadByte(result, bytes.Count)) != 0) bytes.Add(value);
            var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(bytes.ToArray()));
            object partial;
            return parsed.TryGetValue("partial", out partial) && !String.IsNullOrWhiteSpace(partial as string);
        }

        static void ReadResult(IntPtr result, Action<string, float> callback,
            Action<string, float, int, long> detailed = null, long processingMs = 0)
        {
            if (result == IntPtr.Zero) return;
            var bytes = new List<byte>();
            byte value;
            while (bytes.Count < 65536 && (value = Marshal.ReadByte(result, bytes.Count)) != 0) bytes.Add(value);
            var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(bytes.ToArray()));
            string text = (string)parsed["text"];
            if (String.IsNullOrWhiteSpace(text)) return;
            object details;
            float confidence = 0;
            double first = 0, last = 0;
            if (parsed.TryGetValue("result", out details))
            {
                float sum = 0;
                int count = 0;
                foreach (var item in (System.Collections.IEnumerable)details)
                {
                    var fields = (Dictionary<string, object>)item;
                    sum += Convert.ToSingle(fields["conf"], System.Globalization.CultureInfo.InvariantCulture);
                    if (count == 0) first = Convert.ToDouble(fields["start"]);
                    last = Convert.ToDouble(fields["end"]);
                    count++;
                }
                if (count > 0) confidence = sum / count;
            }
            if (detailed != null) detailed(text, confidence, (int)Math.Round((last - first) * 1000), processingMs);
            else callback(text, confidence);
        }

        public void Dispose()
        {
            Stop();
            capture.ContinueWith(_ =>
            {
                if (model != IntPtr.Zero) { Vosk.FreeModel(model); model = IntPtr.Zero; }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        static class Vosk
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
            static IntPtr module;
            public static void Initialize(string path)
            {
                if (module == IntPtr.Zero) module = LoadLibraryEx(path, IntPtr.Zero, 0x1100);
                if (module == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            }
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_set_log_level")] public static extern void SetLogLevel(int value);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_model_new")] public static extern IntPtr NewModel(byte[] path);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_model_free")] public static extern void FreeModel(IntPtr model);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_new")] public static extern IntPtr NewRecognizer(IntPtr model, float rate);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_new_grm")] public static extern IntPtr NewGrammarRecognizer(IntPtr model, float rate, byte[] grammar);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_set_words")] public static extern void SetWords(IntPtr recognizer, int enabled);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_free")] public static extern void FreeRecognizer(IntPtr recognizer);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_accept_waveform")] public static extern int AcceptWaveform(IntPtr recognizer, IntPtr data, int bytes);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_partial_result")] public static extern IntPtr PartialResult(IntPtr recognizer);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_result")] public static extern IntPtr Result(IntPtr recognizer);
            [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_final_result")] public static extern IntPtr FinalResult(IntPtr recognizer);
        }

        sealed class Microphone : IDisposable
        {
            [StructLayout(LayoutKind.Sequential, Pack = 2)]
            struct Format
            {
                public short Tag, Channels;
                public int Rate, Average;
                public short Align, Bits, Extra;
            }
            [StructLayout(LayoutKind.Sequential)]
            struct Header
            {
                public IntPtr Data;
                public int Length, Recorded;
                public IntPtr User;
                public int Flags, Loops;
                public IntPtr Next, Reserved;
            }
            static readonly int HeaderSize = Marshal.SizeOf(typeof(Header));
            readonly List<IntPtr> buffers = new List<IntPtr>();
            IntPtr device;
            int inputRate;
            readonly short[] downsampled = new short[1600];

            [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr device, uint id, ref Format format, IntPtr callback, IntPtr user, uint flags);
            [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr device, IntPtr header, int size);
            [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr device, IntPtr header, int size);
            [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr device, IntPtr header, int size);
            [DllImport("winmm.dll")] static extern int waveInStart(IntPtr device);
            [DllImport("winmm.dll")] static extern int waveInReset(IntPtr device);
            [DllImport("winmm.dll")] static extern int waveInClose(IntPtr device);

            public Microphone()
            {
                int result = 0;
                foreach (int candidate in new[] { SampleRate, 48000, 32000 })
                {
                    var format = new Format { Tag = 1, Channels = 1, Rate = candidate, Average = candidate * 2, Align = 2, Bits = 16 };
                    result = waveInOpen(out device, UInt32.MaxValue, ref format, IntPtr.Zero, IntPtr.Zero, 0);
                    if (result == 0) { inputRate = candidate; break; }
                    if (result != 32) break;
                }
                Check(result, "waveInOpen");
                try
                {
                    for (int i = 0; i < 4; i++)
                    {
                        int length = inputRate / 5;
                        var header = new Header { Length = length, Data = Marshal.AllocHGlobal(length) };
                        IntPtr pointer = Marshal.AllocHGlobal(HeaderSize);
                        Marshal.StructureToPtr(header, pointer, false);
                        buffers.Add(pointer);
                        Check(waveInPrepareHeader(device, pointer, HeaderSize), "waveInPrepareHeader");
                        Check(waveInAddBuffer(device, pointer, HeaderSize), "waveInAddBuffer");
                    }
                    Check(waveInStart(device), "waveInStart");
                }
                catch { Dispose(); throw; }
            }

            public void Pump(Action<IntPtr, int> process)
            {
                foreach (IntPtr pointer in buffers)
                {
                    var header = (Header)Marshal.PtrToStructure(pointer, typeof(Header));
                    if ((header.Flags & 1) == 0) continue;
                    if (header.Recorded > 0)
                    {
                        if (inputRate == SampleRate) process(header.Data, header.Recorded);
                        else
                        {
                            int ratio = inputRate / SampleRate;
                            int count = Math.Min(downsampled.Length, header.Recorded / (2 * ratio));
                            for (int i = 0; i < count; i++)
                            {
                                int sum = 0;
                                for (int sample = 0; sample < ratio; sample++)
                                    sum += Marshal.ReadInt16(header.Data, 2 * (i * ratio + sample));
                                downsampled[i] = (short)(sum / ratio);
                            }
                            var pin = GCHandle.Alloc(downsampled, GCHandleType.Pinned);
                            try { process(pin.AddrOfPinnedObject(), count * 2); }
                            finally { pin.Free(); }
                        }
                    }
                    Check(waveInAddBuffer(device, pointer, HeaderSize), "waveInAddBuffer");
                }
            }

            public void Dispose()
            {
                waveInReset(device);
                foreach (IntPtr pointer in buffers)
                {
                    waveInUnprepareHeader(device, pointer, HeaderSize);
                    Marshal.FreeHGlobal(((Header)Marshal.PtrToStructure(pointer, typeof(Header))).Data);
                    Marshal.FreeHGlobal(pointer);
                }
                buffers.Clear();
                waveInClose(device);
            }

            static void Check(int result, string operation) { if (result != 0) throw new InvalidOperationException(operation + " returned MMRESULT " + result); }
        }
    }
}





