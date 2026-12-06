using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace BigButton
{
    sealed partial class MainWindow
    {
        Window chatWindow;
        WebView2 chatView;
        bool chatOpening;
        static readonly string ChatProfile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BigButtonDemo", "ChatWebViewProfile");

        async Task<bool> OpenEmbeddedChat()
        {
            if (chatOpening) return false;
            if (chatWindow != null)
            {
                chatWindow.Show();
                chatWindow.WindowState = WindowState.Maximized;
                chatWindow.Activate();
                WindowState = WindowState.Minimized;
                return true;
            }
            chatOpening = true;
            big.IsEnabled = false;
            status.Text = "Открываю помощника...";
            Window window = null;
            WebView2 view = null;
            try
            {
                var layout = new DockPanel();
                var bar = new DockPanel { Margin = new Thickness(8) };
                var home = WindowButton("Домой");
                home.Click += (s,e) => {
                    // Destroy the view to stop its microphone/session; the profile retains login.
                    if (chatWindow != null) chatWindow.Close();
                };
                DockPanel.SetDock(home, Dock.Right);
                bar.Children.Add(home);
                var minimize = WindowButton("Свернуть");
                minimize.Click += (s,e) => { if (chatWindow != null) chatWindow.WindowState = WindowState.Minimized; };
                DockPanel.SetDock(minimize, Dock.Right);
                bar.Children.Add(minimize);
                bar.Children.Add(new TextBlock { Text = "ChatGPT — встроенный режим (тест)", FontSize = 20, VerticalAlignment = VerticalAlignment.Center });
                DockPanel.SetDock(bar, Dock.Top);
                layout.Children.Add(bar);
                view = new WebView2();
                layout.Children.Add(view);
                window = new Window { Title = "Большая кнопка — разговор", Content = layout,
                    Width = 1000, Height = 750, WindowState = WindowState.Maximized };
                chatWindow = window;
                chatView = view;
                window.Closed += (s,e) => {
                    if (chatWindow == window) { chatWindow = null; chatView = null; }
                    try { view.Dispose(); } catch { }
                    StopMcp();
                    if (!closing) { RestoreMain(); status.Text = "Нажмите кнопку, чтобы поговорить"; }
                };
                window.Show();
                WindowState = WindowState.Minimized;
                var environment = await CoreWebView2Environment.CreateAsync(null, ChatProfile);
                if (chatWindow != window || closing) return false;
                await view.EnsureCoreWebView2Async(environment);
                if (chatWindow != window || closing) return false;
                var core = view.CoreWebView2;
                if (!await WaitForConfiguredTunnel())
                    throw new InvalidOperationException("Tunnel not ready");
                if (chatWindow != window || closing) return false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                // Do not supply credentials, intercept authentication, or auto-approve permissions.
                core.NavigationStarting += (s,e) => {
                    Uri uri;
                    if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out uri) || !AllowedChatOrigin(uri))
                        e.Cancel = true;
                };
                core.NewWindowRequested += (s,e) => {
                    // No external browser popups. Authentication that requires them is unsupported in this prototype.
                    e.Handled = true;
                    Uri uri;
                    if (Uri.TryCreate(e.Uri, UriKind.Absolute, out uri) && AllowedChatOrigin(uri))
                        core.Navigate(uri.AbsoluteUri);
                };
                core.PermissionRequested += (s,e) => {
                    Uri uri;
                    if (e.PermissionKind != CoreWebView2PermissionKind.Microphone ||
                        !Uri.TryCreate(e.Uri, UriKind.Absolute, out uri) ||
                        uri.Scheme != "https" || uri.Host != "chatgpt.com")
                        e.State = CoreWebView2PermissionState.Deny;
                    // Leave the official microphone prompt enabled for chatgpt.com.
                };
                core.NavigationCompleted += (s,e) => {
                    if (!e.IsSuccess && chatWindow == window)
                        window.Title = "Большая кнопка — ошибка загрузки ChatGPT";
                };
                core.SourceChanged += (s,e) => RememberConversation(core.Source);
                core.Navigate(LastConversation());
                TechnicalLog.Write("embedded_chat_initialized");
                return true;
            }
            catch
            {
                TechnicalLog.Write("embedded_chat_failed");
                if (chatWindow == window && window != null) window.Close();
                else if (view != null) view.Dispose();
                if (!closing) { StopMcp(); RestoreMain(); status.Text = "Не удалось открыть помощника. Проверьте WebView2, интернет и подключение туннеля."; }
                return false;
            }
            finally { chatOpening = false; big.IsEnabled = true; }
        }

        static bool AllowedChatOrigin(Uri uri)
        {
            return uri.Scheme == "https" && uri.IsDefaultPort && String.IsNullOrEmpty(uri.UserInfo) &&
                (uri.Host == "chatgpt.com" || uri.Host == "auth.openai.com" || uri.Host == "auth0.openai.com" ||
                 uri.Host == "accounts.google.com" || uri.Host == "login.microsoftonline.com" ||
                 uri.Host == "login.live.com" || uri.Host == "appleid.apple.com");
        }

        static readonly string ConversationPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BigButtonDemo", "last-chat.dpapi");

        static bool IsConversation(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) &&
                uri.Scheme == "https" && uri.Host == "chatgpt.com" && uri.IsDefaultPort &&
                String.IsNullOrEmpty(uri.UserInfo) && String.IsNullOrEmpty(uri.Query) &&
                String.IsNullOrEmpty(uri.Fragment) && Regex.IsMatch(uri.AbsolutePath, @"^/c/[A-Za-z0-9-]{8,100}$");
        }

        static void RememberConversation(string url)
        {
            if (!IsConversation(url)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConversationPath));
                File.WriteAllBytes(ConversationPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(url),
                    null, DataProtectionScope.CurrentUser));
            }
            catch { }
        }

        static string LastConversation()
        {
            try
            {
                if (File.Exists(ConversationPath))
                {
                    string url = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(ConversationPath),
                        null, DataProtectionScope.CurrentUser));
                    if (IsConversation(url)) return url;
                }
            }
            catch { }
            return OfficialChat.Home.AbsoluteUri;
        }

        void CloseEmbeddedChat()
        {
            if (chatWindow != null) chatWindow.Close();
        }
    }
}
