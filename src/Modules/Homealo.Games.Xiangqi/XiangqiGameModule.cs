using Homealo.Games.Core;

namespace Homealo.Games.Xiangqi;

public sealed class XiangqiGameModule : IMiniGameModule
{
    public MiniGameDescriptor Descriptor { get; } = new(
        Id: "xiangqi",
        Name: "弈界象棋",
        Icon: "♟️",
        Subtitle: "普通 · 半盲揭棋 · 全随机盲棋",
        Description: "三模式零分配 C# 并行 PIMC 象棋引擎、Lv.1-10 对手与高一档 Lv.2-11 AI 辅助、整局复盘分级、SQLite 存档与 WG 防作弊权威联机。",
        SupportsSinglePlayer: true,
        SupportsAuthoritativeMultiplayer: true,
        WebSocketPath: "/ws/games/xiangqi");
}
