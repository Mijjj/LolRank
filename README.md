# LolRank — 海克斯大乱斗队友评分排位（国服 / Windows）

对局结束后自动读取我方 5 人的 **对英雄伤害**（LoL 客户端本地 LCU 接口）和 **WeGame 评分**（对 WeGame 战绩详情页截图，用 PaddleOCR PP-OCRv5 识别「评价」列），
两项分别排名赋分（第一 5 分 … 第五 1 分），相加得总分并排名；另有可清零的累计榜。

## 使用
1. 把 `LolRank.exe` 和旁边的 `models` 文件夹放在一起运行（需要 .NET 8 Desktop Runtime）。
   国服客户端的 lockfile 是空的，程序从 `LeagueClientUx.exe` 的启动参数读取端口，无需填写安装目录。
2. 打完一局海克斯大乱斗，结果窗口自动弹出（先只有伤害分）。
3. 在 WeGame 里打开这局的战绩详情页：3 分钟内会自动识别评分；也可以点「识别 WeGame 评分」。
   识别错了或缺了，双击「WeGame 评分」格手动填写，总分会立刻重算。

数据目录：`%APPDATA%\LolRank`（settings.json、history.json、lolrank.log、ocr-last.png / ocr-last.txt）。
自检（结果写入 selftest.txt）：
- `LolRank.exe --selftest`：读取最近一局 + 模拟战绩表 OCR
- `LolRank.exe --ocrfile 截图.png [x,y,w,h]`：用真实截图测试识别

## 构建
```bash
scripts/get-models.sh        # 下载 PP-OCRv5 中文识别模型与字典
dotnet publish src/LolRank -c Release -o publish
```
OCR：[RapidOcrNet](https://github.com/BobLd/RapidOcrNet)（PaddleOCR ONNX 模型 + ONNX Runtime），检测/方向模型随 NuGet 包提供。

## 致谢
- 读取客户端启动参数的方式（`NtQueryInformationProcess`）、WebSocket 事件订阅思路、国服大区名称表参考/移植自
  [LeagueAkari](https://github.com/LeagueAkari/LeagueAkari)（MIT License, Copyright (c) 2026 Hanxven）。
