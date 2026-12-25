# Tampo（日语词汇宝库）上下文交接文档 (Context Handover)

> **文档适用对象**：后续接手此工程的任何 Agent 或工程师。请在不破坏现有核心架构与跨端同步契约的前提下，遵循本文档约定继续迭代。

---

## 1. 项目定位与核心技术栈

### 1.1 项目目标与核心功能
**一句话定位**：面向日语学习者的 Windows 桌面端生词库与 FSRS 智能间隔重复记忆工具，并与 Android 端通过局域网 HTTP/SSE + UDP 协议实现双向增量同步。
- **生词管理**：支持假名、汉字、声调、词性、释义、例句检索与批量清洗/导入/导出，支持日期层级树与自定义专属词单管理。
- **FSRS 记忆调度**：基于 `FsrsEngine` 预测遗忘曲线与下一次复习日期，支持今日打卡、撤销、改分与遗忘分析。
- **后台局域网同步**：支持独立低内存后台守护进程 `TampoSyncService`（HTTP/SSE 端口 `52080`、UDP 发现端口 `52081`）以及主程序直连控制，双端采用正交字段合并与实体墓碑协议。
- **多语言与系统集成**：支持简体中文 (`zh-CN`)、日语 (`ja-JP`)、英语 (`en-US`) 运行时热切换；支持自定义安装/更新/静默卸载体系与单实例窗口唤醒。

### 1.2 核心技术选型及版本
| 层次 / 组件 | 技术选型 | 版本 / 说明 |
| :--- | :--- | :--- |
| **主程序运行时** | .NET 8 SDK (`net8.0-windows10.0.26100.0`) | 目标平台 Windows 10/11 |
| **UI 框架** | Windows App SDK / WinUI 3 | `Microsoft.WindowsAppSDK` `2.5.1`（非打包 Unpackaged 模式；发布脚本启用 `WindowsAppSDKSelfContained=true`） |
| **架构模式** | MVVM | `CommunityToolkit.Mvvm` `8.4.2` |
| **存储层** | SQLite (WAL 模式) | `sqlite-net-pcl` `1.11.285` + `SQLitePCLRaw.bundle_green` `2.1.11` + `SQLitePCLRaw.lib.e_sqlite3` `2.1.12` |
| **后台同步守护** | `SyncService\TampoSyncService.csproj` | `net8.0-windows`，低内存 GC 配置，链接共享 Model 与核心 Service |
| **自研安装/卸载** | `Installer\Tampo.Installer.csproj` | WPF (`net8.0-windows`) 单文件，生成 `Setup\Tampo_Setup_v1.6.0.exe` 与 `Setup\Tampo_Update_v1.6.0.exe`，另预构建轻量无 Payload 的 `Uninstall.exe` |
| **单元测试** | xUnit (`Tests\Tampo.Tests.csproj`) | `net8.0` 独立测试工程（输出 `Tampo.Tests2`），155 项单元与集成测试 |
| **跨端协议** | UDP `52081` + HTTP/SSE `52080` | `SyncMergeEngine` 双端正交合并 (`StateUpdatedAt` 与 `MetaUpdatedAt`) + 墓碑 (`word`, `word_list`, `review_log`) |

---

## 2. 当前系统架构与关键约定

### 2.1 目录结构与模块分工

```text
Tampo_Multiplatform/
├── App.xaml / App.xaml.cs          # 应用生命周期、主题、偏好延迟重载、全局异常处理
├── MainWindow.xaml / MainWindow.xaml.cs # 主导航壳、语言切换响应、侧边栏宽度与关闭收尾
├── Program.cs                      # 自定义入口：单实例互斥量与 Win32 窗口激活置顶
├── Tampo.csproj                    # 主程序工程配置 (Version 1.6.0, DISABLE_XAML_GENERATED_MAIN)
├── Models/                         # 核心模型 (Word, WordList, ReviewLog, SyncTombstone, SyncPayload, PairedDevice, DateHierarchyNode 等)
├── Services/                       # 核心业务与基础设施服务
│   ├── DatabaseService.cs          # SQLite 连接锁、WAL 初始化与迁移、分块查询、备份与安全还原
│   ├── SyncMergeEngine.cs          # 共享双向增量负载构建 (BuildSyncPayloadAsync) 与单事务正交合并引擎
│   ├── LanSyncService.cs           # 局域网直连 HTTP 服务端（CORS/浏览器头拦截、PIN 限流、委托 SyncMergeEngine）
│   ├── SyncServiceController.cs    # 守护进程启动/停止、维护锁控制、开机自启注册表管理
│   ├── CrossProcessEventHelper.cs / CrossProcessEventListener.cs # 主程序与守护进程跨进程数据同步通知
│   ├── UserPreferenceService.cs    # 偏好缓存与串行化持久化队列
│   ├── FsrsEngine.cs               # FSRS 记忆调度纯数学引擎
│   ├── DateHierarchyBuilder.cs     # 词库与词单共享的日期层级树构建器
│   ├── LocalizationService.cs      # 三语静态备援字典与 .resw 回退、热切换事件分发
│   ├── DataRefreshGate.cs          # 跨页面异步刷新防抖与版本号门控
│   ├── SoundService.cs / DialogHelper.cs / ClipboardHelper.cs / CrashLogger.cs / PresetManager.cs 等
├── ViewModels/                     # MVVM 视图模型 (StudyViewModel, AllWordsViewModel, WordListViewModel, TodayStudyViewModel, RecentStudyViewModel, ActivityCalendarViewModel, MemoryAnalyticsViewModel, ImportViewModel, SettingsViewModel)
├── Views/                          # WinUI 3 XAML 页面及 Dialogs/（7 个缓存页通过 Loaded/Unloaded 生命周期管理语言订阅）
├── Controls/                       # 自定义 UI 控件 (CalendarGridPanel)
├── SyncService/                    # 独立局域网后台守护服务
│   ├── Program.cs                  # 守护服务启动入口、DayRolloverHour 同步、低内存回收调度
│   ├── HttpSyncServer.cs           # HTTP/SSE 监听 (52080)、实例维护租约、分块 JSON 解析、并发 SSE 推送
│   ├── UdpDiscoveryServer.cs       # UDP 局域网发现应答 (52081)
│   └── MemoryOptimizer.cs          # 工作集裁剪策略
├── Installer/                      # 自研安装与卸载器 (Tampo.Installer.csproj)
│   ├── App.xaml.cs                 # 支持 --uninstall 与 --quiet 静默卸载入口
│   ├── MainWindow.xaml.cs          # 安装/升级向导（检测运行中进程、解包并保留轻量 Uninstall.exe）
│   ├── UninstallWindow.xaml.cs     # 卸载向导（数据库保留选项、清理开机自启项、幂等 %TEMP% 自清理脚本）
│   └── InstallerLocalization.cs / ShortcutHelper.cs
├── Tests/                          # xUnit 测试套件 (155 项测试，与主库源码文件链接编译)
├── Strings/                        # .resw 多语言资源文件 (zh-CN, en-US, ja-JP)
├── Assets/                         # 应用图标与图形资产 (AppIcon.ico, StoreLogo.png 等)
├── tampo_android/                  # 同仓库 Android Flutter 客户端
└── build_publish.ps1               # 自动化发布主程序、守护进程、轻量 Uninstall.exe 与安装/更新包
```

### 2.2 核心数据流与同步安全契约
1. **数据库并发与还原安全 (`DatabaseService`)**：
   - 统一通过 `_dbLock` 序列化连接初始化、`PRAGMA data_version` 读取、`RestoreFromBackupFileAsync` 与批量写入。
   - 还原快照时暂存并回写当前已配对设备 `PairedDevices` 与非同步应用偏好（排除 `sync_epoch` 与 `data_version`），维持还原库自身 `SyncEpoch` 直至维护逻辑显式轮换。
   - 所有批量查询通过 `QueryWordsByIdsChunkedAsync` 按 500 条分块执行，规避 SQLite 参数上限；手动重置为 `New` 或标记 `Mastered` 均保证 `StateUpdatedAt` 单调前进。
2. **双向同步合并 (`SyncMergeEngine`)**：
   - 主程序 `LanSyncService` 与守护进程 `HttpSyncServer` 共享同一套 `SyncMergeEngine`：支持 SQL 游标下推增量导出（`BuildSyncPayloadAsync`）及单事务合并（`MergeSyncPayloadAsync`）。
   - `HttpSyncServer` 拒绝浏览器跨域（禁止 wildcard CORS、拦截 `Origin` / `OPTIONS` / 跨站 `Sec-Fetch-Site`），鉴权仅从请求头读取 Token，禁止通过 URL `?token=` 传参，内部异常不向响应体回传 `ex.Message`。
3. **硬性代码与 UI 约束**：
   - **严格零 Emoji**：所有代码、文案、注释、测试断言及交接文档中禁止使用任何 Emoji 字符。
   - **非打包规则**：WinUI 3 界面及服务层避免假设存在 MSIX 包标识；`LocalizationService` 必须保留完整的三语内存备援字典，避免精简系统缺失资源崩溃。
   - **偏好加载与线程安全**：后台加载用户偏好后须通过 UI 线程队列刷新主窗口主题/侧边栏宽度与设置页状态；已缓存页面的 `LanguageChanged` 事件必须在 `Loaded`/`Unloaded` 中对称挂摘。

---

## 3. 版本与验证指南

开发环境前提：Windows 10/11、.NET 8 SDK、`PowerShell`。

### 3.1 构建主程序、守护服务与安装器
```powershell
dotnet build Tampo.csproj -c Release --nologo
dotnet build SyncService/TampoSyncService.csproj -c Release --nologo
dotnet build Installer/Tampo.Installer.csproj -c Release --nologo
```

### 3.2 运行 xUnit 单元测试
```powershell
dotnet test Tests/Tampo.Tests.csproj --nologo
```
- 当前基准：155 项测试全数通过，覆盖 FSRS 算法、数据库持久化与备份还原、跨进程通知、局域网守护服务 HTTP 安全边界、多语言 75 项格式化键占位符一致性及零 Emoji 检验、PresetManager/CrashLogger 隔离测试等。

### 3.3 打包生成发行版与安装器
```powershell
powershell -ExecutionPolicy Bypass -File ".\build_publish.ps1"
```
- 脚本自动以 `-p:WindowsAppSDKSelfContained=true` 发布独立 WinUI 3 应用与 `TampoSyncService`，预编译无 Payload 的轻量 `Uninstall.exe` 放入发布目录后再压入 `payload.zip`，最终输出 `Setup\Tampo_Setup_v1.6.0.exe` 与 `Setup\Tampo_Update_v1.6.0.exe`。
