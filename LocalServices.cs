using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Speech.Synthesis;

namespace BigButton
{
    sealed class LocalSpeech : IDisposable
    {
        SpeechRecognitionEngine input;
        readonly SpeechSynthesizer output;
        bool listening;

        public LocalSpeech()
        {
            SpeechSynthesizer candidate = null;
            try
            {
                candidate = new SpeechSynthesizer();
                var russian = candidate.GetInstalledVoices().FirstOrDefault(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "ru");
                if (russian == null) { candidate.Dispose(); return; }
                candidate.SelectVoice(russian.VoiceInfo.Name);
                candidate.Rate = -2;
                output = candidate;
            }
            catch { if (candidate != null) candidate.Dispose(); }
        }

        public bool Start(Action<string, float> recognized, Action failed)
        {
            try
            {
                Stop();
                var russian = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "ru");
                if (russian == null) return false;
                var engine = new SpeechRecognitionEngine(russian);
                input = engine;
                engine.SetInputToDefaultAudioDevice();
                var builder = new GrammarBuilder(new Choices(new[] { "Стоп", "Остановись", "Отмена" })) { Culture = russian.Culture };
                engine.LoadGrammar(new Grammar(builder));
                try { engine.LoadGrammar(new DictationGrammar()); } catch (InvalidOperationException) { }
                engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(1100);
                engine.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(1500);
                engine.SpeechRecognized += (sender, e) =>
                {
                    if (listening && engine == input) recognized(e.Result.Text, e.Result.Confidence);
                };
                engine.RecognizeCompleted += (sender, e) =>
                {
                    if (listening && engine == input) failed();
                };
                listening = true;
                engine.RecognizeAsync(RecognizeMode.Multiple);
                return true;
            }
            catch { Stop(); return false; }
        }

        public bool HasVoice { get { return output != null; } }

        public async System.Threading.Tasks.Task SpeakToEndAsync(string words, System.Threading.CancellationToken token)
        {
            if (output == null) throw new InvalidOperationException();
            Say(words);
            while (IsSpeaking) await System.Threading.Tasks.Task.Delay(35, token);
            await System.Threading.Tasks.Task.Delay(230, token);
        }

        public bool IsSpeaking { get { return output != null && output.State == SynthesizerState.Speaking; } }

        public void Say(string words)
        {
            if (output == null) return;
            try { output.SpeakAsyncCancelAll(); output.SpeakAsync(words); }
            catch (InvalidOperationException) { }
        }

        public void Quiet()
        {
            if (output != null) output.SpeakAsyncCancelAll();
        }

        public void Stop()
        {
            listening = false;
            SpeechRecognitionEngine old = input;
            input = null;
            if (old == null) return;
            try { old.RecognizeAsyncCancel(); } catch (InvalidOperationException) { }
            old.Dispose();
        }

        public void Dispose()
        {
            Stop();
            if (output != null) output.Dispose();
        }
    }

    static class TechnicalLog
    {
        public static string Folder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BigButtonDemo"); } }
        public static void Write(string eventCode)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string path = Path.Combine(Folder, "events.log");
                if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024) File.WriteAllText(path, "");
                File.AppendAllText(path, DateTimeOffset.UtcNow.ToString("o") + " " + eventCode + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    static class Audio
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class DeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDeviceEnumerator
        {
            void EnumAudioEndpoints(int flow, int stateMask, out IntPtr devices);
            void GetDefaultAudioEndpoint(int flow, int role, out IDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDevice
        {
            void Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IVolume
        {
            void RegisterControlChangeNotify(IntPtr callback);
            void UnregisterControlChangeNotify(IntPtr callback);
            void GetChannelCount(out uint channels);
            void SetMasterVolumeLevel(float level, ref Guid context);
            void SetMasterVolumeLevelScalar(float level, ref Guid context);
            void GetMasterVolumeLevel(out float level);
            void GetMasterVolumeLevelScalar(out float level);
        }

        public static int Change(float delta) { return SetOrChange(delta, false); }

        public static int SetPercent(int percent)
        {
            if (percent < 0 || percent > 100) throw new ArgumentOutOfRangeException("percent");
            return SetOrChange(percent / 100f, true);
        }

        static int SetOrChange(float delta, bool absolute)
        {
            IDeviceEnumerator devices = (IDeviceEnumerator)new DeviceEnumerator();
            IDevice endpoint = null;
            object raw = null;
            try
            {
                devices.GetDefaultAudioEndpoint(0, 1, out endpoint);
                Guid id = typeof(IVolume).GUID;
                endpoint.Activate(ref id, 23, IntPtr.Zero, out raw);
                var volume = (IVolume)raw;
                float current;
                volume.GetMasterVolumeLevelScalar(out current);
                if (absolute || delta != 0)
                {
                    Guid context = Guid.Empty;
                    volume.SetMasterVolumeLevelScalar(Math.Min(1f, Math.Max(0f, absolute ? delta : current + delta)), ref context);
                    volume.GetMasterVolumeLevelScalar(out current);
                }
                return (int)Math.Round(current * 100);
            }
            finally
            {
                if (raw != null) Marshal.ReleaseComObject(raw);
                if (endpoint != null) Marshal.ReleaseComObject(endpoint);
                Marshal.ReleaseComObject(devices);
            }
        }

    }
}

