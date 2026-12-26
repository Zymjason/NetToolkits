# NetToolkits · 网络工具集

[![Release](https://img.shields.io/badge/release-0.1.5--beta-orange)](#)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-22d3ee)](#)
[![.NET](https://img.shields.io/badge/.NET-11%20Desktop-512bd4)](#)
[![License](https://img.shields.io/badge/license-MIT-3ddc97)](LICENSE)

NetToolkits 是本地运行的 Windows 网络工具集，当前包含三个模块：

| 模块 | 作用 |
| --- | --- |
| **NetMoniter** | 按进程统计上传 / 下载流量：实时曲线、进程排行、日 / 月统计、HTML/CSV/JSON 报告、阈值与 PCDN 风险告警 |
| **NetNoder** | 从本机观测节点验证白名单站点与 API 的可达性，给出带证据链的可用性判定，结果可贡献入库 |
| **NetCapture** | 抓取本机网络会话元数据；显式开启后可通过本地代理解密并查看 HTTPS 请求与响应 |

> 当前版本 **0.1.5-beta**（预发布）。版本号规则见 [docs/VERSIONING.md](docs/VERSIONING.md)：
> `a.b.c`，`a` 只在**新增模块**时加一，`b` 在某模块**新增功能**时加一，`c` 为修复优化；`a = 0` 一律带 `-beta`。

![NetMoniter](docs/images/app-live.jpg)

## 下载与安装

| 方式 | 文件 | 说明 |
| --- | --- | --- |
| **安装包（推荐）** | `NetToolkits-Setup-0.1.5-beta.exe` | 双击安装；**已安装时双击新版安装包即静默覆盖升级，不再逐次询问**。装到 `%LOCALAPPDATA%\Programs\NetToolkits`，写入「应用和功能」卸载项 |
| 便携包 | `NetToolkits-0.1.5-beta-portable.zip` | 解压到任意目录，双击 `NetToolkits.exe` |
| 脚本安装 | `install.ps1` | `powershell -ExecutionPolicy Bypass -File install.ps1 -Target "D:\Apps\NetToolkits"` |

运行环境：Windows 10 1809+ / Windows 11（x64）+ [.NET 11 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/11.0/runtime)。
安装包已内置安装器运行时，**不要求**目标机器预装 .NET 即可打开安装程序；应用本体仍需该运行时。

首次启动会显示 **最终用户许可协议（EULA）**，必须滚动到底才能同意；不同意则退出。卸载不会删除流量历史。

## 功能说明

### NetMoniter · 按进程流量

- **两种采集模式**
  - *标准模式*（免管理员）：网卡计数 + 套接字归属 + 进程树分摊，数值为估算，界面标注「估算」；
  - *增强模式*（管理员 + ETW 内核网络）：逐事件精确统计每个进程的收发字节，覆盖 TCP/UDP、IPv4/IPv6，并把本地代理流量归还直连应用。
- **PID 校准**：多路降级解析应用名——镜像路径 → psapi 回退 → WOW64 重定向还原 → 文件版本信息（`msedge` → Microsoft Edge）→ svchost 服务名 / UWP 包名 → 窗口标题 → 进程名兜底。
- **告警中心**
  - 阈值告警：对全部或指定进程设置下载 / 上传速率上限、统计周期、持续时长与冷却时间；
  - PCDN 判定：内置风险库（`data/risk-library.json`）+ 行为规则（上传远大于下载、夜间持续上行），分「名单确认 / 行为疑似」两级，疑似默认不弹通知。
- **导出**：HTML 可视化报告（内嵌图表、离线可看）、CSV（Excel）、JSON（自动化）。

### NetNoder · 服务可用性观测

比常见“众包投诉量”服务更严谨：**每次判定都来自本机可复现的探测链**，并给出置信度和证据。

1. DNS 解析（使用系统 DNS，**不记录解析结果**）
2. TCP 握手（每轮 1 次，3 轮取中位）
3. HTTP 探测（状态码类别、TTFB、是否被重定向离开目标站点域名）
4. 可选 ICMP（单次 Ping，记录是否可达与 RTT）
5. 判定模型：3 轮采样（每轮依次 DNS → TCP → HTTP）+ 本地历史 TCP 耗时均值作基线，**基线偏离 + 绝对阈值双判据**，输出 `正常 / 降级 / 不可达 / 疑似被拦截 / 无法判定`
6. **对照探测**：结论为 `不可达` 或 `疑似被拦截` 时再测试基准站点，若基准也失败则提示可能是本地网络问题，并把置信度限制在 35% 以内，避免误把本地故障说成服务故障
7. 本地 HTML 报告

`疑似被拦截` 仅在「TCP 可达但 HTTP 被重定向离开目标站点域名」时成立——这是只看投诉量的服务给不出的结论。

### NetCapture · 抓包与会话分析

- **会话元数据**：五元组 + 所属进程 + 状态，默认只存内存，不落盘、不含载荷。
- **HTTPS 解密（高风险，默认关闭）**：本机首次使用时自动生成 CA（私钥 DPAPI 保护），在「设置 → 证书与 HTTPS 解密」点一次「一键安装证书」即可写入当前用户的受信任根（`certutil -addstore -user Root`，不需要管理员权限、不弹 UAC）；之后本地代理按 SNI 动态签发证书，记录 HTTP/HTTPS 请求与响应（支持 chunked / gzip / keep-alive 与流式响应）。HTTP/2 降级为 1.1 以便查看，HTTP/3 无法解密只记元数据，证书固定（pinning）应用不会被解密。
- 导出 HAR 前二次确认；用完后可在界面一键卸载根证书。

详见 [docs/CAPTURE.md](docs/CAPTURE.md)。

## 数据与隐私

- 所有数据默认保存在 `%LOCALAPPDATA%\NetToolkits`：`netpulse.db`（历史流量）、`settings.json`、`risk-library.json`、`sourcenode-*`、`capture/`（CA 证书与私钥）。
- **无遥测**：程序不内置统计、广告或行为上报 SDK。
- **可选上报**：只有在用户主动点击「贡献结果 / 提交风险报告」、并在预览框勾选确认后，才会向 `Zymjason/NetToolkits-data` 创建**公开 Issue**，且必须经**仓库所有者审核**（`approved` 标签）后才会并入公开数据集。提交内容包括站点 id、判定、分档耗时、时间戳与可选城市，**不含** IP、DNS 应答、证书、路径、用户名、主机名。

详见 [docs/PRIVACY.md](docs/PRIVACY.md)。

## 从源码构建

需要 **.NET 11 SDK**（Windows x64）。

```powershell
dotnet build src/NetToolkits/NetToolkits.csproj
powershell -ExecutionPolicy Bypass -File build.ps1
```

产物在 `artifacts/`：`NetToolkits-Setup-0.1.5-beta.exe`、`NetToolkits-0.1.5-beta-portable.zip`、`install.ps1`、`SHA256SUMS.txt`。
安装包由仓库自带的 C# 自解压打包器（`installer/`）生成，不需要额外安装工具。

## 目录结构

```
src/NetToolkits/            主程序（WPF）
  App.xaml(.cs)             启动、EULA 门禁、模块与托盘装配
  MainWindow.xaml(.cs)      无边框窗口：模块导航 / 拖动 / 全屏 / 置顶 / 浮动窗
  Themes/                   Dark.xaml、Light.xaml 双主题资源
  Views/                    EULA、关于、告警、NetNoder、NetCapture、上报预览等
  Services/                 主题、告警引擎、风险库、上报、NetNoder 探测、NetCapture 代理
  Modules/NetMoniter/       采样、存储、报表、图表控件与该模块页面
  Native/                   窗口命中测试
data/                       风险库与 NetNoder 白名单（可由数据仓库更新）
installer/                  自解压安装器（Bootstrapper 宿主 + Pack 打包器）
docs/                       架构、版本规则、隐私、安全、贡献与抓包说明
tools/                      图标生成与离屏渲染工具
```

## 贡献

欢迎 Issue 与 PR，请先阅读 [docs/CONTRIBUTING.md](docs/CONTRIBUTING.md)。新增模块时版本号 `a` 加一（见 [docs/VERSIONING.md](docs/VERSIONING.md)）。

## 许可证

[GPL_V3](LICENSE)。第三方依赖与许可证见「关于」页。
