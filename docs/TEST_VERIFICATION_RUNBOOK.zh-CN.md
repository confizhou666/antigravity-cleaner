# Antigravity Cleaner 3.9.0 独立测试与验收手册

> 语言：[English](TEST_VERIFICATION_RUNBOOK.md) · **简体中文**

本文档用于在**完全隔离的合成目录**中复现 Antigravity Cleaner 3.9.0 的全部安全、并发、故障注入、原生集成、中英双语 WPF 界面、Linux POSIX 与性能回归测试。

> **安全边界**：所有测试套件均在随机临时合成目录中运行，严禁指向真实 `~/.gemini`、`AppData`、`LocalAppData` 或修改真实 Windows 计划任务。

## 1. 环境要求

- Windows 10 / 11 (x64, NTFS)
- .NET 10 SDK (`net10.0-windows`)
- 可选：本地离线 NuGet 缓存（通过 `--source "$env:USERPROFILE\.nuget\packages"` 免外网还原）

## 2. 退出码约定

| 退出码 | 含义 |
| ---: | :--- |
| `0` | 全部用例通过，无失败、无跳过（`WinIntegration` 在 `--strict-known-defects` 下且无已知缺陷） |
| `1` | 存在测试失败（或 `WinIntegration` 在 `--strict-known-defects` 下发现已知缺陷） |
| `4` | 存在跳过项（`SKIP > 0`，例如当前环境无法创建真实 NTFS 联接点或未传入 `--real-recycle-bin`）；CI 不得将退出码 `4` 视为全部通过 |

## 3. 各测试套件编译与运行命令

> 多个清理测试套件共享执行期互斥锁，请**串行**运行各套件，避免跨进程互斥锁争用。

### 3.1 Release 单文件发布与内置自检 (`--self-test`)

```powershell
dotnet publish src/AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false -p:TreatWarningsAsErrors=true -p:UseSharedCompilation=false -o out/app
.\out\app\AntigravityCleaner.exe --version
.\out\app\AntigravityCleaner.exe --self-test
```

### 3.2 并发、大数据集与布局压力回归 (`Pressure`)

```powershell
dotnet build tests/Pressure.csproj -c Release -p:TreatWarningsAsErrors=true -o out/pressure
.\out\pressure\Pressure.exe
```

### 3.3 故障注入与双端安全回归 (`FaultSuite`)

覆盖文件系统/硬链接/联接点异常、SQLite 索引事务回滚与辅助 PB 同步、并发与中断锁、桌面版与 AGY CLI 双端互防（含镜像行过滤与无关 WAL 不误锁）、CLI 孤立 `brain` 目录时间与文件边界、统一 7 天闲置/缺失规则及 10 条安全不变式：

```powershell
dotnet build tests/FaultSuite/FaultSuite.csproj -c Release -p:TreatWarningsAsErrors=true -o out/fault
.\out\fault\FaultSuite.exe
```

### 3.4 Windows 原生集成、计划任务状态机与 WPF UI 回归 (`WinIntegration`)

```powershell
dotnet build tests/WinIntegration/WinIntegration.csproj -c Release -p:TreatWarningsAsErrors=true -o out/winint
# 完整严格验收（仅对测试新建的唯一合成文件执行真实回收站与 NTFS 联接点测试，不清空系统回收站）：
.\out\winint\WinIntegration.exe --only d1,d2,d4 --real-recycle-bin --strict-known-defects
# 验证省略 --real-recycle-bin 时准确返回退出码 4：
.\out\winint\WinIntegration.exe --only d1
```

### 3.5 发布包一致性与隐私门禁检查 (`tools/package.py`)

```powershell
python tools/package.py --check-only
```

### 3.6 Linux CLI 交叉发布与原机自检（`antigravity-cleaner --self-test`）

```bash
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o out/linux-x64
# 在隔离 HOME 与 XDG 目录中验证 POSIX 符号链接、link(2) 硬链接、FreeDesktop Trash、/proc 与 systemd 解析：
mkdir -p /tmp/agc-test/home /tmp/agc-test/cfg /tmp/agc-test/data
HOME=/tmp/agc-test/home XDG_CONFIG_HOME=/tmp/agc-test/cfg XDG_DATA_HOME=/tmp/agc-test/data ./out/linux-x64/antigravity-cleaner --self-test
```

### 3.7 可选：成对性能基准 (`PerfBench`)

```powershell
dotnet build tests/PerfBench/PerfBench.csproj -c Release -p:TreatWarningsAsErrors=true -o out/perf
.\out\perf\PerfBench.exe --scales 10000 --runs 5 --include-ui --data-dir "<abs_temp_dir>"
```

## 4. 隐私与安全核验

- 本仓库及测试套件不包含任何本机数据库、真实会话 UUID、用户目录路径、白名单、日志或备份文件。
- 请勿在公开 Issue 或 PR 中附带本机运行产生的 `logs/`、`backups/`、`keep_ids.txt` 或 `state.json`。
