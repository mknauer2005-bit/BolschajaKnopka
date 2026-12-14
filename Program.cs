using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace BigButton
{
    static class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        public static int Main(string[] args)
        {
            SetProcessDPIAware();
            AppDomain.CurrentDomain.UnhandledException += (s, e) => GoshaDiagnostics.Write("unhandled_exception", new { error = Convert.ToString(e.ExceptionObject), terminating = e.IsTerminating });
            TaskScheduler.UnobservedTaskException += (s, e) => GoshaDiagnostics.Write("unobserved_task_exception", new { error = e.Exception.ToString() });
            string mode = args.Length == 1 ? args[0] : "";
            if (mode == "--exit-for-maintenance") return LifecycleSettings.RequestOwnerExit();
            if (mode == "--startup" && (LifecycleSettings.Paused || !StartupSettings.IsEnabled())) return 0;
            if (args.Length == 0) LifecycleSettings.Resume();
            if (args.Length == 3 && args[0] == "--diagnostics-test") return DiagnosticsTest.Run(args[1], args[2]);
            if (mode == "--enable-diagnostics")
            {
                try { GoshaDiagnostics.SetEnabled(true); return GoshaDiagnostics.Enabled ? 0 : 1; }
                catch { return 1; }
            }
            if (args.Length == 5 && args[0] == "--asr-benchmark") return SpeechBenchmark.Run(args[1], args[2], args[3], args[4]);
            if (mode == "--self-test") return SelfTest.Run();
            if (mode == "--preflight-agent") return SelfTest.CheckAgent();
            if (mode == "--desktop-tools-test") return SelfTest.CheckDesktop();
            if (mode == "--mcp-test") return McpTest.Run();
            if (mode == "--enable-startup" || mode == "--disable-startup")
            {
                try { StartupSettings.SetEnabled(mode == "--enable-startup"); return 0; }
                catch { return 1; }
            }
            if (args.Length == 2 && (args[0] == "--speech-file-test" || args[0] == "--wake-file-test"))
            {
                try
                {
                    bool wake = args[0] == "--wake-file-test";
                    string words = PortableSpeech.RecognizeFile(args[1]);
                    File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "speech-test.txt"), words);
                    return wake ? (words == "гоша" || words == "эй гоша" || words == "слушай гоша" ? 0 : 1) : words.Length > 0 ? 0 : 1;
                }
                catch { return 1; }
            }
            if (mode == "--voice-device-test")
            {
                try
                {
                    Task.Run(async () =>
                    {
                        using (var voice = new PortableSpeech())
                        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                        {
                            await voice.SpeakAsync("Здравствуйте. Проверка русского голоса.", timeout.Token);
                            await voice.StartAsync((words, confidence) => { }, () => { });
                            await Task.Delay(350, timeout.Token);
                            await voice.StopAsync();
                        }
                    }).GetAwaiter().GetResult();
                    return 0;
                }
                catch (Exception ex)
                {
                    GoshaDiagnostics.Write("voice_device_test_error", new { error = ex.ToString() });
                    Console.Error.WriteLine(ex);
                    return 1;
                }
            }
            using (var mutex = new Mutex(false, @"Local\BigButtonDemoWindow"))
            {
                try { if (!mutex.WaitOne(0)) { if (args.Length == 0) LifecycleSettings.ShowRunning(); else if (mode == "--startup") LifecycleSettings.RecoverRunning(); return 0; } }
                catch (AbandonedMutexException) { }
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    app.DispatcherUnhandledException += (sender, e) =>
                    {
                        e.Handled = true;
                        GoshaDiagnostics.Write("dispatcher_exception", new { error = e.Exception.ToString() });
                        TechnicalLog.Write("dispatcher_failure");
                        app.Shutdown(1);
                    };
                    System.Windows.Forms.Integration.WindowsFormsHost.EnableWindowsFormsInterop();
                    app.Exit += (sender, e) => { GoshaDiagnostics.Write("application_exit", new { exitCode = e.ApplicationExitCode }); GeminiVision.CloseCamera(CancellationToken.None); };
                    var window = new MainWindow();
                    app.SessionEnding += (s, e) => window.PrepareForSessionEnd();
                    if (mode == "--smoke-test") window.ContentRendered += (s, e) => window.RunSmokeTest();
                    if (mode == "--reliability-test") window.ContentRendered += (s, e) => window.RunReliabilityTests();
                    if (mode == "--lifecycle-test") window.ContentRendered += (s, e) => window.RunLifecycleTest();
                    if (args.Length == 3 && args[0] == "--gemini-task")
                        window.ContentRendered += (s, e) => window.RunGeminiTaskTest(args[1], args[2]);
                    if (mode == "--chat-launch-test") window.ContentRendered += async (s, e) =>
                    {
                        bool opened = await window.OpenChat();
                        Application.Current.Shutdown(opened ? 0 : 1);
                    };
                    TechnicalLog.Write("started_stage3");
                    return app.Run(window);
                }
                catch (Exception ex) { GoshaDiagnostics.Write("startup_failure", new { error = ex.ToString() }); return 1; }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }

    sealed partial class MainWindow : Window
    {
        static readonly Brush Paper = new SolidColorBrush(Color.FromRgb(242, 245, 239));
        static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(23, 40, 34));
        readonly TextBlock status;
        readonly Button big;
        readonly Button taskButton;
        readonly Window floating;
        bool closing;

        public MainWindow()
        {
            Title = "Большая кнопка — " + BuildInfo.Identity;
            GoshaDiagnostics.Write("application_build", new { version = BuildInfo.Identity, executable = Process.GetCurrentProcess().MainModule.FileName });
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            ResizeMode = ResizeMode.NoResize;
            Background = Paper;
            Foreground = Ink;
            FontFamily = new FontFamily("Segoe UI");
            UseLayoutRounding = true;
            var shell = new DockPanel();
            var journalNotice = new TextBlock { Text = "История разговоров и действий сохраняется на этом компьютере для обслуживания Гоши.", FontSize = 19, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(18, 8, 18, 8) };
            DockPanel.SetDock(journalNotice, Dock.Bottom);
            shell.Children.Add(journalNotice);
            var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 8, 12, 4) };
            taskButton = WindowButton("Поручить задачу");
            taskButton.Click += (s, e) => TaskButtonPressed();
            var minimize = WindowButton("Свернуть");
            minimize.Click += (s, e) => WindowState = WindowState.Minimized;
            var close = WindowButton("Закрыть");
            close.Click += (s, e) => Close();
            // Legacy Codex task mode is not exposed on the main test screen.
            controls.Children.Add(minimize);
            controls.Children.Add(close);
            DockPanel.SetDock(controls, Dock.Top);
            shell.Children.Add(controls);

            var panel = new StackPanel { Width = 1000, VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(Label("Большая кнопка", 60));
            big = RoundButton();
            big.Click += async (s, e) => await OpenChat();
            big.Margin = new Thickness(0, 38, 0, 34);
            panel.Children.Add(big);
            status = Label("Нажмите кнопку, чтобы поговорить", 45);
            status.MinHeight = 110;
            panel.Children.Add(status);
            shell.Children.Add(new Viewbox { Child = panel, Margin = new Thickness(27), Stretch = Stretch.Uniform });
            Content = shell;

            var companion = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6) };
            var back = WindowButton("Домой");
            back.Click += (s, e) => ReturnHome();
            companion.Children.Add(back);
            var stopConnection = WindowButton("Стоп");
            stopConnection.Click += (s, e) => { DisarmWakeWord(); EndConversation(); StopMcp(); ReturnHome(); status.Text = "Защищённое подключение остановлено."; };
            companion.Children.Add(stopConnection);
            var wake = WindowButton("Гоша");
            wake.Click += async (s,e) => { if (conversation == null) { DisarmWakeWord(); await OpenChat(); } };
            companion.Children.Add(wake);
            var companionPanel = new StackPanel { Width = 380 };
            var compactJournalNotice = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 2, 10, 2) };
            companionPanel.Children.Add(compactJournalNotice);
            var instructions = Label("Большая кнопка", 19);
            instructions.Margin = new Thickness(12, 8, 12, 0);
            companionPanel.Children.Add(instructions);
            companion.HorizontalAlignment = HorizontalAlignment.Center;
            companionPanel.Children.Add(companion);
            floating = new Window
            {
                Title = "Помощник", ShowInTaskbar = false, Topmost = true, ShowActivated = false,
                ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None,
                SizeToContent = SizeToContent.WidthAndHeight, Background = Paper, Foreground = Ink, Content = companionPanel
            };
            floating.Opacity = 0.94;
            instructions.FontSize = 25;
            instructions.MinHeight = 38;
            var companionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            Action updateCompanion = () =>
            {
                if (closing) return;
                journalNotice.Visibility = GoshaDiagnostics.Enabled ? Visibility.Visible : Visibility.Collapsed;
                compactJournalNotice.Text = !GoshaDiagnostics.Enabled ? "" : GoshaDiagnostics.LastError == null ?
                    "История сохраняется на этом компьютере для обслуживания." : "Не удалось записать журнал. Сообщите владельцу.";
                string state = conversation == null ? (wakeArmed ? "Скажите «Гоша»" : "Нажмите «Гоша»") :
                    conversationSpeaking ? "Я говорю" : conversationBusy ? (conversationActing ? "Выполняю поручение" : "Я думаю — подождите") :
                    status.Text.StartsWith("Готовлю") || status.Text.StartsWith("Распозна") ? "Распознаю — подождите" : "Я слушаю — говорите";
                instructions.Text = state;
                instructions.Foreground = conversation != null && !conversationBusy && !conversationSpeaking ? Brushes.DarkGreen : Ink;
                bool away = !hiddenForToma && (WindowState == WindowState.Minimized || (!IsActive && (conversation != null || wakeArmed)));
                if (away && !floating.IsVisible)
                {
                    Rect work = SystemParameters.WorkArea;
                    floating.Left = Math.Max(work.Left, work.Right - 392);
                    floating.Top = Math.Max(work.Top, work.Bottom - 125);
                    floating.Show();
                }
                else if (!away && floating.IsVisible) floating.Hide();
            };
            companionTimer.Tick += (s,e) => updateCompanion();
            StateChanged += (s,e) => updateCompanion();
            Activated += (s,e) => updateCompanion();
            Deactivated += (s,e) => updateCompanion();
            Loaded += (s,e) => companionTimer.Start();
            Closed += (s,e) => companionTimer.Stop();
            AutomationProperties.SetName(big, "Включить или остановить защищённое подключение");
            Loaded += async (s, e) => { big.Focus(); if (NormalLaunch) await ArmWakeWord(); };
            InitializeLifecycle();
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.F12 && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
                { OwnerSettings(); e.Handled = true; }
                else if (e.Key == Key.Escape)
                { if (IsTaskActive) StopTask(); else if (mcp != null || conversation != null || wakeArmed) { DisarmWakeWord(); EndConversation(); StopMcp(); status.Text = "Доступ MCP остановлен."; } else ReturnHome(); e.Handled = true; }
            };
            Closed += (s, e) =>
            {
                closing = true;
                DisarmWakeWord();
                EndConversation();
                StopMcp();
                CancelTask();
                CloseHint();
                portable.Dispose();
                fallbackSpeech.Dispose();
                floating.Close();
            };
        }

        static TextBlock Label(string text, int size)
        {
            return new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        }

        static Button WindowButton(string text)
        {
            return new Button { Content = text, FontSize = 21, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(5, 0, 0, 0) };
        }

        static Button RoundButton()
        {
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(145));
            border.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(181, 20, 36)));
            border.SetValue(Border.BorderBrushProperty, Brushes.White);
            border.SetValue(Border.BorderThicknessProperty, new Thickness(6));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var focused = new Trigger { Property = IsKeyboardFocusedProperty, Value = true };
            focused.Setters.Add(new Setter(OpacityProperty, .9));
            template.Triggers.Add(focused);
            return new Button { Width = 290, Height = 290, Template = template, Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Center,
                Content = new TextBlock { Text = "●", FontSize = 72, Foreground = Brushes.White } };
        }

        bool connectionOpening;

        internal async Task<bool> OpenChat()
        {
            if (connectionOpening) return false;
            DisarmWakeWord();
            if (conversation != null || (mcp != null && ownedTunnel != null))
            {
                EndConversation();
                StopMcp();
                status.Text = "Подключение остановлено.";
                ResumeWakeWord();
                return false;
            }
            connectionOpening = true;
            big.IsEnabled = false;
            CancelTask();
            CloseHint();
            try
            {
                await portable.StopAsync();
                if (GeminiConfigured)
                {
                    StopMcp();
                    await BeginConversation();
                    return conversation != null;
                }
                if (!File.Exists(TunnelSettingsPath))
                {
                    status.Text = "Владелец должен настроить защищённое подключение.";
                    return false;
                }
                status.Text = "Подключаю помощника...";
                if (!StartConfiguredConnection() || !await WaitForConfiguredTunnel())
                {
                    StopMcp();
                    status.Text = "Туннель: " + tunnelFailure;
                    return false;
                }
                status.Text = "Управление подключено. Голосовой режим пока не готов.";
                TechnicalLog.Write("mcp_test_connection_ready");
                await BeginConversation();
                return true;
            }
            catch
            {
                StopMcp();
                status.Text = "Ошибка защищённого подключения.";
                return false;
            }
            finally { connectionOpening = false; big.IsEnabled = true; }
        }

        void RestoreMain()
        {
            if (closing) return;
            hiddenForToma = false;
            ShowInTaskbar = true;
            if (!IsVisible) Show();
            floating.Hide();
            WindowState = WindowState.Maximized;
            Topmost = true;
            Activate();
            Topmost = false;
        }

        void ReturnHome()
        {
            CancelTask();
            CloseHint();
            RestoreMain();
            if (wakeArmed) status.Text = "Скажите «Гоша». Микрофон включён локально.";
            else if (conversation == null) status.Text = mcp != null && ownedTunnel != null ? "Управление подключено. Для нового разговора остановите и снова запустите помощника." : "Нажмите кнопку, чтобы поговорить";
            big.Focus();
        }

        void OwnerSettings()
        {
            var panel = new StackPanel { Margin = new Thickness(22) };
            var dialog = new Window { Owner = this, Title = "Для владельца", Width = 650,
                SizeToContent = SizeToContent.Height, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var startup = new CheckBox { Content = "Запускать вместе с Windows", Margin = new Thickness(0, 8, 0, 12) };
            try { startup.IsChecked = StartupSettings.IsEnabled(); } catch { startup.IsEnabled = false; }
            var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            startup.Click += (s, e) =>
            {
                try { StartupSettings.SetEnabled(startup.IsChecked == true); }
                catch { result.Text = "Не получилось изменить автозапуск."; }
            };
            panel.Children.Add(startup);
            var engine = new ComboBox { Margin = new Thickness(0, 0, 0, 6), SelectedIndex = 0 };
            engine.Items.Add("Vosk");
            engine.Items.Add("Whisper Base");
            engine.Items.Add("Whisper Small");
            engine.SelectedIndex = (int)WhisperSpeech.Selected;
            engine.SelectionChanged += (s, e) =>
            {
                if (engine.SelectedIndex < 0 || engine.SelectedIndex == (int)WhisperSpeech.Selected) return;
                var choice = (SpeechEngine)engine.SelectedIndex;
                try
                {
                    if (choice != SpeechEngine.Vosk && !WhisperSpeech.Available(choice))
                        throw new FileNotFoundException();
                    WhisperSpeech.Save(choice);
                    result.Text = "Распознавание изменится при следующем разговоре.";
                }
                catch
                {
                    engine.SelectedIndex = (int)WhisperSpeech.Selected;
                    result.Text = "Модель недоступна. Подготовьте её через меню сборки.";
                }
            };
            panel.Children.Add(new TextBlock { Text = "Распознавание разговорной речи" });
            panel.Children.Add(engine);
            var vision = new CheckBox { Content = "Зрение Gemini: передавать снимок активного окна в Google", IsChecked = GeminiVision.Enabled, Margin = new Thickness(0, 4, 0, 4) };
            vision.Click += (s,e) =>
            {
                try { GeminiVision.SetEnabled(vision.IsChecked == true); }
                catch { vision.IsChecked = GeminiVision.Enabled; result.Text = "Не удалось сохранить настройку зрения."; }
            };
            panel.Children.Add(vision);
            panel.Children.Add(new TextBlock { Text = "Снимки могут содержать личные данные. Включайте только с согласия пользователя компьютера. Закрывайте личные страницы перед задачей. Снимки отправляются Google, но не сохраняются в журнале.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,5) });
            var memory = new CheckBox { Content = "Долговременная память Гоши (Gemini)", IsChecked = GoshaMemory.Enabled, Margin = new Thickness(0, 4, 0, 4) };
            memory.Click += (s,e) =>
            {
                try { EndConversation(); GoshaMemory.SetEnabled(memory.IsChecked == true); }
                catch { memory.IsChecked = GoshaMemory.Enabled; result.Text = "Не удалось изменить настройку памяти."; }
            };
            panel.Children.Add(memory);
            panel.Children.Add(new TextBlock { Text = "Сохраняет текст успешных разговоров на диске в зашифрованном виде без автоматического срока удаления. Недавние и подходящие записи передаются Gemini при разговоре. Не включайте без согласия собеседника и не диктуйте секреты.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,5) });
            AddSetting(panel, "Очистить долговременную память", () =>
            {
                if (MessageBox.Show(dialog, "Удалить сохранённую историю разговоров Гоши? Это действие необратимо.", "Память Гоши", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                try { EndConversation(); GoshaMemory.Clear(); result.Text = "История удалена. Диагностические журналы не затронуты."; }
                catch { result.Text = "Не удалось удалить историю."; }
            });
            var diagnostics = new CheckBox { Content = "Записывать диагностический журнал разговоров и действий", IsChecked = GoshaDiagnostics.Enabled, Margin = new Thickness(0, 4, 0, 4) };
            diagnostics.Click += (s,e) =>
            {
                try { GoshaDiagnostics.SetEnabled(diagnostics.IsChecked == true); }
                catch { diagnostics.IsChecked = GoshaDiagnostics.Enabled; result.Text = "Не удалось сохранить настройку журнала."; }
            };
            panel.Children.Add(diagnostics);
            AddSetting(panel, "Полностью завершить Гошу для обслуживания", () => { dialog.Close(); ExitForOwner(true); });
            panel.Children.Add(new TextBlock { Text = "История хранится только на этом компьютере без ограничения срока и без автоматического удаления. Заполненный файл продолжается в следующем файле. Записи нужны владельцу для обслуживания; Тома должна знать об этом. Автоматической отправки журналов нет.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,5) });
            AddSetting(panel, "Открыть папку диагностических журналов", () =>
            {
                try { Directory.CreateDirectory(GoshaDiagnostics.Folder); Process.Start(new ProcessStartInfo(GoshaDiagnostics.Folder) { UseShellExecute = true }); }
                catch { result.Text = "Не удалось открыть папку журналов."; }
            });
            panel.Children.Add(new TextBlock { Text = "При сохранённом ключе красная кнопка запускает Gemini напрямую, без туннеля; иначе ChatGPT с общим лимитом Work и Codex. Подключение аккаунта ChatGPT: " + (plan.Connected ? "сохранено." : "требуется."),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
            AddSetting(panel, "Включить ожидание имени Гоша", async () => { dialog.Close(); await ArmWakeWord(); });
            AddSetting(panel, GeminiConfigured ? "Gemini: настроить или удалить ключ" : "Gemini: подключить бесплатный API", () => { dialog.Close(); ConfigureGemini(); });
            AddSetting(panel, "Подключить существующий аккаунт ChatGPT", () => { dialog.Close(); ConnectTaskAccount(); });
            AddSetting(panel, "Указать установленный Codex CLI", () =>
            {
                var chooser = new Microsoft.Win32.OpenFileDialog { Filter = "Codex CLI (codex.exe)|codex.exe", CheckFileExists = true };
                if (chooser.ShowDialog(dialog) != true) return;
                try { CodexGuide.SetExecutable(chooser.FileName); result.Text = "Путь сохранён. Перед отправкой задачи проверяются ограничения."; }
                catch { result.Text = "Не удалось сохранить путь."; }
            });
            AddSetting(panel, "Настроить автоматический туннель", () => { dialog.Close(); ConfigureTunnel(); });
            AddSetting(panel, mcp == null ? "Включить локальный MCP на 30 минут" : "Остановить локальный MCP", () =>
            {
                dialog.Close();
                if (mcp == null) StartMcp();
                else { StopMcp(); status.Text = "Доступ MCP остановлен."; }
            });
            AddSetting(panel, "Настройки расхода подписки", () => OfficialChat.Open(OfficialChat.Usage));
            AddSetting(panel, "Справка по Computer Use в ChatGPT Desktop", () => OfficialChat.Open(OfficialChat.ComputerUseGuide));
            panel.Children.Add(result);
            dialog.ShowDialog();
        }

        static void AddSetting(Panel panel, string title, Action run)
        {
            var button = new Button { Content = title, Margin = new Thickness(0, 4, 0, 4), Padding = new Thickness(8) };
            button.Click += (s, e) => run();
            panel.Children.Add(button);
        }

        internal void RunSmokeTest()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "smoke.txt");
            try
            {
                if (!IsVisible || ActualWidth < 300 || ActualHeight < 300) throw new InvalidOperationException();
                File.WriteAllLines(path, new[] {
                    "WPF rendered: " + ActualWidth + "x" + ActualHeight,
                    "Ordinary chat destination: " + OfficialChat.Home.AbsoluteUri,
                    "Windows system volume: " + Audio.Change(0),
                    "Autostart: " + StartupSettings.IsEnabled()
                });
                Application.Current.Shutdown(0);
            }
            catch { Application.Current.Shutdown(1); }
        }
    }
}





