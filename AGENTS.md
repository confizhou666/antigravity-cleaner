# Antigravity Cleaner 开发与防跑偏宪法 (AGENTS.md)

本项目是面向个人 Windows 用户的 Antigravity（Desktop + AGY CLI）轻量本地清理工具。
核心原则只有三条：**务实防误删、默认省心可自动回收、代码简洁易维护**。

开始任何改动前，必读本文件。

---

## 一、威胁模型边界（必须防什么 / 严禁防什么）

### 必须守住的真实安全底线
1. **防客户端并发写坏数据**：清理会话文件或改 SQLite/PB 索引前，检测对应客户端进程与 lockfile，必须离线执行；`Apply` 持有进程间互斥锁。
2. **防误删用户劳动成果**：硬保护非空 `worktrees`、非空 `scratch`、非空 `.user_uploaded`、`brain/` 下非 `.system_generated` 的任何用户文件或未知目录、`sidecar_data`、`plugin_data`、`browser_recordings`、`chapter_titles`、白名单（`keep_ids.txt`）、置顶/星标/归档、正在运行或仍被活跃会话引用的分支。
3. **防路径越界与链接逃逸**：所有删除目标必须通过路径硬围栏校验，拒绝重解析点（Junction/Symlink）与硬链接逃逸；**默认移入 Windows 回收站**，永久删除仅在用户显式选择时执行。
4. **防索引损坏与错误锁死**：修改 `conversation_summaries.db` 与辅助索引（`agyhub_summaries_proto.pb` / `jetbox_summaries_proto.pb`）前必须备份；文件删完后在单次 SQLite 事务内同步移除对应记录；事后复扫只核验本轮目标，**清理纯缓存/旧日志时不得因无关会话库状态触发中断锁**。
5. **双端互防误伤**：只互相读取标准桌面端（`%USERPROFILE%\.gemini\antigravity`）与标准 CLI（`%USERPROFILE%\.gemini\antigravity-cli`）的在册会话 ID，若某单条 ID 仍在另一端活跃或被引用则仅保护该单条，**不得因另一端存在个别 WAL 或未知文件而整批冻结**。

### 严禁踩踏的过度防御红线（违反任一条直接打回返工）
1. **禁止「测试走后门、真机被阉割」**：严禁出现任何 `CompleteRootCoverage`、`GeneratedFixtureBoundary` 或「因为无法证明全盘不存在隐藏便携目录就拒绝真机清理」的逻辑。**真机路径与测试路径必须 100% 共用同一套生产决策代码。**
2. **禁止加密狗式激活与升级锁**：严禁首次启动强制只读锁定、严禁校验旧版 EXE SHA-256、严禁绑定 `ModuleVersionId` 或 NTFS 卷号/FileID、严禁与旧目录永久绑定、严禁要求用户「点准备→关闭→重开」才能清理。新版必须开箱即用，平滑读取已有 `keep_ids.txt`、`state.json`、`ui_prefs.json`。
3. **禁止内核级 Oplock 与密码学过度戏码**：严禁使用 `FSCTL_REQUEST_OPLOCK`、`DeviceIoControl`、unsafe `NativeMemory` 指针租约；严禁对普通聊天索引调用 `CryptographicOperations.ZeroMemory`；严禁在客户端已离线的前提下每删 1 个分组就全盘重扫所有 `.db` 或反复 `sqlite3_serialize` 整库；严禁防「恶意 SQLite 触发器」而对全部非目标行做全列 SHA-256 比对。
4. **禁止单版本硬编码与样本过拟合**：严禁写死 `agy.exe` 版本号/字节大小/SHA-256；严禁写死「只认 1 主 1 子」或「只认 `SUBAGENT_STATE_ALIVE`」；严禁写死 84 字节原始 Protobuf 字节序列或手写多层 Protobuf 字节拼接器（应正常按 Protobuf 字段编号读取）；严禁在生产代码中添加「只展示不执行」的摆设功能（如 `OfficialAgyCommands`）。
5. **禁止律师函式 UI 文案**：界面和提示必须用简短大白话直接告诉用户「可清多少、保留了什么、为什么」，禁止满屏堆砌「暂时无法核实」「不能作为删除证明」等免责废话。

---

## 二、已确认的产品策略（v3.7 瘦身双端版）

- **双端统一深度清理**：Desktop 与 AGY CLI 共用同一套核心清理引擎（通过 `ClientProfile` 参数化数据根目录、辅助索引文件名、缓存与日志目录），拒绝复制两套引擎。
- **统一的 7 天默认规则（界面可调 `IdleDays`）**：
  - 主对话仍在：已结束、无工作成果、无保护且连续闲置满 `IdleDays`（默认 7 天）的子会话，纳入默认清理。
  - 主对话已消失：无工作成果、无保护且连续闲置/消失满 `IdleDays`（默认 7 天）的分支，**直接默认勾选并纳入后台自动清理（默认移入回收站）**；不满 7 天但用户确认刚删过的原对话，保留轻量手动列表供提前勾选清理。
  - CLI 官方删除后残留的 `brain/<uuid>` 目录：采用通用规则支持任意数量子会话——凡确认已删或满 7 天孤立的会话目录，只要目录内仅含 `.system_generated`（及空的 `.user_uploaded`/`scratch`）、无任何用户文件或附件、且无跨端/索引引用，即可整体移入回收站。
- **全自动静默巡检**：Windows 计划任务按周期静默运行，同时处理 Desktop 与 CLI 符合条件的过期子会话、满期无成果孤儿分支、安全缓存与旧日志（默认进回收站）。客户端运行中不强关、不弹窗打扰，仅在真失败或中断锁时限流提醒。

---

## 三、工程协作与 Git 纪律（强制执行）

1. **Git 单仓单线工作**：所有代码改动必须在当前仓库根 `src/`、`tests/` 与清晰的功能分支/`main` 上直接进行。**严禁创建 `development/`、`rcX/` 副本目录，严禁往仓库里放 ISO、虚拟机、重复打包 EXE。**
2. **克制范围，拒绝过度防御**：只做当次任务明确约定的需求范围，不准擅自扩 scope、不准顺手新增红线外的防御层。
3. **减法优先，严控代码体量**：3.6.2 基线为 46 个源码/XAML 文件、21,258 行。目标是在完成瘦身与双端深度清理后总行数**明显低于 3.6.2（控制在 14,000–17,000 行内）**。每轮交付必须报告 `git diff --stat` 与净增删行数。
4. **实测交付**：每轮修改必须通过 `dotnet build src/AntigravityCleaner.csproj -c Release -p:TreatWarningsAsErrors=true`（0 警告 0 错误）及对应隔离自检；**严禁拿用户真实会话做删除测试**；禁止修改 `legacy-python/` 与 `backups/`。
5. **隐私底线**：提交与打包前核对 `.gitignore`，绝不纳入数据库、日志、白名单、缓存、备份、偏好配置或真实会话 ID。
