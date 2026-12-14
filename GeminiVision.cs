using System;
using System.IO;
using System.Linq;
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

        static readonly Regex Private = new Regex(@"password|passkey|credential|login|sign.?in|bank|payment|checkout|account|api.?key|token|secret|wallet|mail|purchase|buy|subscribe|donate|transfer|delete|format|shutdown|install|security|парол|секрет|банк|плат[её]ж|оплат|войти|почт|уч[её]тн|ключ|кошел|купить|покупк|подписк|пожертв|перевод средств|удал|форматир|установить|безопасност|zahlung|bezahlen|überweisen|passwort|kennwort|anmelden|bestellen|löschen|kaufen", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal sealed class Frame
        {
            public string Base64;
            public int Width, Height;
            public string Id, Application;
            public IntPtr Window;
            public IntPtr ContextWindow;
            public uint ProcessId;
            public System.Windows.Rect WindowBounds;
            public System.Windows.Rect ContextBounds;
            public Rectangle Crop;
            public DateTime CapturedUtc;
        }

        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr handle, uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr handle, uint command);
        [StructLayout(LayoutKind.Sequential)] struct GuiThreadInfo
        {
            public int Size, Flags;
            public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            public int Left, Top, Right, Bottom;
        }
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

        static bool PointBelongsToFrame(Frame frame, Point point)
        {
            IntPtr hit = WindowFromPoint(point), root = GetAncestor(hit, 2);
            uint pid;
            if (GetWindowThreadProcessId(root, out pid) == 0 || pid != frame.ProcessId) return false;
            IntPtr context = frame.ContextWindow == IntPtr.Zero ? frame.Window : frame.ContextWindow;
            if (root == frame.Window || root == context || GetAncestor(root, 3) == context) return true;
            var name = new System.Text.StringBuilder(80);
            GetClassName(root, name, name.Capacity);
            if (name.ToString() != "#32768") return false;
            var info = new GuiThreadInfo { Size = Marshal.SizeOf(typeof(GuiThreadInfo)) };
            uint thread = GetWindowThreadProcessId(frame.Window, out pid);
            return GetGUIThreadInfo(thread, ref info) && info.MenuOwner != IntPtr.Zero &&
                (info.MenuOwner == frame.Window || info.MenuOwner == context || GetAncestor(info.MenuOwner, 2) == context);
        }
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

        internal static bool Current(Frame frame)
        {
            uint pid;
            return Enabled && frame != null && (DateTime.UtcNow - frame.CapturedUtc).TotalSeconds <= 45 &&
                GetForegroundWindow() == frame.Window && GetWindowThreadProcessId(frame.Window, out pid) != 0 &&
                pid == frame.ProcessId && DesktopGuide.WindowBounds(frame.Window) == frame.WindowBounds &&
                (frame.ContextWindow == IntPtr.Zero || DesktopGuide.WindowBounds(frame.ContextWindow) == frame.ContextBounds);
        }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);

        internal static Point Pixel(Frame frame, int x, int y)
        {
            if (!Current(frame) || x < 0 || x > 1000 || y < 0 || y > 1000)
                throw new InvalidOperationException("Снимок устарел или координаты неверны. Посмотрите окно снова.");
            return new Point(frame.Crop.Left + (int)Math.Round(x * (frame.Crop.Width - 1) / 1000.0),
                frame.Crop.Top + (int)Math.Round(y * (frame.Crop.Height - 1) / 1000.0));
        }

        internal static DesktopGuide.Target Hint(Frame frame, int x, int y)
        {
            var point = Pixel(frame, x, y);
            var box = Rectangle.Intersect(frame.Crop, new Rectangle(point.X - 18, point.Y - 15, 36, 30));
            if (box.Width < 4 || box.Height < 4) throw new InvalidOperationException("Точка вне окна.");
            return new DesktopGuide.Target { Window = frame.Window, WindowBounds = frame.WindowBounds,
                ButtonBounds = new System.Windows.Rect(box.X, box.Y, box.Width, box.Height), Element = null };
        }

        static bool PointAllowed(Frame frame, Point point)
        {
            if (!PointBelongsToFrame(frame, point)) return false;
            AutomationElement item;
            try { item = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y)); }
            catch (ElementNotAvailableException) { return false; }
            for (int depth = 0; item != null && depth < 16; depth++)
            {
                var info = item.Current;
                if (info.ProcessId != (int)frame.ProcessId || info.IsPassword ||
                    Private.IsMatch(info.Name ?? "")) return false;
                if (info.ControlType == ControlType.Document || info.ControlType == ControlType.Window) break;
                item = TreeWalker.RawViewWalker.GetParent(item);
            }
            return true;
        }

        internal static ToolResult Click(Frame frame, int x, int y, CancellationToken token, int count, bool right)
        {
            token.ThrowIfCancellationRequested();
            var point = Pixel(frame, x, y);
            if (!InputAllowed(frame) || !PointAllowed(frame, point))
            {
                GoshaDiagnostics.Write("click_target", new { application = frame.Application, outcome = "protected_or_occluded" });
                return new ToolResult(false, new { reason = "Точка закрыта другим окном или недоступна для безопасного нажатия." });
            }
            token.ThrowIfCancellationRequested();
            if (!Current(frame) || !PointBelongsToFrame(frame, point) || !SetCursorPos(point.X, point.Y))
                return new ToolResult(false, new { reason = "Окно изменилось." });
            Point actual;
            if (!GetCursorPos(out actual) || Math.Abs(actual.X - point.X) > 1 || Math.Abs(actual.Y - point.Y) > 1)
                return new ToolResult(false, new { reason = "Курсор не достиг запрошенной точки." });
            GoshaDiagnostics.Write("pointer_geometry", new { normalizedX = x, normalizedY = y, pixelX = point.X, pixelY = point.Y,
                actualX = actual.X, actualY = actual.Y, cropWidth = frame.Crop.Width, cropHeight = frame.Crop.Height,
                imageWidth = frame.Width, imageHeight = frame.Height });
            uint down = right ? 0x0008u : 0x0002u;
            uint up = right ? 0x0010u : 0x0004u;
            int sent = 0;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (GetForegroundWindow() != frame.Window || !PointBelongsToFrame(frame, point)) break;
                mouse_event(down, 0, 0, 0, UIntPtr.Zero);
                mouse_event(up, 0, 0, 0, UIntPtr.Zero);
                sent++;
            }
            if (sent != count)
                return new ToolResult(false, new { requested = sent > 0, verified = false, reason = "Окно изменилось во время нажатия. Проверьте результат." });
            return InputRequested();
        }

        internal static ToolResult Drag(Frame frame, int x, int y, int endX, int endY, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var start = Pixel(frame, x, y);
            var end = Pixel(frame, endX, endY);
            if (!InputAllowed(frame) || !PointAllowed(frame, start) || !PointAllowed(frame, end))
                return new ToolResult(false, new { reason = "Начало или конец перетаскивания недоступны." });
            token.ThrowIfCancellationRequested();
            if ((GetAsyncKeyState(1) & 0x8000) != 0 || !Current(frame) || !SetCursorPos(start.X, start.Y))
                return new ToolResult(false, new { reason = "Отпустите кнопку мыши или проверьте активное окно." });
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
            try
            {
                for (int i = 1; i <= 12; i++)
                {
                    if (token.WaitHandle.WaitOne(12)) token.ThrowIfCancellationRequested();
                    var point = new Point(start.X + (end.X - start.X) * i / 12, start.Y + (end.Y - start.Y) * i / 12);
                    if (!Current(frame) || !PointBelongsToFrame(frame, point) || !SetCursorPos(point.X, point.Y))
                        return new ToolResult(false, new { reason = "Перетаскивание прервано: окно изменилось." });
                }
            }
            finally { mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); }
            return InputRequested();
        }

        static ToolResult InputRequested()
        {
            return new ToolResult(true, new { requested = true, verified = false, hint = "Получите новый снимок и проверьте результат." });
        }

        [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

        static bool InputAllowed(Frame frame)
        {
            if (!Current(frame) || frame.ProcessId == (uint)Process.GetCurrentProcess().Id) return false;
            var root = AutomationElement.FromHandle(frame.Window);
            return !DesktopSafety.NeedsHumanDecision(root) && !Private.IsMatch(root.Current.Name ?? "") &&
                root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsPasswordProperty, true)) == null;
        }

        internal static ToolResult MoveOrScroll(Frame frame, int x, int y, int scroll, CancellationToken token, bool horizontal = false)
        {
            token.ThrowIfCancellationRequested();
            var point = Pixel(frame, x, y);
            if (!InputAllowed(frame) || !PointBelongsToFrame(frame, point))
                return new ToolResult(false, new { reason = "Точка или окно недоступны для управления." });
            if (scroll < -3 || scroll > 3) return new ToolResult(false, new { reason = "Прокрутка: от -3 до 3 шагов." });
            token.ThrowIfCancellationRequested();
            if (!Current(frame) || !PointBelongsToFrame(frame, point) || !SetCursorPos(point.X, point.Y)) return new ToolResult(false, new { reason = "Окно изменилось." });
            if (scroll != 0) mouse_event(horizontal ? 0x1000u : 0x0800u, 0, 0, unchecked((uint)(scroll * 120)), UIntPtr.Zero);
            return new ToolResult(true, new { requested = true, verified = false, hint = "Посмотрите новый снимок." });
        }

        static readonly System.Collections.Generic.Dictionary<string,byte> Keys =
            new System.Collections.Generic.Dictionary<string,byte>(StringComparer.OrdinalIgnoreCase) {
                {"TAB",9},{"ESC",27},{"LEFT",37},{"UP",38},{"RIGHT",39},{"DOWN",40},
                {"HOME",36},{"END",35},{"PAGEUP",33},{"PAGEDOWN",34},{"BACKSPACE",8},{"INSERT",45},{"DELETE",46},{"DEL",46},{"SPACE",32},{"ENTER",13},{"RETURN",13},{"ESCAPE",27},
                {"CAPSLOCK",20},{"NUMLOCK",144},{"SCROLLLOCK",145},{"ADD",107},{"SUBTRACT",109},{"MULTIPLY",106},{"DIVIDE",111},{"DECIMAL",110},
                {"VOLUME_MUTE",173},{"VOLUME_DOWN",174},{"VOLUME_UP",175},{"MEDIA_NEXT",176},{"MEDIA_PREVIOUS",177},{"MEDIA_STOP",178},{"MEDIA_PLAY_PAUSE",179}
            };

        internal static ToolResult PressKey(Frame frame, string key, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            byte vk;
            string chord = (key ?? "").Trim().ToUpperInvariant();
            var parts = chord.Split('+');
            string bare = parts[parts.Length - 1];
            var modifiers = new System.Collections.Generic.List<byte>();
            for (int i = 0; i < parts.Length - 1; i++)
            {
                byte modifier = parts[i] == "CTRL" || parts[i] == "CONTROL" ? (byte)17 : parts[i] == "SHIFT" ? (byte)16 : parts[i] == "ALT" ? (byte)18 : parts[i] == "WIN" ? (byte)91 : (byte)0;
                if (modifier == 0 || modifiers.Contains(modifier))
                    return new ToolResult(false, new { reason = "Недопустимый модификатор." });
                modifiers.Add(modifier);
            }
            int function;
            if (Regex.IsMatch(bare, "^[A-Z0-9]$")) vk = (byte)bare[0];
            else if (bare.StartsWith("NUMPAD") && Int32.TryParse(bare.Substring(6), out function) && function >= 0 && function <= 9)
                vk = (byte)(96 + function);
            else if (bare.StartsWith("F") && Int32.TryParse(bare.Substring(1), out function) && function >= 1 && function <= 24)
                vk = (byte)(111 + function);
            else if (!Keys.TryGetValue(bare, out vk))
                return new ToolResult(false, new { reason = "Неизвестная клавиша." });
            bool browser = IsBrowser(frame);
            if (modifiers.Contains(91) && !new[] { "D", "E", "M", "TAB", "LEFT", "RIGHT", "UP", "DOWN", "HOME" }.Contains(bare) ||
                modifiers.Contains(17) && modifiers.Contains(18) && (vk == 46 || vk == 27) ||
                modifiers.Contains(17) && modifiers.Contains(16) && vk == 27 ||
                browser && modifiers.Contains(17) && modifiers.Contains(16) && (bare == "I" || bare == "J" || bare == "C") ||
                browser && ((modifiers.Contains(17) && bare == "V") ||
                    (modifiers.Contains(16) && bare == "INSERT")) ||
                browser && vk >= 112 && vk <= 123 && vk != 116 && vk != 122)
                return new ToolResult(false, new { reason = "Эта комбинация недоступна в текущем окне." });
            if (!InputAllowed(frame)) return new ToolResult(false, new { reason = "Окно недоступно для клавиатуры." });
            var focused = AutomationElement.FocusedElement;
            if (vk == 46 && (focused == null || !Writable(focused, frame)))
                return new ToolResult(false, new { reason = "Delete доступен только в редактируемом тексте. Удаление файлов требует отдельного решения человека." });
            if (focused == null || focused.Current.ProcessId != (int)frame.ProcessId || focused.Current.IsPassword ||
                Private.IsMatch(focused.Current.Name ?? "")) return new ToolResult(false, new { reason = "Фокус находится вне безопасного поля." });
            foreach (int modifier in new[] {16,17,18,91,92})
                if ((GetAsyncKeyState(modifier) & 0x8000) != 0) return new ToolResult(false, new { reason = "Отпустите клавиши-модификаторы." });
            token.ThrowIfCancellationRequested();
            if (!Current(frame) || !focused.Equals(AutomationElement.FocusedElement)) return new ToolResult(false, new { reason = "Окно или фокус изменились." });
            foreach (byte modifier in modifiers) keybd_event(modifier, 0, 0, UIntPtr.Zero);
            try
            {
                uint flags = vk >= 33 && vk <= 40 || vk == 45 ? 1u : 0u;
                keybd_event(vk, 0, flags, UIntPtr.Zero);
                keybd_event(vk, 0, flags | 2, UIntPtr.Zero);
            }
            finally
            {
                for (int i = modifiers.Count - 1; i >= 0; i--)
                    keybd_event(modifiers[i], 0, 2, UIntPtr.Zero);
            }
            return InputRequested();
        }

        static bool IsBrowser(Frame frame)
        {
            return Regex.IsMatch(frame.Application ?? "", @"^(chrome|msedge|firefox|brave|opera|vivaldi|browser)$", RegexOptions.IgnoreCase);
        }

        // Classic native text controls may expose Edit through UI Automation
        // without implementing ValuePattern. Use native edit messages only
        // for an actual, visible, empty multiline control in the same window.
        delegate bool ChildVisitor(IntPtr hwnd, IntPtr state);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr hwnd, ChildVisitor callback, IntPtr state);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder buffer, int max);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
        static extern IntPtr EditMessage(IntPtr hwnd, uint message, UIntPtr wparam, IntPtr lparam, uint flags, uint timeout, out UIntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
        static extern IntPtr EditWrite(IntPtr hwnd, uint message, UIntPtr wparam, string lparam, uint flags, uint timeout, out UIntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
        static extern IntPtr EditRead(IntPtr hwnd, uint message, UIntPtr wparam, System.Text.StringBuilder lparam, uint flags, uint timeout, out UIntPtr result);

        static bool NativeEditor(IntPtr hwnd, Frame frame)
        {
            uint owner;
            if (hwnd == IntPtr.Zero || GetAncestor(hwnd, 2) != frame.Window ||
                GetWindowThreadProcessId(hwnd, out owner) == 0 || owner != frame.ProcessId ||
                !IsWindowVisible(hwnd) || !IsWindowEnabled(hwnd)) return false;
            var cls = new System.Text.StringBuilder(128);
            if (GetClassName(hwnd, cls, cls.Capacity) == 0 ||
                !Regex.IsMatch(cls.ToString(), @"^(Edit|RichEdit20W|RICHEDIT50W)$", RegexOptions.IgnoreCase)) return false;
            long style = GetWindowLongPtr(hwnd, -16).ToInt64();
            // ES_MULTILINE, not ES_PASSWORD or ES_READONLY
            return (style & 4) != 0 && (style & 0x0820) == 0;
        }

        static ToolResult TryNativeEditor(Frame frame, string text, CancellationToken token)
        {
            // Restrict native fallback to Windows' plain-text Notepad process.
            // Other programs still use standard verified editable fields.
            if (!String.Equals(frame.Application, "notepad", StringComparison.OrdinalIgnoreCase)) return null;
            using (var app = Process.GetProcessById((int)frame.ProcessId))
            {
                string actual = app.MainModule.FileName;
                string system = Path.Combine(Environment.SystemDirectory, "notepad.exe");
                string windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
                if (!String.Equals(actual, system, StringComparison.OrdinalIgnoreCase) &&
                    !String.Equals(actual, windows, StringComparison.OrdinalIgnoreCase)) return null;
            }
            var candidates = new System.Collections.Generic.List<IntPtr>();
            EnumChildWindows(frame.Window, (hwnd, state) =>
            {
                if (NativeEditor(hwnd, frame)) candidates.Add(hwnd);
                return candidates.Count < 2;
            }, IntPtr.Zero);
            if (candidates.Count != 1) return null;
            IntPtr edit = candidates[0];
            token.ThrowIfCancellationRequested();
            UIntPtr length;
            if (!InputAllowed(frame) || !NativeEditor(edit, frame) ||
                EditMessage(edit, 0x000E, UIntPtr.Zero, IntPtr.Zero, 2, 500, out length) == IntPtr.Zero)
                return new ToolResult(false, new { reason = "Не удалось проверить содержимое текстового поля Блокнота." });
            if (length.ToUInt64() != 0)
                return new ToolResult(false, new { reason = "В Блокноте уже есть текст. Не буду его заменять." });
            token.ThrowIfCancellationRequested();
            if (!Current(frame) || !NativeEditor(edit, frame))
                return new ToolResult(false, new { reason = "Окно Блокнота изменилось." });
            string normalized = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
            UIntPtr written;
            // EM_REPLACESEL reports an ordinary edit to the owning application.
            // WM_SETTEXT clears the modified flag and could close without a save prompt.
            if (EditWrite(edit, 0x00C2, new UIntPtr(1), normalized, 2, 1000, out written) == IntPtr.Zero)
                return new ToolResult(false, new { reason = "Windows не подтвердила запись в текстовое поле Блокнота." });
            UIntPtr modified;
            if (EditMessage(edit, 0x00B8, UIntPtr.Zero, IntPtr.Zero, 2, 500, out modified) == IntPtr.Zero || modified == UIntPtr.Zero)
                return new ToolResult(false, new { reason = "Редактор не отметил текст как несохранённый. Не закрывайте документ; сохраните его и проверьте файл." });
            var buffer = new System.Text.StringBuilder(normalized.Length + 32);
            UIntPtr read;
            bool verified = EditRead(edit, 0x000D, new UIntPtr((uint)buffer.Capacity), buffer, 2, 1000, out read) != IntPtr.Zero &&
                buffer.ToString().Replace("\r\n","\n") == normalized.Replace("\r\n","\n");
            return new ToolResult(verified, new { inserted = verified, submitted = false, method = "native_multiline_edit",
                reason = verified ? "" : "Текст передан, но прочитанный результат не совпал. Не повторяйте запись вслепую." });
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KeyboardInput
        {
            public ushort VirtualKey, Scan;
            public uint Flags, Time;
            public UIntPtr ExtraInfo;
        }

        // The build targets x64. The native INPUT union starts at offset 8
        // and must also have room for the larger MOUSEINPUT member.
        [StructLayout(LayoutKind.Explicit, Size = 40)]
        struct Input
        {
            [FieldOffset(0)] public uint Type;
            [FieldOffset(8)] public KeyboardInput Keyboard;
        }

        [DllImport("user32.dll")] static extern uint SendInput(uint count, Input[] events, int size);

        static ToolResult InsertUnicode(Frame frame, AutomationElement focused, string text, CancellationToken token)
        {
            foreach (int modifier in new[] {16,17,18,91,92})
                if ((GetAsyncKeyState(modifier) & 0x8000) != 0)
                    return new ToolResult(false, new { reason = "Отпустите клавиши-модификаторы." });

            // Enter and Tab can submit forms or move focus. Multiline text
            // still uses the verified ValuePattern or native editor path.
            if (text.IndexOfAny(new[] {'\r', '\n', '\t'}) >= 0)
                return new ToolResult(false, new { reason = "Это поле не поддерживает проверяемую вставку многострочного текста." });
            var events = new Input[text.Length * 2];
            for (int i = 0; i < text.Length; i++)
            {
                events[i * 2] = new Input { Type = 1, Keyboard = new KeyboardInput { Scan = text[i], Flags = 4 } };
                events[i * 2 + 1] = new Input { Type = 1, Keyboard = new KeyboardInput { Scan = text[i], Flags = 6 } };
            }
            token.ThrowIfCancellationRequested();
            if (!Current(frame) || !focused.Equals(AutomationElement.FocusedElement) || !Writable(focused, frame))
                return new ToolResult(false, new { reason = "Фокус изменился." });
            uint sent = SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input)));
            if (sent != events.Length)
                return new ToolResult(false, new { requested = sent > 0, verified = false, reason = "Не весь текст передан. Проверьте содержимое поля." });
            return InputRequested();
        }

        internal static ToolResult TypeText(Frame frame, string text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (String.IsNullOrEmpty(text) || text.Length > 4000 || Private.IsMatch(text) || Regex.IsMatch(text, @"(?i)AIza[A-Za-z0-9_-]{20,}|sk-[A-Za-z0-9_-]{16,}|-----BEGIN .*PRIVATE KEY-----") ||
                System.Linq.Enumerable.Any(text, c => Char.IsControl(c) && c != '\r' && c != '\n' && c != '\t'))
                return new ToolResult(false, new { reason = "Текст слишком длинный, конфиденциальный или содержит управляющие символы." });
            if (!InputAllowed(frame)) return new ToolResult(false, new { reason = "Окно недоступно для ввода." });
            var root = AutomationElement.FromHandle(frame.Window);
            var focused = AutomationElement.FocusedElement;
            if (!Writable(focused, frame))
            {
                var candidates = root.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                AutomationElement single = null;
                int count = 0;
                foreach (AutomationElement candidate in candidates)
                {
                    if (!Writable(candidate, frame)) continue;
                    single = candidate;
                    count++;
                    if (count > 1) break;
                }
                if (count != 1)
                {
                    if (count == 0)
                    {
                        var nativeResult = TryNativeEditor(frame, text, token);
                        if (nativeResult != null) return nativeResult;
                    }
                    return new ToolResult(false, new { reason = "В активном окне нет единственного доступного поля. Проверьте, что открыт нужный редактор.", writableFields = count });
                }
                token.ThrowIfCancellationRequested();
                if (!Current(frame)) return new ToolResult(false, new { reason = "Окно изменилось." });
                single.SetFocus();
                focused = AutomationElement.FocusedElement;
                if (!single.Equals(focused) || !Writable(focused, frame))
                    return new ToolResult(false, new { reason = "Windows не смогла установить фокус в текстовом поле." });
            }
            object pattern;
            if (!focused.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
            {
                if (text.IndexOfAny(new[] {'\r', '\n', '\t'}) >= 0)
                {
                    var nativeResult = TryNativeEditor(frame, text, token);
                    if (nativeResult != null) return nativeResult;
                }
                return InsertUnicode(frame, focused, text, token);
            }
            var field = (ValuePattern)pattern;
            if (!String.IsNullOrEmpty(field.Current.Value)) return InsertUnicode(frame, focused, text, token);
            token.ThrowIfCancellationRequested();
            if (!Current(frame) || !focused.Equals(AutomationElement.FocusedElement))
                return new ToolResult(false, new { reason = "Фокус изменился." });
            field.SetValue(text);
            bool verified = field.Current.Value.Replace("\r\n","\n") == text.Replace("\r\n","\n");
            return new ToolResult(verified, new { inserted = verified, submitted = false });
        }

        static bool Writable(AutomationElement element, Frame frame)
        {
            if (element == null) return false;
            var info = element.Current;
            if (info.ProcessId != (int)frame.ProcessId || info.IsPassword || !info.IsEnabled || info.IsOffscreen ||
                info.ControlType != ControlType.Edit || Private.IsMatch(info.Name ?? "")) return false;
            object pattern;
            return !element.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) || !((ValuePattern)pattern).Current.IsReadOnly;
        }

        static string SafeProcessName(uint pid) { using (var app = Process.GetProcessById((int)pid)) return app.ProcessName; }

        static CameraPreview camera;

        static bool IsPreview(IntPtr hwnd)
        {
            return hwnd != IntPtr.Zero && camera != null && camera.IsHandleCreated && camera.Handle == hwnd;
        }

        internal static bool IsCameraWindow() { return IsPreview(GetForegroundWindow()); }

        internal static bool FocusCamera()
        {
            if (camera == null) return false;
            if (camera.WindowState == System.Windows.Forms.FormWindowState.Minimized)
                camera.WindowState = System.Windows.Forms.FormWindowState.Normal;
            camera.Activate();
            return IsCameraWindow();
        }

        internal static ToolResult CloseCamera(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (camera != null) camera.Close();
            return new ToolResult(camera == null, new { closed = camera == null });
        }

        internal static ToolResult OpenCamera(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Enabled) return new ToolResult(false, new { reason = "В настройках владельца выключена передача изображений Gemini." });
            if (camera != null)
                return FocusCamera() ? CameraOpened() : CameraFocusFailed();

            var preview = new CameraPreview();
            try
            {
                preview.FormClosed += (sender, args) => { if (camera == preview) camera = null; };
                preview.Show();
                preview.Update();
                preview.Start(token);
                camera = preview;
                if (FocusCamera()) return CameraOpened();
                preview.Close();
                return CameraFocusFailed();
            }
            catch (OperationCanceledException) { preview.Dispose(); throw; }
            catch (InvalidOperationException ex)
            {
                preview.Dispose();
                return new ToolResult(false, new { reason = ex.Message });
            }
            catch (Exception ex)
            {
                preview.Dispose();
                return new ToolResult(false, new { reason = "Не удалось запустить просмотр камеры. Проверьте разрешение Windows и занятость камеры.",
                    error = ex.HResult.ToString("X8") });
            }
        }

        static ToolResult CameraOpened() { return new ToolResult(true, new { opened = true, verified = true }); }

        static ToolResult CameraFocusFailed()
        {
            return new ToolResult(false, new { reason = "Окно камеры не удалось вывести на передний план." });
        }

        internal static Frame Capture(CancellationToken token, IntPtr allowedOwnWindow)
        {
            token.ThrowIfCancellationRequested();
            if (!Enabled) throw new InvalidOperationException("Владелец ещё не разрешил передачу изображения окна в Google.");
            IntPtr hwnd = GetForegroundWindow();
            uint pid;
            if (hwnd == IntPtr.Zero || IsIconic(hwnd) || GetWindowThreadProcessId(hwnd, out pid) == 0 || (pid == (uint)Process.GetCurrentProcess().Id && hwnd != allowedOwnWindow && !IsPreview(hwnd)))
                throw new InvalidOperationException("Активное окно недоступно для снимка. Откройте обычное окно; настройки помощника не передаются.");
            using (var app = Process.GetProcessById((int)pid))
            {
                if (Private.IsMatch(app.ProcessName) || DesktopSafety.RestrictedProcess.IsMatch(app.ProcessName))
                    throw new InvalidOperationException("Это окно не подходит для передачи изображения.");
            }
            var root = AutomationElement.FromHandle(hwnd);
            if (Private.IsMatch(root.Current.Name ?? "")) throw new InvalidOperationException("Окно может содержать личные данные.");
            var password = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsPasswordProperty, true));
            if (password != null) throw new InvalidOperationException("В окне найдено поле пароля.");
            var bounds = DesktopGuide.WindowBounds(hwnd);
            if (bounds.IsEmpty) throw new InvalidOperationException("Окно недоступно.");
            // A ribbon or native menu may be the foreground HWND. Include its
            // owning application window so the model retains visual context.
            IntPtr context = hwnd;
            var contextBounds = bounds;
            IntPtr owner = GetAncestor(hwnd, 3);
            uint ownerPid;
            object windowPattern;
            bool modal = root.Current.ClassName == "#32770" ||
                (root.TryGetCurrentPattern(WindowPattern.Pattern, out windowPattern) && ((WindowPattern)windowPattern).Current.IsModal);
            if (!modal && owner != IntPtr.Zero && owner != hwnd && GetWindowThreadProcessId(owner, out ownerPid) != 0 && ownerPid == pid)
            {
                var ownerRoot = AutomationElement.FromHandle(owner);
                if (Private.IsMatch(ownerRoot.Current.Name ?? "") || ownerRoot.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.IsPasswordProperty, true)) != null)
                    throw new InvalidOperationException("Окно владельца содержит признаки защищённого интерфейса.");
                var ownerBounds = DesktopGuide.WindowBounds(owner);
                if (!ownerBounds.IsEmpty) { context = owner; contextBounds = ownerBounds; }
            }
            var captureBounds = System.Windows.Rect.Union(bounds, contextBounds);
            var requested = Rectangle.FromLTRB((int)captureBounds.Left, (int)captureBounds.Top, (int)captureBounds.Right, (int)captureBounds.Bottom);
            var screen = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
            var crop = Rectangle.Intersect(requested, screen);
            if (crop.Width < 80 || crop.Height < 80 || crop.Width > 8000 || crop.Height > 8000)
                throw new InvalidOperationException("Размер окна не подходит для снимка.");
            using (var bitmap = new Bitmap(crop.Width, crop.Height))
            {
                using (var g = Graphics.FromImage(bitmap)) g.CopyFromScreen(crop.Location, Point.Empty, crop.Size);
                if (GetForegroundWindow() != hwnd || DesktopGuide.WindowBounds(hwnd) != bounds || DesktopGuide.WindowBounds(context) != contextBounds)
                    throw new InvalidOperationException("Окно изменилось во время снимка.");
                token.ThrowIfCancellationRequested();
                double scale = Math.Min(1.0, 1920.0 / Math.Max(crop.Width, crop.Height));
                int w = Math.Max(1, (int)(crop.Width * scale)), h = Math.Max(1, (int)(crop.Height * scale));
                using (var image = new Bitmap(bitmap, w, h))
                using (var bytes = new MemoryStream())
                {
                    var encoder = System.Linq.Enumerable.First(ImageCodecInfo.GetImageEncoders(), c => c.MimeType == "image/jpeg");
                    using (var parameters = new EncoderParameters(1))
                    {
                        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
                        image.Save(bytes, encoder, parameters);
                    }
                    return new Frame { Base64 = Convert.ToBase64String(bytes.ToArray()), Width = w, Height = h,
                        Id = Guid.NewGuid().ToString("N").Substring(0,12), Window = hwnd, ProcessId = pid, Application = SafeProcessName(pid),
                        WindowBounds = bounds, ContextWindow = context, ContextBounds = contextBounds, Crop = crop, CapturedUtc = DateTime.UtcNow };
                }
            }
        }
    }
}
