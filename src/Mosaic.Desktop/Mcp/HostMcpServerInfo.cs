using Mosaic.Ai.Contracts;
using Mosaic.Settings.Contracts;

namespace Mosaic.Desktop.Mcp;

/// <summary>
/// 把宿主持有的 <see cref="TaskMcpServer"/> 与 host 设置适配成 UI 模块可读的
/// <see cref="IMcpServerInfo"/>。MCP 服务在模块启动之后才创建，所以用访问器延迟读取。
/// </summary>
internal sealed class HostMcpServerInfo(Func<TaskMcpServer?> server, IHostSettingSource settings) : IMcpServerInfo
{
    public McpServerInfo Current
    {
        get
        {
            var enabled = settings.GetValue("mcp.server.enabled") is not false;
            var configuredPort = settings.GetValue("mcp.server.port") is int configured and >= 1024 and <= 65535
                ? configured
                : AiDefaults.McpPort;
            var live = server();
            return new McpServerInfo(enabled, live is { IsRunning: true }, live?.Port ?? configuredPort,
                live?.IsRunning == true ? live.Endpoint : null, AiDefaults.McpTools);
        }
    }
}
