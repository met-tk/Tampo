# Tampo 内置词典引擎

Windows 版本的查词窗口使用独立的 Yomitan V3 词典兼容层，不启动 Chrome，也不连接 Yomitan localhost API。

## 导入

打开查词窗口右上角的导入图标，选择标准 Yomitan 词典 ZIP。词典必须包含 `index.json` 和一个或多个 `term_bank_*.json` 文件。导入后的索引保存在 `%LOCALAPPDATA%\NihongoVocab\Yomitan\yomitan-dictionaries.db`。

## 软件设置

查词配置中的释义数量只影响 Tampo 窗口。词典目录显示软件数据目录，词典管理和查询都在 Tampo 内完成。窗口置顶、窗口位置和大小也会单独保存。

## 发音

如果词条带有可用音频，窗口会播放词条音频。没有音频时使用 Windows 日语语音合成，并将 WAV 缓存到本地媒体目录。

## 当前兼容范围

当前版本支持 Yomitan V1 和 V3 词条导入、词条元数据、汉字词条、标签、表达式和读音查询、常见日语活用的轻量候选查询、句子最长匹配分词、结构化释义和词典样式的安全渲染、词典媒体提取、Tampo 生词库添加以及独立发音源。复杂的日语去活用规则链、完整 Anki 模板系统和全部 Yomitan 专项设置仍需继续移植，未把 Yomitan 扩展源码打入发布包。
