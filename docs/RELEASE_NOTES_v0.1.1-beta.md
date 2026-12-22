# NetToolkits 0.1.1-beta

修复 0.1.0-beta 用户反馈的问题，并为 NetCapture 增加 HTTP/HTTPS 解包。版本号按规则只递增补丁位（`c`）。

## 下载

| 文件 | 说明 |
| --- | --- |
| **NetToolkits-Setup-0.1.1-beta.exe** | 安装包：双击运行，装到 `%LOCALAPPDATA%\Programs\NetToolkits`，创建开始菜单与桌面快捷方式 |
| NetToolkits-0.1.1-beta-portable.zip | 便携包：解压即用 |
| SHA256SUMS.txt | 产物校验值 |
| install.ps1 | 脚本安装（可指定目录） |

运行要求：Windows 10 1809+ / Windows 11 x64 + [.NET 11 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/11.0/runtime)。

## 修复

- **小窗模式报错**：悬浮窗因图标相对路径与缺失的 `CaptionButton` 样式在打开时抛异常。图标改为 pack URI，样式移入应用级资源；悬浮窗现已正常显示实时速率、今日累计与告警角标。
- **无法切换增强模式**：切换失败时不再静默停留在原模式，会弹出具体原因（ETW 会话被拦截、缺权限等）与处置建议。
- **仍显示 PID**：应用名解析增加内核镜像名（`NtQueryInformationProcess(ProcessImageFileName)`）、服务显示名、应用包、进程名与命令行等多级降级；短暂存活或已退出的进程会重试若干次再回退。现在 `explorer`→「Windows 资源管理器」、`cmd`→「Windows 命令处理程序」、`svchost` 会带服务名。
- **深色下复选框看不清文字**：重写 CheckBox / RadioButton 模板（自绘框 + 勾选框 + 前景继承），并修 ComboBox 下拉项、DatePicker、DataGrid 单元格的前景色。
- **下拉框白底白字**：ComboBox 改为完整自定义模板（深色底、主题前景、自绘箭头与弹出列表）。

## 新增

- **侧栏可收起**：左下角「收起侧栏」或 `Ctrl+B`，收起后只保留图标轨道，状态持久化。
- **设置与关于迁入侧栏**：两者从标题栏区域移到左侧导航；「关于」改为页内页面（不再是独立窗口）。
- **NetCapture HTTP/HTTPS 解包**：
  - 采集请求体与响应体，自动解压 gzip / deflate / brotli，文本按 UTF-8 展示、二进制显示十六进制；
  - 详情区改为「请求 / 响应」两个标签页，分别展示头部与解包正文；
  - HAR 导出包含 `postData` 与 `content.text`；
  - 修复 HTTPS 解密不可用的根因：叶证书改为持久化 CNG 密钥（此前报「平台不支持临时密钥」），并固定 ALPN 为 `http/1.1`。
- 会话列表新增「大小」列，列表请求行显示为 `方法 主机/路径`（此前会把完整 URL 拼进主机名）。

## 已验证

- 通过本地代理实测：`http://neverssl.com` → 200，记录 6.2 KB 响应体；
- HTTPS：`GET example.com/` 经本地 CA 解密后返回 200，证书链为 `CN=example.com ← NetToolkits Local Capture CA`，TLS 1.3；
- 悬浮窗、侧栏收起/展开、关于页、设置页在深浅色下均正常渲染。

## 已知限制

- HTTP/3（QUIC）与启用证书固定的应用无法解密，只记录连接元数据。
- 部分系统保护进程（如内核态服务、已退出进程）仍只能显示 PID 或服务名。
- 安装包自带安装器运行时（约 51 MB），首次启动解压略慢；便携包仅 1.4 MB。
