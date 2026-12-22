# NetToolkits 架构说明

## 总览

```
┌──────────────────────────── WPF 界面（视图层） ────────────────────────────┐
│ MainWindow：侧边导航 + 模式卡片 + 托盘交互                                  │
│ LiveView（实时曲线/排行）  StatsView（日/月统计）                          │
│ ReportsView（报告导出）    SettingsView（模式/保留期/开机启动）             │
│ ChartControl / BarChartControl：DrawingVisual 自绘，无第三方图表库          │
└───────────────▲───────────────────────────────▲────────────────────────────┘
                │ SampleSnapshot（每秒）          │ 只读查询（日/小时/进程聚合）
┌───────────────┴───────────────┐   ┌───────────┴────────────────────────────┐
│ TrafficService（采样线程）     │   │ TrafficStore（SQLite 读写）              │
│ · 标准模式：HeuristicCollector │   │ sessions  每个进程会话的累计收发          │
│ · 增强模式：EtwNetworkCollector│   │ monthly   按月汇总                       │
│ · 归属：ProcessTree / ProcessCatalog                          │
└───────────────▲───────────────┘   └────────────────────────────────────────┘
                │
┌───────────────┴────────────────────────────────────────────────────────────┐
│ Win32 原生层：iphlpapi（GetExtendedTcpTable/UdpTable、GetIfTable2）、        │
│ ETW（StartTraceEx/EnableTraceEx2/ProcessTrace）、进程查询、提权、暗色标题栏  │
└────────────────────────────────────────────────────────────────────────────┘
```

## 采集

### 标准模式（免管理员）

1. `NetworkInterface.GetIPStatistics()` 读取全部非回环网卡的累计收发字节。
2. 每秒两次取值求差，得到系统级收发增量。
3. `GetExtendedTcpTable`（TCP_TABLE_OWNER_PID_ALL）与 `GetExtendedUdpTable`（UDP_TABLE_OWNER_PID）列出持有套接字的进程。
4. 用 `CreateToolhelp32Snapshot` 读取父子关系，把持有套接字的辅助进程（如 `steamwebhelper`）向上追溯到应用主进程（如 `steam`）。
5. 增量按 `1 + log10(1 + 套接字数)` 加权分摊到归属进程，余数累加到下一秒避免小流量被截断。

由于 Windows 没有向普通权限开放「按套接字的字节计数」（`GetPerTcpConnectionEStats` 需要管理员先 `Set` 开启采集），标准模式的数值只能近似，界面上会标注「估算」。

### 增强模式（管理员 + ETW）

1. `StartTraceW` 创建实时跟踪会话 `NetToolkits-KernelNetwork`（`EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_SYSTEM_LOGGER_MODE`）。
2. `EnableTraceEx2` 启用 Microsoft-Windows-Kernel-Network 提供者的 `KERNEL_LOGGER_NETWORK | KERNEL_LOGGER_TCPIP` 关键字。
3. `OpenTraceW` + `ProcessTrace` 在后台线程消费事件；每个 SEND(10) / RECV(11) 事件的 MOF 负载格式为
   `FILETIME(8) | PID(4) | size(8) | daddr(4) | saddr(4) | dport(2) | sport(2)`。
4. 同时维护进程级与连接级（PID + 本地端口）计数。每秒采样时：
   - 连接级计数用于识别本地代理（VPN 系统代理、浏览器代理插件等）：代理辅助进程的本地端口若同时出现在其它进程的远端端口上，则说明有应用正通过它上网，这部分流量按连接数平摊回直连应用；
   - 其余部分直接按 PID 计入。

增强模式在非管理员环境下会返回 `ERROR_ACCESS_DENIED (5)`，此时界面提示并提供「以管理员身份重启」。程序清单为 `asInvoker`，通过 `ShellExecute("runas")` 重新启动自身完成提权。

## 存储

SQLite（`Microsoft.Data.Sqlite`，文件 `%LOCALAPPDATA%\NetToolkits\netpulse.db`）：

```sql
sessions(key, pid, exe_name, exe_path, start_time, last_seen, rx, tx)  -- key = pid@start_time，防 PID 复用
monthly(key, rx, tx)                                                  -- key = yyyy-MM
proc(id, exe_name, exe_path)                                          -- 进程字典
```

每次采样写入「本秒增量」（`rx = rx + excluded.rx`），读取时按 `exe_name + exe_path` 聚合、按天或小时分桶。保留期清理在启动时与「立即清理」按钮中执行。

## 报告

`ReportBuilder` 把区间聚合为 `ReportData`：

- HTML：内嵌全部 CSS 与 SVG，无外部资源，可离线打开、打印；
- CSV：UTF-8 BOM，Excel 直接打开不码；
- JSON：区间、合计、进程列表与时间桶，便于其它系统消费。

## 界面设计

- 配色：深海军蓝底 `#0B1120`，面板 `#111A2E`，下载青 `#22D3EE`，上传绿 `#3DDC97`，强调橙 `#FFB02E`。
- 图表全部由 `DrawingVisual` 绘制：`ChartControl` 负责带面积渐变的收发曲线，`BarChartControl` 负责排行条，支持 DPI 缩放与空数据状态。
- 通过 `DwmSetWindowAttribute` 把系统标题栏染成同色系，避免浅色边框突兀。
