声笺 · CallJot v1.7.0 新增可选中文识别引擎、持久化本机向量索引，并强化队列并发、说话人分组与英文无障碍体验。

### 主要更新
- **中文识别引擎（SenseVoice / FunASR）**：`CallJot.AI` 升级至 `1.2.0`，新增基于 `sherpa-onnx` 的可选进程隔离本地引擎，支持校验导入 **SenseVoiceSmall**（中/粤/英/日/韩，词元级时码，保留 FunASR `MODEL_LICENSE` 归属）与 **Paraformer (WSChuan)**（中文/川话，`Apache-2.0`，无词元时码标为 `Chunk` 精度），支持取消并终止进程树、切换回 Whisper 及移除模型。权重与运行库均不随安装包分发。
- **持久化本机向量索引**：跨通话语义检索现将归一化向量按 `(version_id, line_id, model, text_hash)` 缓存至本机 SQLite，支持分句变更自动失效重算、删除/移入本机加密库级联清理、查询前 fail-closed 过滤已保护或已回收通话，并提供一键清除缓存按钮。
- **队列与说话人分组**：本地 CPU 任务并发上限扩展为 `1–4`（默认 `1`，仅并行处理就绪的本地 Whisper CPU 任务）；队列排序新增「置顶」「置底」与待处理数量提示。试验性本机说话人分组升级为对数幅度谱压缩 + 均值归一化 + 余弦距离与有界中心平滑。
- **英文界面与无障碍**：补全顶栏、录制库搜索/筛选/视图切换、插件页、关于页、设置页关键控件与逐字稿查找栏的英文文本、`ToolTip` 与 `AutomationProperties.Name`。
- **定位与文档**：拓展项目定位说明，准确覆盖默认微信来源与按需启用的 QQ NT、腾讯会议、飞书、钉钉、Discord、Teams 试验性来源（均默认关闭，实际验证范围详见 README 兼容性表）。

### 升级与校验提示
- **资料库格式升级**：本版本新增 `review_vectors` 表，`PRAGMA user_version` 升至 `4`，旧版 `v1.6.0` 无法直接打开升级后的资料库，升级前请先备份。
- 安装包（标准版/精简版）和 7 个插件均由 `release-index.json` 的 ECDSA 签名与 SHA-256 校验保护。这是应用内的来源验证，不是 Windows Authenticode 证书。离线安装请使用同构建的插件 ZIP，或一起保存对应版本的 `release-index.json`。
