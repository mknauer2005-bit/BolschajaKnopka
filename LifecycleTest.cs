using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace BigButton
{
    sealed partial class MainWindow
    {
        internal async void RunLifecycleTest()
        {
            var checks = new List<string>();
            int exit = 1;
            try
            {
                await ArmWakeWord();
                if (!wakeArmed) throw new Exception("Initial microphone not ready");
                await HideForTomaAsync();
                if (IsVisible || floating.IsVisible || !wakeArmed || closing) throw new Exception("Hide lost wake listener");
                checks.Add("Hide removed both windows and kept name listener active");
                RestoreMain();
                if (!IsVisible) throw new Exception("Restore did not show main window");
                checks.Add("Hidden screen restored");
                Close();
                for (int i = 0; i < 30 && !wakeArmed; i++) await Task.Delay(100);
                if (closing || IsVisible || !wakeArmed) throw new Exception("Ordinary close exited or lost microphone");
                checks.Add("Ordinary Close cancelled application exit and rearmed microphone");
                await HandlePowerModeAsync(PowerModes.Suspend);
                if (wakeArmed) throw new Exception("Suspend kept capture active");
                await HandlePowerModeAsync(PowerModes.Resume);
                if (!wakeArmed || IsVisible) throw new Exception("Resume recovery failed");
                checks.Add("Shared suspend/resume handler stopped and reopened microphone (simulated notifications)");
                exit = 0;
            }
            catch (Exception ex) { checks.Add(ex.ToString()); }
            finally
            {
                GoshaDiagnostics.WriteReport(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lifecycle-test.jsonl"), "lifecycle_test", new { passed = exit == 0, checks = checks });
                allowApplicationExit = true;
                Application.Current.Shutdown(exit);
            }
        }
    }
}
