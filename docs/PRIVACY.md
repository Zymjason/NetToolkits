# 隐私说明

NetToolkits 的默认行为是**完全离线**：不联网、不上报、不内置遥测。只有在用户主动触发时才会发生网络请求，且每一次都在界面上可见。

## 本地数据

| 文件 / 目录 | 内容 | 是否上传 |
| --- | --- | --- |
| `netpulse.db` | 进程会话级流量历史（进程名、路径、收发字节、时间） | 否 |
| `settings.json` | 采集模式、主题、告警阈值、EULA 同意版本 | 否 |
| `netpulse.log` | 启动与错误日志（不含浏览内容） | 否 |
| `risk-library.json` | 本地风险规则（内置 + 自定义） | 否 |
| `sourcenode-baseline.json` | 各站点本机历史成功率与耗时基线 | 否 |
| `capture/nettoolkits-ca.pfx` | 本地 CA 证书与私钥（DPAPI 加密，仅当前用户可解） | 否 |
| `github-token.bin` | 上报用的 GitHub 令牌（DPAPI 加密，可随时退出登录） | 否 |

数据目录：`%LOCALAPPDATA%\NetToolkits`。卸载应用不会删除该目录；在「设置 → 清空历史数据」或手动删除可彻底清除。

## 会发起网络请求的功能

1. **NetNoder 可用性检测**（需用户在贡献者模式下主动点击）
   - 目标：白名单内的站点与 API。
   - 记录：解析与握手耗时、状态码类别、是否被重定向。
   - 不记录：解析出的 IP、响应正文、证书内容。
2. **拉取白名单 / 风险库更新**：从 `raw.githubusercontent.com` 读取公共 JSON，仅下行，不携带任何本地信息。
3. **数据贡献（可选）**：向 `Zymjason/NetToolkits-data` 创建公开 Issue，内容为脱敏后的枚举与分档值，提交前必须勾选确认。
4. **NetCapture 本地代理**（默认关闭）：只听 `127.0.0.1`，转发请求到目标站点，不经过任何第三方服务器。

## 明确不会发生的事

- 不上传抓包内容、页面正文、Cookie 或证书。
- 不读取浏览器数据库、不注入进程、不修改系统代理设置（需要你把应用或系统代理指向本地端口）。
- 不在未经确认的情况下创建 Issue 或修改仓库。

## 你可以自行验证

- 代码中所有出站请求都集中在 `Services/NetNoder/NodeProber.cs`、`Services/ReportSubmitter.cs` 与 `Services/NetCapture/InspectionProxy.cs`。
- 断网后除「检测」与「贡献」外的功能全部正常。
- 用 `netstat -b` 或 NetMoniter 自身观察 NetToolkits 的连接。
