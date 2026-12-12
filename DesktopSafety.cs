using System;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace BigButton
{
    static class DesktopSafety
    {
        internal static readonly Regex RestrictedProcess = new Regex(@"^(powershell(?:_ise)?|pwsh|cmd|wscript|cscript|mshta|regedit|mmc|wt|windowsterminal|taskmgr|control|rundll32|msiexec|certmgr|services|windowsdefender|securityhealth|credentialuibroker|python(?:w|[0-9.]+)?|py|node|bash|sh|wsl|shutdown|logoff|diskpart|format|bcdedit|cleanmgr|unins.*|uninstall.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // Risk markers, not an allow-list of ordinary controls. Fail closed if
        // a decision dialog cannot be inspected. Hints and reading remain available.
        static readonly Regex DataLoss = new Regex(@"don't save|do not save|discard|without saving|not save|не сохраня|без сохран|не збер|verwerfen|nicht speichern|replace|overwrite|заменить|перезапис|ersetzen|delete (?:file|folder)|удалить (?:файл|папк)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool NeedsHumanDecision(AutomationElement root)
        {
            try
            {
                if (DataLoss.IsMatch(root.Current.Name ?? "")) return true;
                int visited = 0;
                return HasDecision(root, 0, ref visited);
            }
            catch (ElementNotAvailableException) { return true; }
            catch (System.Runtime.InteropServices.COMException) { return true; }
        }

        static bool HasDecision(AutomationElement element, int depth, ref int visited)
        {
            if (depth > 10 || visited >= 250) return false;
            var walker = TreeWalker.ControlViewWalker;
            for (var child = walker.GetFirstChild(element); child != null && visited++ < 250; child = walker.GetNextSibling(child))
            {
                var info = child.Current;
                if (info.IsOffscreen) continue;
                if ((info.ControlType == ControlType.Button || info.ControlType == ControlType.Text) && DataLoss.IsMatch(info.Name ?? "")) return true;
                if (info.ControlType != ControlType.Edit && info.ControlType != ControlType.Document &&
                    info.ControlType != ControlType.List && info.ControlType != ControlType.Tree &&
                    info.ControlType != ControlType.MenuBar && info.ControlType != ControlType.ToolBar &&
                    HasDecision(child, depth + 1, ref visited)) return true;
            }
            return false;
        }
    }
}
