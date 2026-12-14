using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace BigButton
{
    static class LifecycleSettings
    {
        static readonly string PauseFile = Path.Combine(TechnicalLog.Folder, "maintenance-paused");
        internal const string ExitEvent = @"Local\GoshaOwnerMaintenanceExit";
        internal const string ShowEvent = @"Local\GoshaShowMainWindow";
        internal const string ResumeEvent = @"Local\GoshaResumeWakeListener";
        internal static void RecoverRunning()
        {
            try { using (var signal = EventWaitHandle.OpenExisting(ResumeEvent)) signal.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
        }
        internal static void ShowRunning()
        {
            try { using (var signal = EventWaitHandle.OpenExisting(ShowEvent)) signal.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
        }
        internal static bool Paused { get { return File.Exists(PauseFile); } }
        internal static void Pause() { Directory.CreateDirectory(TechnicalLog.Folder); File.WriteAllText(PauseFile, DateTimeOffset.Now.ToString("o")); }
        internal static void Resume() { if (File.Exists(PauseFile)) File.Delete(PauseFile); }
        internal static int RequestOwnerExit()
        {
            Pause();
            try { using (var signal = EventWaitHandle.OpenExisting(ExitEvent)) signal.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
            return 0;
        }
    }

    sealed partial class MainWindow
    {
        bool hiddenForToma, allowApplicationExit, powerSuspended;
        readonly SemaphoreSlim lifecycleGate = new SemaphoreSlim(1, 1);
        EventWaitHandle ownerExitSignal;
        RegisteredWaitHandle ownerExitWait;
        EventWaitHandle showSignal;
        RegisteredWaitHandle showWait;
        EventWaitHandle resumeSignal;
        RegisteredWaitHandle resumeWait;
        DateTime lastResumeUtc = DateTime.MinValue;

        bool NormalLaunch
        {
            get { var args = Environment.GetCommandLineArgs(); return args.Length == 1 || (args.Length == 2 && args[1] == "--startup"); }
        }
        bool LifecycleEnabled { get { return NormalLaunch || Array.IndexOf(Environment.GetCommandLineArgs(), "--lifecycle-test") >= 0; } }
        internal void PrepareForSessionEnd() { allowApplicationExit = true; }

        void InitializeLifecycle()
        {
            Closing += async (s, e) =>
            {
                if (!LifecycleEnabled || allowApplicationExit || closing) return;
                e.Cancel = true;
                await HideForTomaAsync();
            };
            if (NormalLaunch)
            {
                ownerExitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, LifecycleSettings.ExitEvent);
                ownerExitWait = ThreadPool.RegisterWaitForSingleObject(ownerExitSignal,
                    (state, timedOut) => Dispatcher.BeginInvoke(new Action(() => ExitForOwner(true))), null, Timeout.Infinite, false);
                showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, LifecycleSettings.ShowEvent);
                showWait = ThreadPool.RegisterWaitForSingleObject(showSignal,
                    (state, timedOut) => Dispatcher.BeginInvoke(new Action(RestoreMain)), null, Timeout.Infinite, false);
                resumeSignal = new EventWaitHandle(false, EventResetMode.AutoReset, LifecycleSettings.ResumeEvent);
                resumeWait = ThreadPool.RegisterWaitForSingleObject(resumeSignal,
                    (state, timedOut) => Dispatcher.BeginInvoke(new Action(async () => await HandlePowerModeAsync(PowerModes.Resume))), null, Timeout.Infinite, false);
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
            }
            Closed += (s, e) =>
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                if (ownerExitWait != null) ownerExitWait.Unregister(null);
                if (ownerExitSignal != null) ownerExitSignal.Dispose();
                if (showWait != null) showWait.Unregister(null);
                if (showSignal != null) showSignal.Dispose();
                if (resumeWait != null) resumeWait.Unregister(null);
                if (resumeSignal != null) resumeSignal.Dispose();
            };
        }

        async Task HideForTomaAsync()
        {
            await lifecycleGate.WaitAsync();
            try
            {
                if (closing) return;
                DisarmWakeWord(); EndConversation(); StopMcp(); CancelTask(); CloseHint();
                hiddenForToma = true;
                floating.Hide(); ShowInTaskbar = false; Hide();
                await portable.StopAsync();
                if (!powerSuspended)
                {
                    await ArmWakeWord();
                    if (!wakeArmed) RestoreMain();
                }
                GoshaDiagnostics.Write("hidden_waiting_for_name", new { microphoneReady = wakeArmed });
            }
            catch (Exception ex) { GoshaDiagnostics.Write("hide_recovery_error", new { error = ex.ToString() }); }
            finally { lifecycleGate.Release(); }
        }

        void ExitForOwner(bool pauseRecovery)
        {
            if (closing) return;
            if (pauseRecovery) LifecycleSettings.Pause();
            GoshaDiagnostics.Write("owner_exit", new { recoveryPaused = pauseRecovery });
            allowApplicationExit = true;
            Close();
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(async () => await HandlePowerModeAsync(e.Mode)));
        }

        internal async Task HandlePowerModeAsync(PowerModes mode)
        {
            await lifecycleGate.WaitAsync();
            try
            {
                if (closing) return;
                if (mode == PowerModes.Suspend)
                {
                    powerSuspended = true;
                    lastResumeUtc = DateTime.MinValue;
                    DisarmWakeWord(); EndConversation(); StopMcp(); CancelTask(); CloseHint();
                    await portable.StopAsync();
                    GoshaDiagnostics.Write("power_suspend", new { microphoneStopped = true });
                }
                else if (mode == PowerModes.Resume)
                {
                    if ((DateTime.UtcNow - lastResumeUtc).TotalSeconds < 10) return;
                    lastResumeUtc = DateTime.UtcNow;
                    powerSuspended = false;
                    DisarmWakeWord(); EndConversation(); StopMcp(); CancelTask(); CloseHint();
                    await portable.StopAsync();
                    // Devices may not be ready when Windows first sends Resume.
                    for (int attempt = 0; attempt < 3 && !closing; attempt++)
                    {
                        await Task.Delay(attempt == 0 ? 1500 : 2500);
                        await ArmWakeWord();
                        if (wakeArmed) break;
                    }
                    GoshaDiagnostics.Write("power_resume", new { microphoneReady = wakeArmed, hidden = hiddenForToma });
                    if (!wakeArmed) RestoreMain();
                }
            }
            catch (Exception ex) { GoshaDiagnostics.Write("power_recovery_error", new { error = ex.ToString() }); }
            finally { lifecycleGate.Release(); }
        }
    }
}
