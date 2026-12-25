# Antigravity Cleaner 1.0.0

> 语言：[English](QUICKSTART.md) · **简体中文**

**Windows x64（桌面版 + CLI）与 Linux x64/arm64（CLI）快速入门**

支持 **Antigravity 桌面版** 与 **AGY CLI** 双端安全清理，独立社区开源项目（MIT License），与 Google 无隶属关系。Windows 界面支持**中 / 英文即时切换**（首次启动自动跟随系统语言）。

## 1. 打开后先看这里

推荐运行 `AntigravityCleaner-1.0.0-Setup.exe` 一键安装到当前用户目录（免装 .NET，卸载自动保留设置与白名单）；如使用便携压缩包，把程序解压到任意可写目录（不要放到 `Program Files` 等只读目录），双击 `AntigravityCleaner.exe`。首次启动只会只读扫描，**不会**自动删除任何文件，也不会自动注册计划任务。

- **从旧便携版迁移**：把旧目录里的 `keep_ids.txt` 复制到新目录即可无缝继承保护名单；若曾开启过自动巡检，打开新版点 **自动巡检 → 切换至本程序** 即可更新任务路径。

- **双端切换**：如果本机同时检测到 AGY CLI 数据目录，顶栏会出现「桌面版 / AGY CLI」切换按钮；切换后会重新扫描，手动清理只针对当前选中的一端。
- **已选项目占用**：表示当前勾选的待处理预计容量，不是已经释放的空间。左侧勾选决定本次清理范围，右侧搜索只做界面筛选，隐藏的已选项目仍在本次清单内。
- **保留页**：列出所有被保护的活跃主会话、子会话及原因（如正在运行、置顶/星标/归档、含有工作文件或附件、保护名单、或另一端仍在使用）。

## 2. 统一的 7 天闲置规则（天数可调）

- **主对话仍在**：已结束、无工作成果、无保护且连续闲置满设定天数（默认 7 天）的子会话，会自动纳入默认清单。
- **主对话已消失**：按整组最近活动时间计算，满设定天数且整组无工作成果/保护的孤儿分支，会直接纳入默认清单与自动巡检（默认移入回收站）；同组只要有任一成员受保护，整组保留。
- **近期刚删的原对话（未满设定天数）**：默认不勾选，可点击「查看并确认」按原对话分组查看：
  - 确认刚删过某组原对话，可勾选该组提前加入本轮清单；
  - 想先跳过，点「暂时跳过」（仅本次窗口有效）；
  - 想长期保护，点「加入保护名单」（规则按完整会话 ID 保存在本地 `keep_ids.txt`，可在「保留 → 手动保护规则」随时撤销）。
- **AGY CLI 专项清理**：同时覆盖过期 `cli-*.log` / 崩溃日志，以及已到期且仅剩 `.system_generated`（无用户文件或附件）的残留 `brain/<uuid>` 目录，自动保留 `conversations_precompact`。

## 3. 执行清理与恢复说明

1. 勾选需要处理的分类后，点击 **检查清单**。旧版目录、临时 Scratch 等可能含工作成果的类别默认不勾选。
2. 清理会话前请先正常退出对应客户端（程序不会强行结束正在工作的客户端）。
3. **默认移入 Windows 回收站**（清空回收站前可随时还原，也仍占用磁盘空间）；仅在你显式切换为「永久删除」时才不可从回收站恢复。
4. 清理前会自动备份索引库（`conversation_summaries.db` 与对应 `.pb` 辅助索引），清理后自动只读复查本轮目标。

| 界面提示 | 建议操作 |
|---|---|
| 对应客户端正在运行 | 先保留现状，保存工作并正常退出客户端后点「重新扫描」。 |
| 存在未核实索引 / 读库受限 | 相关会话已自动保护跳过；客户端退出后重新扫描或查看日志排查。 |
| 提示「上次清理未完成」 | 点「核对上次清理」查看实际残留，确认无误后再点「我已核对，解除锁定」（仅归档记录并重扫，不会续删）。 |

> **恢复提示**：如需还原误删文件，先关闭自动巡检并退出客户端，优先从 Windows 回收站直接还原；索引备份仅覆盖会话摘要索引，不包含聊天附件或工作区文件，请勿直接覆盖较新索引。

## 4. 自动巡检（可选，默认关闭）

在界面点「自动巡检」即可一键开启或关闭 Windows 计划任务（`AntigravityAutoCleaner`）：

- 同一项计划任务按设定周期（默认每 7 天）静默巡检 **桌面版 + AGY CLI** 两端。
- 默认移入回收站，仅清理到期的闲置子会话、满期无成果孤儿分支、安全缓存与旧日志。
- 客户端运行中不强关、不弹窗打扰，默认仅在真实失败或中断锁时限流提醒。

## 5. 命令行速查

> 在 Windows PowerShell 中调用命令行模式时，建议末尾加上 `| Out-Host`（或 `| Out-String`），让 PowerShell 同步等待命令结束并正确拿到 `$LASTEXITCODE`；命令行输出默认跟随系统语言，也可用 `--lang zh` / `--lang en` 手动指定。

```powershell
# 桌面版只读预览（JSON，默认桌面端）
.\AntigravityCleaner.exe --dry-run --json | Out-Host

# AGY CLI 只读预览与清理
.\AntigravityCleaner.exe --profile cli --dry-run --json | Out-Host
.\AntigravityCleaner.exe --profile cli --apply | Out-Host

# 只读审计 / 核对中断锁 / 查看帮助与版本
.\AntigravityCleaner.exe --audit | Out-Host
.\AntigravityCleaner.exe --inspect-interrupted | Out-Host
.\AntigravityCleaner.exe --help | Out-Host
.\AntigravityCleaner.exe --version | Out-Host
```

```bash
# Linux CLI（antigravity-cleaner）同样支持全部核心命令与 --install-task（systemd --user）
./antigravity-cleaner --profile cli --dry-run --json
./antigravity-cleaner --profile cli --apply
./antigravity-cleaner --self-test
```

> 请勿把程序生成的 `logs/`、`backups/`、`keep_ids.txt`、`state.json` 或未脱敏预览提交到公开 Issue。

## 6. 从源码构建

完整构建与验收命令见 [docs/BUILD.zh-CN.md](BUILD.zh-CN.md) 与 [docs/TEST_VERIFICATION_RUNBOOK.zh-CN.md](TEST_VERIFICATION_RUNBOOK.zh-CN.md)。程序使用 Windows 原生字体栈，不捆绑第三方字体文件；项目许可证见 [LICENSE](../LICENSE)，第三方组件声明见 [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md)。
