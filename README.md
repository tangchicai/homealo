# Homealo

基于 .NET 11 + Avalonia 12 的家用多端工具集：桌面端（Windows）与 Android 端共用一套 UI，并附带一个无头 Host（ASP.NET Core），在局域网 / WireGuard 组网下提供剪贴板、语音、视频库、遥测与象棋联机等服务。

## 功能模块

| 模块 | 说明 |
| --- | --- |
| 网络与路由 | 多网卡绑定、sing-box TUN 识别、WireGuard 好友旁路主机路由与实时诊断 |
| 跨设备剪贴板 | 局域网 / WG 实时双向同步，抖音直播流过期倒计时与一键 MPV 播放 |
| Forza 遥测（FH6/5） | 接收 Forza UDP 遥测，Skia 仪表 / 双车 PK / 赛道图 / 透明 HUD |
| P2P 语音 | C# UDP + Opus 语音房间，WebRTC APM 回声消除，全局 PTT 按键说话 |
| 视频库 | 剧集聚合、本地 HTTP Range 流、IIS 目录兼容、MPV 播放 |
| 象棋与小游戏 | 象棋（含盲棋模式）并行 PIMC AI 与 WG 防作弊双人联机 |

## 仓库结构

```
src/
  Core/
    Homealo.Core            路径、设置、SQLite、崩溃日志等公共基础设施
    Homealo.Networking      网卡分类、路由旁路规划、多网卡 UDP
  Modules/
    ForzaTelemetry.Core     Forza UDP 遥测解析、引擎与统计
    Homealo.Clipboard       剪贴板同步与直播流链接分析
    Homealo.Voice           Opus 语音房间、抖动缓冲、DSP、UDP 中继
    Homealo.Video           视频库扫描、剧集聚合、MPV IPC、HTTP 串流
    Homealo.Games.Core      小游戏契约
    Homealo.Games.Xiangqi   象棋规则 / 引擎 / 联机
  Host/
    Homealo.Host.Core       ASP.NET Core Host：/api/* 与 /ws/* 接口
    Homealo.Host.Cli        homealo-host 命令行（serve / sim / replay / dump / routes）
  UI/
    Homealo.UI              Avalonia 界面与各模块 ViewModel
  Heads/
    Homealo.Desktop         Windows 桌面端（托盘、HUD、全局热键）
    Homealo.Android         Android 端
tests/                      四个 TUnit 测试工程
data/cars.json              Forza 车辆内置数据
```

## 构建与测试

需要 .NET SDK `11.0.100`（见 `global.json`）。

```powershell
dotnet build Homealo.slnx -c Release
dotnet test  Homealo.slnx -c Release
```

Android 端（需要安装 android workload）：

```powershell
dotnet build Homealo.Android.slnx -c Release
```

## 运行

```powershell
# Windows 桌面端
dotnet run --project src/Heads/Homealo.Desktop

# 无头 Host
dotnet run --project src/Host/Homealo.Host.Cli -- --help
```

## 本地数据

运行时的设置、数据库、剪贴板内容、录像与自定义数据都写在 `data/` 下（`homealo.db`、`settings.json`、`drivers.json`、`custom-cars.json` 等），已在 `.gitignore` 中排除，不会提交到仓库；仓库只保留内置的 `data/cars.json`。