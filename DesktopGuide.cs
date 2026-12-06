using System;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace BigButton
{
    static class DesktopGuide
    {
        internal sealed class Target
        {
            public IntPtr Window;
            public Rect WindowBounds;
            public Rect ButtonBounds;
            public AutomationElement Element;

        }

        [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr handle, out NativeRect bounds);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr handle, IntPtr above, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr handle, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr handle, int index, IntPtr value);

        internal static Rect WindowBounds(IntPtr handle)
        {
            NativeRect native;
            if (!GetWindowRect(handle, out native) || native.Right <= native.Left || native.Bottom <= native.Top) return Rect.Empty;
            return new Rect(native.Left, native.Top, native.Right - native.Left, native.Bottom - native.Top);
        }

        internal static Window Show(Target target)
        {
            if (GetForegroundWindow() != target.Window || WindowBounds(target.Window) != target.WindowBounds) return null;
            if (target.Element != null && (target.Element.Current.IsOffscreen || !target.Element.Current.IsEnabled || target.Element.Current.BoundingRectangle != target.ButtonBounds)) return null;
            var button = target.ButtonBounds;
            var crop = new Int32Rect((int)button.X, (int)button.Y, (int)button.Width, (int)button.Height);
            BitmapImage screenshot;
            using (var bitmap = new System.Drawing.Bitmap(crop.Width, crop.Height))
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            using (var bytes = new MemoryStream())
            {
                graphics.CopyFromScreen(crop.X, crop.Y, 0, 0, bitmap.Size);
                bitmap.Save(bytes, ImageFormat.Png);
                bytes.Position = 0;
                screenshot = new BitmapImage();
                screenshot.BeginInit();
                screenshot.CacheOption = BitmapCacheOption.OnLoad;
                screenshot.StreamSource = bytes;
                screenshot.EndInit();
                screenshot.Freeze();
            }
            if (GetForegroundWindow() != target.Window || WindowBounds(target.Window) != target.WindowBounds) return null;

            int width = Math.Max(365, crop.Width + 310);
            var monitor = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(crop.X, crop.Y)).Bounds;
            bool labelOnLeft = crop.X + width > monitor.Right && crop.X + crop.Width + 4 - width >= monitor.Left;
            int highlightX = labelOnLeft ? width - crop.Width - 8 : 0;
            int height = Math.Max(62, crop.Height + 12);
            var canvas = new Canvas { Width = width, Height = height };
            var outline = new Border { Width = crop.Width + 8, Height = crop.Height + 8, BorderBrush = Brushes.Gold,
                BorderThickness = new Thickness(4), Child = new Image { Source = screenshot, Stretch = Stretch.Fill } };
            Canvas.SetLeft(outline, highlightX);
            canvas.Children.Add(outline);
            double x = crop.Width + 11, y = (crop.Height + 8) / 2.0;
            var arrow = new Polygon { Fill = Brushes.Red, Stroke = Brushes.White, StrokeThickness = 2,
                Points = new PointCollection {new Point(x, y), new Point(x+33,y-21), new Point(x+33,y-9), new Point(x+90,y-9),
                    new Point(x+90,y+9),new Point(x+33,y+9),new Point(x+33,y+21)} };
            if (labelOnLeft) arrow.RenderTransform = new ScaleTransform(-1, 1, width / 2.0, 0);
            canvas.Children.Add(arrow);
            var label = new TextBlock { Text = target.Element == null ? "Посмотрите сюда" : "Нажмите сюда", Foreground = Brushes.White, Background = Brushes.Black,
                FontSize = 25, FontWeight = FontWeights.Bold, Padding = new Thickness(8, 3, 8, 3) };
            Canvas.SetLeft(label, labelOnLeft ? 7 : x + 94);
            Canvas.SetTop(label, Math.Max(0, y - 18));
            canvas.Children.Add(label);
            var window = new Window
            {
                Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false, Topmost = true,
                AllowsTransparency = true, Background = Brushes.Transparent, WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize, Content = new Viewbox { Child = canvas, Stretch = Stretch.Fill }
            };
            window.SourceInitialized += (s, e) =>
            {
                var handle = new WindowInteropHelper(window).Handle;
                long style = GetWindowLongPtr(handle, -20).ToInt64();
                SetWindowLongPtr(handle, -20, new IntPtr(style | 0x08000020L));
                SetWindowPos(handle, new IntPtr(-1), crop.X - 4 - highlightX, crop.Y - 4, width, height, 0x0010);
            };
            DateTime expires = DateTime.UtcNow.AddSeconds(20);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            timer.Tick += (s, e) =>
            {
                try
                {
                    if (GetForegroundWindow() != target.Window || WindowBounds(target.Window) != target.WindowBounds ||
                        DateTime.UtcNow >= expires || (target.Element != null && (target.Element.Current.IsOffscreen ||
                        target.Element.Current.BoundingRectangle != target.ButtonBounds))) window.Close();
                }
                catch (ElementNotAvailableException) { window.Close(); }
                catch (System.Runtime.InteropServices.COMException) { window.Close(); }
            };
            window.Closed += (s, e) => timer.Stop();
            window.Show();
            timer.Start();
            return window;
        }
    }
}





