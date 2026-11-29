# LolRank — 海克斯大乱斗队友评分排位（国服 / Windows）

对局结束后自动读取我方 5 人的 **对英雄伤害**（LoL 客户端本地 LCU 接口）和 **WeGame 评分**（对 WeGame 战绩页截图做 Windows OCR），
两项分别排名赋分（第一 5 分 … 第五 1 分），相加得总分并排名；另有可清零的累计榜。

## 使用
1. 运行 `LolRank.exe`（需要 .NET 8 Desktop Runtime；Windows 需装中文 OCR 语言包，中文系统一般自带）。
   国服客户端的 lockfile 是空的，程序从 `LeagueClientUx.exe` 的启动参数读取端口，无需填写安装目录。
2. 打完一局海克斯大乱斗，结果窗口自动弹出（先只有伤害分）。
3. 在 WeGame 里打开这局的战绩详情页：3 分钟内会自动识别评分；也可以点「识别 WeGame 评分」。
   识别错了或缺了，双击「WeGame 评分」格手动填写，总分会立刻重算。

数据目录：`%APPDATA%\LolRank`（settings.json、history.json、lolrank.log、ocr-last.png / ocr-last.txt）。
自检：`LolRank.exe --selftest`（读取最近一局 + 模拟战绩表 OCR，结果写入 selftest.txt）。

## 构建
```bash
dotnet publish src/LolRank -c Release -o publish
```
