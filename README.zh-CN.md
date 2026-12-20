<div align="center">

<a href="https://confizhou666.github.io/antigravity-cleaner/">
  <img src="docs/assets/logo.svg" width="116" height="116" alt="Antigravity Cleaner Logo">
</a>

<h1>Antigravity Cleaner</h1>

<p><strong>面向 Google Antigravity 桌面版与 AGY CLI 的安全本地存储清理工具。</strong><br>
默认移入系统回收站 / FreeDesktop Trash · 顶栏 <code>EN</code> / <code>中文</code> 零重扫热切换 · 零后台常驻托盘。</p>

<p>
  <a href="https://confizhou666.github.io/antigravity-cleaner/">
    <img src="https://img.shields.io/badge/Official_Website-访问官网-FF5A1F?style=for-the-badge&logo=googlechrome&logoColor=white&labelColor=111114" alt="访问官网">
  </a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases/latest">
    <img src="https://img.shields.io/github/v/release/confizhou666/antigravity-cleaner?style=for-the-badge&logo=github&color=22C55E&labelColor=111114" alt="最新版本">
  </a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/actions/workflows/ci.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/confizhou666/antigravity-cleaner/ci.yml?branch=main&style=for-the-badge&logo=githubactions&logoColor=white&label=CI%20791%20项实测&labelColor=111114" alt="CI 状态">
  </a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases">
    <img src="https://img.shields.io/github/downloads/confizhou666/antigravity-cleaner/total?style=for-the-badge&logo=github&color=0EA5E9&labelColor=111114" alt="下载次数">
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/License-MIT-F59E0B?style=for-the-badge&logo=opensourceinitiative&logoColor=white&labelColor=111114" alt="MIT 开源协议">
  </a>
</p>

<p>
  <a href="README.md">English</a> · <strong>简体中文</strong>
</p>

<br>

<a href="https://confizhou666.github.io/antigravity-cleaner/">
  <img src="docs/assets/hero-showcase-zh.png" width="900" alt="Antigravity Cleaner v3.9 双墨深浅双主题界面">
</a>

<br><br>

<table>
  <tr>
    <td align="center" width="20%"><a href="#为什么需要它"><b>01 · 解决痛点</b></a></td>
    <td align="center" width="20%"><a href="#原位粒子消散动效"><b>02 · 消散动效</b></a></td>
    <td align="center" width="20%"><a href="#核心能力"><b>03 · 核心能力</b></a></td>
    <td align="center" width="20%"><a href="#下载与快速上手"><b>04 · 下载使用</b></a></td>
    <td align="center" width="20%"><a href="#架构与自动化验证"><b>05 · 架构验证</b></a></td>
  </tr>
</table>

</div>

---

## 为什么需要它

<table>
<tr>
<td width="56%">

重度使用 **Google Antigravity 桌面版**（`~/.gemini/antigravity`）与 **AGY CLI**（`~/.gemini/antigravity-cli`）一两周后，已结束的子会话、原对话删除后残留的孤儿分支、Electron / 浏览器缓存、旧更新安装包和过期日志会悄悄堆积到数 GB 甚至几十 GB。

直接手工删文件夹很容易把 `conversation_summaries.db` 与 Protobuf 辅助索引（`agyhub_summaries_proto.pb` / `jetbox_summaries_proto.pb`）搞坏，或者误伤仍在使用的 `worktrees`、上传附件和另一端共享会话。

**Antigravity Cleaner** 直接核验真实 SQLite 与 Protobuf 索引，强制离线检查与符号链接/硬链接围栏，修改前自动备份索引，并**默认将清理目标移入系统回收站 / FreeDesktop Trash**。

</td>
<td width="44%">

```mermaid
flowchart TB
    subgraph manual["手工直删 ~/.gemini"]
        direction TB
        m1["盲目删除目录"] --> m2["SQLite 与 .pb 索引错位"]
        m2 --> m3["误伤 worktrees / 跨端活跃会话"]
    end
    subgraph cleaner["Antigravity Cleaner"]
        direction TB
        c1["离线校验与双端互防"] --> c2["索引备份 + 移入回收站"]
        c2 --> c3["单事务同步与事后复核"]
    end
```

</td>
</tr>
</table>

---

## 原位粒子消散动效

核实清理成功的条目会在屏幕原像素位置解体成微粒向上消散，同时比例存储条平滑收拢至剩余受保护容量（自动尊重 Windows **减少动画** 设置）。

<div align="center">
  <img src="docs/assets/demo-dissolve.svg" width="880" alt="原位粒子消散动效演示">
</div>

<p align="center">
  <sub>前往 <a href="https://confizhou666.github.io/antigravity-cleaner/#playground">独立官网交互体验区</a>，可直接在浏览器中亲自点击体验消散效果。</sub>
</p>

---

## 核心能力

<table>
  <tr>
    <td width="33%" valign="top">
      <h3>桌面版 + AGY CLI 单核统一</h3>
      纯 <code>.NET 10</code> 核心同时治理 <code>~/.gemini/antigravity</code> 与 <code>~/.gemini/antigravity-cli</code>。顶栏精密轨道一键瞬切，两端互读活跃会话 ID，绝不误伤对端正在使用的会话。
    </td>
    <td width="33%" valign="top">
      <h3>直觉统一的 7 天闲置规则</h3>
      已结束子会话与原对话已删的孤儿分支，满 7 天（可调）且无工作成果即自动纳入清理与巡检；未满 7 天的近期分组留在左轨提示条，仅由你手动确认。
    </td>
    <td width="33%" valign="top">
      <h3>回收站优先与链接围栏</h3>
      默认移入 Windows 回收站或 Linux FreeDesktop Trash 1.0。阻断符号链接、NTFS 联接点与多硬链接（<code>nlink &gt; 1</code>）；Linux 跨挂载点安全拒删，绝不偷偷变 <code>rm -rf</code>。
    </td>
  </tr>
  <tr>
    <td width="33%" valign="top">
      <h3>劳动成果自动硬保护</h3>
      绝不强关运行中客户端，硬保护置顶/星标/归档、非空 <code>worktrees</code>、<code>.user_uploaded</code>、<code>scratch</code>（按需）、<code>brain/</code> 下未知用户文件、<code>conversations_precompact</code> 与 <code>keep_ids.txt</code>。
    </td>
    <td width="33%" valign="top">
      <h3>双墨精工界面 · 中英热切换</h3>
      暗色阳极黑铝 + 浅色温润纸感，使用 Windows 原生字体栈（零第三方字体捆绑）。顶栏 <code>EN / 中文</code> 即点即切，无需重启、不重扫磁盘。
    </td>
    <td width="33%" valign="top">
      <h3>零常驻原生定时巡检</h3>
      可选注册 Windows 计划任务（<code>AntigravityAutoCleaner</code>）或 Linux <code>systemd --user</code> 定时器，零后台托盘、成功零弹窗，仅在真实异常或中断锁时限流提醒。
    </td>
  </tr>
</table>

---

## 下载与快速上手

所有官方发布包均由 GitHub Actions（`windows-latest` 与 `ubuntu-latest`）从公开源码自动编译验证，并附统一 `SHA256SUMS.txt` 发布于 [**GitHub Releases**](https://github.com/confizhou666/antigravity-cleaner/releases/latest)。

| 平台与版本 | 发布包 | 环境要求 |
| --- | --- | --- |
| **Windows x64（免装环境独立版）** | `AntigravityCleaner-<版本>-win-x64-standalone.zip` | 无需安装 .NET（自包含界面 + CLI） |
| **Windows x64（精简版，约 1.6 MB）** | `AntigravityCleaner-<版本>-win-x64.zip` | [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) |
| **Linux x64（单文件 CLI）** | `antigravity-cleaner-<版本>-linux-x64.tar.gz` | 无需安装 .NET（独立单文件） |
| **Linux arm64（单文件 CLI）** | `antigravity-cleaner-<版本>-linux-arm64.tar.gz` | 无需安装 .NET（独立单文件） |

### Windows（桌面界面 + 命令行）

1. 解压到任意可写目录并双击 `AntigravityCleaner.exe`（首次启动仅执行只读扫描，不删文件、不建计划任务）。
2. 若本机安装了 AGY CLI，顶栏精密轨道可一键瞬切 **桌面版 / AGY CLI**（后台预热 + 内存快照复用）。
3. 正常退出目标客户端，核对分类后点 **检查清单** 确认回收。

```powershell
# 桌面版 / AGY CLI 只读 JSON 预览
.\AntigravityCleaner.exe --dry-run --json
.\AntigravityCleaner.exe --profile cli --dry-run --json

# 执行清理（默认移入系统回收站）
.\AntigravityCleaner.exe --profile cli --apply

# 只读审计与内置隔离自检
.\AntigravityCleaner.exe --audit
.\AntigravityCleaner.exe --self-test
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
Get-FileHash .\AntigravityCleaner-*-win-x64*.zip -Algorithm SHA256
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
├── AntigravityCleaner.csproj Windows x64 WPF + CLI（双墨界面，中英热切换）
└── Cli/                      Linux x64 / arm64 独立单文件 CLI
```

每次提交与发版标签均在 `-p:TreatWarningsAsErrors=true` 下自动跑通 **791 项双端测试**：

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

- [独立官网](https://confizhou666.github.io/antigravity-cleaner/) · [English README](README.md)
- [详细快速入门与恢复指南](docs/QUICKSTART.md) · [安全边界与限制](docs/SAFETY.md)
- [源码构建指南](docs/BUILD.md) · [测试与验收手册](docs/TEST_VERIFICATION_RUNBOOK.md)
- [更新日志](CHANGELOG.md) · [贡献指南](CONTRIBUTING.md) · [安全披露政策](SECURITY.md)
- [MIT 开源协议](LICENSE) · [第三方组件声明](THIRD_PARTY_NOTICES.md)

<div align="center">
  <br>
  <sub>独立社区开源项目，与 Google 无隶属关系。提交公开 Issue 时请勿附带本机 <code>logs/</code>、<code>backups/</code>、<code>keep_ids.txt</code> 或未脱敏预览。</sub>
</div>
