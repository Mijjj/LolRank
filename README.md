<img src="design/icon/lolrank-256.png" width="96" align="right" alt="LolRank 图标">

# LolRank — 海克斯大乱斗队友评分排位（国服 / Windows）

每局海克斯大乱斗结束后，自动给我方 5 名队友打分排名：

- **对英雄伤害**：从 LoL 客户端本地接口（LCU）读取；
- **WeGame 评价**：截取 WeGame 结算后弹出的「队友 / 评价」窗口（或战绩详情页），用 PaddleOCR 识别。

两项各自排名赋分（第一 5 分、第二 4 分……第五 1 分），相加得总分；总分相同时伤害高的排前。另有可清零的累计榜和历史对局。
和你一起组队排进来的队友会标上「组队」。累计榜默认统计当天，也可以选昨天、近 7 天、近 30 天、全部或自定义日期范围，并可只统计组队队友、不统计路人。

| 主窗口 | 结算悬浮卡 |
| --- | --- |
| ![主窗口](design/ui-main.png) | ![结算悬浮卡](design/ui-card.png) |

（截图中的玩家名均为虚构）

## 下载与运行

1. 从 [Releases](../../releases) 下载 `LolRank-win-x64.zip`，解压后保持 `LolRank.exe` 和 `models` 文件夹在同一目录。
2. 需要 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（x64）。
3. 运行 `LolRank.exe`，启动时会弹出一次 UAC 确认：WeGame 以管理员权限启动 LoL，
   不以管理员身份运行就读不到客户端的连接参数。

## 使用

- 程序常驻托盘（关闭窗口 = 缩到托盘），对局结束后自动读取伤害并弹出结算悬浮卡。
- **先别关 WeGame 右下角的评分弹窗**：LolRank 会在结算后 3 分钟内自动识别评价，卡片随之更新；
  也可以在主窗口点「识别 WeGame 评分」（WeGame 战绩详情页打开时同样可以识别）。
- 识别错了或缺了：双击主窗口里的「评价」格手动填写，总分立刻重算。
- 设置页可选悬浮卡位置（WeGame 弹窗上方 / 桌面右上角 / 记住拖动位置）、是否只统计海克斯大乱斗等。

数据目录：`%APPDATA%\LolRank`（`settings.json`、`history.json`、`lolrank.log`、最近一次识别的 `ocr-last.png` / `ocr-last.txt`）。

自检命令（结果写入数据目录）：

| 命令 | 作用 |
| --- | --- |
| `LolRank.exe --selftest` | 读取最近一局 + 模拟战绩表 OCR（`selftest.txt`） |
| `LolRank.exe --ocrfile 截图.png [x,y,w,h]` | 用一张真实截图测试识别（`selftest.txt`） |
| `LolRank.exe --probe-cmdline` | 测试当前权限能否读到客户端启动参数（`probe.txt`） |
| `LolRank.exe --render-ui` | 把各界面渲染成 PNG（`ui-*.png`） |

## 工作原理

- **连接客户端**：国服客户端的 `lockfile` 是空的，端口和 token 只在 `LeagueClientUx.exe` 的启动参数里，
  用 `NtQueryInformationProcess`（失败退回 WMI）读取。
- **对局结束**：订阅 LCU WebSocket 事件 `OnJsonApiEvent_lol-gameflow_v1_gameflow-phase`，HTTP 查询兜底；
  `EndOfGame` 时读 `/lol-end-of-game/v1/eog-stats-block` 拿 gameId，再读 `/lol-match-history/v1/games/{id}` 拿伤害。
  海克斯大乱斗的队列 ID 为 2400（gameMode `KIWI`）。
- **WeGame 评价**：截取 WeGame 的 `pallas` 进程窗口（结算弹窗），PP-OCRv5 识别后按「名字（含 #tag）→ 同行最右边的小数」配对；
  漏识别的行会把名字右侧区域放大重识别。

## 构建

需要 .NET 8 SDK（可在 macOS / Linux 上交叉编译 Windows 版）。

```bash
scripts/get-models.sh        # 下载 PP-OCRv5 中文识别模型（检测/方向模型随 NuGet 包提供）
dotnet publish src/LolRank -c Release -o publish
```

## 致谢

- [PaddleOCR](https://github.com/PaddlePaddle/PaddleOCR)（Apache-2.0）的 PP-OCRv5 模型与字典，ONNX 版本来自 [RapidOCR](https://github.com/RapidAI/RapidOCR)；
  .NET 推理使用 [RapidOcrNet](https://github.com/BobLd/RapidOcrNet) + ONNX Runtime。
- 读取客户端启动参数的方式（`NtQueryInformationProcess`）、WebSocket 事件订阅思路、国服大区名称表参考/移植自
  [LeagueAkari](https://github.com/LeagueAkari/LeagueAkari)（MIT License, Copyright (c) 2026 Hanxven）。

## 许可证

[MIT](LICENSE)。第三方组件与模型沿用各自的许可证（见上方致谢）。

本项目与 Riot Games、腾讯、WeGame 无关。
