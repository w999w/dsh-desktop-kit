# dsh-desktop-kit

DSH 桌面工具一体化插件（Windows x64）。一个可整体卸载的 bundle 同时提供：**窗口记忆 + 重启/仅关闭**。

## 安装与更新（从 GitHub）

本插件安装后以 Git 规格保存在 profile（通过 DSH 插件管理器安装 GitHub 仓库），由 DSH 管理：

- 仓库：<https://github.com/w999w/dsh-desktop-kit>
- 首次安装：在 **插件** 页面用 GitHub 仓库地址安装（`github:w999w/dsh-desktop-kit#<完整提交>`）。
- 更新：DSH 的 Git 安装以完整提交固定；发布新版本时提升 `package.json` 版本号并推送新提交，然后在插件管理器中以新的提交规格更新（新版本号必须大于已安装版本）。
- 卸载/禁用后：窗口记忆辅助进程退出，DSH 主窗口恢复内置默认行为；重启入口、路由、斜杠命令与 Agent 工具一并注销。

## 设置（设置 → 桌面工具包）

设置页按功能分为几个区块，修改后**即时保存并生效**（部分需要重启 DSH 才会重新的辅助进程行为见各条说明）：

### DSH 窗口
- **记住窗口大小与位置**（`windowEnabled`，默认开）：开启后拖动/缩放停止约 1 秒后自动保存主窗口的尺寸与位置；最小化不会覆盖普通位置。关闭后辅助进程停止，不再自动记忆。
- **启动时恢复上次的状态**（`windowRestoreOnStart`，默认开）：下次打开 DSH 时按保存的几何（含最大化状态、位置）恢复；关闭则只记录不恢复。
- **自动保存延迟**（`windowDebounceMs`，默认 1200 毫秒，200–10000）：停止移动/缩放后等待多久再写入。
- **状态检测间隔**（`windowPollMs`，默认 400 毫秒，100–5000）：后台检测窗口变化的频率。
- 状态区实时显示：后台是否在记录、**已保存**的尺寸位置、**当前窗口**的尺寸位置、最近一次事件，以及三个按钮：
  - 「立即保存当前窗口状态」：把当前几何直接写入保存文件；
  - 「立即恢复到已保存的尺寸位置」：立刻把当前窗口恢复到保存的值；
  - 「清除已保存的窗口状态」：删除状态文件（确认后），下次启动用默认几何。
- 状态文件：`DSH_HOME/dsh-desktop-kit/window-memory/window-state.json`，诊断日志在同目录 `helper.log`。

### 重启与关闭
- 重启 / 仅关闭按钮（仅关闭不自动重启，需要确认）；
- 总开关 `allowRestart`、二次确认 `confirm`、平台会话鉴权 `platformAuth`；

### 重启入口
侧栏面板、侧栏底部按钮、会话标题栏、设置→通用行、Windows 标题栏菜单项等入口分别开关，拨动即时生效并写入本机配置；斜杠命令 `/restart [--force] [--wait]` 与 `restart_now` Agent 工具始终可用（受总开关等安全门禁约束）。

### 高级 / 诊断
- 可执行文件路径 `exePath`（留空自动推导，非空必须是已存在文件）；
- 重启前预检（只读快照）；
- 运行版本与支持范围检测。

### 上次重启 / 关闭
显示上一次重启或关闭的回执（耗时、失败原因等）。

### 版本与更新
- 显示当前插件版本与代码来源（GitHub 仓库）。
- 点击「检查更新」会读取 GitHub 仓库的 `package.json` 与提交记录（raw + Atom 源，不依赖 GitHub API 配额），显示是否已是最新版本、是否有新提交或新版本。
- 检查结果缓存到 `DSH_HOME/dsh-desktop-kit/update-check.json`，设置页会显示上次检查时间。
- 发现新版本时，请在插件管理器中更新（需要新版本号与新的提交）。

## 配置项（持久化位置）

界面修改保存到 profile 的 `desktop-kit.config.json`；`cordis.patch.yml` 的 `config` 块提供默认值；优先级：内置默认 < patch config < 本机配置文件。

| 键 | 默认 | 说明 |
|---|---|---|
| `allowRestart` | `true` | 重启/关闭总开关 |
| `confirm` | `true` | 点击重启前二次确认 |
| `exePath` | `''` | 留空自动推导 `DeepSeek Harness.exe` |
| `platformAuth` | `true` | 平台会话鉴权 |
| `entryPanel` / `entryFooter` / `entryHeader` / `entrySettingsRow` / `entryTitlebar` | `true` | 各重启入口显示开关 |
| `windowEnabled` | `true` | 记住窗口大小位置 |
| `windowRestoreOnStart` | `true` | 启动时恢复上次窗口几何 |
| `windowDebounceMs` | `1200` | 自动保存延迟（毫秒，200–10000） |
| `windowPollMs` | `400` | 状态检测间隔（毫秒，100–5000） |

## 重启模块来源与许可

重启/仅关闭模块改写自 [Mr54233/dsh-restart-now](https://github.com/Mr54233/dsh-restart-now) v1.5.6（MIT），已重命名模块/路由/配置文件名/界面标识以避免与原插件冲突。详见 `NOTICE.md`。窗口记忆模块（`lib/window-memory.js`、`native/WindowMemoryHelper.cs` 及其编译产物）为原创实现，仅使用 .NET Framework 自带 Win32 互操作。

## 开发说明

- 运行环境：DSH Desktop ≥ 0.2.0-0，Windows x64；插件无需构建步骤，客户端为 `lib/client.js` 单文件 UMD 形态。
- 原生辅助程序由 `native/WindowMemoryHelper.cs` 用系统自带 `csc.exe` 编译为 `native/bin/dsh-desktop-kit-window-helper.exe`：
  `%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /optimize+ /target:exe /out:native\bin\dsh-desktop-kit-window-helper.exe native\WindowMemoryHelper.cs`
- 修改窗口逻辑时同步修改 C# 源码与编译产物；修改设置页只需改 `lib/client.js` 与 `lib/config-store.js`。

## 平台与限制

- 窗口记忆仅在 Windows 上实现；重启模块保留官方对 macOS 的代码路径但本包仅 Windows 验证。
- 不含遥测或外部数据发送；窗口状态只保存在本机用户目录。
