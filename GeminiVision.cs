using System;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace BigButton
{
    static class GeminiVision
    {
        static readonly string Flag = Path.Combine(TechnicalLog.Folder, "vision-enabled");
        internal static bool Enabled { get { return File.Exists(Flag); } }
        internal static void SetEnabled(bool value)
        {
            if (value) { Directory.CreateDirectory(TechnicalLog.Folder); File.WriteAllText(Flag, "1"); }
            else File.Delete(Flag);
        }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr handle);

        static readonly Regex Private = new Regex(@"password|passkey|credential|login|sign.?in|bank|payment|checkout|account|api.?key|token|secret|wallet|mail|парол|секрет|банк|плат[её]ж|оплат|войти|почт|уч[её]тн|ключ|кошел", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal sealed class Frame
        {
            public string Base64;
            public int Width, Height;
        }

        internal static Frame Capture(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Enabled) throw new InvalidOperationException("Владелец ещё не разрешил передачу изображения окна в Google.");
            IntPtr hwnd = GetForegroundWindow();
            uint pid;
            if (hwnd == IntPtr.Zero || IsIconic(hwnd) || GetWindowThreadProcessId(hwnd, out pid) == 0 || pid == (uint)Process.GetCurrentProcess().Id)
                throw new InvalidOperationException("Откройте нужное окно на экране.");
            using (var app = Process.GetProcessById((int)pid))
            {
                if (Private.IsMatch(app.ProcessName) || Regex.IsMatch(app.ProcessName, @"^(powershell|pwsh|cmd|regedit|mmc|wt|windowsterminal|taskmgr|control|credentialuibroker)$", RegexOptions.IgnoreCase))
                    throw new InvalidOperationException("Это окно не подходит для передачи изображения.");
            }
            var root = AutomationElement.FromHandle(hwnd);
            if (Private.IsMatch(root.Current.Name ?? "")) throw new InvalidOperationException("Окно может содержать личные данные.");
            var password = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsPasswordProperty, true));
            if (password != null) throw new InvalidOperationException("В окне найдено поле пароля.");
            var bounds = DesktopGuide.WindowBounds(hwnd);
            if (bounds.IsEmpty) throw new InvalidOperationException("Окно недоступно.");
            var requested = Rectangle.FromLTRB((int)bounds.Left, (int)bounds.Top, (int)bounds.Right, (int)bounds.Bottom);
            var screen = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
            var crop = Rectangle.Intersect(requested, screen);
            if (crop.Width < 80 || crop.Height < 80 || crop.Width > 8000 || crop.Height > 8000)
                throw new InvalidOperationException("Размер окна не подходит для снимка.");
            using (var bitmap = new Bitmap(crop.Width, crop.Height))
            {
                using (var g = Graphics.FromImage(bitmap)) g.CopyFromScreen(crop.Location, Point.Empty, crop.Size);
                if (GetForegroundWindow() != hwnd || DesktopGuide.WindowBounds(hwnd) != bounds)
                    throw new InvalidOperationException("Окно изменилось во время снимка.");
                token.ThrowIfCancellationRequested();
                double scale = Math.Min(1.0, 1440.0 / Math.Max(crop.Width, crop.Height));
                int w = Math.Max(1, (int)(crop.Width * scale)), h = Math.Max(1, (int)(crop.Height * scale));
                using (var image = new Bitmap(bitmap, w, h))
                using (var bytes = new MemoryStream())
                {
                    image.Save(bytes, ImageFormat.Jpeg);
                    return new Frame { Base64 = Convert.ToBase64String(bytes.ToArray()), Width = w, Height = h };
                }
            }
        }
    }
}
