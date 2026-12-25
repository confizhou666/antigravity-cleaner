"""Build clean release archives (win-x64 binary + source). No git history, network upload, tasks or user profiles."""
from pathlib import Path, PurePosixPath, PureWindowsPath
from hashlib import sha256
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED
from tempfile import TemporaryDirectory
import argparse
import os
import re
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
CODE = """
AntigravityCleaner.csproj App.xaml App.xaml.cs app.ico
Cli/AntigravityCleaner.Cli.csproj Cli/Program.cs
Core/AntigravityCleaner.Core.csproj Core/CliRunner.cs Core/CleanerEngine.cs Core/CleanupGuard.cs Core/CleanupVerification.cs
Core/ConversationEvidence.cs Core/ConversationMetadata.cs Core/ConversationPolicy.cs Core/HubIndex.cs
Core/IndexObserver.cs Core/IndexSnapshot.cs Core/InterruptionGuard.cs Core/Models.cs Core/PlatformPaths.cs
Core/Perf/FastFs.cs Core/Perf/FastFs.Windows.cs Core/Perf/FastProcess.cs Core/Perf/FastProcess.Windows.cs
Core/Perf/FastFs.Linux.cs Core/Perf/FastProcess.Linux.cs Core/Perf/ParseCache.cs
Core/Recovery/RecoveryRecord.cs Core/Recovery/RecoveryStatus.cs Core/Recovery/ReviewPresentation.cs
Core/ReferenceAudit.cs Core/RootHistory.cs Core/SafeDeleter.cs Core/SafeDeleter.Windows.cs Core/SafeDeleter.Linux.cs
Core/SafetyRegressions.cs Core/SchedulerHelper.cs Core/SchedulerHelper.Windows.cs Core/SchedulerHelper.Linux.cs
Core/SelfTest.cs Core/SelfTest.Linux.cs
Core/StorageAudit.cs Core/WorkflowRegressions.cs
MainWindow.Annihilation.cs MainWindow.CleanupPolish.cs MainWindow.MissingReview.cs MainWindow.xaml MainWindow.xaml.cs
MissingReviewPresentation.cs Ui/CategoryRowView.cs
Ui/Controls.xaml Ui/Converters.cs Ui/DarkTheme.xaml Ui/Icons.xaml Ui/LightTheme.xaml
Ui/ParticleLayer.cs Ui/ReadableCleanupResult.cs Ui/RowAnnihilationLayer.cs
Ui/Strings.zh-CN.xaml Ui/Strings.en-US.xaml Ui/UiText.cs
Ui/ThemeManager.cs Ui/UiPrefs.cs Ui/UiViewModels.cs Ui/WindowEffects.cs
""".split()
SOURCE = ["src/" + s for s in CODE] + [
    "tests/Pressure.cs", "tests/Pressure.csproj", "tools/package.py",
    "docs/QUICKSTART.md", "docs/QUICKSTART.zh-CN.md", "LICENSE", "THIRD_PARTY_NOTICES.md", ".gitignore"]
BINARY = ["AntigravityCleaner.exe", "README.md", "LICENSE", "THIRD_PARTY_NOTICES.md"]
GUID = re.compile(r"(?i)\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b")
KNOWN = {"00000000-0000-0000-0000-000000000000", "1ac14e77-02e7-4e5d-b744-2eb1ae5198b7"}


def check_path(path, base):
    current = path
    while current != base:
        if (not current.is_relative_to(base) or current.is_symlink() or current.is_junction()
                or current.resolve() != current):
            raise ValueError("Unexpected link in build tree")
        current = current.parent


def inspect(name, data):
    if (not data or PureWindowsPath(name).anchor or "\\" in name or ":" in name
            or PurePosixPath(name).as_posix() != name or ".." in PurePosixPath(name).parts):
        raise ValueError("Invalid entry " + name)
    for private in (str(ROOT), str(Path.home()), str(os.environ.get("TEMP", ""))):
        if len(private) > 4 and any(path.encode(enc) in data for enc in ("utf-8", "utf-16-le")
                                   for path in (private, private.replace("\\", "/"))):
            raise ValueError("Local path found in " + name)
    if name.endswith((".exe", ".ico", ".otf")):
        return
    text = data.decode("utf-8-sig")
    if any(m.lower() not in KNOWN for m in GUID.findall(text)) or re.search(
        r"(?i)[A-Z]:[\\/]+(?:Users|Temp|workspace)[\\/]|lifecycle-\d+|cleanup_\d{8}_|sk-[A-Za-z0-9_-]{25,}", text
    ):
        raise ValueError("Potential private data in " + name)


def inputs():
    # Compare the actual project against the reviewed list. Never package a glob.
    check_path(ROOT/"src", ROOT)
    for folder, dirs, files in (ROOT/"src").walk():
        dirs[:] = [d for d in dirs if d not in {"obj", "bin"}]
        for d in dirs:
            check_path(folder/d, ROOT)
        for file in files:
            name = (folder/file).relative_to(ROOT).as_posix()
            if (name.lower().endswith((".cs", ".csproj", ".xaml", ".ico", ".targets", ".props", ".otf"))
                    and name not in SOURCE):
                raise ValueError("Unreviewed project input under src: " + name)
    entries = {}
    for name in SOURCE:
        path = ROOT/name
        check_path(path, ROOT)
        if not path.is_file():
            raise ValueError("Missing input " + name)
        data = path.read_bytes()
        inspect(name, data)
        entries[name] = data
    project = ET.fromstring(entries["src/AntigravityCleaner.csproj"])
    version = project.findtext(".//Version")
    if not version or not re.fullmatch(r"\d+\.\d+\.\d+", version):
        raise ValueError("Unexpected version")
    if entries["docs/QUICKSTART.md"].decode("utf-8-sig").splitlines()[0] != "# Antigravity Cleaner " + version:
        raise ValueError("Quick start version mismatch")
    if entries["docs/QUICKSTART.zh-CN.md"].decode("utf-8-sig").splitlines()[0] != "# Antigravity Cleaner " + version:
        raise ValueError("Chinese quick start version mismatch")
    notices = entries["THIRD_PARTY_NOTICES.md"].decode("utf-8-sig").replace("\r\n", "\n")
    if "Antigravity Cleaner " + version not in notices:
        raise ValueError("Third-party notices version mismatch")
    if not all(s in notices for s in ("Lucide Icons", "Cole Bemis", "SQLitePCLRaw",
                                      "Apache License", "Microsoft.Data.Sqlite", "MIT License")):
        raise ValueError("Incomplete third-party notices")
    core = ET.fromstring(entries["src/Core/AntigravityCleaner.Core.csproj"])
    cli = ET.fromstring(entries["src/Cli/AntigravityCleaner.Cli.csproj"])
    if cli.findtext(".//Version") != version:
        raise ValueError("CLI version mismatch")
    for package in project.findall(".//PackageReference") + core.findall(".//PackageReference") + cli.findall(".//PackageReference"):
        if package.get("Include") not in notices or package.get("Version") not in notices:
            raise ValueError("Review package notices")
    return version, entries


def check_output(path):
    check_path(path, ROOT)
    if os.path.lexists(path):
        raise FileExistsError("Refusing to overwrite " + path.name)


def build(tree, out, local):
    cmd = ["dotnet", "publish", str(tree / "src/AntigravityCleaner.csproj"),
           "-c", "Release", "-r", "win-x64", "--self-contained", "false",
           "--artifacts-path", str(out / "artifacts"), "-o", str(out / "bin"),
           "-p:TreatWarningsAsErrors=true", "-p:UseSharedCompilation=false"]
    if local:
        cmd += ["--source", os.environ.get("NUGET_PACKAGES", str(Path.home()/".nuget/packages")),
                "-p:NuGetAudit=false"]
    subprocess.run(cmd, cwd=tree, check=True)
    return out / "bin/AntigravityCleaner.exe"


def archive(file, entries, allowed):
    if set(entries) != set(allowed):
        raise ValueError("Unexpected archive manifest")
    with ZipFile(file, "x") as z:
        for name, data in sorted(entries.items()):
            inspect(name, data)
            z.writestr(ZipInfo(name, (2000, 1, 1, 0, 0, 0)), data, compress_type=ZIP_DEFLATED)
    with ZipFile(file) as z:
        if z.testzip() or sorted(z.namelist()) != sorted(allowed) or any(
            z.read(name) != data for name, data in entries.items()
        ):
            raise ValueError("Archive verification failed")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--offline", action="store_true", help="Use the local NuGet package cache")
    parser.add_argument("--out-dir", default="release", help="Output directory relative to repo root (default: release)")
    parser.add_argument("--tag", default="", help="Optional candidate suffix such as rc5 (default: empty)")
    parser.add_argument("--check-only", action="store_true", help="Validate inputs and output names without building or writing")
    args = parser.parse_args()
    if args.tag and not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,15}", args.tag):
        raise ValueError("Invalid candidate tag")
    out_rel = PurePosixPath(args.out_dir.replace("\\", "/"))
    if (PureWindowsPath(args.out_dir).anchor or ":" in args.out_dir or ".." in out_rel.parts
            or any(part.endswith((" ", ".")) for part in out_rel.parts)):
        raise ValueError("Invalid out-dir")
    out_dir = ROOT / Path(*out_rel.parts)
    version, entries = inputs()
    prefix = "AntigravityCleaner-" + version + (("-" + args.tag) if args.tag else "")
    filenames = [prefix + suffix for suffix in ("-win-x64.zip", "-source.zip", "-SHA256.txt")]
    for filename in filenames:
        check_output(out_dir/filename)
    if args.check_only:
        print(prefix, "checked", len(SOURCE), "source entries (native Windows fonts, zero bundled font binaries)")
        return
    for target in (out_dir, ROOT / "cache"):
        check_path(target, ROOT)
        target.mkdir(parents=True, exist_ok=True)
        check_path(target, ROOT)
    with TemporaryDirectory(prefix="package-", dir=ROOT/"cache") as tmp:
        work = Path(tmp)
        if work.resolve().parent != ROOT/"cache":
            raise ValueError("Unexpected working directory")
        for key in ("TEMP", "TMP", "DOTNET_BUNDLE_EXTRACT_BASE_DIR", "DOTNET_CLI_HOME"):
            os.environ[key] = str(work)
        os.environ.setdefault("NUGET_PACKAGES", str(Path.home()/".nuget/packages"))
        os.environ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        tree = work/"tree"
        for name, data in entries.items():
            (tree/name).parent.mkdir(parents=True, exist_ok=True)
            (tree/name).write_bytes(data)

        exe = build(tree, work/"desktop", args.offline)
        if subprocess.check_output([exe, "--version"]).decode().strip() != "AntigravityCleaner " + version:
            raise ValueError("Version mismatch")
        app_zip, src_zip, sums = (work/name for name in filenames)
        archive(app_zip, {
            BINARY[0]: exe.read_bytes(),
            BINARY[1]: entries["docs/QUICKSTART.md"],
            BINARY[2]: entries["LICENSE"],
            BINARY[3]: entries["THIRD_PARTY_NOTICES.md"],
        }, BINARY)
        archive(src_zip, {name: entries[name] for name in SOURCE}, SOURCE)
        clean = work/"source-only"
        with ZipFile(src_zip) as z:
            z.extractall(clean)
        standalone = build(clean, work/"test-source", args.offline)
        if subprocess.check_output([standalone, "--version"]) != subprocess.check_output([exe, "--version"]):
            raise ValueError("Source package did not build the expected version")
        hashes = []
        for file in (app_zip, src_zip):
            code = sha256(file.read_bytes()).hexdigest()
            hashes.append(code + "  " + file.name)
        sums.write_text("\n".join(hashes)+"\n", encoding="ascii", newline="\n")
        for filename in filenames:
            check_output(out_dir/filename)
        for file in (app_zip, src_zip, sums):
            destination = out_dir/file.name
            check_output(destination)
            # Both operations fail if a competing writer created the destination.
            if os.name == "nt":
                os.rename(file, destination)
            else:
                os.link(file, destination)
        print("Release archives checked. No upload.")
        print("Program", sha256(exe.read_bytes()).hexdigest())
        print(*hashes, sep="\n")


if __name__ == "__main__":
    main()
