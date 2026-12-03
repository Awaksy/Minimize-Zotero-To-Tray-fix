# Minimize Zotero To Tray 2.0.2

把 Zotero 关到系统托盘，需要时用托盘图标或全局热键叫回来；**右键托盘可以直接重启或彻底退出 Zotero**。

本项目是基于原作者 [B3000Kcn/minimize-zotero-to-tray](https://github.com/B3000Kcn/minimize-zotero-to-tray)（MIT License）的**非官方社区重写与修复分支**，针对 Zotero 7–10 / Windows 10–11 重写了 C# 托盘助手，并系统修复了关闭到托盘、最大化恢复、多窗口纳管、热键反馈、重启退出、Win11 深色/高 DPI 适配与启动性能相关的问题。

## 界面

托盘右键菜单：

![托盘菜单](docs/tray-menu-2.0.1.png)

「退出 Zotero」位于「关于」下面，是菜单最后一项；中间有分隔线，与「重启 Zotero」分开。

偏好页：

![偏好页](docs/preferences.png)

## 功能

- **关闭到托盘**：点 X、Alt+F4 或从任务栏关闭主窗口，只是把窗口藏到托盘，Zotero 继续在后台运行。
- **托盘菜单**
  - 显示 / 隐藏 Zotero
  - **重启 Zotero**（会等进程完全退出后，用原命令行重新启动）
  - 立即同步
  - 按标识符添加条目…
  - 设置…
  - 开机自动启动 Zotero
  - 打开数据文件夹 / 打开日志文件夹
  - 关于
  - **退出 Zotero**（菜单最底部）
- **全局热键**：默认 `Ctrl+Alt+Z`，可在偏好页里录制任意组合键。
- **开机自动启动时隐藏到托盘**：开启此选项后，只有 Windows 开机自动启动 Zotero 时才会收进托盘。手动打开或从托盘重启 Zotero 时，窗口正常显示。
- **关闭行为可选**：最小化到托盘 / 直接退出 / 每次询问；按住 Shift 点关闭 = 直接退出。
- **安全兜底**：托盘助手没有连上时，插件不会拦截关闭，也不会自动隐藏，避免出现“窗口没了、托盘也叫不出来”的锁死。
- **不会重复图标**：单实例互斥量 + 父进程看门狗；Zotero 退出或崩溃，助手立即退出。

## 与原版的区别

| 原版问题 | 2.0 的处理 |
|---|---|
| AutoHotkey 编译的 exe 每次启动都解压到 `%TEMP%`，Defender 反复报毒（#1/#2） | 改用 C# WinForms 助手，固定安装到 `%LOCALAPPDATA%\ZoteroTray\bin\ZoteroTrayHelper-<版本>.exe`，同版本只解压一次；常规启动通过 `.meta` 印记跳过解压与二进制比对 |
| 托盘菜单只有 Show/Hide，不能退出（#3/#4） | 增加“重启 Zotero”“退出 Zotero”，首尾分隔防误触 |
| 固定端口 23120，和 Zotero Connector / 其他软件冲突（#5） | 改用 `127.0.0.1` 随机端口 + 每次启动随机 token，端口写在 `%LOCALAPPDATA%\ZoteroTray\ipc\<PID>.json` |
| 托盘图标重复 / 幽灵图标（#7） | 按 Zotero PID 建互斥量；插件重载会重连现有助手；助手监听父进程，父进程退出就自杀 |
| 每次重启生成新的 `tray_helper.exe`（#9） | 稳定路径，同版本复用；更新版本才换文件名 |
| Zotero 8/10 上无法加载 / 找不到 helper | 重写了解压与 IPC；已在 Zotero 10.0.8 实测 |
| 插件用 js-ctypes 操作窗口，Win11 上可能崩 | Zotero 进程里不再用 ctypes；Win32 操作全部在 C# 助手里 |

### 2.0.2 重点修复与性能优化

- **启动与常驻性能优化**：
  - 插件 `startup()` 改为非阻塞后台启动助手，不再拖住 Zotero 启动链；IPC 连接采用渐进退避轮询，显著减少握手等待。
  - 助手启动改用原生 `NtQueryInformationProcess` 读取父进程命令行（仅在不可用时回退 WMI），提前启动 IPC 并将日志/旧 IPC 清理移入后台线程，实测助手首日志到 IPC 就绪仅约 35–50 ms。
  - 移除 40 ms UI 轮询定时器，改用 `PostMessage` 事件驱动，常驻后台零空转唤醒，热键与 IPC 派发降至毫秒级；编译启用 `-optimize+`。
  - 托盘重启去掉退出前后的固定盲等，立即轮询 `parent.lock` 释放后拉起，单次重启提速约 2 秒。
- **体验与界面打磨**：
  - 仅在 Windows 开机自启（`-zotero-tray-autostart` 标记）时自动隐藏到托盘；手动打开或从托盘重启 Zotero 保持正常显示。
  - 适配 Windows 11 浅色/深色主题与高 DPI（含托盘自绘菜单、关于弹窗和偏好页侧栏单色图标）。
  - 偏好页支持基于物理键位（`event.code`）录制全局热键，热键切换采用双 ID 原子注册，冲突时无损保留原热键并即时反馈原因。
- **稳定性与边界修复**：
  - 修复最大化窗口恢复变小窗、隐藏状态下“按标识符添加条目”失效、多窗口漏管与论文标题关键词误杀、重启超时后状态残留误触发重启、`Shift+关闭` 超时锁死、1.x 升级清空热键后重启复活及窗口卸载瞬间被 `DISCOVER` 误回加等问题。

## 安装

本仓库只保存源码，不提交预编译的 `.exe` 和 `.xpi` 产物。你可以通过以下任一方式获取并安装 `minimize-zotero-to-tray-2.0.2.xpi`：

### 方式一：从源码构建并安装（推荐）

仅需 Windows 10/11 系统自带的 `.NET Framework 4.x`（使用内置 `csc.exe`，**无需安装 Visual Studio 或 .NET SDK**）。

1. 克隆仓库并执行构建脚本：

```powershell
git clone https://github.com/Awaksy/Minimize-Zotero-To-Tray-fix.git
cd Minimize-Zotero-To-Tray-fix
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1
```

脚本会自动调用 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 编译 `helper/ZoteroTrayHelper.cs`，并把 `addon/` 打包为仓库根目录下的 `minimize-zotero-to-tray-2.0.2.xpi`。

2. 在 Zotero 中安装：打开 Zotero → **工具 → 插件 → 右上角齿轮 → 从文件安装…**，选择刚生成的 `minimize-zotero-to-tray-2.0.2.xpi`。
3. 按提示重启 Zotero，右键任务栏托盘图标，应能看到「重启 Zotero / 退出 Zotero」。

### 方式二：让 AI Agent 帮你构建并安装

如果你使用 Claude Code、Codex、Antigravity、Cursor 等 AI 编程助手，可以直接把这段提示词发给它：

```text
帮我安装 https://github.com/Awaksy/Minimize-Zotero-To-Tray-fix ：
1. 把仓库克隆到本地目录，并运行 `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1` 编译打包出 `minimize-zotero-to-tray-2.0.2.xpi`。
2. 构建完成后告诉我 `.xpi` 的完整路径并打开所在文件夹，引导我在 Zotero（工具 → 插件 → 齿轮 → 从文件安装）中完成安装与验证。
```

### 方式三：从 GitHub Releases 下载现成 XPI

如果 [GitHub Releases](https://github.com/Awaksy/Minimize-Zotero-To-Tray-fix/releases) 页面已上传对应版本的 `minimize-zotero-to-tray-2.0.2.xpi`，也可以直接下载后在 Zotero 里「从文件安装」，无需本地构建。

> 本分支是非官方社区修复版，使用独立插件 ID（`minimize-zotero-to-tray-fix@awaksy.github.io`），避免与停更的原版 1.1.5 在插件商店产生冲突。
> 若此前安装过原版 `Minimize Zotero To Tray`（1.1.5 或旧 ID 版本），请先在 Zotero 插件管理器中卸载旧版，再安装本版本（原有偏好设置会自动保留）。
> `manifest.json` 里的 `update_url` 指向本仓库的 `update.json`，后续发布新版时 Zotero 可自动检查更新。

## 使用

- **左键单击托盘图标**：显示 / 隐藏 Zotero（可在偏好页改成“总是显示”）。
- **右键托盘图标**：显示/隐藏、重启、退出、同步、按标识符添加、设置、开机启动、打开目录。
- **全局热键**：默认 `Ctrl+Alt+Z`。
- **关闭窗口**：默认收进托盘；Shift+关闭 = 退出；也可在偏好页改成直接退出或每次询问。
- **彻底退出**：右键托盘 → 退出 Zotero，或 Ctrl+Q。

## 偏好页

Zotero → 编辑 → 设置 → 托盘（插件注册的页面）：

- 关闭主窗口时的行为（含「每次询问」弹窗中的“记住我的选择”）
- 左键点击托盘图标的行为（切换显示 / 隐藏 vs 总是显示并置顶）
- 开机自动启动时隐藏到托盘（需开启“开机自动启动 Zotero”，手动打开和从托盘重启时保持显示）
- 开机自动启动 Zotero（保留 `-profile` / `-datadir` 等原始启动参数，并以系统注册表实际状态为准）
- 全局热键录制 / 清除 / 恢复默认（即时反馈热键占用冲突）
- 托盘菜单项开关（立即同步、按标识符添加、打开数据文件夹）
- 诊断：助手连接状态、PID、版本；重启托盘助手、打开日志/数据文件夹

## 架构

```
Zotero 插件 bootstrap.js
  ├─ 偏好页、关闭拦截、退出/重启协调
  ├─ 读取助手写出的 IPC JSON（随机端口 + token）
  └─ 通过回环 TCP 收发命令
        │
C# 托盘助手 ZoteroTrayHelper.exe
  ├─ NotifyIcon / 右键菜单 / RegisterHotKey
  ├─ EnumWindows + ShowWindow + SetForegroundWindow
  ├─ 监视 Zotero 进程退出
  └─ 重启时按启动时捕获的原始命令行重新拉起 Zotero
```

助手在启动时优先通过原生 `NtQueryInformationProcess` 读取 Zotero 的完整命令行（仅在不可用时回退 WMI），保留 `-profile`、`-datadir` 等参数，重启和设置开机自启时原样复用，因此自定义 profile / 数据目录不会丢失。

2.0.2 从安装包 manifest 读取实际版本，常规启动通过 `.meta` 印记跳过重复解压；手动同版本覆盖 XPI 后会自动回退到全量内容比对并刷新助手，即使插件管理器的版本标签暂时没有刷新，也会使用安装包中的实际助手。

## 日志与排查

- 助手日志：`%LOCALAPPDATA%\ZoteroTray\logs\helper-<ZoteroPID>.log`
- 重启记录：`%LOCALAPPDATA%\ZoteroTray\logs\restart.log`
- 插件日志：Zotero 调试输出里搜索 `ZoteroInTray:`

如果托盘图标或热键失效：

1. 先试 Ctrl+Q 正常退出 Zotero；
2. 重新打开 Zotero，插件会重启助手；
3. 仍不行时看 `helper-*.log`，或在偏好页点“重启托盘助手”。

## 文件

```
addon/
  bootstrap.js                 插件主逻辑（关闭拦截、助手管理、IPC、本地兜底）
  manifest.json                2.0.2，独立插件 ID 与 update_url（指向仓库 update.json）
  prefs.js                     默认偏好
  preferences.xhtml            偏好页结构
  preferences.js               偏好页交互 / event.code 热键录制
  preferences.css              浅色 / 深色自适应样式
  bin/zotero_128.ico           托盘与可执行文件图标
  content/icons/favicon.png    插件管理器图标
  content/icons/tray-pane.svg  偏好页侧栏单色 SVG 图标
docs/
  preferences.png              偏好页截图
  tray-menu-2.0.1.png          托盘右键菜单截图
helper/
  ZoteroTrayHelper.cs          C# 托盘助手源码（高 DPI、Win11 浅/深色自适应菜单）
scripts/
  build.ps1                    编译助手与打包 XPI 脚本
update.json                    Zotero 自动更新清单
```

`addon/bin/ZoteroTrayHelper.exe` 和 `.xpi` 由构建脚本生成，不放进仓库。

## License

MIT License，见 [LICENSE](LICENSE)。本项目基于原作者 [B3000Kcn/minimize-zotero-to-tray](https://github.com/B3000Kcn/minimize-zotero-to-tray) 的 MIT 开源代码重写，原始版权声明与许可全文完整保留在 [LICENSE](LICENSE) 中。
