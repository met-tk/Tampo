# Tampo Android (日语词汇宝库移动端) - 上下文与架构交接文档

> **项目名称**：Tampo Android (日语词汇宝库移动端)  
> **基线源头**：移植自 Windows 桌面端 Tampo (`v1.5.4`)
>
> **当前展示版本**：v1.5.4 (界面展示纯净版本号，严禁暴露构建号；`pubspec.yaml` 为 `1.5.4+39`)
> **制作人署名**：AI-driven by Taketo  
> **设计哲学**：黑白极简主义（Black & White Minimalism），零任何 Emoji，极速响应，离线优先。

---

## 1. 项目定位与背景

本项目是将 Windows 桌面端日语词汇记忆软件 **Tampo** 移植至 Android（手机/平板/墨水屏）的 Flutter 客户端。
移动端与 Windows 端拥有完全互通的 SQLite 模型、FSRS 算法参数及局域网同步协议，可通过 UDP 广播自动发现同网段桌面端或后台守护服务，并基于 HTTP REST + SSE 实现双向增量同步与实时状态推送。

---

## 2. 技术栈与目录分层结构

- **核心框架**：Flutter / Dart SDK (`>=3.0.0`)
- **本地存储**：`sqflite` + `path` + `shared_preferences`
- **网络与音频**：`http` + Android 原生 MethodChannel (`MainActivity.kt`，`android.media.MediaPlayer` & `TextToSpeech`)
- **状态与事件**：单例服务模式 + `StreamController.broadcast` 全局事件总线 (`DataEventService`)

### 目录分层架构
```text
tampo_android/
├── android/                        # 原生 Android 工程配置与 MainActivity.kt (MethodChannel 音频与 TTS)
├── apks/                           # 历史版本安装包归档
├── lib/
│   ├── main.dart                   # 应用入口、主题监听、前后台恢复重连 SSE、四主页导航
│   ├── models/
│   │   └── word_models.dart        # 数据实体 (Word, WordList, ReviewLog, SyncTombstone)
│   ├── services/
│   │   ├── db_service.dart         # SQLite 核心服务 (单例，CRUD、事务化 FSRS 打卡/改分/撤销、500 分块批处理、墓碑)
│   │   ├── event_service.dart      # DataEventService 全局数据事件总线 (Stream 广播)
│   │   ├── fsrs_engine.dart        # FSRS 记忆调度算法 (与 Windows C# 公式及逻辑日对齐)
│   │   ├── preset_service.dart     # 文本导入清洗预设管理
│   │   ├── sync_service.dart       # 局域网同步服务 (UDP 52081 发现、HTTP/SSE 52080 通信、正交合并与 FSRS 重放)
│   │   ├── theme_service.dart      # 明暗主题与跟随系统状态管理
│   │   └── tts_service.dart        # 优先链式 TTS 发音引擎、音频响应校验与哈希缓存管理
│   ├── theme/
│   │   └── app_theme.dart          # 黑白极简调色板与 Material 3 控件样式
│   ├── views/
│   │   ├── words_page.dart         # 词库页：分类筛选、长按多选批量标记[掌握/重学/删除]、单词详情与发音
│   │   ├── study_page.dart         # 学习页：FSRS 智能卡片复习、静默增量队列刷新、即时打卡
│   │   ├── today_page.dart         # 今日打卡页：打卡明细流、记忆留存率、改分与撤销
│   │   ├── import_sync_page.dart   # 批量导入清洗、设备配对管理、局域网实时同步与日志
│   │   └── settings_dialog.dart    # 设置弹窗：TTS 配置与模板提示、音频缓存统计与清理、数据库清理危险区、纯净版本展示
│   └── widgets/
│       ├── tts_auto_toggle_action.dart # 共享自动朗读开关与复制提示组件
│       └── word_progress_bg.dart   # 单词学习进度背景条与极简组件
├── test/
│   ├── sync_service_test.dart      # URL 规整、Epoch 权威同步门控、时钟偏斜 since 计算等测试
│   └── widget_test.dart            # FSRS 算法对齐、自然日边界、ReviewLog 跨端兼容性测试
├── pubspec.yaml                    # 依赖与版本定义 (1.5.4+39)
└── CONTEXT_HANDOVER.md             # 本上下文交接文档
```

---

## 3. 核心机制与关键技术实现

### 3.1 本地 SQLite 数据模型与事务保证 (`db_service.dart`)
数据库包含四张核心表并与桌面端保持互通：
- `words`：生词主表（`text`, `reading`, `meaning`, `state`, `nextReviewDate`, `stability`, `difficulty`, `reps`, `lapses`, `isInList`, `wordListId`, `wordListName`, `stateUpdatedAt`, `metaUpdatedAt` 等）；
- `word_lists`：词单表（`id`, `name`, `createdAt`, `updatedAt`，创建时采用 `LOWER(TRIM(name))` 去重并存储 T 隔标准 ISO8601）；
- `review_logs`：打卡记录表（记录 `state` 为打卡前状态、`stabilityBefore`/`After` 等）；
- `sync_tombstones`：实体墓碑表（`entityType`, `entityKey`, `deletedAt`，统一通过 `_upsertTombstone` 维护）。
- 全部批量删除、词单关联、批量标记状态与重学操作均按 500 条上限分块执行；`reviewWordFSRS`、`changeTodayReviewRating` 与 `revertTodayReview` 均运行在单个数据库事务内。

### 3.2 FSRS 记忆调度算法 (`fsrs_engine.dart`)
- 与 Windows 端 `FsrsEngine.cs` 保持公式、逻辑日切换边界 (`DayRolloverHour`) 及脏数据防御完全一致；
- `Mastered` 状态与 `nextReviewDate` 脱钩，重学或手动标记重置为 `New` 时确保 `stateUpdatedAt` 单调前进。

### 3.3 优先链式 TTS 发音引擎与缓存校验 (`tts_service.dart`)
- 通过 `_activeSpeakId` 序列号防护异步播放竞态；
- HTTP 拉取音频前校验 `Content-Type`（拒绝网页错误页 `text/html`/`application/json`）及音频文件头魔数（`ID3`、MPEG sync、`RIFF`、`OggS`、`fLaC`、`ADIF`、`ftyp`）；
- 采用确定性哈希缓存键 (`_toHashKey`) 避免长单词文件名超限，同时兼容读取历史十六进制缓存文件；播放失败时清理坏缓存并回退下一引擎。

### 3.4 局域网同步与实时事件流 (`sync_service.dart` & `DataEventService`)
- **UDP 广播发现 (`52081`) + HTTP REST & SSE (`52080`)**：`discoverHost` 负责清理旧调度定时器并重设连接；应用恢复前台 (`AppLifecycleState.resumed`) 时自动尝试恢复 SSE 长连接；当出现 `401`/`403` 时清除失效配对凭据。
- **增量同步与首次配对保护**：本地持久化 `last_sync_time`，配合服务器时间偏斜通过 `computeClockAdjustedSinceMs` 计算安全游标 `?since=`；首次配对（本地 `storedEpoch` 为空）时通过 `shouldTriggerAuthoritativeSync` 保留双方合并语义，仅当已有旧 `sync_epoch` 发生跃迁（桌面端还原/清库）时才触发权威下行覆盖。
- **正交合并与重放**：单词与词单合并以及批量 FSRS 复习日志重放均在事务中完成，且变更通过 `DataEventService` 通知学习页与今日页无感静默刷新。

---

## 4. 规范与准则 (必须遵守)

1. **版本号纯净原则**：
   - 界面展示一律仅显示纯净版本号（例如 `Tampo Android v1.5.4`），禁止展示 `+39` 等内部构建号；
   - `pubspec.yaml` 中保留 `1.5.4+39` 供 Android 安装系统识别升级。
2. **UI 风格与零 Emoji 约束**：
   - 保持黑白极简风格，严格禁止在界面文案、组件、代码注释与文档中引入任何 Emoji 字符。
3. **数据安全防护**：
   - 单词重学、词库清空及权威同步覆盖操作需保留明确确认或安全事务边界。

---

## 5. 验证与构建指引

在 `tampo_android` 目录下执行：
- 静态分析：`flutter analyze`（必须 0 问题通过）
- 单元测试：`flutter test`（当前基准 18 项测试全部通过）
- 调试包构建：`flutter build apk --debug`
