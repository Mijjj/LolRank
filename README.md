# LolRank — 海克斯大乱斗队友评分排位（国服 / Windows）

对局结束后自动读取我方 5 人的 **对英雄伤害**（LoL 客户端本地 LCU 接口）和 **WeGame 评分**（WeGame 战绩接口），
两项分别排名赋分（第一 5 分 … 第五 1 分），相加得总分并排名；另有可清零的累计榜。

## 使用
1. 运行 `LolRank.exe`（需要 .NET 8 Desktop Runtime 与 Edge WebView2 Runtime）。
2. 设置页 →「登录 WeGame / 记录接口」，扫码登录，打开英雄联盟战绩页点开任一局，再点「保存登录并关闭」。
3. 打完一局海克斯大乱斗，结果窗口会自动弹出；也可以在「本局」页点「读取最近一局」。

数据目录：`%APPDATA%\LolRank`（settings.json、history.json、lolrank.log、wegame-capture.log）。

## 构建
```bash
dotnet publish src/LolRank -c Release -o publish
```
