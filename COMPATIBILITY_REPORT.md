# LeafTab 0.10.1 文件定位修复（2026-12-22）

在 Windows 11 x64 上，原版从一个目录切到另一个目录时，`SHOpenFolderAndSelectItems` 可能在约 20 秒后返回 `E_ABORT`。此时 `FindWindowSW` 已能找到新目录，选择命令却没有送达。修复后，目录变化时重新登记 Shell 视图，同一目录的重复更新保持原登记。

- 修复版实机验证覆盖从后台唤醒、新开与复用标签、最小化恢复、长列表滚动、文件刚写入、中文与空格路径、32 位调用方多选和 `explorer.exe /select`。连续 18 次定位均核对了真实选区和窗口前台状态。
- 新增回归覆盖切换目录时的注册变化、只读查询不激活窗口、列表重置后的多选恢复、跨窗口复用和连续打开同一目录。可用 `scripts/verify.ps1 -IncludeInteractive` 运行，需有可交互的 Windows 桌面。
- 本轮未在 Windows 10 或混合 DPI 多屏环境复测。不同设备的目录加载时间可能不同。

---

# LeafTab 0.10.0 发布验收（2026-12-11）

- 正式版本主程序（`LeafTab.csproj`）、安装器（`LeafTab.Setup.csproj`）、清单、诊断标题、版本号常量与回归断言统一升级为 `0.10.0`。干净 `Release | x64`（`--no-incremental`）构建 `0` 警告、`0` 错误（自动编译 x64 原生 `LeafTabExplorerBridge.dll` 并嵌入 `LeafTab.exe`，同步打包生成 `LeafTab-v0.10.0-Setup-x64.exe`）。
- 自动化验收（Windows 11 x64，全量最终构建产物）：
  - 常规回归 `183/183`（涵盖 Step 1 与 Step 2 全部新增用例：安全与 COM 守卫、事件驱动选区/无白闪切页/方向面包屑、Row 2 零位移搜索与中文别名、自定义快捷键、`ClipboardPasteFileService` 原子落盘与 32 位 DIB Alpha 修复、`AppConfig` `IExtensibleDataObject` 向前兼容、`AdaptiveTabStripPanel` `OpenProgress=0.0` 零残影收口与预热宿主复用清理等）；
  - 5 套可离线/离屏运行的原生回归合计 `44/44`（`--external-selection-native` `6/6`、`--search-navigation-native` `12/12`、`--search-history-native` `15/15`、`--window-search-native` `5/5`、`--focus-navigation-native` `6/6`）；
  - 内置原生自检 `LeafTab.exe --self-test` 返回退出码 `0`、`## RESULT: PASS`（50 轮标签循环收尾 `GDI=217, USER=349, PrivateBytes=216.2 MB`，`NarrowWindowTabOverflow` 实测 `Inside=True`）；
  - 零白帧与高频开闭压测：连续快速打开 5 个新标签（3 槽全尺寸预热 + 2 次冷延迟隐藏挂载原子交接）10 ms 轮询 `blankFramesDetected = 0`；连点 `+` 同步耗时 `3.49–22.94 ms`、切页 `1.09–3.40 ms`、连点 `×` `1.83–5.91 ms`；
  - WPF STA 运行时绑定与动效冒烟（启用 `PresentationTraceSources.DataBindingSource` 与 `AnimationSource` Warning 级别）：实例化 `SettingsWindow`（全部 6 分页切换、物理胶囊开关与折叠面板）、`UpdateDialog` 与 `LiquidGlassContextMenuStyle` 展开动效，`0` 绑定警告、`0` 动效警告、`0` 运行时异常。
- 核心变更摘要：
  - **独立 Fluent 2 × 云雾玻璃设置窗与 `⋯` 菜单瘦身**：`Ctrl + ,` 打开 6 分页设置窗（`常规` / `系统集成` / `搜索` / `预览` / `快捷键` / `关于与更新`），含 4 层系统集成健康面板、可选保守兼容模式、默认新标签页位置与外部目录复用配置；
  - **Row 2 零位移搜索形态切换（Fusion 1 Search Morph）**：固定 `42 px` 高度原地切换类型单选胶囊与时间/大小下拉，支持 `Tab` / `Shift + Tab` / `Alt + 1~5` / `Alt + T` / 空框 `Backspace` 零点击键盘操作及中文别名（`今天` / `昨天` / `本周` / `本月` / `空`）；
  - **剪贴板粘贴为文件（默认 `Ctrl + Shift + S`）与自定义快捷键**：支持剪贴板 PNG/位图与纯文本零弹窗原子落盘并自动选中进入内联重命名；
  - **预览提速与 HTML 网页摘要卡**：12 项 LRU 缓存、70 ms 防抖让帧、120 ms 防闪白宽限期、16 KB 首屏快显与 `.html/.htm` `<title>` 摘要卡；
  - **事件驱动选区同步、零卡顿标签生命周期与液态玻璃动效精修**：`DShellFolderViewEvents` + `DirectUIHWND` `< 16 ms` 选区响应、全尺寸 3 槽空闲预热池 + 干净 `此电脑` 宿主零销毁回收、冷标签隐藏挂载与首帧导航就绪后零白闪原子交接、`SyncBrowserRect` 脏矩形短路、`0.0 px` 无残影平滑关闭（`90 ms` 淡出 + `160 ms` 收拢）、空闲分片 COM 释放、同目录面包屑复用、iOS 物理胶囊开关与共享冻结动效资源；
  - **安全与基建加固**：`PIPE_REJECT_REMOTE_CLIENTS`、`ExplorerBridge.cpp` `RtlGetVersion` + SEH 守卫、零依赖 `.NET 4.8` `ECDsaCng` 可选 `SHA256SUMS.txt.sig` 验签与 GitHub Actions x64 CI（`.github/workflows/ci.yml`）。
- 覆盖安装与已归档构建产物校验值（`artifacts/releases/v0.10.0/`）：
  - 实机干净静默覆盖安装至 `%LOCALAPPDATA%\Programs\LeafTab` 验证通过（退出码 `0`，`DisplayVersion = 0.10.0`，保留默认资源管理器接管、右键菜单与快捷方式，安装目录 `LeafTab.exe` SHA-256 与构建产物 100% 一致）；
  - `LeafTab-v0.10.0-Setup-x64.exe`：`619,008` 字节（`604.5 KiB`），SHA-256 `13f40fa5577c5b17f71c3e7f6694d6dd197e1d46944227cbd603fee3ea76c5b4`
  - 内嵌主程序 `LeafTab.exe`：`1,061,888` 字节（`1,037.0 KiB`，GZip 压缩后 `499,211` 字节），SHA-256 `833fc65ca866750e6a5b1e39ae9e9f227699b4a0a7f4a6e7e5c8f729892e8223`
- 范围边界：隔离测试桌面环境不支持跨桌面核验 `IShellWindows` 实时注册，因此 `--shell-selection-native` 仍需在真实交互桌面（`WinSta0\Default`）单独执行实机验证；本轮未在 Windows 10 或多屏混合 DPI 环境下做实机复测，安装包暂未进行 Authenticode 代码签名。

---

# LeafTab 0.9.0 发布验收（2026-12-10）

- 正式版本主程序、安装器与版本号常量统一为 `0.9.0`，重点新增软件内检查更新与保留设置的静默原地升级能力：
  - 接入 GitHub Releases 正式版检测（自动过滤 draft 与 prerelease；匿名 API 触发 403/429 限流时自动回退至网页 `/releases/latest` 重定向并按需读取 `RELEASE-NOTES.txt` 与 `SHA256SUMS.txt`）；
  - 窗口首次可见后延迟 8 秒静默检测（24 小时节流，可在更新窗口开关），状态栏毛玻璃胶囊与 `⋯` 菜单蓝点无打扰提示；
  - 新增液态玻璃风格更新窗口，下载全程强制 TLS 1.2+、受信任 GitHub HTTPS 域名白名单逐跳重定向校验、流式 SHA-256 核验、PE 头校验与重解析点防护；
  - 安装器 `LeafTab.Setup` 新增 `--wait-pid` / `/WAITPID=` 优雅等待参数，已注册安装目录升级自动保留默认资源管理器接管、右键菜单、书签与偏好设置并静默原地替换重启。
- 已归档构建产物及校验值（`artifacts/releases/v0.9.0/`）：
  - `LeafTab-v0.9.0-Setup-x64.exe`：`560,640` 字节（`547.5 KiB`），SHA-256 `9db73309502da164b87de11d3ed44e4bede7f97cd821aa1c5f529e5c900c0bac`
- 范围边界：沿用隔离测试桌面边界，跨桌面 `--shell-selection-native` 需在真实交互桌面（`WinSta0\Default`）实机验证；未覆盖 Windows 10 或多屏混合 DPI 实机复测；安装包未签名。

---

# LeafTab 0.8.0 发布验收（2026-12-09）

- 正式版本主程序、安装器、清单、诊断标题、版本号兜底与回归断言统一为 `0.8.0`。干净 `Release | x64` 构建 `0` 警告、`0` 错误（自动编译原生 x64 `LeafTabExplorerBridge.dll` 并嵌入 `LeafTab.exe`，并打包生成 `LeafTab-v0.8.0-Setup-x64.exe`）。
- 6 套安全离线/离屏回归套件合计 `203` passed / `0` failed：常规回归 `159/159`（含新增 8 项标签拖拽动画、首尾槽迟滞换位、预拆分/磁吸回吸、跨窗预占位合并、边缘半屏分屏、`Esc`/右键取消与液态玻璃嵌套子菜单专项测试）、`--external-selection-native` `6/6`、`--search-navigation-native` `12/12`、`--search-history-native` `15/15`、`--window-search-native` `5/5`、`--focus-navigation-native` `6/6`。
- 实机交互验收（Windows 11 x64）：
  - 同窗口标签动画重排（含第 0 槽与最末槽双向无缝互换）、邻居滑移让位与边缘自动滚轨验证通过；
  - 多标签 1A 混合预拆分悬浮缩略图预览与 `±18 DIP` 磁吸回吸、2A 单标签窗口直拖合窗、3A 跨窗 Z-Order 命中与实时预占位合并、4A 屏幕左右边缘半屏分屏、`Esc`/右键取消拖拽与右键「移动到其他窗口 / 合并所有窗口」验证通过。
- 构建产物及校验值：
  - `LeafTab-v0.8.0-Setup-x64.exe`：`529,408` 字节（`517.0 KiB`），SHA-256 `ad23a28da539e3068fdc43395bbcbd61f7e9b72d574169a46da1cd04bad5c521`
  - 内嵌主程序 `LeafTab.exe`：`814,080` 字节（`795.0 KiB`，GZip 压缩后 `410,812` 字节），SHA-256 `df67dd1c0338e9e0340b1e9c86f4c5d907c14efa461993bc29731a3d7e88f846`
  - 内嵌桥接模块 `LeafTabExplorerBridge.dll`：`198,656` 字节（`194.0 KiB`），SHA-256 `f083c2f14205db14cf1f58a4051193337c880061479ce132fde1faa987e608b6`
- 范围边界：隔离测试桌面环境下未直接运行跨桌面 `--shell-selection-native` 与额外启动 `LeafTab.exe --self-test`（避免影响当前用户桌面已运行的 LeafTab 实例）；本轮未在 Windows 10 或多屏混合 DPI 环境下做实机复测，安装包未签名。

---

# LeafTab 0.7.0 发布验收（2026-12-09）

- 正式版本主程序、安装器、清单、诊断标题、版本号兜底与回归断言统一为 `0.7.0`。干净 `Release | x64` 构建 `0` 警告、`0` 错误（自动编译原生 x64 `LeafTabExplorerBridge.dll` 并嵌入 `LeafTab.exe`）。
- 6 套回归套件合计 `195` passed / `0` failed：常规回归 `151/151`、`--external-selection-native` `6/6`、`--search-navigation-native` `12/12`、`--search-history-native` `15/15`、`--window-search-native` `5/5`、`--focus-navigation-native` `6/6`；内置原生自检 `LeafTab.exe --self-test` 返回 `RESULT: PASS`（退出码 `0`）。
- 实机端到端验证（Windows 11 25H2 Build 26200.9457）：
  - 微信 `/select`、WPS `/n,/e,/select`、直接目录 `explorer.exe "<目录>"` 均通过 `CLSID_ExplorerLauncher` 桥接 DLL 前置拦截，原生 `CabinetWClass` 窗口创建数为 `0`；
  - NGEN 预编译后完全冷启动（无后台进程 → 弹出前台）约 `505 ms`（优化前 `2,359 ms`），热驻留管道直达约 `5.7 ms`。
- 构建产物及校验值：
  - `LeafTab-v0.7.0-Setup-x64.exe`：`502,784` 字节（`491.0 KiB`），SHA-256 `e2e30572aa2bac05fb7dac4d522b1063efcfa95e7e50dc9fdc548c711e81f440`
  - 内嵌主程序 `LeafTab.exe`：`747,520` 字节（`730.0 KiB`，GZip 压缩后 `384,052` 字节），SHA-256 `8a5b0032ab49af2534d2054125e38ff051e6190ca15424204c5526b9fd111562`
  - 内嵌桥接模块 `LeafTabExplorerBridge.dll`：`198,656` 字节（`194.0 KiB`），SHA-256 `f083c2f14205db14cf1f58a4051193337c880061479ce132fde1faa987e608b6`
- 范围边界：隔离测试桌面环境下未直接运行跨桌面 `--shell-selection-native`（已通过常规回归与真实默认桌面 `IShellWindows` 句柄核验 `StandardOleMarshalObject` 注册与 `OnNavigate`）；本轮未在 Windows 10 或多屏混合 DPI 环境下做实机复测，安装包未签名。

---

# LeafTab 0.6.10 发布验收（2026-11-21）

- 正式版本主程序、安装器、清单、诊断标题与版本号兜底统一为 `0.6.10`。项目外隔离 `Release | x64` 构建 `0` 警告、`0` 错误。
- 6 套安全离线/离屏回归套件合计 `192` passed / `0` failed：常规回归 `148/148`、`--external-selection-native` `6/6`、`--search-navigation-native` `12/12`、`--search-history-native` `15/15`、`--window-search-native` `5/5`、`--focus-navigation-native` `6/6`。
- 构建产物及校验值：
  - `LeafTab-v0.6.10-Setup-x64.exe`：`391,680` 字节（`382.5 KiB`），SHA-256 `a612f8e5bc3111c94495bae272df2d37a92e09192afc93791a0ef3273e66fe0b`
  - 内嵌主程序 `LeafTab.exe`：`634,880` 字节（`620.0 KiB`，GZip 压缩后 `277,598` 字节），SHA-256 `45f34b42b92c8e349866738c1de87f9e0d1bdd0d70aadfad7861ddc34bdbafe5`
- 范围边界：当前构建与验证环境为提权会话，未运行 `--shell-selection-native` 与交互式前台焦点套件；本轮未在 Windows 10 或多屏混合 DPI 环境下做实机复测，安装包未签名。

---

# LeafTab 0.6.9 发布验收（2026-11-17）

- 正式版本主程序、安装器、界面及清单版本统一为 0.6.9。项目外 Release/x64 构建 0 警告、0 错误，115 项常规、46 项原生回归全部通过，内置自检 RESULT: PASS；功能代码此前的 7 项真实键盘输入验收通过。
- 正式产物验证目录：`D:\开发\LeafTab-release-20261117\verified-v0.6.9`；发布安装包：`artifacts/releases/v0.6.9/LeafTab-v0.6.9-Setup-x64.exe`，371200 字节。
- 安装包 SHA-256：`106f7181b5c746a4e2c64a46bc5f182b7da3bee11b71f4a11875f5faf5e93b35`。主程序 SHA-256：`a7415e2c0390aa72b54245f81f921fd5ae7cff8c04ec5295ea3e4c56d4f88cf4`。
- 本机从 v0.6.8 覆盖安装至 v0.6.9，安装器退出码 0；安装后的主程序与正式构建哈希相同，卸载项版本一致，默认接管和右键菜单健康检查通过。
- 保留书签、热驻留、标签恢复及预览宽度偏好；保留开始菜单快捷方式，不额外生成原先不存在的桌面快捷方式。升级前二进制与配置已备份，原 4 个标签及选中项目已恢复并核对。随后用户继续导航和调整界面，保留其最新状态。
- `artifacts/latest` 仅保留 v0.6.9 包及对应校验清单；旧文件另行保留。Windows 10、多屏混合 DPI 未在本轮实机复测；搜索性能取舍见 README。

---

# LeafTab 审查修复与回归（2026-11-17，发布前验证）

- 基线为 v0.6.8 `a52841b`。以下为发布前阶段记录，该阶段仅修改源码及测试，尚未安装或发布。
- 已修复首次后台唤醒覆盖标签、COM 中继退出和跨副本退出隔离、同名真实目录误识别、完整 COM 参数及多选路由、注册表默认动词恢复。
- 已修复搜索后端语义、虚拟目录筛选、单盘重复扫描、隐藏项跨窗口搜索刷新、搜索退出和 UNC 历史；普通名称及规范扩展名/文件类型条件保留 Everything 加速，不等价的完整本地查询使用原生扫描/缓存。
- 已修复快捷键与原生重命名、导航树焦点同步、重命名后的预览身份、预览还焦、地址解析/补全取消、预热导航旧回调、新建延迟操作错误目录；修复 EXIF 八种方向、Markdown 代码/链接、预览宽度恢复及菜单/书签/标签拖拽细节。
- 焦点先使用隔离窗口真实复现再修复。另实测菜单新建从搜索/预览进入命名、F2→Ctrl+L→点击列表往返、图片方向键切图且宽度不变。树切窗后返回文件列表宿主，没有回到搜索框；不声称恢复至原树节点。

最终命令：`scripts/verify.ps1 -OutputRoot D:\开发\LeafTab-fixes-20261117-verified -IncludeInteractive`，退出码 0。主程序、安装包及测试程序 Release/x64 构建 **0 警告、0 错误**。

| 验证 | 结果 |
| --- | --- |
| 常规回归 | 115 通过，0 失败 |
| 外部文件选择 | 6 通过，0 失败 |
| Shell 原生选择协议 | 9 通过，0 失败 |
| 搜索导航 | 12 通过，0 失败 |
| UNC 历史与取消 | 5 通过，0 失败 |
| 跨窗口搜索设置 | 5 通过，0 失败 |
| 焦点及导航竞态 | 6 通过，0 失败 |
| 首次后台唤醒及副窗口保存 | 3 通过，0 失败 |
| 独立真实键盘输入验收 | 7 通过，0 失败 |
| 内置原生自检 | RESULT: PASS |

- 完整构建与原生日志：`D:\开发\LeafTab-fixes-20261117-verified`。真实输入、修前/修后焦点日志：`D:\开发\LeafTab-fixes-20261117-focus`。Everything 实际 IPC 对照：`D:\开发\LeafTab-fixes-20261117-search\semantics-probe`。
- 自检旧的同名快捷方式断言已更新：启动器 CLSID 跳转此电脑；无关的同名路径保持原目标。内置自检中未取得前台的图片输入检查标为 Skipped，已通过独立真实输入验收覆盖，未把跳过当作实际按键通过。
- 原有源码 `bin/obj` 和过期 v0.6.6/v0.6.7 安装包已移至 `D:\开发\LeafTab-fixes-20261117-housekeeping` 留存；`artifacts/latest` 保留原发布的 v0.6.8 包及匹配哈希。未伪装为新的发布包，也未添加不存在的 CI 声明。
- 环境边界：本机 Windows 11 验证。Windows 10、多屏混合 DPI、真实安装升级/卸载及真实离线共享未实机重跑；安装器使用隔离进程/注册表沙盒，UNC 成功及取消使用可控解析并另验证离线地址超时。独立真实 Explorer 窗口转接脚本本轮未重跑，避免与正在使用的已安装接管实例竞争；选择协议、重定向逻辑和后台保护已纳入本轮回归。

---

# LeafTab 0.6.8 外部文件定位与系统接管验证（2026-11-16）

- 修复前复现：普通文件夹关联正常，但 `explorer.exe /select` 绕过关联打开原生窗口；`SHOpenFolderAndSelectItems` 打开 LeafTab 后未选中文件，约 20 秒返回 `E_ABORT`。
- 原生定位修复：通过 `IShellWindows.RegisterPending / Register / OnNavigate` 注册当前目录，补齐 `IWebBrowserApp` 与 `Document → IServiceProvider → IShellView` 协议，完成 Windows 的文件选择步骤。只读 COM 查询不主动激活窗口，失效关联立即拒绝并撤销。
- Explorer 转接：仅接管启用后新出现的、前台普通文件夹窗口；读取目录与选择，收到 LeafTab 导航和精确选择成功回执后，再复核源窗口状态并关闭。原有窗口、多标签窗口、隐藏/最小化窗口、系统虚拟目录与转接失败窗口保留。
- 多选及生命周期：IPC 保留最多 128 个选中项目；定位等待实际导航与文件就绪，用户交互、新请求及导航变更取消旧重试。关闭预热后仍可保留默认接管监听；“彻底退出”结束监听。
- 统一 Release/x64 构建 **0 警告、0 错误**；常规回归 **90 通过、0 失败**；外部选择原生回归 **6/6**，Shell 选择协议 **9/9**，搜索导航原生回归 **12/12**。
- Explorer 窗口真实回归 **5/5**：启动前窗口排除、失败保留、成功关闭、回调期间改选保留、禁用后不转接。早期后台启动未取得前台的用例如实记录为失败，最终完整通过日志另存，没有把跳过当作成功。
- 本机 Windows 11 build 26200 安装升级成功，安装后主程序与候选包内主程序哈希一致；书签、预热与会话恢复偏好核对未变。
- 实际入口：完全退出主进程后，64 位外部 API 冷启动并选中两个文件和一个文件夹（约 2.05 秒）；32 位调用方可定位到 64 位 LeafTab，实际选择与期望路径一致；最小化后同目录 API 调用恢复窗口并选中；直接 Explorer `/select` 最终转入 LeafTab，目标文件选中且原窗关闭。
- 浏览器实际验收：用户点击 Edge 下载记录的“在文件夹中显示”，LeafTab 打开下载目录，截图确认测试文件高亮，状态栏显示选中 1 个项目。未代操作微信客户端的具体文件按钮；其相关底层 Shell API 与 Explorer 命令入口已覆盖。
- 验证日志归档：`artifacts/verification/v0.6.8-shell-20261116`；独立构建副本另存于项目外。`scripts/ShellEntryProbe.cs` 支持编译 x86/x64 调用探针，测试程序 `--inspect-shell-selection` 只读核对指定目录的真实选择，不改变前台。
- 边界：直接启动 Explorer 的转接可能短暂显示原窗；完全退出 LeafTab 后无法监听绕过文件夹关联的原生请求。Windows 10、混合 DPI 多屏及所有第三方客户端版本未实机遍历。

---

# LeafTab 0.6.7 图片方向键与焦点同步修复验证（2026-11-16）

- 根因：WPF 逻辑焦点仍可能指向搜索框，原生列表鼠标焦点没有同步回 WPF；仅在窗口 `ThreadPreprocessMessage` 转发箭头时，WPF 可能已经将其解释为方向焦点导航并标记已处理。
- 修复：原生宿主记住逻辑焦点但不保留 WPF 键盘焦点；实现 `TabIntoCore` 和受前台/真实原生焦点约束的 `TranslateAcceleratorCore`，将箭头交给当前原生树、列表或重命名编辑框。原生鼠标焦点同步后恢复原有 HWND；明确点击预览非文本内容时立即归还列表焦点，真正的输入框编辑不被抢走。
- 真实前台验收使用两张 640×420 的红/蓝图片，实际鼠标点击与键盘输入通过 Windows 交互工具执行；只读记录器同时确认 `ownsForeground=True`、选中文件、预览标题及 `ActualWidth`。未使用程序选择第二张图片来代替方向键验收。
- 已通过：搜索框焦点 → 点击文件 → 左右切图；搜索框焦点 → 点击右侧预览 → 方向键切图；拖动分隔条后继续左右切图；详情视图 Up/Down；切出/切回窗口后切图；地址栏与搜索框内方向键编辑；F2 → Left → Esc 取消重命名后继续切图。
- 预览栏实际宽度：默认 **340.00**，手动拖宽后 **420.00**；方向键切图未改变对应宽度。图片实际内容与预览标题同步红/蓝切换。
- 最终 Release/x64 构建：**0 警告、0 错误**；常规回归 **73 通过、0 失败**；搜索导航原生回归 **12 通过、0 失败**。最终构建在 API 消息传参修正后再次复核了前台图片切换与分隔条场景。
- 日志：`artifacts/verification/v0.6.7-focus-20261116/interactive-focus-v3.log` 保存完整交互矩阵；`interactive-focus-final.log` 保存最终构建复核；`regression-final.log`、`search-native-final.log` 与 `tested-artifacts.json` 保存回归及交付校验。
- 安装包：`LeafTab-v0.6.7-Setup-x64.exe`，**344,064 字节**，SHA-256 `A18DABE15F8AD982766706C99075D5498C581BCBF14C75AFC58D48C5BBF78D64`。
- 主程序：版本 **0.6.7.0**，**542,208 字节**，SHA-256 `FD9FEE5F530D9D946506490188BC3B25CD4FF5B036C95EB429C2B6FC44CDCB69`。
- 本轮未重跑完整综合前台自检，使用了针对本问题的真实交互验收与现有回归；Windows 10、混合 DPI 多屏未专项验证。

---

# LeafTab 0.6.6 搜索导航与预览焦点修复验证（2026-11-16）

## 发布状态与修复范围

- GitHub 已发布 [v0.6.6](https://github.com/Fahaxiki123/LeafTab/releases/tag/v0.6.6)，版本标签对应 `e8c028b29eaebafe22dadf823e396eb63fdfbcfe`。
- 搜索时保留普通目录的原生左侧导航树，搜索结果仅覆盖右侧文件列表；隐藏被覆盖的源列表，防止键盘或无障碍操作到背后的内容。目录导航完成时统一退出搜索，结果文件夹默认打开转交主浏览器，覆盖层跟随原生布局变化。
- 预览分隔条及外层滚动容器不再捕获键盘焦点；预览相关交互后恢复文件列表焦点，并刷新方向键引起的选择变化。
- Markdown 连续普通文本与硬换行合并为少量 WPF `Run`，仍保留 AST 预算、样式边界、截断范围和提示。性能测试将控件预热和测试自身的节点遍历移出计时，保留 450 ms 阈值。

## 发布产物复核

- 本轮使用 `v0.6.6` 标签源码构建测试程序，加载实际已安装的发布版 `LeafTab.exe` 和 GitHub 对应安装包执行回归，而非只验证重新构建的主程序。
- 常规回归：**73 项通过、0 失败**。密集硬换行 Markdown 构建与布局 **60 ms**、WPF Inline 节点 **2**，语义测试覆盖硬换行、粗体/链接边界与截断提示。
- 搜索导航原生回归：**12 项通过、0 失败**，包含真实原生导航树选择与导航完成回调、搜索视图无导航树、覆盖层几何/缩放/原生布局变化、重复搜索、退出搜索、结果默认打开回调及后台测试不抢前台。
- Release/x64 构建通过，0 警告、0 错误。
- 本轮审计记录位于 `D:\临时\LeafTab-v0.6.6-published-audit-20261116`。此前候选包的 70 通过/1 性能失败及旧哈希已被本节发布版复核结果取代。

## 安装包与本机状态

- 安装包 `LeafTab-v0.6.6-Setup-x64.exe`：**341,504 字节**，SHA-256 `6B6828608353F9E8B64AB901E521EE87B732E2B69FC7F128BB80921C41A4CD2A`；与 GitHub Release 资产 digest 一致。
- 本机 `%LOCALAPPDATA%\Programs\LeafTab\LeafTab.exe`：版本 **0.6.6.0**，**535,552 字节**，SHA-256 `8927C84D10D8FBD7B6E4C82E91137949D9312FED4457AC8CD29202E5B510F77C`，已运行。

## 验证边界与自检记录修正

- 无前台权限时，原生自检通过程序选择第二张图片来验证选择与预览同步。这不能证明前台鼠标焦点恢复或真实方向键切图。
- 原自检在该分支把点击和方向键结果直接记为 `True`，已在后续源码中改为 `Skipped`；只有测试窗口拥有前台时才执行并判定相应操作。此修正仅涉及自检与记录，已发布的 v0.6.6 安装包及版本标签保持原样。
- 本轮未重新执行前台交互自检，也未验证 Windows 10 实机、混合 DPI 多屏。结果文件夹测试调用默认打开回调，并非物理双击；同目标导航测试不等同于重复点击当前选中的树节点。

---

# LeafTab 0.6.5 资源管理器快捷入口回归修复验证（2026-11-15）

- 根因：0.6.4 将 `SetNoShowUI(true)` 与 `SW_HIDE` 一并视为丢弃打开命令的条件。真实任务栏 `File Explorer.lnk` 调用已进入 `Execute`，却记录 `shell-open-suppressed-silent` 后返回成功，导致窗口未打开。
- 修复：`SetNoShowUI` 继续保存并传给原生系统组件，但不再阻断正常文件夹打开；仅保留显式 `SW_HIDE` 的隐藏处理。后台 COM 启动隔离、空闲退出守卫、焦点保护、IPC 权限与系统关联配置保持现有逻辑。
- 回归验证：新增与修正的两项用例先在旧实现上失败；修复后 **71 项全部通过**。覆盖普通/新窗口打开、提示开关、显式隐藏、资源管理器启动 CLSID，以及已有的 COM 生命周期与焦点保护。
- 隔离 `Release|x64` 构建 **0 警告、0 错误**，原生自检 `RESULT: PASS`；最小化/后台输入焦点保持和主动打开恢复窗口断言均通过。
- 本机安装器升级退出码为 0，安装后主程序版本为 `0.6.5.0` 且 SHA-256 与验证构建一致。通过 Windows Shell 调用任务栏使用的原始 `File Explorer.lnk`，成功打开「此电脑」并记录 `shell-open-request-no-error-ui`；普通文件夹 `.lnk` 同样打开正确目录。用户随后实际点击任务栏按钮确认恢复正常。COM 探测保持隐藏并空闲退出，主窗口继续运行；书签、驻留和会话恢复偏好核对未变。
- 安装包 `artifacts/latest/LeafTab-v0.6.5-Setup-x64.exe`：338,432 字节，SHA-256 `400E5C42793291F46695D16AC86C1D94184425BFD99508552A41F128092D3F42`。主程序 SHA-256 `B04CE4D1B6DB435B63BC4E5F0094A3191BBEB14C0E941C0FF6657B647F76E520`。
- 构建、失败复现、回归、原生自检与安装后快捷方式日志位于 `artifacts/verification/v0.6.5-20261115`；旧发布包与本机安装/配置备份一并保留在该目录。
- 本轮未专项复测 Windows 10、混合 DPI 多屏及完整 UAC 权限组合；未通过自动化按键实测 Win+E。

---

# LeafTab 0.6.4 后台激活与焦点修复验证（2026-11-15）

- 修复前隔离复现：空目标 `--com-server` 经 IPC 解码后变为普通启动请求，最小化窗口恢复并新增标签；`SetNoShowUI(true)` 仍路由前台打开；延迟 `FocusNativeView` 会清除另一个 WPF 文本框的输入焦点。运行中安装版的命令行为 `--com-server -Embedding`，父进程为 `DcomLaunch`。
- 修复与复核收尾：
  1. **基础设施启动静默隔离与冷启动空闲退出保护**（`App.xaml.cs` / `SingleInstanceService.cs`）：`--com-server` / `-Embedding` / `--background` 保持隐藏启动，不再编码为 `ACTIVATE_NEW_TAB`；存在主实例时注册隐藏 COM 转发服务，仅转发实际 `Execute` 请求；补充 `_hasHandledExternalOpen` 与 `ShouldExitOnComIdle` 守卫，并将主实例空闲计时器置于 `EnsureHandle` 早期缓冲请求消费之后启动，确保任何存在可见窗口或已处理过实际打开请求（含后续进入后台热驻留）的主实例绝不被 30 秒空闲计时器误关。
  2. **跨完整性命名管道转发与本地回退**（`NativeMethods.cs` / `SingleInstanceService.cs` / `App.xaml.cs`）：命名管道服务端在仅授权当前用户 SID 的 DACL 基础上附加 `S:(ML;;NW;;;ME)` Medium 完整性标签，进程路径校验改用 `PROCESS_QUERY_LIMITED_INFORMATION`（`QueryFullProcessImageNameW`），并在隐藏 COM 转发超时/失败时自动降级本地打开窗口，避免标准 UAC 下普通权限 `explorer.exe` 向提权主实例转发失败导致打开文件夹无响应。
  3. **静默 Shell 请求拦截、原生焦点守卫与最小前台授权**（`ExplorerVerbComServer.cs` / `ExplorerBrowserHost.cs` / `MainWindow.xaml.cs` / `MainWindow.AddressAndSearch.cs`）：尊重 `SetNoShowUI(true)` 与 `SW_HIDE`；原生焦点操作统一核对可见性、非最小化、窗口激活与全局前台 HWND；IPC 仅对实际接收进程 PID 授予前台唤醒权限。
- `scripts/verify.ps1` 项目外副本隔离 `Release|x64` 构建 **0 警告、0 错误**，**70 项回归测试全部通过**（`RESULT: 70 passed, 0 failed`，含冷启动/热驻留 COM 空闲退出守卫、Medium 完整性标签命名管道真实连接与进程路径校验）。
- 原生 `--self-test` 全部断言通过（`## RESULT: PASS`）：
  - `[冷启动首屏资源基准]`（1 标签 `此电脑`、零前序操作）：`WorkingSet=158.9 MB`，`PrivateBytes=100.4 MB`，`GDI=137`，`USER=132`。
  - 后台焦点保护断言：`MinimizedWindowPreservesTypingFocus`（`TypingReady=True, Preserved=True, NoAddedTabs=True`）、`InactiveWindowPreservesTypingFocus`（`Preserved=True`）、`ExplicitOpenStillRestoresWindow`（`Restored=True`）。
  - `NativeSelectAll1000`：1,000 个测试文件全选通过（本次记录耗时 **426 ms**，测试目录已清理）；`NarrowWindowTabOverflow` 通过（72.0 DIP）。
- 当前交付主程序 `LeafTab.exe`（525,824 字节 / 513.5 KB）SHA-256：`D94A29D02E0086B3FC61B14C8A9FA0ED71A158622E5FED881F8B36A52CCEA626`。
- 当前安装包 `LeafTab-v0.6.4-Setup-x64.exe`（338,432 字节 / 330.5 KB）SHA-256：`73720B8DF7E9A2CDF218EBA3E46108EE95DD1DFABCAC68142340904C19BF153B`，已同步至 `artifacts/latest`，原始验证日志归档于 `artifacts/verification/v0.6.4-20261115`。
- 已静默更新本机 `%LOCALAPPDATA%\Programs\LeafTab` 至最终 `0.6.4` 构建并后台启动，保留用户原有配置、系统接管与开始菜单快捷方式，未新增桌面快捷方式；审查临时目录 `LeafTab-Review` 已彻底清理。

尚未执行：Windows 10 实机、混合 DPI 多屏及断网共享/移动盘热插拔专项实测。

---

# LeafTab 0.6.3 搜索完善、预览复杂度限制与复审边界收尾验证（2026-11-15）

- 围绕四轮审查建议与高 ROI 体验优化收敛至 **`v0.6.3`**，含复审 5 项组合边界修复，全部改动已落地并完成项目外隔离构建与回归验证：
  1. **内存搜索缓存文件级新鲜度复核与隐藏子目录可见性跟踪**（`FastFileSearchService.cs`）：在目录修改时间快照与 30 秒绝对 TTL 基础上，对缓存命中的候选条目在交付前通过 `GetFileAttributesExW` 实时复核文件属性、字节大小、修改时间及作用域内上级目录隐藏状态；同时记录首次扫描跳过的隐藏子目录快照（`WasHidden=true`），当隐藏文件夹被取消隐藏但父目录时间戳未变时立即触发缓存失效重新扫描（仍保持隐藏的子目录内部写入如 `.git` 不触发误失效）。
  2. **原生搜索筛选语法、子句级 `|` 或运算与 Everything 正则路径语义**（`FastFileSearchService.QueryParser.cs` / `FastFileSearchService.cs`）：原生扫描与缓存完整支持 `ext:`、`size:`、`dm:`/`date:`、`type:`/`kind:`、`folder:`/`dir:`、`file:`、`path:`、`regex:`/`path:regex:` 及完整子句级 `|` 或运算（如 `size:>4kb | ext:txt`、`ext:txt | size:>4kb`、`folder:sub | size:>4kb`，兼容紧凑与空格分隔写法并保护正则内部 `|` 分支）；修复带反斜杠转义正则（如 `regex:^report_\d+\.txt$`）在递归子目录误按相对路径匹配导致 `^` 锚点失效的问题，默认匹配文件名并支持显式 `path:regex:`；未运行 Everything 输入 `content:` 等仅索引语法时输出明确中文提示。
  3. **搜索结果视图闭环能力**（`ShellComInterfaces.cs` / `ExplorerBrowserHost.cs` / `ExplorerBrowserHost.Search.cs` / `MainWindow.AddressAndSearch.cs`）：搜索详细信息视图通过 `IColumnManager` 自动注入「所在文件夹」（`System.ItemFolderPathDisplay`）列并开放排序菜单项；状态栏新增「继续加载更多」渐进扩容按钮（`400 -> 1,200 -> 3,600 -> 10,000`）；命令栏、`Ctrl + Enter` 与 `⋯` 菜单新增「打开所在位置」，在新标签页（或复用已有标签页）打开父目录并等待原生视图枚举完成后精确高亮选中目标文件（严格校验 `S_OK` 与 `SVGIO_SELECTION > 0`）。
  4. **Markdown 预览严格内联节点预算与后台预解析**（`FilePreviewService.cs` / `FilePreviewService.Markdown.cs` / `MainWindow.Preview.cs`）：将 Markdown 语法块解析移至后台线程，限制单文档块节点数（`320`）、表格总行数（`120`）、表格单元格总数（`800`）、单段行数（`1,200`）与总内联节点数（`2,400`，严格计入 `LineBreak` 硬换行、文本与嵌套内联节点，合并普通软换行）；命中 3,500 行超密表格或 20,000 行带换行标记文本时自动切换为零卡顿源码预览，且用户手动点击「渲染」时在 AST 与 WPF 物化双阶段严格截断于 `2,400` 内联节点上限内，杜绝 UI 布局卡顿。
  5. **多窗口统一会话恢复、偏好记忆、无障碍与后台静默诊断**（`AppConfig.cs` / `AppConfigStore.cs` / `MainWindow.xaml` / `MainWindow.xaml.cs` / `App.xaml.cs`）：持久化保存预览侧栏宽度 `PreviewPaneWidthDip` 及可选「启动时恢复上次打开的标签页」（`RestorePreviousTabs`，默认关闭）；在「彻底退出」与系统注销关闭全部窗口前通过 `SaveUnifiedSessionBeforeExit` 一次性聚合保存所有打开窗口的完整标签列表并跳过逐窗口关闭覆写，解决多窗口退出仅恢复最后一个窗口标签的问题；为工具栏纯图标按钮补齐 `AutomationProperties.Name`；统一挂载全局未处理异常写入 `DiagnosticLog`，在无可见窗口的后台热驻留态静默记录异常并重置预热宿主。
- `scripts/verify.ps1` 项目外副本隔离构建与测试完整通过（源码目录无 `bin/obj`）：.NET SDK `Release|x64` 构建 **0 警告、0 错误**。
- **64 个独立回归用例全部通过**（`RESULT: 64 passed, 0 failed`），在 59 项基础上新增 5 组复审组合边界回归：多窗口「彻底退出」统一保存全部窗口标签会话、子句级 `|` 任意顺序组合 `size:`/`ext:`/`folder:`/`regex:`（冷扫与缓存一致）、带 `\d`/`\.` 转义的 `regex:` 递归子目录匹配与 `path:regex:` 语义、隐藏子目录取消隐藏后缓存自动失效、80 KB 两万行硬换行 Markdown 手动点击「渲染」严格截断内联节点数（`<= 2402`）与隔离控件布局耗时保护。
- 原生 `--self-test` 全部断言通过（`## RESULT: PASS`）：
  - `[冷启动首屏资源基准]`（1 标签 `此电脑`、零前序操作）：`WorkingSet=158.8 MB`，`PrivateBytes=100.6 MB`，`GDI=143`，`USER=139`。
  - `AsyncSearch '*.cs'`：`MatchedCount=55`，`Backend=NativeFastScan`，`BackendMs=186ms`，`FolderPathColVisible=True`，`ExitedCleanly=True`。
  - `SearchLoadMoreAndOpenLocation`：`LoadMoreOk=True`（超 400 项渐进加载扩容），`OpenItemLocationOk=True`（定位父目录并精确选中目标文件），`ToolbarA11yOk=True`。
  - `ThisPcAsyncSearch 'C:'`：`MatchedCount=1`，`EnteredSearchMode=True`，`Exited=True`；`NativeSelectAll1000`：1,000 个测试文件全选通过（本次记录耗时 **411 ms**，测试目录已清理）。
- 当前交付主程序 `LeafTab.exe`（516,608 字节 / 504.5 KB）SHA-256：`7FC7416C49FAF37D713B7CED2CC8E2F20A99725076AC6B8E5679BCD603508540`。
- 当前安装包 `LeafTab-v0.6.3-Setup-x64.exe`（334,336 字节 / 326.5 KB）SHA-256：`3755C62FEA6AE1BECB7B421798A9A6FA456CBF5D270D2233CA5E8EE22B15733C`，已同步至 `artifacts/latest`，原始验证日志归档于 `artifacts/verification/v0.6.3-20261115`。

尚未执行：Windows 10 实机、多显示器混合 DPI 实测、非沙盒环境下的真实用户默认关联安装/升级/卸载、断网共享/移动盘热插拔实测、代码签名及 GitHub Actions 云端运行记录。

---

# LeafTab 0.6.2 审查修复与边界回归收尾验证（2026-11-14）

- 两轮代码审查发现的 **11 项问题（首轮 6 项 + 二轮补充复现 2 项 P1、3 项 P2）** 及模块职责拆分、CI 配置均已落地并完成隔离验证：
  1. **搜索完整性与缓存一致性**（`FastFileSearchService.cs` / `EverythingIpcClient.cs`）：修复高密度目录同轮多批次覆盖丢结果问题；补齐 Everything IPC `offset` 连续翻页与截断提示；改用单次 `GetFileAttributesExW` 捕获前置目录时间戳，将缓存目录跟踪上限扩展至 `2048` 个子目录，并在超限或元数据不可读时自动放弃写入缓存（杜绝部分跟踪导致的新增文件漏报），同时以 `CreatedUtc` 严格限制 30 秒绝对有效期；协调 `EverythingIpcClient` 首次并发查询的惰性后台窗口/消息泵初始化，确保高并发冷启动仅创建唯一 `HWND_MESSAGE` 窗口且 `Dispose` 后零句柄/线程残留。
  2. **预览侧栏线程边界、大图保护与刷新同步**（`FilePreviewService.cs` / `PidlManager.cs` / `MainWindow.AddressAndSearch.cs`）：图标与类型名称统一移至后台线程提取，UNC 远程路径直接使用文件属性提取避免网络阻塞；图片预览前置采用 `BitmapCacheOption.None` 探测尺寸，限制单图总像素上限 `67.1 MP`（超限回退信息卡）及超长图解码高度 `1600 px`；工具栏刷新按钮与 `F5` 共用 `RefreshActiveTab`，同步清空 `_lastPreviewSelectionKey` 并重拉当前选中文件的预览内容。
  3. **安装器事务级回滚保护**（`SetupEngine.cs` / `ShellAssociationRecovery.cs`）：安装前完整快照受管关联子树、容器键默认值与备份槽位，解决跨目录安装（`A -> B`）中途失败丢失原安装目录 `A` 系统关联与备份的问题；将临时释放文件与 `.previous` 备份严格绑定当前事务 ID，杜绝尚未替换主程序即失败时误用历史遗留 `.previous` 覆盖当前程序。
  4. **核心大文件拆分、冷启动基准与本地验收**：按职责拆分 `MainWindow`（窗口生命周期 / 地址与搜索 / 预览侧栏）、`ExplorerBrowserHost`（原生宿主 / 搜索控制器）与 `FilePreviewService`（加载服务 / Markdown 渲染器）；`--self-test` 新增零操作前 1 标签冷启动纯净资源基准；提供 `scripts/verify.ps1` 本地隔离验证脚本；仓库当前未配置 GitHub Actions CI。
- `scripts/verify.ps1` 项目外副本隔离构建与测试完整通过（源码树无 `bin/obj`）：.NET SDK `Release|x64` 构建 **0 警告、0 错误**。
- **54 个独立回归用例全部通过**（`RESULT: 54 passed, 0 failed`），新增覆盖：高密度目录全批次交付、Everything 过滤后连续翻页、超 64 子目录（100 子目录）新增文件自动失效与超限放弃缓存、12 路并发冷启动 Everything IPC 唯一窗口与零泄漏销毁、后台图标与 UNC 防阻塞、超长图限高与亿级像素炸弹拦截、安装事务故障注入回滚、跨目录 `A -> B` 失败保留 `A` 关联与备份、遗留 `.previous` 防误覆写、工具栏刷新与 `F5` 预览缓存同步。
- 原生 `--self-test` 全部断言通过（`## RESULT: PASS`）：
  - `[冷启动首屏资源基准]`（1 标签 `此电脑`、零前序操作）：`WorkingSet=158.9 MB`，`PrivateBytes=100.8 MB`，`GDI=143`，`USER=139`。
  - `ToolbarRefreshUpdatesPreviewPane`：选中文件外部修改后点击工具栏刷新按钮，`InitialLoaded=True`，`UpdatedAfterToolbarClick=True`。
  - `PreviewPaneToggleSameFolder`：`Kind='Markdown'`，`SHELLDLL_DefView` 宽度 `1250 -> 819 -> 1250` 像素，`KeptSelection=True`。
  - `NativeSelectAll1000`：1,000 个测试文件全选通过（本次记录耗时 **314 ms**，测试目录已清理）；`NarrowWindowTabOverflow` 通过（72.0 DIP）。
- 当前交付主程序 `LeafTab.exe`（452,608 字节 / 442.0 KB）SHA-256：`BFDAA8C9E8F0443C941E211929F463F7659780BAB02339706F3D87FE2A6EDBD0`。
- 当前安装包 `LeafTab-v0.6.2-Setup-x64.exe`（312,832 字节 / 305.5 KB）SHA-256：`FE46BA82EA140A47F38DDEA0BE255F2C3FB2517CE8827CB2D2020378E3569F7E`，已同步至 `artifacts/latest`，原始验证日志归档于 `artifacts/verification/audit-fixes-20261114`。

尚未执行：Windows 10 实机、多显示器混合 DPI 实测、非沙盒环境下的真实用户默认关联安装/升级/卸载、代码签名及 GitHub Actions 云端运行记录。

---

# LeafTab 0.6.2 交互细节、内置预览侧栏与安装包精简验证（2026-11-14）

- 四项改进及内置预览方案全部落地并验证：
  1. 顶部 `预览` 按钮改为控制 LeafTab 内置轻量 WPF 预览侧栏（支持可拖动分割线与状态持久化）：自动渲染 `.md`/`.markdown` 富文档并支持 `渲染`/`源码` 切换；以无锁方式读取 `UTF-8`/`ANSI(GBK)` 文本、代码与配置（上限 96 KB）；安全解码常见图片展示缩略图与分辨率（上限 32 MB）；其余文件夹、驱动器与二进制文件展示图标、类型与大小卡片及 `用默认程序打开` 入口；同时明确关闭底部无第三方的 Shell 原生 `EP_PreviewPane`。
  2. 点击面包屑地址栏空白区由 `BreadcrumbContainerGrid` 统一截获（`BreadcrumbScrollViewer` 设为 `Focusable="False"` 并过滤 `ButtonBase` 子控件），立即进入编辑态、同步 Win32/WPF 焦点并全选完整路径；点击文件区时自动退出地址编辑态。
  3. 主窗口与任务栏标题对齐 Windows 原生资源管理器（仅显示当前文件夹名称，移除末尾 ` - LeafTab` 后缀）。
  4. 精简分发形态为单一图形化一键安装包 `LeafTab-v0.6.2-Setup-x64.exe`（移除独立单文件绿色便携版发布物），并更新默认资源管理器提示语，明确卸载时自动恢复系统默认。
- `scripts/verify.ps1` 与安装包构建完整通过（于临时目录 `LeafTab-v062-preview-*` 隔离编译运行后已清理，源码目录无 `bin/obj`）：.NET SDK Release/x64 构建 **0 警告、0 错误**。
- **40 个独立回归用例全部通过**（`RESULT: 40 passed, 0 failed`），包括默认接管提示语、版本一致性、面包屑空白点击命中过滤，以及 4 项内置文件预览侧栏测试（Markdown 无锁富文本渲染、96 KB `UTF-8`/`ANSI(GBK)` 截断解码、PNG 尺寸无锁读取、二进制信息卡回退）。
- 原生 `--self-test` 全部断言通过（`## RESULT: PASS`）：
  - `[此电脑]`：`WindowTitle='此电脑'`。
  - `WindowTitleMatchesFolderOnly`：窗口标题与标签标题完全一致且无 ` - LeafTab` 后缀。
  - `AddressBarBlankClickSelectsAll`：`Handled=True`，`AddressTextBox.SelectedText` 与当前完整路径一致。
  - `PreviewPaneToggleSameFolder`：在当前目录选中 `README.md` 打开预览后，`Kind='Markdown'`，`SHELLDLL_DefView` 宽度由 `1250` 收缩至 `819` 像素，关预览后恢复 `1250` 像素，且保持选中状态（`KeptSelection=True`）。
  - `NativeSelectAll1000`：1,000 个测试文件全选通过（记录耗时 **255 ms**，仅代表本次本机运行）；`NarrowWindowTabOverflow` 通过（72.0 DIP，裁剪开启）。
- 当前安装包 `LeafTab-v0.6.2-Setup-x64.exe`（274,432 字节 / 268.0 KB）SHA-256：`10BE21468E32DAF5E90516DBBB77DC69823AC422C1B6E909B3630D2564773554`，位于 `artifacts/latest`。

---

# LeafTab 0.6.1 验收收尾验证（2026-11-14）

- 对照 Gemini 提出的 6 项问题核实并修复：安装接管遗漏便携实例、标签展开时新建按钮跳位、菜单勾选未区分程序路径、右键菜单异常阻断默认关联自愈、注销关联未退出后台实例、标签下拉图标及自检临时目录残留。
- 安装接管请求当前会话内各 LeafTab 副本正常退出，分别调用各副本自身的 `--quit`，兼容旧版命名方式；未勾选默认接管时仍只处理目标安装路径。未增加强杀。
- `--unregister-shell` 恢复成功后发送退出请求，先查询命名管道接收进程并核对完整路径，保留其他安装副本。
- `scripts/verify.ps1` 完整通过；.NET SDK Release/x64 构建 **0 警告、0 错误**，主程序和安装器均成功生成。
- **33 个独立回归用例全部通过**，新增 6 个用例覆盖路径归属和取消勾选、改动命令保护、自愈分支独立性、标签展开进度与窄宽往返布局、真实管道接收进程路径校验、隔离进程的安装接管退出。
- 原生自检全部断言通过：1,000 个文件全选，记录耗时 **380 ms**；本次临时目录已清理；30 个额外标签溢出时末尾激活标签完整可见，最小宽度 72 DIP。
- 隔离窗口界面检查通过：单标签隐藏下拉按钮、双标签显示矢量箭头、标签列表与当前选中项正常、关闭到单标签后再次隐藏。验证窗口已退出。
- 当前交付主程序 SHA-256：`D7A6FF3C3C4914968988F1AA46D030D1462A6EF0C692278E1D66C2848214CA30`。
- 当前安装包 SHA-256：`B7E29C157D4683AA5CD066881DF36293497DBA28AF07BAB0D9FCCB4E24BD897C`。
- 本轮日志位于 `artifacts/verification/review-fixes-20261114`；更新后的可分发文件位于 `artifacts/latest`，更新前交付文件保留在本轮证据目录的 `previous-package`。

本轮关联测试使用注册表沙盒；安装器退出测试使用独立模拟进程，没有执行真实默认关联的安装/升级/卸载或旧版 COM 接管实测。当前运行的安装版保留原样；本轮未重跑 Visual Studio MSBuild 和 Windows 10 实机测试。

---

# LeafTab 0.6.1 首轮修复验证（2026-11-14，收尾补丁前记录）

- 本机：Windows 11 x64，系统构建 10.0.28000.0，.NET Framework 4.8。
- `scripts/verify.ps1` 在项目外复制源码、构建并执行测试；源码目录没有构建输出。
- .NET SDK `dotnet build` 与 Visual Studio MSBuild 的 Release/x64 构建均成功。最终构建为 0 警告、0 错误。
- **27 个独立回归用例全部通过**：关联归属与旧副本保护、缺失主程序恢复、改动过的命令和 COM 服务保护、升级选项、迁移冲突和备份、多窗口书签同步、补全、标签最小宽度、IPC/PIDL/ACL/超时、安装辅助进程错误与超时、释放内容与本次构建哈希一致、替换失败保留旧 EXE。
- 原生 `--self-test` 全部断言通过，补齐导航、面包屑、历史、搜索、恢复标签断言，并增加了原生全选与窄窗口标签边界检查。
- 本次原生全选测试：1,000 个测试文件全部选中，记录耗时 **82 ms**；仅代表本机该次运行，不承诺其他设备相同耗时。
- 窄窗口原生检查：额外打开 30 个标签，激活末尾标签后仍完整位于滚动视口内，标签宽度 72 DIP，裁剪开启。
- 人工界面验收：隔离窗口 20 标签、窄窗列表切换与自动滚入视图、最大化后 Alt+Space 与标题栏右键菜单定位通过。验证窗口已关闭，原安装版保留运行。
- .NET SDK 与 Visual Studio 构建得到的主程序 SHA-256 一致：`0D2FD2847F98B8432C53107910BE153598A82B6090FD1AB33C4870490C924E6E`。
- 验证原始记录保存在本次交付的 `artifacts/verification`；可分发文件与校验值在 `artifacts/latest`。

尚未执行：Windows 10 实机、多台显示器不同 DPI 同时使用、真实默认文件夹关联的安装/升级/卸载、长时间 COM 资源压力测试。关联变更仅在注册表沙盒中验证；短时资源数据不作为“完全无泄漏”的结论。

---

以下保留 0.6.0 的历史验证记录，供对照。

# LeafTab Stage 1-3 + Liquid Glass (v0.6.0) Automated Diagnostic Telemetry
- Timestamp: 2026-11-13 18:30:22
- OSVersion: Microsoft Windows NT 10.0.26200.0 (64BitOS=True, 64BitProc=True)
- CLR Version: 4.0.30319.42000
- Executable: D:\LeafTab\src\LeafTab\bin\x64\Release\net48\LeafTab.exe (321.5 KB)
- ResolvedProjectDir: D:\LeafTab

## 1. Folder & Namespace Navigation Checks
- [此电脑] Title='此电脑', ItemCount=3, Items=[WPS云盘, 系统 (C:), 新加卷 (D:)]
  - [此电脑 GroupHeader '设备和驱动器'] DoubleClick -> IgnoredOrAmbiguous (Leaf='UIProperty')
  - [此电脑 Item 'WPS云盘'] MiddleClick -> HitItem (3.01ms), Resolved=True ('D:\WPS\WPS Cloud\WPSDrive\603841493\WPS云盘')
  - [此电脑 Item '系统 (C:)'] MiddleClick -> HitItem (3.92ms), Resolved=True ('C:\')
  - [此电脑 Item '新加卷 (D:)'] MiddleClick -> HitItem (2.68ms), Resolved=True ('D:\')
- [当前项目目录 D:\LeafTab] Input='D:\LeafTab' -> OK (411ms), Title='LeafTab', Count=6, Sample=[src, .gitignore, COMPATIBILITY_REPORT, DESIGN, LeafTab.sln, README]
  - GestureProbe [详细信息视图 (FVM_DETAILS)]: DirectUIHWND=0xC21246, DiscoveredElements=6
    * Item 'src' (AutoId='0'): MiddleClick -> HitItem (3.00ms, FOLDER_RESOLVED='D:\LeafTab\src'); DoubleClickOnItem -> IgnoredOrAmbiguous (Leaf='UIProperty')
    * Item '.gitignore' (AutoId='1'): MiddleClick -> HitItem (2.29ms, REJECTED (Non-folder or ambiguous)); DoubleClickOnItem -> IgnoredOrAmbiguous (Leaf='UIProperty')
    * Item 'COMPATIBILITY_REPORT' (AutoId='2'): MiddleClick -> HitItem (2.78ms, REJECTED (Non-folder or ambiguous)); DoubleClickOnItem -> IgnoredOrAmbiguous (Leaf='UIProperty')
    * Item 'DESIGN' (AutoId='3'): MiddleClick -> HitItem (2.25ms, REJECTED (Non-folder or ambiguous)); DoubleClickOnItem -> IgnoredOrAmbiguous (Leaf='UIProperty')
    * BlankArea (727,828): DoubleClick -> HitBlankView (1.97ms, Leaf='UIItemsView')
  - GestureProbe [图标视图 (FVM_ICON)]: DirectUIHWND=0xC21246, DiscoveredElements=6
    * Item 'src' (AutoId='0'): MiddleClick -> HitItem (3.67ms, FOLDER_RESOLVED='D:\LeafTab\src'); DoubleClickOnItem -> IgnoredOrAmbiguous (Leaf='UIItem')
    * Item '.gitignore' (AutoId='1'): MiddleClick -> HitItem (2.17ms, REJECTED (Non-folder or ambiguous)); DoubleClickOnItem -> IgnoredOrAmbiguous (Leaf='UIItem')
    * Item 'COMPATIBILITY_REPORT' (AutoId='2'): MiddleClick -> HitItem (2.66ms, REJECTED (Non-folder or ambiguous)); DoubleClickOnItem -> IgnoredOrAmbiguous (Leaf='UIProperty')
    * Item 'DESIGN' (AutoId='3'): MiddleClick -> HitItem (2.93ms, REJECTED (Non-folder or ambiguous)); DoubleClickOnItem -> IgnoredOrAmbiguous (Leaf='UIItem')
    * BlankArea (727,828): DoubleClick -> HitBlankView (1.63ms, Leaf='UIItemsView')

## 2. Stage 2 Feature Checks (Breadcrumbs, History Stack, Async Search, Reopen Tab, config.json)
- BreadcrumbChain: [此电脑 > 新加卷 (D:) > LeafTab] (Count=3)
- HistoryStack Back/Forward: CanBackBefore=True, CanFwdAfterBack=True, RestoredTitle='LeafTab'
- AsyncSearch '*.cs': MatchedCount=46, Elapsed=230ms, EnteredSearchMode=True, ExitedCleanly=True, Sample=[App.xaml.cs, AdaptiveTabStripPanel.cs, ExplorerBrowserHost.cs, SelfTestRunner.cs, NativeMethods.cs]
- ReopenClosedTab (Ctrl+Shift+T): Closed='下载', Reopened=True, ActiveTitle='下载'
- PrewarmedThisPcTabPool: Armed=True, SwitchLatency=27.10ms, DirectUiImmediate=True, ConsumedCleanly=True
- PrewarmedReopenHistoryRetention: Reopened=True, NavigatedProject=True, CanNavigateBack=True
- ConfigJsonAtomicAndBackupRecovery: SavedV1=True, SavedV2=True, LoadedV2Bar=True, BakRecovered=True

## 2B. Stage 3 & v0.6.0 Checks (CLI Parser, Multi-Window, Side Buttons, Smart Reuse, Address Autocomplete, Volatile Guard, HKCU Sandbox)
- LaunchRequestParserChecks: Passed=True (QuoteFix='D:\', CommaSelect='D:\Work, 2026' -> 'report.pdf', ExplorerLauncherRedirect='此电脑', Flags=True)
- ExplorerLauncherClsidRedirect: Passed=True
- DirectUiFocusSuppression: DirectUIHWND=0x1C12DC, FocusHwnd=0x2710A0, Selected=0, UIState=0x3, HideFocusActive=True, ParkedAwayFromDirectUI=True
- MouseSideButtons (XBUTTON1/XBUTTON2): Back=True, Forward=True, RestoredTitle='LeafTab' (Matched=True)
- MultiWindowSplitAndClose: Duplicated=True, SecondWindowOpenedWithHistory=True, SecondaryClosedCleanly=True
- ExternalLaunchAndSmartReuse: NewTabForUnopen=True, ReusedDuplicateFolder=True, ReusedAndSelectedSln=True
- AddressAutocompleteAndVolatileGuard: ToolCmds=True, AutocompleteMatchedSrc=True, VolatileGuard=True
- MinimizedStatusPollingThrottle: PausedWhenMinimized=True
- ShellIntegrationSandbox: Enabled=True, SelfHealed=True, FolderOpenAndNewWinUpgraded=True, VolatileRefusedClobber=True, OwnershipProtected=True, RestoredPriorVerb='CustomPriorVerb' (CleanRollback=True)
- [虚拟目录：回收站] Input='回收站' -> OK (400ms), Title='回收站', Count=9, Sample=[D:\project\trunk\Client\assets\resources\ConfigForClient.zip.r44, D:\project\trunk\Config\sharedata\excel\D-单位属性表(UnitAttrData), D:\project\trunk\Client\assets\script\Config\Typings\HeroData.ts.mine, D:\project\trunk\Client\assets\script\Config\Typings\HeroData.ts.r44, C:\Users\Administrator\Desktop\Screen, D:\project\trunk\Client\assets\script\Config\Typings\SoldierData.ts.mine, D:\project\trunk\Client\assets\script\Config\Typings\SoldierData.ts.r44, D:\project\trunk\Config\sharedata\excel\Z-战斗属性表(FightAttrData), C:\Users\Administrator\Desktop\迅雷]
- [WSL 命名空间 (\\wsl.localhost)] Input='\\wsl.localhost' -> OK (393ms), Title='wsl.localhost', Count=0, Sample=[]

## 3. Unreachable Network Path Async Pre-Check
- UNC \\192.0.2.1\nonexistent_share: NavSucceeded=False, ElapsedMs=2521ms, UiDispatcherHeartbeatsDuringWait=22

## 4. Multi-Tab Resource Benchmark (1 / 10 / 20 Tabs)
- [1 个标签 (此电脑)] Tabs=1, WorkingSet=165.6 MB, PrivateBytes=111.9 MB, GDI=204, USER=204
- [10 个标签 (多磁盘与系统目录混合)] Tabs=10, WorkingSet=177.3 MB, PrivateBytes=124.6 MB, GDI=529, USER=596
- [20 个标签 (满载保活状态)] Tabs=20, WorkingSet=191.1 MB, PrivateBytes=139.7 MB, GDI=909, USER=1033
- [从 20 标签关闭回落至 2 标签 (压测起点)] Tabs=2, WorkingSet=186.4 MB, PrivateBytes=135.0 MB, GDI=305, USER=370
- [反复开关第 10/50 次后 (保持 2 标签)] Tabs=2, WorkingSet=188.8 MB, PrivateBytes=137.6 MB, GDI=243, USER=372
- [反复开关第 20/50 次后 (保持 2 标签)] Tabs=2, WorkingSet=189.2 MB, PrivateBytes=137.8 MB, GDI=243, USER=372
- [反复开关第 30/50 次后 (保持 2 标签)] Tabs=2, WorkingSet=189.4 MB, PrivateBytes=138.1 MB, GDI=243, USER=372
- [反复开关第 40/50 次后 (保持 2 标签)] Tabs=2, WorkingSet=189.7 MB, PrivateBytes=138.3 MB, GDI=243, USER=372
- [反复开关第 50/50 次后 (保持 2 标签)] Tabs=2, WorkingSet=189.8 MB, PrivateBytes=138.8 MB, GDI=243, USER=372
- [50 次开关静置收敛后 (保持 2 标签)] Tabs=2, WorkingSet=189.8 MB, PrivateBytes=138.8 MB, GDI=243, USER=370

## RESULT: PASS (All Automated Assertions Succeeded)
