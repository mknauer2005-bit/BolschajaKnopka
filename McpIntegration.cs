using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace BigButton
{
    sealed partial class MainWindow
    {
        McpServer mcp;
        System.Windows.Threading.DispatcherTimer mcpExpiry;

        void StartMcp()
        {
            if (mcp != null) return;
            if (MessageBox.Show(this, "Разрешить доверенному локальному клиенту читать и менять громкость, видеть список программ и просить подсказку на экране? Доступ действует 30 минут.",
                "Локальный MCP", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string token = McpServer.GenerateToken();
            if (!StartMcpCore(token)) return;
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock { Text = "Локальный адрес: http://127.0.0.1:" + McpServer.Port + McpServer.Path });
            panel.Children.Add(new TextBlock { Text = "Ключ для заголовка Authorization: Bearer. Передайте его только доверенному клиенту на этом компьютере.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 5) });
            panel.Children.Add(new TextBox { Text = token, IsReadOnly = true });
            new Window { Owner = this, Title = "Параметры локального MCP", Width = 570, SizeToContent = SizeToContent.Height,
                Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }

        bool StartMcpCore(string token)
        {
            if (mcp != null) return false;
            var tools = new WindowsTools(question => MessageBox.Show(this, question, "Большая кнопка",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes, ShowHint);
            try
            {
                mcp = new McpServer(McpServer.Port, token, (name, args, ct) =>
                    Dispatcher.InvokeAsync(() => ExecuteMcp(tools, name, args, ct),
                        System.Windows.Threading.DispatcherPriority.Normal, ct).Task);
            }
            catch
            {
                status.Text = "Не получилось запустить локальный MCP.";
                TechnicalLog.Write("mcp_start_failed");
                return false;
            }
            mcpExpiry = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
            mcpExpiry.Tick += (s, e) => { StopMcp(); status.Text = "Время доступа MCP истекло."; };
            mcpExpiry.Start();
            status.Text = "Локальный MCP включён. Escape останавливает доступ.";
            TechnicalLog.Write("mcp_started_local");
            return true;
        }

        internal static ToolResult ExecuteMcp(WindowsTools tools, string name, Dictionary<string, object> args, CancellationToken token)
        {
            return name == "windows_inspect_active" ? tools.InspectActive(token) : tools.Execute(name, args, token);
        }

        void StopMcp()
        {
            StopOwnedTunnel();
            if (mcpExpiry != null) { mcpExpiry.Stop(); mcpExpiry = null; }
            if (mcp == null) return;
            mcp.Dispose();
            mcp = null;
            CloseHint();
            TechnicalLog.Write("mcp_stopped");
        }
    }
}
