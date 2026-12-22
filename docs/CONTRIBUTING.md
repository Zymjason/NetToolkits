# 贡献指南

感谢你愿意改进 NetToolkits。本文说明代码贡献、数据贡献与问题报告的流程。

## 沟通渠道

- **缺陷 / 功能建议**：在仓库提交 Issue，附上「关于」页「复制诊断信息」的内容（版本、模式、平台、DPI，不含用户名与 IP）。
- **安全漏洞**：请勿公开提交 Issue，按 [SECURITY.md](SECURITY.md) 私下报告。

## 代码贡献流程

1. Fork 仓库，基于 `main` 新建分支，例如 `feat/noder-icmp-v2`、`fix/alert-cooldown`。
2. 修改代码并本地验证：
   ```powershell
   dotnet build src/NetToolkits/NetToolkits.csproj
   powershell -ExecutionPolicy Bypass -File build.ps1
   ```
   需要实际启动 `artifacts/publish/NetToolkits.exe` 走一遍受影响页面。
3. **版本号**：按 [VERSIONING.md](VERSIONING.md) 调整 `Directory.Build.props` 里的
   `NetToolkitsMajor / Minor / Patch`：
   - 新增模块 → `Major + 1`；
   - 某模块新增功能 → `Minor + 1`、`Patch` 归零；
   - 修复 / 优化 → `Patch + 1`。
   构建脚本会校验 `a = 0` 必须带 `-beta`、`a ≥ 1` 不得带 `-beta`。
4. 提交信息使用 `type(scope): 说明`，例如 `feat(netcapture): 支持 HAR 导出`。
5. 提交 PR，说明**影响范围、测试方式与隐私影响**（涉及网络请求的功能必须说明发给谁、发了什么）。

### 代码约定

- WPF + .NET 11，`Nullable` 开启；不使用第三方 UI 库，图表自绘。
- 颜色一律使用主题资源（`{DynamicResource XxxBrush}`），不要硬编码色值，否则浅色模式下会失效。
- 字体图标与文本保持中文界面；新增文案需同时可在浅色 / 深色下阅读。
- 网络相关的功能必须做到：**默认关闭、显式确认、可撤销、不上传隐私数据**。

## 数据贡献（无需写代码）

风险库与 NetNoder 白名单位于数据仓库 `Zymjason/NetToolkits-data`，由项目所有者审核后合并。

- **新增 / 修改风险规则**：编辑 `risk-library.json` 的 `rules` 数组，字段包括
  `id / name / process[] / publisher[] / keywords[] / category / score / note`。
  请附上判定依据（进程名特征、官方说明或可复现的流量特征），`score` 建议 ≥ 70 才标为高危。
- **新增白名单站点**：编辑 `sourcenode-whitelist.json` 的 `entries`，字段
  `id / name / host / port / scheme / probePath / category`。只接受
  ①面向公众 ②有稳定探针路径 ③不含个人 / 企业内部系统的站点或 API。
- 也可以直接在应用里完成检测后点「贡献结果」，程序会生成待审核 Issue，所有者打上
  `approved` 标签后由工作流合并入库。

## 应用内上报的字段

提交前界面会展示完整 JSON。允许的字段：站点 id、判定、置信度、分档耗时、失败环节枚举、
时间戳、可选昵称与城市。**禁止**出现：IP、域名原文之外的解析结果、证书、文件路径、用户名、
主机名、文件哈希、抓包载荷。

## 行为准则

保持技术讨论、尊重不同网络环境下的观测结果；不得利用本项目的采集能力审计他人设备。
