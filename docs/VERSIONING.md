# 版本号规则（NetToolkits）

## 格式

```
a . b . c [-beta]
```

| 位置 | 名称 | 递增条件 | 示例 |
| --- | --- | --- | --- |
| `a` | 大版本号 | **仅当新增模块时 +1**（模块：NetMoniter / NetNoder / NetCapture / …） | 新增 NetCapture → `0.x.y` 进入下一模块计数 |
| `b` | 中版本号 | **仅当某个模块新增功能时 +1**（新面板、新检测项、新告警策略等） | NetMoniter 新增告警周期 → `0.2.0-beta` |
| `c` | 小版本号 | **修复与优化 +1**（缺陷修复、UI 优化、性能、文案） | 修图表文字位置 → `0.1.1-beta` |
| `-beta` | 测试后缀 | **`a = 0` 时必须带 `-beta`**；`a ≥ 1` 起为正式版，**不得**再带后缀 | `0.1.0-beta` / `1.0.0` |

> 当前 `a = 0`，因此所有版本都是测试版，例如 `0.1.0-beta`、`0.2.0-beta`、`0.2.1-beta`。
> 三个模块（NetMoniter、NetNoder、NetCapture）作为首版一起上线，所以记为 `0.1.0-beta`；之后每新增一个模块才把 `a` 加一（`1.0.0` 是首个正式版，不带 `-beta`）。

## 落地位置

- `Directory.Build.props`：`NetToolkitsMajor/Minor/Patch` 三个整数是唯一事实源，`Version` / `FileVersion` / `AssemblyVersion` / `InformationalVersion` 由它推导。
- `build.ps1`：构建前校验
  - `a = 0` 时 `-beta` 后缀必须存在；
  - `a ≥ 1` 时不允许出现 `-beta`；
  - 版本产物文件名统一使用 `NetToolkits-Setup-<version>.exe` / `NetToolkits-<version>-portable.zip`。
- 界面：关于页与标题栏显示 `v<version>`，`a = 0` 时额外显示「预发布」徽标。
- Release：`a = 0` 一律按 **pre-release** 发布。

## 变更记录

| 版本 | 类型 | 说明 |
| --- | --- | --- |
| `0.1.0-beta` | major(0)+minor+patch | 首个多模块测试版：NetMoniter、NetNoder、NetCapture |
