<div align="center">

<a href="https://confizhou666.github.io/antigravity-cleaner/">
  <img src="docs/assets/logo.svg" width="96" height="96" alt="Antigravity Cleaner 图标">
</a>

<h1>Antigravity Cleaner</h1>

<p><strong>把 Google Antigravity 悄悄吃掉的磁盘空间安全地要回来，不弄坏你的对话记录。</strong></p>

<p>免费开源 · 桌面版 + AGY CLI 都支持 · Windows 图形界面 / Linux 命令行 · 默认全部进回收站，随时可恢复</p>

<p>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases/latest"><img src="https://img.shields.io/github/v/release/confizhou666/antigravity-cleaner?style=flat-square&color=22C55E" alt="最新版本"></a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/confizhou666/antigravity-cleaner/ci.yml?branch=main&style=flat-square&label=CI%20%C2%B7%20791%20tests" alt="CI 状态"></a>
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0EA5E9?style=flat-square" alt="支持 Windows 与 Linux">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-F59E0B?style=flat-square" alt="MIT 开源协议"></a>
</p>

<p>
  <a href="#30-秒上手"><b>30 秒试用（只读）</b></a> ·
  <a href="#安全吗"><b>安全吗？</b></a> ·
  <a href="#下载与命令行"><b>下载安装</b></a> ·
  <a href="https://confizhou666.github.io/antigravity-cleaner/">交互官网</a> ·
  <a href="README.md">English</a>
</p>

<a href="https://confizhou666.github.io/antigravity-cleaner/">
  <img src="docs/assets/hero-showcase-zh.png" width="860" alt="Antigravity Cleaner 主界面：按分类显示可回收空间，深浅两种主题">
</a>

</div>

---

## 问题在哪

天天用 Google Antigravity 桌面版或 AGY CLI，`~/.gemini/` 会越来越大：

- 已经结束、再也不会打开的**子代理（subagent）对话**
- 删掉对话后残留的**孤儿分支**
- Chromium / Electron **缓存**和旧的**更新安装包**
- 过期的 **CLI 日志**，以及 SQLite 数据库里的空闲页

手动删文件夹也行，但 Antigravity 用 `conversation_summaries.db` 和 Protobuf 缓存记录你的对话列表。删错一个目录，索引就会错位、对话打不开，或者把还在用的 `worktree` 一起删掉。

**Antigravity Cleaner 读取同一份索引，判断哪些真正可以删，然后移进回收站。** 只要你不清空回收站，就没有任何东西被永久删除。

## 30 秒上手

1. 从 [**Releases**](https://github.com/confizhou666/antigravity-cleaner/releases/latest) 下载 **`AntigravityCleaner-<版本>-Setup.exe`**（推荐，一键安装到当前用户目录，免装 .NET），或下载便携版 **`AntigravityCleaner-<版本>-win-x64-standalone.zip`** 解压到任意可写目录。
2. 打开 **Antigravity Cleaner**。**首次扫描只读**：不删文件、不装计划任务，只告诉你每一类各占多少空间（如果本机同时装了桌面版与 AGY CLI，可在顶栏一键切换）。
3. 想清理？先正常退出 Antigravity，点 **检查清单** 确认即可。文件全部移入回收站。

习惯命令行或使用 Linux？直接看 [下载与命令行](#下载与命令行)。

> [!NOTE]
> Windows 程序暂未做代码签名，SmartScreen 可能提示“Windows 已保护你的电脑”。点 **更多信息 &rarr; 仍要运行** 即可；也可以用 `SHA256SUMS.txt` 校验压缩包，或[从源码构建](#从源码构建)。

## 安全吗

| 保证 | 具体含义 |
| --- | --- |
| **先只读** | 扫描和预览不修改任何东西。 |
| **默认进回收站** | 清理的文件进入 Windows 回收站或 Linux FreeDesktop 回收站，随时可恢复；改动 SQLite 与 `.pb` 索引前自动备份。 |
| **绝不碰你的成果** | 运行中的客户端、置顶 / 星标 / 归档的对话、非空 `worktrees`、上传的附件、`conversations_precompact`、`brain/` 下的未知文件一律保护。高风险的 `scratch` 与旧版目录默认不勾选（仅按需手动展开），自动巡检绝不触碰。 |
| **7 天缓冲期** | 只有闲置满 7 天（可调）的已结束子代理和整组孤儿分支会被自动清理，更近删除的分组需要你手动确认。 |
| **不走危险捷径** | 拒绝处理符号链接、NTFS 联接点和多硬链接文件（`nlink > 1`），Linux 跨挂载点拒删且绝不退化成 `rm -rf`。 |
| **构建可核验** | 发布包由 GitHub Actions 从公开源码编译，附 `SHA256SUMS.txt`；每次发版自动跑通 791 项原生测试。 |

详见：[安全边界与限制](docs/SAFETY.zh-CN.md) · [快速入门与文件恢复](docs/QUICKSTART.zh-CN.md)

## 功能

- **桌面版 + AGY CLI 一个工具搞定**：顶栏一键切换，清理一端绝不误伤另一端正在用的会话。
- **Windows 和 Linux**：Windows x64 图形界面 + 命令行，Linux x64 / arm64 独立单文件命令行。
- **中文 / English**：顶栏一键切换界面语言，无需重启、无需重扫。
- **可选定时清理**：使用原生 Windows 计划任务或无 root 的 `systemd --user` 定时器；无托盘图标、无后台常驻进程，仅出错时限流提醒。
- **深浅双色双墨界面**：核验清理成功的条目会在原位消散成无重力微粒（可在[官网交互区](https://confizhou666.github.io/antigravity-cleaner/#playground)直接点击体验），自动遵循 Windows“减少动画”设置。

---

## 下载与命令行

前往 [**GitHub Releases**](https://github.com/confizhou666/antigravity-cleaner/releases/latest) 获取最新压缩包与统一 `SHA256SUMS.txt`：

| 平台与版本 | 发布包 | 环境要求 |
| --- | --- | --- |
| **Windows x64（一键安装版，推荐）** | `AntigravityCleaner-<版本>-Setup.exe` | 无需安装 .NET（当前用户免管理员安装，约 60 MB） |
| **Windows x64（免装环境便携版）** | `AntigravityCleaner-<版本>-win-x64-standalone.zip` | 无需安装 .NET（自包含界面 + CLI，约 61 MB） |
| **Windows x64（精简版，约 1.6 MB）** | `AntigravityCleaner-<版本>-win-x64.zip` | [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) |
| **Linux x64（单文件 CLI）** | `antigravity-cleaner-<版本>-linux-x64.tar.gz` | 无需安装 .NET（独立单文件） |
| **Linux arm64（单文件 CLI）** | `antigravity-cleaner-<版本>-linux-arm64.tar.gz` | 无需安装 .NET（独立单文件） |

### Windows 命令行

```powershell
# 桌面版 / AGY CLI 只读 JSON 预览（PowerShell 下加 | Out-Host 同步等待）
.\AntigravityCleaner.exe --dry-run --json | Out-Host
.\AntigravityCleaner.exe --profile cli --dry-run --json | Out-Host

# 执行清理（默认移入系统回收站）
.\AntigravityCleaner.exe --profile cli --apply | Out-Host

# 只读审计、中英帮助（--lang zh|en）与内置隔离自检
.\AntigravityCleaner.exe --audit | Out-Host
.\AntigravityCleaner.exe --help | Out-Host
.\AntigravityCleaner.exe --self-test | Out-Host
```

### Linux（`x64` / `arm64` 单文件 CLI）

```bash
tar -xzf antigravity-cleaner-*-linux-x64.tar.gz
chmod +x ./antigravity-cleaner

# 只读预览与回收站清理（FreeDesktop Trash 1.0）
./antigravity-cleaner --profile cli --dry-run --json
./antigravity-cleaner --profile cli --apply

# 可选：注册无 root 的 systemd --user 定时巡检（每 7 天，回收站模式）
./antigravity-cleaner --install-task --interval-days 7 --idle-days 7 --recycle-bin
```

<details>
<summary>核验下载包 SHA-256 校验和</summary>

```powershell
# Windows
Get-FileHash .\AntigravityCleaner-*-Setup.exe, .\AntigravityCleaner-*-win-x64*.zip -Algorithm SHA256
```

```bash
# Linux
sha256sum -c SHA256SUMS.txt --ignore-missing
```

</details>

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
├── AntigravityCleaner.csproj Windows x64 WPF + CLI（深浅色界面，中英热切换）
└── Cli/                      Linux x64 / arm64 独立单文件 CLI
```

所有代码改动均在 `-p:TreatWarningsAsErrors=true` 下自动跑通 **791 项双端原生测试**：

- **Windows（620 项 PASS）**：`--self-test`（162）· `Pressure` 万级会话压测（19）· `FaultSuite` 故障注入与双端互防（165）· `WinIntegration` 真实回收站、NTFS 联接点、计划任务与中英双语 100%–150% DPI 布局回归（274）
- **Linux（171 项 PASS）**：原生 `ext4` `--self-test`，覆盖 POSIX 符号链接、`link(2)` 硬链接、`statx`、FreeDesktop Trash 与跨设备拒删、`/proc` 进程分类与 `systemd --user` 单元解析

### 从源码构建

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)：

```powershell
dotnet publish src/AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false -p:TreatWarningsAsErrors=true -o publish/win-x64
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o publish/linux-x64
```

> **平台说明**：Windows（`x64`）与 Linux（`x64` / `arm64`）均为原生内核实测支持。核心引擎 `src/Core` 为纯 `net10.0`，欢迎有 Mac 设备的开发者贡献 macOS CLI 后端 PR，详见 [CONTRIBUTING.md](CONTRIBUTING.md)。

---

## 文档与社区

- [独立交互官网](https://confizhou666.github.io/antigravity-cleaner/) · [English README](README.md)
- [详细快速入门与恢复指南](docs/QUICKSTART.zh-CN.md) · [安全边界与限制](docs/SAFETY.zh-CN.md)
- [源码构建指南](docs/BUILD.zh-CN.md) · [测试与验收手册](docs/TEST_VERIFICATION_RUNBOOK.zh-CN.md)
- [更新日志](CHANGELOG.zh-CN.md) · [贡献指南](CONTRIBUTING.md) · [安全披露政策](SECURITY.md)
- [MIT 开源协议](LICENSE) · [第三方组件声明](THIRD_PARTY_NOTICES.md)

<div align="center">
  <br>
  <sub>独立社区开源项目，与 Google 无隶属关系。提交公开 Issue 时请勿附带本机 <code>logs/</code>、<code>backups/</code>、<code>keep_ids.txt</code> 或未脱敏预览。</sub>
</div>
