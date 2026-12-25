# 构建与运行（Windows & Linux）

> 语言：[English](BUILD.md) · **简体中文**

## Windows x64（桌面版 WPF + CLI）

运行框架依赖版需 x64 的 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（GitHub Release 同时提供免装运行时的 Standalone 独立版）；编译需要 Windows 及 .NET 10 SDK。

```powershell
dotnet restore .\src\AntigravityCleaner.csproj -r win-x64
dotnet publish .\src\AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false --no-restore -p:TreatWarningsAsErrors=true -o .\publish\win-x64
.\publish\win-x64\AntigravityCleaner.exe --version | Out-String
```

如需构建免装 .NET 运行时的压缩独立单文件版（约 63 MB）：

```powershell
dotnet publish .\src\AntigravityCleaner.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:TreatWarningsAsErrors=true -o .\publish\win-x64-standalone
```

如需构建 Windows 一键安装包（`AntigravityCleaner-1.0.0-Setup.exe`，需 Inno Setup 6/7）：

```powershell
pwsh -NoProfile -File .\src\Installer\build.ps1 -AlsoPortableZip
```

## Linux x64 / arm64（纯 CLI：`antigravity-cleaner`）

可在 Linux 或 Windows（交叉发布）上使用 .NET 10 SDK 构建自包含单文件：

```bash
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o ./publish/linux-x64
./publish/linux-x64/antigravity-cleaner --version
```

ARM64 只需将 `-r linux-x64` 替换为 `-r linux-arm64`。

## 说明

程序版本应为 `1.0.0`。打开主程序或直接运行 CLI 将按当前用户的实际环境扫描，测试必须使用另行配置的隔离数据，不要把「文件夹不同」当作已隔离数据。

Windows 界面使用原生字体栈（`Segoe UI Variable` / `Segoe UI` / `Microsoft YaHei UI`），不捆绑第三方字体二进制文件；从公开仓库源码按上述命令即可独立复现完整发布版本。项目源码采用 MIT 协议开源（见 [LICENSE](../LICENSE)），第三方依赖声明见 [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md)。
