<div align="center">

# NetPortMonitor

**轻量级 Windows 11 原生任务栏网络监控工具 — 实时查看连接总数、TCP/UDP 动态端口剩余量及各进程占用明细。**

[English](README.md) | 简体中文

</div>

---

## 界面预览

### 任务栏组件
直接停靠在 Windows 11 任务栏（`Shell_TrayWnd`）中的原生组件，采用 DirectWrite 像素对齐渲染，自动适配高 DPI、深/浅色任务栏，并自动避让相邻的任务栏小组件。

![任务栏组件](assets/taskbar.png)

### 实时监控面板
左键点击任务栏图标即可弹出实时面板，一目了然查看 TCP/UDP 动态端口剩余数、连接状态分布、每秒建连失败/重传速率、进程占用排行及远程 `IP:端口` 明细。

<img src="assets/flyout.png" alt="实时监控面板" width="460" />

---

## 为什么要做这个工具？

Windows 电脑出现**间歇性断网**，常见原因之一就是本机 **TCP/UDP 临时（动态）端口耗尽**（系统日志 `Tcpip 4231 / 4266`），或是后台软件出现连接泄漏（`CLOSE_WAIT` / `SYN_SENT` / `TIME_WAIT` 暴涨）。

**NetPortMonitor** 体积仅约 236 KB，直接调用 Windows 原生 `iphlpapi.dll` API 采集数据（单次采集 < 1ms，不启动子进程），让你随时在任务栏掌握：

- **当前有多少连接**：实时更新，端口占用率过高或每秒建连失败飙升时自动变色预警。
- **动态端口还剩多少**：自动读取系统真实的 TCP/UDP 动态端口段并扣除排除端口范围（`excludedportrange`）。
- **是谁占用了连接**：支持按进程名合并汇总、排序和筛选，点击任意进程即可下钻查看它正在连接哪些远程 `IP:端口`。

---

## 功能特性

- **原生 Windows 11 任务栏样式**
  - 以 `WS_CHILD | WS_EX_LAYERED` 子窗口方式嵌入 `Shell_TrayWnd`，配合 DirectWrite（`TextFormattingMode.Display`）与整数像素对齐绘制，图标与字体锐利清晰。
  - 自动停靠在系统托盘（`TrayNotifyWnd`）及其他右侧任务栏小组件左侧；Explorer 重启后自动重新挂载（`TaskbarCreated`）。
  - 异常自动变色预警：正常纯白/深色 → 黄色（占用 ≥ 35% 或失败 ≥ 10/s）→ 橙色（≥ 60%）→ 红色（≥ 80% 或失败 ≥ 30/s）。
  - 支持 3 种任务栏显示格式：**总连接数**（如 `289`）、**已占/剩余**（如 `186/55k`）、**占用率%**（如 `0.3%`）。
- **实时悬浮监控面板**
  - 独立展示 **TCP / UDP 动态端口剩余量**、已占数量、当前端口范围及 `TcpTimedWaitDelay` 回收时间。
  - 实时展示 `已建立`、`TIME_WAIT`、`CloseWait`、`SynSent`、`Listen` 状态统计，以及基于 `GetTcpStatisticsEx` 的每秒 `新建 / 建连失败 / 重传` 速率。
  - 进程排行支持 **合并同名进程**（如 `chrome (×4)`）、按 `总计 / TCP / UDP / 异常` 排序、关键词搜索，并单独列出内核 `TIME_WAIT` 回收项。
  - 点击任意进程行，底部实时展开该进程的 **Top 远程目标（`IP:端口` + 状态统计）**。
  - 支持 **置顶固定（📌）**、自定义刷新间隔（`1s / 2s / 5s`）和 **开机自启**（写入当前用户 `HKCU\...\Run`）。

---

## 运行环境

- **Windows 10 / Windows 11**（x64）
- [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0)

---

## 下载与编译

### 直接下载
前往 [Releases](../../releases) 下载 `NetPortMonitor.exe`，双击即可运行，无需安装。

### 从源码编译

```powershell
git clone https://github.com/hyc3z/NetPortMonitor.git
cd NetPortMonitor
dotnet publish -c Release -r win-x64 --no-self-contained -o .\publish -p:DebugType=None -p:DebugSymbols=false
```

编译后的单文件可执行程序位于 `.\publish\NetPortMonitor.exe`。

---

## 使用说明

| 操作 | 说明 |
|---|---|
| **鼠标悬停**任务栏图标 | 弹出原生提示条，速览总连接数、TCP/UDP 剩余端口及 Top 3 进程 |
| **左键点击**任务栏图标 | 打开 / 收起实时监控面板 |
| **右键点击**任务栏图标 | 快捷切换任务栏显示模式、开关开机自启或退出程序 |
| **点击面板中的进程行** | 展开该进程实时的 Top 远程 `IP:端口` 连接列表 |
| **点击面板右上角 `📌`** | 固定面板置顶，点击外部不自动收起，方便边操作边实时观察 |

---

## 项目结构

```text
├── App.xaml / App.xaml.cs          # 单实例控制、定时采集、深色右键菜单
├── Native/
│   ├── IpHlpApi.cs                 # P/Invoke 封装：GetExtendedTcpTable / GetExtendedUdpTable (v4/v6) 与 GetTcpStatisticsEx
│   └── Win32Taskbar.cs             # P/Invoke 封装：Shell_TrayWnd 停靠、UpdateLayeredWindow、DPI 与 DWM 圆角
├── Services/
│   ├── NetworkMonitorService.cs    # 高性能连接聚合、动态/排除端口段读取、PID 进程名缓存
│   ├── NetworkSnapshot.cs          # 快照与进程连接数据模型
│   └── SettingsStore.cs            # JSON 配置持久化与开机自启管理
└── UI/
    ├── TaskbarWidget.cs            # DirectWrite + 像素对齐任务栏子窗口与原生提示条
    └── FlyoutWindow.xaml(.cs)      # Windows 11 深色风格实时监控悬浮面板
```

---

## 开源协议

[MIT](LICENSE)
