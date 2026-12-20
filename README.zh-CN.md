<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/banner-zh-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/banner-zh-light.svg">
    <img alt="Antigravity Cleaner — Google Antigravity 桌面版与 AGY CLI 本地安全清理工具" src="docs/assets/banner-zh-dark.svg" width="100%">
  </picture>
</p>

<p align="center">
  <a href="https://github.com/confizhou666/antigravity-cleaner/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/confizhou666/antigravity-cleaner/ci.yml?branch=main&style=flat-square&label=CI&color=FF5A1F&labelColor=1A1A1A" alt="CI 状态"></a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases/latest"><img src="https://img.shields.io/github/v/release/confizhou666/antigravity-cleaner?style=flat-square&label=Release&color=1A1A1A&labelColor=1A1A1A" alt="最新版本"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-1A1A1A?style=flat-square&labelColor=1A1A1A" alt="MIT 开源协议"></a>
  <img src="https://img.shields.io/badge/Platforms-Windows%20x64%20%C2%B7%20Linux%20x64%2Farm64-1A1A1A?style=flat-square&labelColor=1A1A1A" alt="支持平台">
</p>

<p align="center">
  <a href="README.md">English</a> · <strong>简体中文</strong>
  &nbsp;&nbsp;|&nbsp;&nbsp;
  <a href="#下载与快速上手">下载安装</a> · <a href="#清理范围与保护边界">安全边界</a> · <a href="#命令行速查">命令行</a> · <a href="#架构与自动化验证">架构与测试</a> · <a href="#从源码构建">源码构建</a>
</p>

<br>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/home-zh-dark.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/home-zh-light.png">
    <img alt="Antigravity Cleaner 中文界面" src="docs/screenshots/home-zh-dark.png" width="880">
  </picture>
</p>

<p align="center">
  <sub>Windows WPF 原生界面 — 自动适配 GitHub 浅色 / 深色模式 · 顶栏支持 <code>EN</code> / <code>中文</code> 零重扫实时热切换</sub>
</p>

<details>
<summary>查看浅色主题与英文界面预览</summary>
<br>
<table>
  <tr>
    <td><img src="docs/screenshots/home-zh-light.png" alt="中文浅色界面"></td>
    <td><img src="docs/screenshots/home-en-dark.png" alt="英文深色界面"></td>
  </tr>
</table>
</details>

---

## 为什么做这个工具

长期使用 **Google Antigravity 桌面版**（`~/.gemini/antigravity`）与 **AGY CLI**（`~/.gemini/antigravity-cli`）后，已结束的子会话、原对话删除后残留的孤儿分支、Electron / 浏览器缓存、旧更新包和过期 CLI 日志会持续堆积到数 GB。

直接手工删文件夹很容易破坏 `conversation_summaries.db` 与 Protobuf 辅助索引（`agyhub_summaries_proto.pb` / `jetbox_summaries_proto.pb`），误删仍在使用的 `worktrees` 或上传附件，或者误伤另一端客户端正在使用的共享会话。

**Antigravity Cleaner** 直接解析真实的 SQLite 与 Protobuf 索引，强制离线校验与符号链接/硬链接围栏，修改前自动备份索引，并**默认将清理目标移入系统回收站 / FreeDesktop Trash**。

---

## 清理范围与保护边界

| 类别 | 默认处理方式 | 说明 |
|---|---|---|
| **闲置子会话** | 闲置满 **7 天**自动清理（可调） | 仅限已结束、无工作成果且无保护标记的子会话。 |
| **孤儿分支** | 整组闲置满 **7 天**自动清理（可调） | 按整组最近活动时间判断；同组只要有任一成员受保护，整组保留。未满 7 天的近期分组仅支持手动确认。 |
| **应用与浏览器缓存** | 安全清理 | 保留登录态、Cookie 与站点数据，仅清可重建缓存。 |
| **日志、崩溃转储与旧更新包** | 清理过期项 | 覆盖桌面端过期锁文件/旧安装包及 AGY CLI 的 `cli-*.log` / 崩溃日志。 |
| **CLI 孤立 `brain/<uuid>`** | 到期且纯系统目录时清理 | 仅限只含 `.system_generated`（及空的 `.user_uploaded`/`scratch`）且无跨端引用的目录。 |
| **活跃 / 置顶 / 星标 / 归档会话** | **始终硬保护** | 绝不自动清理，并在「保留」页逐条列出保护原因。 |
| **用户工作成果** | **始终硬保护** | 非空 `worktrees`、`.user_uploaded`、`scratch`（高风险仅手动勾选）、`brain/` 下任何未知用户文件、`sidecar_data`、`plugin_data`、`browser_recordings`、`chapter_titles`、`conversations_precompact`。 |
| **跨端会话与 `keep_ids.txt`** | **始终硬保护** | 桌面版与 CLI 互相读取对方活跃会话 ID 做单条防误伤；另一端存在无关 WAL 不会整批冻结清理。 |

---

## 下载与快速上手

所有正式发布包与统一 `SHA256SUMS.txt` 均由 GitHub Actions 自动编译验证并发布在 [**GitHub Releases**](https://github.com/confizhou666/antigravity-cleaner/releases/latest)。

| 平台与版本 | 发布包 | 运行环境要求 |
|---|---|---|
| **Windows x64（免装环境独立版）** | `AntigravityCleaner-<版本>-win-x64-standalone.zip` | 无需安装 .NET（自包含界面 + CLI） |
| **Windows x64（精简版，约 1.6 MB）** | `AntigravityCleaner-<版本>-win-x64.zip` | [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) |
| **Linux x64（单文件 CLI）** | `antigravity-cleaner-<版本>-linux-x64.tar.gz` | 无需安装 .NET（独立自包含单文件） |
| **Linux arm64（单文件 CLI）** | `antigravity-cleaner-<版本>-linux-arm64.tar.gz` | 无需安装 .NET（独立自包含单文件） |

### Windows

1. 解压到任意可写目录并双击 `AntigravityCleaner.exe`。首次启动仅执行只读扫描，不会删除任何文件，也不会自动创建计划任务。
2. 若本机同时安装 AGY CLI，顶栏自动出现 **桌面版 / AGY CLI** 瞬切按钮（后台静默预热 + 快照复用，零闪白）。
3. 正常退出目标客户端，核对分类后点 **检查清单** 确认清理（默认移入 Windows 回收站）。

### Linux（`x64` / `arm64`）

```bash
tar -xzf antigravity-cleaner-*-linux-x64.tar.gz
chmod +x ./antigravity-cleaner

# 只读预览（默认桌面版，加 --profile cli 切到 AGY CLI）
./antigravity-cleaner --dry-run --json
./antigravity-cleaner --profile cli --dry-run --json

# 执行清理（默认移入 FreeDesktop Trash 1.0）
./antigravity-cleaner --profile cli --apply

# 可选：注册无 root 的 systemd --user 定时巡检（每 7 天，回收站模式）
./antigravity-cleaner --install-task --interval-days 7 --idle-days 7 --recycle-bin
```

<details>
<summary>核验下载文件 SHA-256 校验值</summary>

```powershell
# Windows (PowerShell)
Get-FileHash .\AntigravityCleaner-*-win-x64*.zip -Algorithm SHA256
```

```bash
# Linux
sha256sum -c SHA256SUMS.txt --ignore-missing
```

</details>

---

## 命令行速查

Windows（`AntigravityCleaner.exe`）与 Linux（`antigravity-cleaner`）共用同一套命令入口（`src/Core/CliRunner.cs`）：

```text
--profile desktop|cli       指定清理目标端（默认 desktop）
--dry-run [--json]          只读扫描与预览（可选 JSON 输出）
--apply [--yes]             执行清理（默认移入回收站 / FreeDesktop Trash）
--idle-days <N>             临时覆盖闲置天数阈值（默认 7 天）
--audit                     只读检查 SQLite 索引与磁盘存储一致性
--inspect-interrupted       查看中断锁明细（只读，不修改文件）
--install-task              注册系统原生定时巡检（Windows 计划任务 / systemd --user）
--uninstall-task            卸载系统原生定时巡检
--self-test                 在隔离临时目录运行完整安全与系统边界自检
--version                   查看版本号
```

---

## 核心安全保障

| 保护层 | 实现方式 |
|---|---|
| **严格离线校验** | 清理会话或索引前通过 Win32 Toolhelp（Windows）或 `/proc`（Linux）及 lockfile 检测运行状态，绝不强行结束正在工作的客户端。 |
| **路径与链接硬围栏** | 仅允许操作白名单内的 Antigravity 子目录；通过 Win32 原生句柄（Windows）与 `statx` + 分架构精确 `O_NOFOLLOW`（Linux）拦截符号链接、NTFS 联接点与多硬链接（`nlink > 1`）。 |
| **回收站优先** | 默认移入系统回收站 / FreeDesktop Trash 1.0（独占 `.trashinfo` + 同设备原子移动）；Linux 遇到跨文件系统挂载点时直接安全拒删，绝不偷偷回退为永久删除。 |
| **索引备份与事务回滚** | 改库前自动备份 `conversation_summaries.db` 与 `.pb` 辅助索引，单事务移除目标记录并做本轮只读复核，异常时触发可核查的中断锁。 |
| **零常驻自动巡检** | 可选调用系统原生定时任务（Windows 计划任务 / Linux `systemd --user`），零托盘常驻、成功零弹窗，仅在真实故障或中断锁时限流提醒。 |

完整安全边界与恢复流程见 [docs/SAFETY.md](docs/SAFETY.md)。

---

## 架构与自动化验证

```text
src/
├── Core/                     纯 net10.0 核心引擎（零 UI 依赖）
│   ├── CleanerEngine.cs      双端统一扫描、策略、索引同步与复核
│   ├── CliRunner.cs          Windows / Linux 共用命令行分发器
│   ├── Perf/                 Win32 原生句柄与 Linux statx / /proc 后端
│   ├── SafeDeleter.*.cs      Windows 回收站与 Linux FreeDesktop Trash 1.0
│   └── SchedulerHelper.*.cs  Windows 计划任务与 Linux systemd --user
├── AntigravityCleaner.csproj Windows x64 WPF + CLI（原生字体，中英实时热切换）
└── Cli/                      Linux x64 / arm64 独立单文件 CLI
```

每次推送至 `main` 或打发版标签，GitHub Actions（`windows-latest` + `ubuntu-latest`）都会在 `-p:TreatWarningsAsErrors=true` 下自动执行全套隔离验证：

- **Windows（620 项实测）**：`--self-test`（162）· `Pressure` 万级会话压力测试（19）· `FaultSuite` 故障注入与双端互防（165）· `WinIntegration` 真实回收站、NTFS 联接点、计划任务与中英双语 100%–150% DPI 界面回归（274）
- **Linux（171 项实测）**：原生 `ext4` 环境 `--self-test`，覆盖 POSIX 符号链接、`link(2)` 硬链接、`statx`、FreeDesktop Trash 与跨设备拒删、`/proc` 进程分类与 `systemd --user` 单元解析

> **平台说明**：Windows（`x64`）与 Linux（`x64` / `arm64`）均为原生内核实测支持。核心库 `src/Core` 为纯 `net10.0`，欢迎有 Mac 设备的开发者贡献 macOS CLI 后端 PR，详见 [CONTRIBUTING.md](CONTRIBUTING.md)。

---

## 从源码构建

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，不依赖任何第三方字体文件或闭源二进制：

```powershell
# Windows WPF + CLI（框架依赖版）
dotnet publish src/AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false -p:TreatWarningsAsErrors=true -o publish/win-x64

# Linux x64 单文件 CLI（支持在 Windows 或 Linux 直接交叉发布）
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o publish/linux-x64
```

完整构建与验收步骤见 [docs/BUILD.md](docs/BUILD.md) 与 [docs/TEST_VERIFICATION_RUNBOOK.md](docs/TEST_VERIFICATION_RUNBOOK.md)。

---

## 文档与开源协议

- [English README](README.md) · [详细快速入门与恢复指南](docs/QUICKSTART.md)
- [清理范围、保护与限制](docs/SAFETY.md) · [更新日志](CHANGELOG.md)
- [贡献指南](CONTRIBUTING.md) · [安全披露政策](SECURITY.md)
- [MIT 开源协议](LICENSE) · [第三方组件声明](THIRD_PARTY_NOTICES.md)

<sub>独立社区开源项目，与 Google 无隶属关系。提交公开 Issue 时请勿附带本机 <code>logs/</code>、<code>backups/</code>、<code>keep_ids.txt</code> 或未脱敏预览。</sub>
