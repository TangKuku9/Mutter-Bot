namespace Mutter.Web.Models;

public class BotStatusDto
{
    public string Version { get; set; } = string.Empty;
    public bool PanelOnline { get; set; }
    /// <summary>QQ 网关已收到 READY 或 RESUMED。</summary>
    public bool IsConnected { get; set; }
    public string BotQQ { get; set; } = string.Empty;
    public string BotNickname { get; set; } = string.Empty;
    public string Uptime { get; set; } = string.Empty;
    public int WebPanelPort { get; set; }
}
