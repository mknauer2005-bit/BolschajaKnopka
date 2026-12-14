using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace BigButton
{
    static class OfficialChat
    {
        internal static readonly Uri Home = new Uri("https://chatgpt.com/");
        internal static readonly Uri Usage = new Uri("https://chatgpt.com/settings/usage");
        internal static readonly Uri ComputerUseGuide = new Uri("https://learn.chatgpt.com/docs/computer-use");

        public static void Open(Uri address)
        {
            if (address != Home && address != Usage && address != ComputerUseGuide) throw new InvalidOperationException();
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        }
    }

    static class StartupSettings
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "BigButtonDemo";

        internal static void SetEnabled(bool enabled)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled)
                    key.SetValue(ValueName, "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" --startup");
                else key.DeleteValue(ValueName, false);
            }
        }

        internal static bool IsEnabled()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            using (var approved = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"))
            {
                string expected = "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\"";
                var state = approved == null ? null : approved.GetValue(ValueName) as byte[];
                string actual = key == null ? null : Convert.ToString(key.GetValue(ValueName));
                return key != null && (String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase) || String.Equals(actual, expected + " --startup", StringComparison.OrdinalIgnoreCase)) &&
                    (state == null || state.Length == 0 || state[0] != 3);
            }
        }
    }
}

