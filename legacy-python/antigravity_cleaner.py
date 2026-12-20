#!/usr/bin/env python3
"""
Antigravity (反重力) 安全垃圾清理工具

核心清理策略（默认行为，需显式加 --apply 才会真正删除，否则永远为只读 --dry-run）：
1. 已归档主会话（archived:true）及其全部递归子会话：全量删除对话 DB、brain 工作区、worktrees、annotations 与汇总库记录。
2. 所有空闲子智能体（含未归档主会话的直接/多级子智能体 + Workflow 派生的无父级子智能体 + conversation_parents 子记录）：全量删除。
3. 孤儿与畸形残留：无对应 .db 的 brain 目录、拼错的非 UUID 目录、脱离索引的孤儿 .db、空 worktrees、过期的 daemon/presence 锁、projects.json.*.tmp、crashes 日志。
4. 更新器与停更旧版目录：AppData\\Local\\antigravity-updater 残留安装包、AppData\\Roaming\\gemini 停更旧目录（默认 >7 天无更新才清）。
5. 纯缓存目录：AppData\\Roaming\\Antigravity 下的 Electron / 内置浏览器纯缓存（严格保留登录态 Cookies、Local Storage、IndexedDB、Preferences、app_storage.json）及旧版 browser_recordings。
6. SQLite 索引维护（离线模式）：自动备份 conversation_summaries.db 后删除对应记录与幽灵行，并执行 WAL checkpoint + VACUUM 回收空洞。

严格安全红线：
- 默认只读 --dry-run；绝不修改任何用户真实项目目录；所有删除操作经过绝对路径硬围栏与重解析点（符号链接/联接点）阻断检查。
- 绝不删除运行中会话、当前会话、置顶/星标主会话、以及任何未归档的普通主会话本身。
"""

from __future__ import annotations

import argparse
import csv
import dataclasses
import datetime
import io
import json
import os
import re
import shutil
import sqlite3
import stat
import subprocess
import sys
import time
import urllib.request
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Set, Tuple

UUID_RE = re.compile(
    r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
    re.IGNORECASE,
)
ARCHIVED_RE = re.compile(r"\barchived\s*:\s*true\b")
PINNED_RE = re.compile(r"\bpinned\s*:\s*true\b")
STARRED_RE = re.compile(r"\bstarred\s*:\s*true\b")
TITLE_RE = re.compile(r'\btitle\s*:\s*"((?:[^"\\]|\\.)*)"')
SENDER_RE = re.compile(r"sender=([^\s\]]+)")

SELF_DIR = Path(__file__).resolve().parent
STATE_FILE = SELF_DIR / "state.json"
NO_WINDOW_FLAG = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


@dataclasses.dataclass
class CleanupAction:
    category: str
    kind: str  # "dir" | "file" | "db_rows" | "api_delete"
    path: Optional[Path]
    size_bytes: int
    file_count: int
    reason: str
    conv_id: Optional[str] = None
    requires_offline: bool = False


@dataclasses.dataclass
class ConvRecord:
    conv_id: str
    parent_id: str = ""
    nesting_depth: int = 0
    agent_name: str = ""
    title: str = ""
    status: str = ""
    not_fully_idle: bool = False
    killed: bool = False
    source: str = ""
    last_modified: str = ""
    in_summaries: bool = False
    archived: bool = False
    pinned: bool = False
    starred: bool = False
    reuse_count: int = 0


def fmt_size(num_bytes: int) -> str:
    val = float(num_bytes)
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if abs(val) < 1024.0 or unit == "TB":
            return f"{val:7.2f} {unit}" if unit != "B" else f"{int(val):7d} B "
        val /= 1024.0
    return f"{num_bytes} B"


def is_reparse_or_symlink(path: Path) -> bool:
    try:
        if path.is_symlink():
            return True
        st = os.lstat(path)
        attrs = getattr(st, "st_file_attributes", 0)
        reparse_flag = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x0400)
        return bool(attrs & reparse_flag)
    except OSError:
        return False


def fast_dir_stats(path: Path) -> Tuple[int, int, float]:
    """Iterative os.scandir size, file count, and newest mtime; never follows symlinks/junctions."""
    if not path.exists():
        return 0, 0, 0.0
    if is_reparse_or_symlink(path):
        return 0, 0, 0.0
    if path.is_file():
        try:
            st = path.stat()
            return st.st_size, 1, st.st_mtime
        except OSError:
            return 0, 0, 0.0

    total_bytes = 0
    total_files = 0
    newest_mtime = 0.0
    try:
        newest_mtime = os.lstat(path).st_mtime
    except OSError:
        pass
    stack = [str(path)]
    while stack:
        cur = stack.pop()
        try:
            with os.scandir(cur) as it:
                for entry in it:
                    try:
                        if entry.is_symlink():
                            continue
                        if entry.is_dir(follow_symlinks=False):
                            if not is_reparse_or_symlink(Path(entry.path)):
                                st = entry.stat(follow_symlinks=False)
                                if st.st_mtime > newest_mtime:
                                    newest_mtime = st.st_mtime
                                stack.append(entry.path)
                        elif entry.is_file(follow_symlinks=False):
                            st = entry.stat(follow_symlinks=False)
                            total_bytes += st.st_size
                            total_files += 1
                            if st.st_mtime > newest_mtime:
                                newest_mtime = st.st_mtime
                    except OSError:
                        continue
        except OSError:
            continue
    return total_bytes, total_files, newest_mtime


def mtime_to_age_days(mtime: float) -> float:
    if mtime <= 0:
        return 9999.0
    return max(0.0, (time.time() - mtime) / 86400.0)


def parse_iso_age_minutes(ts_str: str) -> Optional[float]:
    if not ts_str:
        return None
    s = ts_str.strip().replace(" ", "T")
    # Trim nanoseconds (>6 fractional digits) so datetime.fromisoformat works on Python 3.9+
    s = re.sub(r"(\.\d{6})\d+", r"\1", s)
    if s.endswith("Z"):
        s = s[:-1] + "+00:00"
    try:
        dt = datetime.datetime.fromisoformat(s)
        if dt.year < 2000:
            return None
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=datetime.timezone.utc)
        now = datetime.datetime.now(datetime.timezone.utc)
        return max(0.0, (now - dt).total_seconds() / 60.0)
    except Exception:
        return None


def load_scheduler_state() -> dict:
    if not STATE_FILE.exists():
        return {}
    try:
        return json.loads(STATE_FILE.read_text(encoding="utf-8"))
    except Exception:
        return {}


def save_scheduler_state(state: dict) -> None:
    try:
        STATE_FILE.write_text(json.dumps(state, ensure_ascii=False, indent=2), encoding="utf-8")
    except OSError:
        pass


def append_scheduler_log(line: str) -> None:
    log_dir = SELF_DIR / "logs"
    log_dir.mkdir(parents=True, exist_ok=True)
    p = log_dir / "auto_scheduler.log"
    ts = datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    existing = p.read_text(encoding="utf-8", errors="replace").splitlines() if p.exists() else []
    existing.append(f"[{ts}] {line}")
    # Keep latest 200 lines so scheduler log never bloats
    p.write_text("\n".join(existing[-200:]) + "\n", encoding="utf-8")


def send_windows_toast(title: str, message: str) -> None:
    if os.name != "nt":
        return
    t_esc = title.replace("'", "''")
    m_esc = message.replace("'", "''")
    ps = (
        "Add-Type -AssemblyName System.Windows.Forms; "
        "$n = New-Object System.Windows.Forms.NotifyIcon; "
        "$n.Icon = [System.Drawing.SystemIcons]::Information; "
        "$n.BalloonTipTitle = '" + t_esc + "'; "
        "$n.BalloonTipText = '" + m_esc + "'; "
        "$n.Visible = $true; "
        "$n.ShowBalloonTip(6000); "
        "Start-Sleep -Seconds 2; "
        "$n.Dispose()"
    )
    try:
        subprocess.Popen(
            ["powershell.exe", "-NoProfile", "-WindowStyle", "Hidden", "-Command", ps],
            creationflags=NO_WINDOW_FLAG,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
    except Exception:
        pass


def detect_running_antigravity() -> List[Tuple[str, int]]:
    """Returns list of (process_name, pid) for running Antigravity/language_server processes."""
    found: List[Tuple[str, int]] = []
    if os.name == "nt":
        try:
            res = subprocess.run(
                ["tasklist", "/FO", "CSV", "/NH"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=10,
                creationflags=NO_WINDOW_FLAG,
            )
            reader = csv.reader(io.StringIO(res.stdout))
            for row in reader:
                if len(row) < 2:
                    continue
                name = row[0].strip()
                lower = name.lower()
                if lower in ("antigravity.exe", "agy.exe") or "language_server" in lower:
                    try:
                        pid = int(row[1].strip())
                    except ValueError:
                        pid = -1
                    found.append((name, pid))
        except Exception:
            pass
    else:
        try:
            res = subprocess.run(
                ["ps", "-eo", "pid,comm"],
                capture_output=True,
                text=True,
                timeout=10,
            )
            for line in res.stdout.splitlines()[1:]:
                parts = line.strip().split(None, 1)
                if len(parts) == 2:
                    pid_s, name = parts
                    lower = name.lower()
                    if "antigravity" in lower or "language_server" in lower:
                        found.append((name, int(pid_s)))
        except Exception:
            pass
    return found


def get_running_pids() -> Set[int]:
    pids: Set[int] = set()
    if os.name == "nt":
        try:
            res = subprocess.run(
                ["tasklist", "/FO", "CSV", "/NH"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=10,
                creationflags=NO_WINDOW_FLAG,
            )
            for row in csv.reader(io.StringIO(res.stdout)):
                if len(row) >= 2:
                    try:
                        pids.add(int(row[1].strip()))
                    except ValueError:
                        pass
        except Exception:
            pass
    return pids


def _handle_remove_readonly(func, path, exc_info):
    try:
        os.chmod(path, stat.S_IWRITE)
        func(path)
    except OSError:
        pass


class SafeDeleter:
    """Centralized path-fenced deleter. Refuses anything outside exact allowlisted roots."""

    def __init__(
        self,
        allowed_descendant_roots: List[Path],
        allowed_exact_roots: List[Path],
        protected_paths: List[Path],
    ):
        self.descendant_roots = [os.path.normcase(os.path.realpath(str(p))) for p in allowed_descendant_roots]
        self.exact_roots = [os.path.normcase(os.path.realpath(str(p))) for p in allowed_exact_roots]
        self.protected_paths = [os.path.normcase(os.path.realpath(str(p))) for p in protected_paths]

    def validate_target(self, target: Path) -> None:
        if is_reparse_or_symlink(target):
            raise RuntimeError(f"安全阻断：拒绝删除符号链接/联接点 {target}")
        real = os.path.normcase(os.path.realpath(str(target)))

        # Must NEVER overlap self or protected directories
        for prot in self.protected_paths:
            if real == prot or real.startswith(prot + os.sep) or prot.startswith(real + os.sep):
                raise RuntimeError(f"安全阻断：目标 {target} 与受保护路径 {prot} 重叠")

        # Container roots: ONLY proper descendants allowed (never delete brain/ or conversations/ itself!)
        for root in self.descendant_roots:
            if real.startswith(root + os.sep):
                return
        # Exact cache/legacy roots: root itself or descendants allowed
        for root in self.exact_roots:
            if real == root or real.startswith(root + os.sep):
                return
        raise RuntimeError(f"安全阻断：目标 {target} 超出反重力允许清理白名单范围")

    def delete_path(self, target: Path) -> Tuple[bool, str]:
        if not target.exists():
            return True, "already_missing"
        self.validate_target(target)
        try:
            if target.is_dir():
                shutil.rmtree(target, onerror=_handle_remove_readonly)
            else:
                try:
                    os.chmod(target, stat.S_IWRITE)
                except OSError:
                    pass
                target.unlink()
            return True, "deleted"
        except Exception as e:
            return False, str(e)


class AntigravityCleaner:
    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.home = Path(os.environ.get("USERPROFILE") or os.path.expanduser("~"))
        self.gemini_dir = self.home / ".gemini"
        self.agy_dir = self.gemini_dir / "antigravity"
        self.appdata_agy = Path(os.environ.get("APPDATA", str(self.home / "AppData" / "Roaming"))) / "Antigravity"
        self.appdata_gemini = Path(os.environ.get("APPDATA", str(self.home / "AppData" / "Roaming"))) / "gemini"
        self.local_updater = (
            Path(os.environ.get("LOCALAPPDATA", str(self.home / "AppData" / "Local"))) / "antigravity-updater"
        )

        self.brain_dir = self.agy_dir / "brain"
        self.conv_dir = self.agy_dir / "conversations"
        self.annot_dir = self.agy_dir / "annotations"
        self.worktrees_dir = self.agy_dir / "worktrees"
        self.daemon_dir = self.agy_dir / "daemon"
        self.presence_dir = self.agy_dir / "presence"
        self.crashes_dir = self.agy_dir / "crashes"
        self.global_scratch_dir = self.agy_dir / "scratch"
        self.sidecar_dir = self.agy_dir / "sidecar_data"
        self.browser_rec_dir = self.agy_dir / "browser_recordings"
        self.summaries_db = self.agy_dir / "conversation_summaries.db"

        self.running_procs = detect_running_antigravity()
        self.is_running = len(self.running_procs) > 0
        self.current_conv_id = os.environ.get("ANTIGRAVITY_CONVERSATION_ID", "").strip()

        self.keep_prefixes = self._load_keep_prefixes()

        # Strict allowlist: container roots allow ONLY children; exact cache/legacy roots allow root itself
        allowed_descendant_roots = [
            self.brain_dir,
            self.conv_dir,
            self.annot_dir,
            self.worktrees_dir,
            self.daemon_dir,
            self.presence_dir,
            self.crashes_dir,
            self.global_scratch_dir,
            self.sidecar_dir,
            self.local_updater,
            self.appdata_agy / "Partitions",
        ]
        allowed_exact_roots = [
            self.browser_rec_dir,
            self.appdata_gemini,
            self.appdata_agy / "Cache",
            self.appdata_agy / "Code Cache",
            self.appdata_agy / "GPUCache",
            self.appdata_agy / "GrShaderCache",
            self.appdata_agy / "ShaderCache",
            self.appdata_agy / "DawnWebGPUCache",
            self.appdata_agy / "DawnGraphiteCache",
            self.appdata_agy / "logs",
        ]
        # Also allow deleting exact projects.json.<uuid>.tmp in ~/.gemini (handled explicitly)
        self.allowed_tmp_dir = self.gemini_dir

        protected_paths = [
            SELF_DIR,
            self.gemini_dir / "config",
            self.agy_dir / "plugin_data",
            self.agy_dir / "builtin",
            self.agy_dir / "mcp",
            self.agy_dir / "bin",
            self.agy_dir / "lib",
            self.summaries_db,
        ]
        self.deleter = SafeDeleter(
            allowed_descendant_roots=allowed_descendant_roots,
            allowed_exact_roots=allowed_exact_roots,
            protected_paths=protected_paths,
        )

        self.records: Dict[str, ConvRecord] = {}
        self.parent_links: Dict[str, str] = {}
        self.fts_archived: Set[str] = set()
        self.fts_uuids: Set[str] = set()
        self.db_freelist_bytes: int = 0
        self.actions: List[CleanupAction] = []
        self.opt_in_summary: List[Tuple[str, int, int, str]] = []
        self.protected_active_users: List[ConvRecord] = []
        self.kept_reused_subagents: List[Tuple[ConvRecord, int]] = []
        self.target_conv_ids_for_db: Set[str] = set()
        self.stale_db_rows: Set[str] = set()
        self.last_freed_bytes: int = 0
        self.last_ok_count: int = 0

    def _load_keep_prefixes(self) -> List[str]:
        prefixes: List[str] = []
        keep_file = Path(self.args.keep_file) if self.args.keep_file else (SELF_DIR / "keep_ids.txt")
        if keep_file.exists():
            for line in keep_file.read_text(encoding="utf-8", errors="replace").splitlines():
                s = line.split("#", 1)[0].strip().lower()
                if s:
                    prefixes.append(s)
        for p in self.args.keep or []:
            s = p.strip().lower()
            if s:
                prefixes.append(s)
        return prefixes

    def _is_whitelisted(self, cid: str) -> bool:
        low = cid.lower()
        return any(low.startswith(pref) for pref in self.keep_prefixes)

    def _load_state(self) -> None:
        # 1. Load conversation_summaries.db (read-only)
        if self.summaries_db.exists():
            try:
                uri = f"file:{self.summaries_db.as_posix()}?mode=ro"
                conn = sqlite3.connect(uri, uri=True, timeout=5)
                cur = conn.cursor()

                # conversation_summaries
                rows = cur.execute(
                    """
                    SELECT conversation_id, parent_conversation_id, nesting_depth,
                           agent_name, title, status, not_fully_idle, killed,
                           source, last_modified_time
                    FROM conversation_summaries
                    """
                ).fetchall()
                for r in rows:
                    cid = r[0]
                    rec = ConvRecord(
                        conv_id=cid,
                        parent_id=r[1] or "",
                        nesting_depth=int(r[2] or 0),
                        agent_name=(r[3] or "").strip(),
                        title=r[4] or "",
                        status=r[5] or "",
                        not_fully_idle=bool(r[6]),
                        killed=bool(r[7]),
                        source=r[8] or "",
                        last_modified=str(r[9] or ""),
                        in_summaries=True,
                    )
                    self.records[cid] = rec
                    if rec.parent_id:
                        self.parent_links[cid] = rec.parent_id

                # conversation_parents (captures extra parented subagents missing from summaries)
                try:
                    for cid, pid in cur.execute("SELECT conversation_id, parent_id FROM conversation_parents").fetchall():
                        self.parent_links[cid] = pid
                        if cid not in self.records:
                            self.records[cid] = ConvRecord(conv_id=cid, parent_id=pid, nesting_depth=1)
                        elif not self.records[cid].parent_id:
                            self.records[cid].parent_id = pid
                except sqlite3.Error:
                    pass

                # conversations_fts (cross-check archived=1 and track FTS rows)
                try:
                    for (cid,) in cur.execute("SELECT DISTINCT conversation_id FROM conversations_fts").fetchall():
                        self.fts_uuids.add(cid)
                    for (cid,) in cur.execute(
                        "SELECT DISTINCT conversation_id FROM conversations_fts WHERE archived = 1"
                    ).fetchall():
                        self.fts_archived.add(cid)
                except sqlite3.Error:
                    pass

                # Freelist waste estimate
                try:
                    fc = cur.execute("PRAGMA freelist_count").fetchone()[0]
                    ps = cur.execute("PRAGMA page_size").fetchone()[0]
                    self.db_freelist_bytes = int(fc) * int(ps)
                except sqlite3.Error:
                    pass

                conn.close()
            except sqlite3.Error as e:
                print(f"[警告] 读取 conversation_summaries.db 失败：{e}", file=sys.stderr)

        # 2. Load annotations/*.pbtxt (authoritative offline source for archived/pinned/starred/title)
        if self.annot_dir.exists():
            for f in self.annot_dir.iterdir():
                if not f.is_file():
                    continue
                cid = f.stem.split(".")[0]
                if not UUID_RE.match(cid):
                    continue
                try:
                    txt = f.read_text(encoding="utf-8", errors="replace")
                except OSError:
                    continue
                rec = self.records.setdefault(cid, ConvRecord(conv_id=cid))
                if ARCHIVED_RE.search(txt):
                    rec.archived = True
                if PINNED_RE.search(txt):
                    rec.pinned = True
                if STARRED_RE.search(txt):
                    rec.starred = True
                if not rec.title:
                    m = TITLE_RE.search(txt)
                    if m:
                        try:
                            rec.title = bytes(m.group(1), "utf-8").decode("unicode_escape")
                        except Exception:
                            rec.title = m.group(1)

        # Cross-check FTS archived flag (only if annotations file didn't explicitly unarchive)
        for cid in self.fts_archived:
            annot_file = self.annot_dir / f"{cid}.pbtxt"
            if annot_file.exists():
                txt = annot_file.read_text(encoding="utf-8", errors="replace")
                if re.search(r"\barchived\s*:\s*false\b", txt):
                    continue
            self.records.setdefault(cid, ConvRecord(conv_id=cid)).archived = True

        # 3. Live API cross-check ONLY when --online-api is explicitly requested
        #    (avoiding ListConversations in default --dry-run prevents language_server from touching .db-wal mtimes!)
        ls_addr = os.environ.get("ANTIGRAVITY_LS_ADDRESS")
        csrf = os.environ.get("ANTIGRAVITY_CSRF_TOKEN")
        if self.is_running and self.args.online_api and ls_addr and csrf:
            try:
                api_active = self._api_list_conversations(ls_addr, csrf, include_archived=False)
                api_all = self._api_list_conversations(ls_addr, csrf, include_archived=True)
                active_ids = {c["id"] for c in api_active}
                for c in api_all:
                    cid = c["id"]
                    rec = self.records.setdefault(cid, ConvRecord(conv_id=cid))
                    ann = c.get("annotations") or {}
                    st = c.get("state") or {}
                    rec.archived = cid not in active_ids or bool(ann.get("archived"))
                    rec.pinned = rec.pinned or bool(ann.get("pinned"))
                    rec.starred = rec.starred or bool(ann.get("starred"))
                    if st.get("runState") in ("RUN_STATE_RUNNING", "RUN_STATE_CANCELLING"):
                        rec.status = "CASCADE_RUN_STATUS_RUNNING"
                    if not rec.title:
                        rec.title = ann.get("title") or st.get("summary") or ""
            except Exception:
                pass

    @staticmethod
    def _api_list_conversations(ls_addr: str, csrf: str, include_archived: bool) -> List[dict]:
        items: List[dict] = []
        token = ""
        for _ in range(30):
            body: dict = {"pageSize": 100, "includeArchived": include_archived}
            if token:
                body["pageToken"] = token
            req = urllib.request.Request(
                f"http://{ls_addr}/product.v1.ConversationService/ListConversations",
                data=json.dumps(body).encode("utf-8"),
                headers={
                    "Content-Type": "application/json",
                    "Connect-Protocol-Version": "1",
                    "x-antigravity-csrf-token": csrf,
                },
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=5) as resp:
                data = json.loads(resp.read().decode("utf-8"))
            items.extend(data.get("conversations", []))
            token = data.get("nextPageToken", "")
            if not token:
                break
        return items

    def _root_of(self, cid: str) -> str:
        cur = cid
        seen: Set[str] = set()
        while cur in self.parent_links and self.parent_links[cur] and cur not in seen:
            seen.add(cur)
            cur = self.parent_links[cur]
        return cur

    def _is_subagent(self, rec: ConvRecord) -> bool:
        if rec.parent_id or rec.nesting_depth > 0 or rec.conv_id in self.parent_links:
            return True
        # Detached / run_workflow subagents have agent_name set (e.g. paper-harvester, probe-builder, self)
        if rec.agent_name:
            return True
        return False

    def _count_subagent_reuses(self, cid: str, children_of: Dict[str, List[str]]) -> int:
        """
        Counts how many times a subagent was woken up / reused AFTER its first planner response
        by an external conversation UUID (parent send_message or peer/coordinator @mention).
        Excludes initial launch prompt, own background task notifications (/task-N), and child replies.
        """
        tp = self.brain_dir / cid / ".system_generated" / "logs" / "transcript.jsonl"
        if not tp.exists():
            return 0
        # Collect descendants of cid so child replies reporting back to cid don't count as reuse
        desc: Set[str] = set()
        stack = [cid]
        while stack:
            u = stack.pop()
            for ch in children_of.get(u, ()):
                if ch not in desc:
                    desc.add(ch)
                    stack.append(ch)

        seen_planner = False
        reuses = 0
        try:
            with open(tp, "r", encoding="utf-8", errors="replace") as fh:
                for line in fh:
                    if not line.strip():
                        continue
                    try:
                        obj = json.loads(line)
                    except Exception:
                        continue
                    t = obj.get("type", "")
                    if t == "PLANNER_RESPONSE":
                        seen_planner = True
                    elif seen_planner and t == "SYSTEM_MESSAGE":
                        txt = obj.get("content", "")
                        if "sender=" not in txt:
                            continue
                        senders = SENDER_RE.findall(txt)
                        if any(UUID_RE.match(s) and s != cid and s not in desc for s in senders):
                            reuses += 1
        except OSError:
            return 0
        return reuses

    def _conv_disk_size(self, cid: str) -> int:
        sz = 0
        for ext in (".db", ".db-wal", ".db-shm"):
            p = self.conv_dir / f"{cid}{ext}"
            if p.exists():
                try:
                    sz += p.stat().st_size
                except OSError:
                    pass
        bsz, _, _ = fast_dir_stats(self.brain_dir / cid)
        return sz + bsz

    def _is_running_conv(self, rec: ConvRecord) -> bool:
        if rec.conv_id == self.current_conv_id:
            return True
        if not self.is_running:
            return False
        if rec.status and rec.status != "CASCADE_RUN_STATUS_IDLE":
            return True
        if rec.not_fully_idle:
            return True
        return False

    def _conv_mtime_minutes_ago(self, cid: str) -> float:
        rec = self.records.get(cid)
        if rec and rec.last_modified:
            age = parse_iso_age_minutes(rec.last_modified)
            if age is not None:
                return age
        newest = 0.0
        for p in (self.conv_dir / f"{cid}.db", self.brain_dir / cid):
            if p.exists():
                try:
                    t = p.stat().st_mtime
                    if t > newest:
                        newest = t
                except OSError:
                    pass
        if newest <= 0:
            return 999999.0
        return max(0.0, (time.time() - newest) / 60.0)

    def _add_conv_deletion_actions(self, cid: str, category: str, reason: str) -> None:
        self.target_conv_ids_for_db.add(cid)
        if self.is_running and self.args.online_api:
            # Estimate total size for reporting; online API handles deletion cleanly
            sz = 0
            fc = 0
            for ext in (".db", ".db-wal", ".db-shm"):
                p = self.conv_dir / f"{cid}{ext}"
                if p.exists():
                    try:
                        sz += p.stat().st_size
                        fc += 1
                    except OSError:
                        pass
            bdir = self.brain_dir / cid
            if bdir.exists():
                bsz, bfc, _ = fast_dir_stats(bdir)
                sz += bsz
                fc += bfc
            wdir = self.worktrees_dir / cid
            if wdir.exists():
                wsz, wfc, _ = fast_dir_stats(wdir)
                sz += wsz
                fc += wfc
            self.actions.append(
                CleanupAction(
                    category=category,
                    kind="api_delete",
                    path=self.conv_dir / f"{cid}.db",
                    size_bytes=sz,
                    file_count=fc,
                    reason=reason,
                    conv_id=cid,
                    requires_offline=False,
                )
            )
            return

        # Offline direct filesystem cleanup (+ DB cleanup in transaction)
        for ext in (".db", ".db-wal", ".db-shm"):
            p = self.conv_dir / f"{cid}{ext}"
            if p.exists():
                try:
                    sz = p.stat().st_size
                except OSError:
                    sz = 0
                self.actions.append(
                    CleanupAction(
                        category=category,
                        kind="file",
                        path=p,
                        size_bytes=sz,
                        file_count=1,
                        reason=reason,
                        conv_id=cid,
                        requires_offline=True,
                    )
                )
        for label, d in (("brain工作区", self.brain_dir / cid), ("worktree", self.worktrees_dir / cid)):
            if d.exists():
                sz, fc, _ = fast_dir_stats(d)
                self.actions.append(
                    CleanupAction(
                        category=category,
                        kind="dir",
                        path=d,
                        size_bytes=sz,
                        file_count=fc,
                        reason=f"{reason} ({label})",
                        conv_id=cid,
                        requires_offline=True,
                    )
                )
        if self.annot_dir.exists():
            for af in self.annot_dir.glob(f"{cid}.*"):
                try:
                    sz = af.stat().st_size
                except OSError:
                    sz = 0
                self.actions.append(
                    CleanupAction(
                        category=category,
                        kind="file",
                        path=af,
                        size_bytes=sz,
                        file_count=1,
                        reason=f"{reason} (annotation)",
                        conv_id=cid,
                        requires_offline=True,
                    )
                )
        plock = self.presence_dir / f"{cid}.lock"
        if plock.exists():
            try:
                sz = plock.stat().st_size
            except OSError:
                sz = 0
            self.actions.append(
                CleanupAction(
                    category=category,
                    kind="file",
                    path=plock,
                    size_bytes=sz,
                    file_count=1,
                    reason=f"{reason} (presence锁)",
                    conv_id=cid,
                    requires_offline=True,
                )
            )

    def scan(self) -> None:
        self._load_state()

        # Gather all UUIDs present on disk
        disk_db_uuids: Set[str] = set()
        if self.conv_dir.exists():
            for f in self.conv_dir.iterdir():
                if f.is_file() and f.name.endswith(".db"):
                    stem = f.name[:-3]
                    if UUID_RE.match(stem):
                        disk_db_uuids.add(stem)

        disk_brain_uuids: Set[str] = set()
        non_uuid_brain_dirs: List[Path] = []
        if self.brain_dir.exists():
            for d in self.brain_dir.iterdir():
                if d.is_dir():
                    if UUID_RE.match(d.name):
                        disk_brain_uuids.add(d.name)
                    else:
                        non_uuid_brain_dirs.append(d)

        # Build protected set: running conversations + their ancestors & descendants + whitelisted
        children_of: Dict[str, List[str]] = {}
        for cid, pid in self.parent_links.items():
            children_of.setdefault(pid, []).append(cid)

        protected_ids: Set[str] = set()
        if self.current_conv_id:
            protected_ids.add(self.current_conv_id)

        for cid, rec in self.records.items():
            if self._is_whitelisted(cid):
                protected_ids.add(cid)
            if self._is_running_conv(rec):
                protected_ids.add(cid)
                # Protect ancestors
                cur = cid
                while cur in self.parent_links and self.parent_links[cur]:
                    cur = self.parent_links[cur]
                    protected_ids.add(cur)
                # Protect running conversation's children too
                stack = [cid]
                while stack:
                    u = stack.pop()
                    for ch in children_of.get(u, []):
                        if ch not in protected_ids:
                            protected_ids.add(ch)
                            stack.append(ch)
            # Online grace period: never touch anything modified within grace_minutes while app is open
            if self.is_running and self.args.grace_minutes > 0:
                if self._conv_mtime_minutes_ago(cid) < self.args.grace_minutes:
                    protected_ids.add(cid)

        # Identify archived roots
        archived_roots = {cid for cid, rec in self.records.items() if rec.archived}

        # ------------------------------------------------------------------
        # Category 1 & 2: Archived conversations (+ descendants) & ALL idle subagents
        # ------------------------------------------------------------------
        scheduled_conv_ids: Set[str] = set()
        active_user_ids: Set[str] = set()

        all_known_ids = set(self.records.keys()) | disk_db_uuids | disk_brain_uuids
        for cid in sorted(all_known_ids):
            rec = self.records.get(cid)
            if cid in protected_ids:
                if rec and not self._is_subagent(rec) and not rec.archived:
                    self.protected_active_users.append(rec)
                    active_user_ids.add(cid)
                continue

            if rec:
                root = self._root_of(cid)
                in_archived_tree = (cid in archived_roots) or (root in archived_roots)
                is_sub = self._is_subagent(rec)

                # Respect pinned/starred on top-level user conversations unless forced
                if not is_sub and (rec.pinned or rec.starred) and not self.args.include_pinned:
                    self.protected_active_users.append(rec)
                    active_user_ids.add(cid)
                    continue

                if in_archived_tree and not self.args.no_archived:
                    if is_sub:
                        reason = f"已归档主会话({root[:8]})的派生子智能体[{rec.agent_name or 'sub'}]"
                    else:
                        reason = f"已归档主会话: {(rec.title or '(无标题)')[:36]}"
                    self._add_conv_deletion_actions(cid, "1_archived_trees", reason)
                    scheduled_conv_ids.add(cid)
                    continue

                if is_sub and not self.args.no_subagents:
                    # Killed subagents can never be revived regardless of past reuse count
                    if rec.killed:
                        reason = f"已终止(killed)的子智能体[{rec.agent_name or 'sub'}]"
                        self._add_conv_deletion_actions(cid, "2_idle_subagents", reason)
                        scheduled_conv_ids.add(cid)
                        continue

                    # Check reuse count for non-killed subagents of unarchived conversations
                    min_keep = int(self.args.min_reuse_keep)
                    rc = self._count_subagent_reuses(cid, children_of) if min_keep > 0 else 0
                    rec.reuse_count = rc
                    if min_keep > 0 and rc >= min_keep:
                        expired = False
                        if self.args.reuse_expire_days > 0:
                            age_days = self._conv_mtime_minutes_ago(cid) / 1440.0
                            if age_days >= self.args.reuse_expire_days:
                                expired = True
                        if not expired:
                            self.kept_reused_subagents.append((rec, self._conv_disk_size(cid)))
                            continue
                        reason = f"已复用{rc}次但超{self.args.reuse_expire_days:.0f}天未用子智能体[{rec.agent_name or 'sub'}]"
                    elif rec.parent_id or rec.conv_id in self.parent_links:
                        reason = f"未归档会话({root[:8]})的0复用子智能体[{rec.agent_name or 'sub'}]" if min_keep == 1 else f"未归档会话({root[:8]})的低复用({rc}次)子智能体[{rec.agent_name or 'sub'}]"
                    else:
                        reason = f"Workflow/独立子智能体[{rec.agent_name}] (复用{rc}次)"
                    self._add_conv_deletion_actions(cid, "2_idle_subagents", reason)
                    scheduled_conv_ids.add(cid)
                    continue

                # Otherwise it's a preserved active user conversation
                self.protected_active_users.append(rec)
                active_user_ids.add(cid)

        # ------------------------------------------------------------------
        # Category 3: Orphans, malformed brain dirs, stale locks/tmp/crashes/empty worktrees
        # ------------------------------------------------------------------
        if not self.args.no_orphans:
            # 3a. Orphan brain/<uuid> with no .db and not in active_user_ids
            for cid in sorted(disk_brain_uuids - disk_db_uuids - scheduled_conv_ids - protected_ids):
                if cid in active_user_ids:
                    continue
                bdir = self.brain_dir / cid
                sz, fc, _ = fast_dir_stats(bdir)
                self.actions.append(
                    CleanupAction(
                        category="3_orphans_and_locks",
                        kind="dir",
                        path=bdir,
                        size_bytes=sz,
                        file_count=fc,
                        reason="孤儿 brain 目录（无对应会话 .db）",
                        conv_id=cid,
                        requires_offline=False,
                    )
                )

            # 3b. Malformed non-UUID dirs in brain/ (e.g. mistyped UUIDs, tempmediaStorage)
            for d in sorted(non_uuid_brain_dirs):
                sz, fc, _ = fast_dir_stats(d)
                self.actions.append(
                    CleanupAction(
                        category="3_orphans_and_locks",
                        kind="dir",
                        path=d,
                        size_bytes=sz,
                        file_count=fc,
                        reason=f"畸形/非 UUID 的 brain 目录 ({d.name})",
                        requires_offline=False,
                    )
                )

            # 3c. Orphan .db files not in summaries and not in parent_links
            for cid in sorted(disk_db_uuids - set(self.records.keys()) - scheduled_conv_ids - protected_ids):
                self._add_conv_deletion_actions(cid, "3_orphans_and_locks", "脱离索引的孤儿会话 .db")
                scheduled_conv_ids.add(cid)

            # 3d. Stale rows in conversation_summaries / FTS whose .db doesn't exist
            for cid, rec in self.records.items():
                if cid not in disk_db_uuids and cid not in scheduled_conv_ids and cid not in protected_ids:
                    self.stale_db_rows.add(cid)
            for cid in self.fts_uuids:
                if cid not in disk_db_uuids and cid not in scheduled_conv_ids and cid not in protected_ids:
                    self.stale_db_rows.add(cid)

            # 3e. Empty / orphan worktrees/<uuid>
            if self.worktrees_dir.exists():
                for d in self.worktrees_dir.iterdir():
                    if not d.is_dir():
                        continue
                    cid = d.name
                    if cid in protected_ids or cid in scheduled_conv_ids:
                        continue
                    sz, fc, _ = fast_dir_stats(d)
                    if fc == 0 or cid not in disk_db_uuids:
                        self.actions.append(
                            CleanupAction(
                                category="3_orphans_and_locks",
                                kind="dir",
                                path=d,
                                size_bytes=sz,
                                file_count=fc,
                                reason="废弃/空 worktree 目录",
                                requires_offline=False,
                            )
                        )

            # 3f. Stale daemon/hub_*.json files
            if self.daemon_dir.exists():
                alive_pids = get_running_pids() if self.is_running else set()
                for f in self.daemon_dir.iterdir():
                    if not f.is_file():
                        continue
                    keep_live = False
                    if self.is_running:
                        try:
                            data = json.loads(f.read_text(encoding="utf-8", errors="replace"))
                            pid = int(data.get("pid", -1))
                            if pid in alive_pids:
                                keep_live = True
                        except Exception:
                            # If file was modified in last 30 min while app is running, keep it safe
                            if (time.time() - f.stat().st_mtime) < 1800:
                                keep_live = True
                    if not keep_live:
                        self.actions.append(
                            CleanupAction(
                                category="3_orphans_and_locks",
                                kind="file",
                                path=f,
                                size_bytes=f.stat().st_size,
                                file_count=1,
                                reason="过期 daemon 残留文件",
                                requires_offline=False,
                            )
                        )

            # 3g. Stale presence/*.lock files
            if self.presence_dir.exists():
                for f in self.presence_dir.iterdir():
                    if not f.is_file():
                        continue
                    cid = f.stem
                    if cid in scheduled_conv_ids:
                        continue
                    if self.is_running and (cid in protected_ids or (time.time() - f.stat().st_mtime) < 1800):
                        continue
                    self.actions.append(
                        CleanupAction(
                            category="3_orphans_and_locks",
                            kind="file",
                            path=f,
                            size_bytes=f.stat().st_size,
                            file_count=1,
                            reason="过期 presence 锁文件",
                            requires_offline=False,
                        )
                    )

            # 3h. Crashes logs
            if self.crashes_dir.exists():
                for f in self.crashes_dir.iterdir():
                    if f.is_file():
                        self.actions.append(
                            CleanupAction(
                                category="3_orphans_and_locks",
                                kind="file",
                                path=f,
                                size_bytes=f.stat().st_size,
                                file_count=1,
                                reason="崩溃日志",
                                requires_offline=False,
                            )
                        )

            # 3i. Leftover ~/.gemini/projects.json.<uuid>.tmp
            if self.gemini_dir.exists():
                for f in self.gemini_dir.iterdir():
                    if f.is_file() and re.match(r"^projects\.json\.[0-9a-f-]+\.tmp$", f.name, re.I):
                        self.actions.append(
                            CleanupAction(
                                category="3_orphans_and_locks",
                                kind="file",
                                path=f,
                                size_bytes=f.stat().st_size,
                                file_count=1,
                                reason="原子写入失败残留 .tmp",
                                requires_offline=False,
                            )
                        )

        # ------------------------------------------------------------------
        # Category 4: Updater double installers (AppData\Local\antigravity-updater)
        # ------------------------------------------------------------------
        if not self.args.no_updater and self.local_updater.exists():
            for child in self.local_updater.iterdir():
                sz, fc, _ = fast_dir_stats(child)
                if sz > 0 or fc > 0:
                    self.actions.append(
                        CleanupAction(
                            category="4_updater_installers",
                            kind="dir" if child.is_dir() else "file",
                            path=child,
                            size_bytes=sz,
                            file_count=fc,
                            reason="自动更新器残留安装包",
                            requires_offline=False,
                        )
                    )

        # ------------------------------------------------------------------
        # Category 5: Legacy AppData\Roaming\gemini (only if stale >= legacy_days)
        # ------------------------------------------------------------------
        if not self.args.no_legacy and self.appdata_gemini.exists():
            sz, fc, newest_mt = fast_dir_stats(self.appdata_gemini)
            age_days = mtime_to_age_days(newest_mt)
            if age_days >= self.args.legacy_days:
                self.actions.append(
                    CleanupAction(
                        category="5_legacy_gemini_appdata",
                        kind="dir",
                        path=self.appdata_gemini,
                        size_bytes=sz,
                        file_count=fc,
                        reason=f"旧版遗留目录 AppData\\Roaming\\gemini（已 {age_days:.1f} 天未更新）",
                        requires_offline=False,
                    )
                )
            elif sz > 0:
                self.opt_in_summary.append(
                    (
                        "--legacy-days 0",
                        sz,
                        fc,
                        f"旧版 AppData\\Roaming\\gemini（已停更 {age_days:.1f} 天，未满阈值 {self.args.legacy_days} 天）",
                    )
                )

        # ------------------------------------------------------------------
        # Category 6: Safe Electron & Built-in Browser Caches (preserves login/cookies/settings!)
        # ------------------------------------------------------------------
        if not self.args.no_caches:
            cache_targets: List[Tuple[Path, str]] = [
                (self.appdata_agy / "Cache", "Electron HTTP 缓存"),
                (self.appdata_agy / "Code Cache", "Electron JS 字节码缓存"),
                (self.appdata_agy / "GPUCache", "GPU 缓存"),
                (self.appdata_agy / "GrShaderCache", "Shader 缓存"),
                (self.appdata_agy / "ShaderCache", "Shader 缓存"),
                (self.appdata_agy / "DawnWebGPUCache", "WebGPU 缓存"),
                (self.appdata_agy / "DawnGraphiteCache", "Graphite 缓存"),
                (self.appdata_agy / "logs", "客户端运行日志"),
            ]
            partitions = self.appdata_agy / "Partitions"
            if partitions.exists():
                for part in partitions.iterdir():
                    if not part.is_dir():
                        continue
                    for sub in (
                        "Cache",
                        "Code Cache",
                        "Service Worker",
                        "GPUCache",
                        "DawnWebGPUCache",
                        "DawnGraphiteCache",
                    ):
                        cache_targets.append((part / sub, f"内置浏览器({part.name})纯缓存/{sub}"))

            for target, desc in cache_targets:
                if target.exists():
                    sz, fc, _ = fast_dir_stats(target)
                    if sz > 0 or fc > 0:
                        self.actions.append(
                            CleanupAction(
                                category="6_safe_browser_and_app_caches",
                                kind="dir",
                                path=target,
                                size_bytes=sz,
                                file_count=fc,
                                reason=desc,
                                requires_offline=True,
                            )
                        )

            # IDE legacy browser_recordings/ if present
            if self.browser_rec_dir.exists():
                sz, fc, _ = fast_dir_stats(self.browser_rec_dir)
                if sz > 0 or fc > 0:
                    self.actions.append(
                        CleanupAction(
                            category="6_safe_browser_and_app_caches",
                            kind="dir",
                            path=self.browser_rec_dir,
                            size_bytes=sz,
                            file_count=fc,
                            reason="旧版 IDE 浏览器录屏截图缓存",
                            requires_offline=False,
                        )
                    )

        # ------------------------------------------------------------------
        # Category 7: SQLite DB cleanup & VACUUM summary action
        # ------------------------------------------------------------------
        if not self.args.no_vacuum and self.summaries_db.exists():
            total_db_deletes = len(self.target_conv_ids_for_db | self.stale_db_rows)
            if total_db_deletes > 0 or self.db_freelist_bytes > 512 * 1024:
                self.actions.append(
                    CleanupAction(
                        category="7_sqlite_vacuum",
                        kind="db_rows",
                        path=self.summaries_db,
                        size_bytes=self.db_freelist_bytes,
                        file_count=total_db_deletes,
                        reason=f"清理 {total_db_deletes} 条索引/幽灵记录并 VACUUM 压缩（当前空洞 {fmt_size(self.db_freelist_bytes).strip()}）",
                        requires_offline=True,
                    )
                )

        # ------------------------------------------------------------------
        # Optional Opt-in Categories (only queued if user explicitly passed flags; always measured for preview!)
        # ------------------------------------------------------------------
        # Opt-in A: Active top-level conversations' brain/<id>/scratch/
        act_scratch_bytes, act_scratch_files = 0, 0
        for cid in sorted(active_user_ids):
            if cid in protected_ids:
                continue
            sdir = self.brain_dir / cid / "scratch"
            if sdir.exists():
                sz, fc, _ = fast_dir_stats(sdir)
                act_scratch_bytes += sz
                act_scratch_files += fc
                if self.args.clean_active_scratch and (sz > 0 or fc > 0):
                    self.actions.append(
                        CleanupAction(
                            category="8_optin_active_scratch",
                            kind="dir",
                            path=sdir,
                            size_bytes=sz,
                            file_count=fc,
                            reason=f"未归档主会话({cid[:8]})的 scratch 临时目录",
                            requires_offline=False,
                        )
                    )
        if not self.args.clean_active_scratch and act_scratch_bytes > 0:
            self.opt_in_summary.append(
                ("--clean-active-scratch", act_scratch_bytes, act_scratch_files, "未归档主会话的 brain/<id>/scratch 临时文件")
            )

        # Opt-in B: Active top-level conversations' old .system_generated/steps (>N days)
        act_steps_bytes, act_steps_files = 0, 0
        for cid in sorted(active_user_ids):
            if cid in protected_ids:
                continue
            stdir = self.brain_dir / cid / ".system_generated" / "steps"
            if stdir.exists():
                sz, fc, newest_mt = fast_dir_stats(stdir)
                if mtime_to_age_days(newest_mt) >= self.args.steps_days:
                    act_steps_bytes += sz
                    act_steps_files += fc
                    if self.args.clean_active_steps and (sz > 0 or fc > 0):
                        self.actions.append(
                            CleanupAction(
                                category="8_optin_active_steps",
                                kind="dir",
                                path=stdir,
                                size_bytes=sz,
                                file_count=fc,
                                reason=f"未归档主会话({cid[:8]})超过 {self.args.steps_days} 天的 steps 输出碎片",
                                requires_offline=False,
                            )
                        )
        if not self.args.clean_active_steps and act_steps_bytes > 0:
            self.opt_in_summary.append(
                (
                    "--clean-active-steps",
                    act_steps_bytes,
                    act_steps_files,
                    f"未归档主会话超过 {self.args.steps_days} 天的 steps 碎片",
                )
            )

        # Opt-in C: Top-level ~/.gemini/antigravity/scratch (excluding SELF_DIR!)
        gscratch_bytes, gscratch_files = 0, 0
        if self.global_scratch_dir.exists():
            self_real = os.path.normcase(os.path.realpath(str(SELF_DIR)))
            for child in sorted(self.global_scratch_dir.iterdir()):
                creal = os.path.normcase(os.path.realpath(str(child)))
                if creal == self_real or self_real.startswith(creal + os.sep):
                    continue
                sz, fc, _ = fast_dir_stats(child)
                gscratch_bytes += sz
                gscratch_files += fc
                if self.args.clean_global_scratch and (sz > 0 or fc > 0):
                    self.actions.append(
                        CleanupAction(
                            category="8_optin_global_scratch",
                            kind="dir" if child.is_dir() else "file",
                            path=child,
                            size_bytes=sz,
                            file_count=fc,
                            reason=f"顶层默认 scratch 项目 ({child.name})",
                            requires_offline=False,
                        )
                    )
        if not self.args.clean_global_scratch and gscratch_bytes > 0:
            self.opt_in_summary.append(
                ("--clean-global-scratch", gscratch_bytes, gscratch_files, "顶层 .gemini\\antigravity\\scratch 项目（自动排除本工具）")
            )

    def print_report(self) -> None:
        cat_labels = {
            "1_archived_trees": "1. 已归档主会话及其全部子智能体/工作区",
            "2_idle_subagents": "2. 未归档会话的空闲子智能体 & Workflow 子任务",
            "3_orphans_and_locks": "3. 孤儿文件 / 畸形目录 / 死锁 / 临时残留",
            "4_updater_installers": "4. 自动更新器残留安装包 (antigravity-updater)",
            "5_legacy_gemini_appdata": "5. 停更旧版目录 (AppData\\Roaming\\gemini)",
            "6_safe_browser_and_app_caches": "6. Electron & 内置浏览器纯缓存（保留登录态）",
            "7_sqlite_vacuum": "7. 汇总数据库索引清理与 VACUUM 空洞回收",
            "8_optin_active_scratch": "8a. [可选开启] 未归档主会话 scratch 临时目录",
            "8_optin_active_steps": "8b. [可选开启] 未归档主会话旧 steps 碎片",
            "8_optin_global_scratch": "8c. [可选开启] 顶层默认 scratch 目录",
        }

        mode_str = "仅预演 (--dry-run，不删除任何文件)" if not self.args.apply else (
            "在线 API 局部清理 (--apply --online-api)" if (self.is_running and self.args.online_api) else "正式执行 (--apply)"
        )
        print("=" * 78)
        print(f"  Antigravity (反重力) 安全垃圾清理报告  |  模式：{mode_str}")
        print("=" * 78)
        if self.is_running:
            proc_names = ", ".join(f"{n}(PID:{p})" for n, p in self.running_procs[:5])
            extra = f" 等共 {len(self.running_procs)} 个进程" if len(self.running_procs) > 5 else ""
            print(f"[运行态提示] 检测到反重力正在运行：{proc_names}{extra}")
            print("             建议先完全退出反重力再运行 --apply，以完整清理 SQLite 索引与浏览器缓存。")
        else:
            print("[运行态提示] 未检测到反重力运行进程，可安全执行全量离线清理与 SQLite 压缩。")
        print("-" * 78)

        by_cat: Dict[str, List[CleanupAction]] = {}
        for act in self.actions:
            by_cat.setdefault(act.category, []).append(act)

        grand_bytes = 0
        grand_files = 0
        offline_blocked_bytes = 0

        for cat_key in sorted(cat_labels.keys()):
            acts = by_cat.get(cat_key, [])
            if not acts:
                continue
            c_bytes = sum(a.size_bytes for a in acts)
            c_files = sum(a.file_count for a in acts)
            c_convs = len({a.conv_id for a in acts if a.conv_id})
            grand_bytes += c_bytes
            grand_files += c_files
            if self.is_running and not self.args.online_api:
                offline_blocked_bytes += sum(a.size_bytes for a in acts if a.requires_offline)
            conv_note = f"，{c_convs} 个会话" if c_convs else ""
            print(f"  {cat_labels[cat_key]}")
            print(f"     -> 预计释放：{fmt_size(c_bytes).strip()} （{len(acts)} 项 / {c_files} 文件{conv_note}）")

        print("-" * 78)
        print(f"  总计预计可释放：{fmt_size(grand_bytes).strip()}  （{len(self.actions)} 个清理项 / {grand_files} 个文件）")
        if self.is_running and not self.args.online_api and offline_blocked_bytes > 0:
            print(f"  （其中 {fmt_size(offline_blocked_bytes).strip()} 需要先退出反重力才能完整清理）")

        # Show Top-12 largest targets so user has full visibility
        top_acts = sorted(self.actions, key=lambda a: a.size_bytes, reverse=True)[:12]
        if top_acts:
            print("\n[体积 Top 12 待清理目标]")
            for a in top_acts:
                if a.size_bytes <= 0:
                    continue
                p_str = str(a.path) if a.path else "(SQLite)"
                if len(p_str) > 64:
                    p_str = "..." + p_str[-61:]
                print(f"  {fmt_size(a.size_bytes)}  | {a.reason[:32]:<32} | {p_str}")

        # Show preserved active user conversations
        print(f"\n[受保护的未归档主会话（绝不删除，共 {len(self.protected_active_users)} 个）]")
        for rec in sorted(self.protected_active_users, key=lambda r: r.last_modified, reverse=True)[:15]:
            flags = []
            if rec.conv_id == self.current_conv_id:
                flags.append("当前")
            if rec.status and rec.status != "CASCADE_RUN_STATUS_IDLE":
                flags.append("运行中")
            if rec.pinned:
                flags.append("置顶")
            if rec.starred:
                flags.append("星标")
            if rec.source == "CORTEX_TRAJECTORY_SOURCE_CLI":
                flags.append("CLI")
            flag_s = f"[{','.join(flags)}] " if flags else ""
            print(f"  - {rec.conv_id[:8]}  {flag_s}{(rec.title or '(无标题)')[:50]}")
        if len(self.protected_active_users) > 15:
            print(f"  ... 以及另外 {len(self.protected_active_users) - 15} 个未归档主会话")

        # Show kept reused subagents (protected by --min-reuse-keep)
        if self.kept_reused_subagents:
            kept_total = sum(sz for _, sz in self.kept_reused_subagents)
            print(
                f"\n[保留：复用次数 >= {self.args.min_reuse_keep} 的未归档子智能体"
                f"（共 {len(self.kept_reused_subagents)} 个，共 {fmt_size(kept_total).strip()}）]"
            )
            for rec, sz in sorted(self.kept_reused_subagents, key=lambda x: x[1], reverse=True)[:12]:
                root = self._root_of(rec.conv_id)
                print(
                    f"  - {rec.conv_id[:8]}  {fmt_size(sz)} | 复用={rec.reuse_count:2d}次"
                    f" | [{rec.agent_name or 'sub'}] (父={root[:8]})"
                )
            if len(self.kept_reused_subagents) > 12:
                print(f"  ... 以及另外 {len(self.kept_reused_subagents) - 12} 个已复用子智能体")

        # Show opt-in extras not enabled by default
        if self.opt_in_summary:
            print("\n[以下为默认保留的可选额外释放项（按需加参数开启）]")
            for flag, sz, fc, desc in self.opt_in_summary:
                print(f"  {flag:<24} 可额外释放 {fmt_size(sz).strip():<10} ({fc} 文件) — {desc}")
        print("=" * 78)

    def _backup_summaries_db(self) -> Optional[Path]:
        if not self.summaries_db.exists():
            return None
        bdir = SELF_DIR / "backups"
        bdir.mkdir(parents=True, exist_ok=True)
        ts = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
        dst = bdir / f"conversation_summaries_{ts}.db"
        # Use sqlite3 online backup API for clean consistent snapshot
        src_conn = sqlite3.connect(f"file:{self.summaries_db.as_posix()}?mode=ro", uri=True, timeout=10)
        dst_conn = sqlite3.connect(str(dst))
        try:
            src_conn.backup(dst_conn)
        finally:
            dst_conn.close()
            src_conn.close()
        # Rotate backups: keep only latest 3
        old = sorted(bdir.glob("conversation_summaries_*.db"), key=lambda p: p.stat().st_mtime, reverse=True)
        for p in old[3:]:
            try:
                p.unlink()
            except OSError:
                pass
        return dst

    def _delete_via_api(self, cid: str) -> Tuple[bool, str]:
        ls_addr = os.environ.get("ANTIGRAVITY_LS_ADDRESS")
        csrf = os.environ.get("ANTIGRAVITY_CSRF_TOKEN")
        if not ls_addr or not csrf:
            return False, "缺少 ANTIGRAVITY_LS_ADDRESS / ANTIGRAVITY_CSRF_TOKEN 环境变量"
        req = urllib.request.Request(
            f"http://{ls_addr}/product.v1.ConversationService/DeleteConversation",
            data=json.dumps({"conversationId": cid}).encode("utf-8"),
            headers={
                "Content-Type": "application/json",
                "Connect-Protocol-Version": "1",
                "x-antigravity-csrf-token": csrf,
            },
            method="POST",
        )
        try:
            with urllib.request.urlopen(req, timeout=15) as resp:
                if 200 <= resp.status < 300:
                    return True, "api_deleted"
                return False, f"HTTP {resp.status}"
        except Exception as e:
            return False, str(e)

    def apply(self) -> int:
        if self.is_running and not self.args.online_api:
            print("\n[已中止] 检测到 Antigravity / language_server 仍在运行！")
            print("        为防止 SQLite 索引损坏或浏览器缓存文件占用失败，请先完全退出反重力客户端后重试。")
            print("        如果你确实想在不关闭客户端的情况下清理，请显式追加参数：--online-api")
            return 2

        if not self.actions:
            print("\n没有需要清理的项目。")
            return 0

        if not self.args.yes:
            ans = input("\n确认执行以上清理？输入 yes 继续，其他任意键取消: ").strip().lower()
            if ans != "yes":
                print("已取消，未删除任何文件。")
                return 0

        log_dir = SELF_DIR / "logs"
        log_dir.mkdir(parents=True, exist_ok=True)
        ts = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
        log_file = log_dir / f"cleanup_{ts}.log"

        freed_bytes = 0
        ok_count = 0
        fail_count = 0
        skipped_count = 0
        logs: List[str] = [f"# Antigravity Cleanup Log {ts}\n"]

        # 1. Offline DB backup first
        if not self.is_running and self.summaries_db.exists() and not self.args.no_vacuum:
            try:
                bak = self._backup_summaries_db()
                logs.append(f"[BACKUP] {bak}\n")
                print(f"[备份] 已自动备份汇总库至：{bak}")
            except Exception as e:
                print(f"[中止] 备份 conversation_summaries.db 失败，停止删除：{e}", file=sys.stderr)
                return 3

        # 2. Execute file/dir/API deletions
        for act in self.actions:
            if act.kind == "db_rows":
                continue
            if self.is_running and act.requires_offline:
                skipped_count += 1
                logs.append(f"[SKIP_RUNNING] {act.path} ({act.reason})\n")
                continue

            if act.kind == "api_delete" and act.conv_id:
                ok, msg = self._delete_via_api(act.conv_id)
                if ok:
                    ok_count += 1
                    freed_bytes += act.size_bytes
                    logs.append(f"[API_OK] {act.conv_id} {act.size_bytes}B ({act.reason})\n")
                else:
                    fail_count += 1
                    logs.append(f"[API_FAIL] {act.conv_id} err={msg}\n")
                continue

            if act.path is None:
                continue

            # Special allowlist check for ~/.gemini/projects.json.<uuid>.tmp
            if act.path.parent.resolve() == self.allowed_tmp_dir.resolve() and re.match(
                r"^projects\.json\.[0-9a-f-]+\.tmp$", act.path.name, re.I
            ):
                try:
                    if not is_reparse_or_symlink(act.path):
                        act.path.unlink()
                    ok, msg = True, "deleted"
                except Exception as e:
                    ok, msg = False, str(e)
            else:
                ok, msg = self.deleter.delete_path(act.path)

            if ok:
                ok_count += 1
                freed_bytes += act.size_bytes
                logs.append(f"[OK:{msg}] {act.path} ({act.size_bytes}B) | {act.reason}\n")
            else:
                fail_count += 1
                logs.append(f"[FAIL] {act.path} err={msg}\n")

        # 3. Clean conversation_summaries.db rows + VACUUM (offline only)
        if not self.is_running and not self.args.no_vacuum and self.summaries_db.exists():
            all_del_ids = sorted(self.target_conv_ids_for_db | self.stale_db_rows)
            before_sz = self.summaries_db.stat().st_size
            try:
                conn = sqlite3.connect(str(self.summaries_db), timeout=15)
                cur = conn.cursor()
                if all_del_ids:
                    # Batch delete in chunks of 400
                    for i in range(0, len(all_del_ids), 400):
                        chunk = all_del_ids[i : i + 400]
                        q = ",".join("?" for _ in chunk)
                        cur.execute(f"DELETE FROM conversation_summaries WHERE conversation_id IN ({q})", chunk)
                        try:
                            cur.execute(
                                f"DELETE FROM conversation_parents WHERE conversation_id IN ({q}) OR parent_id IN ({q})",
                                chunk + chunk,
                            )
                        except sqlite3.Error:
                            pass
                        try:
                            cur.execute(f"DELETE FROM conversations_fts WHERE conversation_id IN ({q})", chunk)
                        except sqlite3.Error:
                            pass
                    conn.commit()
                cur.execute("PRAGMA wal_checkpoint(TRUNCATE)")
                cur.execute("VACUUM")
                conn.close()
                after_sz = self.summaries_db.stat().st_size
                saved = max(0, before_sz - after_sz)
                freed_bytes += saved
                ok_count += 1
                logs.append(
                    f"[SQLITE_OK] deleted_ids={len(all_del_ids)} before={before_sz}B after={after_sz}B saved={saved}B\n"
                )
                print(
                    f"[SQLite] 已移除 {len(all_del_ids)} 条记录并完成 VACUUM："
                    f"{fmt_size(before_sz).strip()} -> {fmt_size(after_sz).strip()}（回收 {fmt_size(saved).strip()}）"
                )
            except Exception as e:
                fail_count += 1
                logs.append(f"[SQLITE_FAIL] {e}\n")
                print(f"[警告] SQLite 索引清理失败（原始库已备份）：{e}", file=sys.stderr)

        self.last_freed_bytes = freed_bytes
        self.last_ok_count = ok_count
        log_file.write_text("".join(logs), encoding="utf-8")

        # Record full offline cleanup timestamp so --auto 7-day schedule stays in sync
        if not self.is_running and fail_count == 0:
            st = load_scheduler_state()
            st["last_full_clean_ts"] = time.time()
            st["last_full_clean_at"] = datetime.datetime.now().isoformat(timespec="seconds")
            st["last_freed_bytes"] = freed_bytes
            st["last_run_status"] = "full_clean_ok"
            save_scheduler_state(st)

        print("-" * 78)
        print(
            f"[完成] 成功 {ok_count} 项，跳过 {skipped_count} 项，失败 {fail_count} 项 | "
            f"实际释放约：{fmt_size(freed_bytes).strip()}"
        )
        print(f"[审计日志] {log_file}")
        return 0 if fail_count == 0 else 1

    def apply_unlocked_only(self) -> Tuple[int, int]:
        """Safe partial cleanup when Antigravity is running during --auto: NEVER touches SQLite or locked caches."""
        unlocked = [a for a in self.actions if not a.requires_offline and a.kind in ("dir", "file") and a.path is not None]
        if not unlocked:
            return 0, 0
        log_dir = SELF_DIR / "logs"
        log_dir.mkdir(parents=True, exist_ok=True)
        ts = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
        log_file = log_dir / f"cleanup_partial_{ts}.log"
        freed, ok_cnt = 0, 0
        logs: List[str] = [f"# Antigravity Auto Partial Cleanup (App Running) {ts}\n"]
        for act in unlocked:
            assert act.path is not None
            if act.path.parent.resolve() == self.allowed_tmp_dir.resolve() and re.match(
                r"^projects\.json\.[0-9a-f-]+\.tmp$", act.path.name, re.I
            ):
                try:
                    if not is_reparse_or_symlink(act.path):
                        act.path.unlink()
                    ok, msg = True, "deleted"
                except Exception as e:
                    ok, msg = False, str(e)
            else:
                ok, msg = self.deleter.delete_path(act.path)
            if ok:
                ok_cnt += 1
                freed += act.size_bytes
                logs.append(f"[OK:{msg}] {act.path} ({act.size_bytes}B) | {act.reason}\n")
            else:
                logs.append(f"[FAIL] {act.path} err={msg}\n")
        log_file.write_text("".join(logs), encoding="utf-8")
        return ok_cnt, freed


def run_auto_mode(args: argparse.Namespace) -> int:
    """
    Smart 7-day automatic scheduler mode (--auto):
    - Checks state.json first; if < interval_days since last full cleanup, exits immediately (<50ms).
    - If due and Antigravity is CLOSED: executes full offline cleanup + SQLite VACUUM + toast notification.
    - If due and Antigravity is RUNNING: never kills the app or touches SQLite; cleans only unlocked safe junk
      at most once/day and defers full cleanup until the next logon/trigger when Antigravity is closed.
    """
    now = time.time()
    state = load_scheduler_state()
    last_full = float(state.get("last_full_clean_ts", 0.0))
    interval_sec = float(args.interval_days) * 86400.0
    elapsed_days = (now - last_full) / 86400.0 if last_full > 0 else 999.0

    if last_full > 0 and (now - last_full) < interval_sec:
        append_scheduler_log(
            f"SKIP: 距上次全量清理仅 {elapsed_days:.2f} 天（周期 {args.interval_days:g} 天），跳过。"
        )
        return 0

    args.apply = True
    args.yes = True
    cleaner = AntigravityCleaner(args)

    if not cleaner.is_running:
        cleaner.scan()
        rc = cleaner.apply()
        freed_s = fmt_size(cleaner.last_freed_bytes).strip()
        append_scheduler_log(
            f"FULL_CLEAN rc={rc} ok={cleaner.last_ok_count} freed={freed_s} "
            f"kept_reused={len(cleaner.kept_reused_subagents)}"
        )
        if not args.no_notify and cleaner.last_freed_bytes >= 1024 * 1024:
            send_windows_toast(
                "反重力定期清理完成",
                f"本次自动释放 {freed_s}（{cleaner.last_ok_count} 项，保留 {len(cleaner.kept_reused_subagents)} 个已复用子智能体）。",
            )
        return rc

    # Antigravity is running: run safe unlocked-only cleanup at most once per 24h, defer full clean
    last_partial = float(state.get("last_partial_clean_ts", 0.0))
    if (now - last_partial) >= 86400.0:
        cleaner.scan()
        ok_cnt, freed = cleaner.apply_unlocked_only()
        state["last_partial_clean_ts"] = now
        state["last_run_status"] = "deferred_app_running"
        save_scheduler_state(state)
        append_scheduler_log(
            f"DEFERRED_PARTIAL: 反重力运行中，仅清理未锁定项 {ok_cnt} 个（释放 {fmt_size(freed).strip()}），"
            f"全量清理顺延至下次关闭客户端/开机时执行。"
        )
    else:
        append_scheduler_log("DEFERRED: 反重力运行中，全量清理顺延至下次关闭客户端/开机时执行。")

    # Gentle reminder if overdue by >= interval + 3 days
    last_rem = float(state.get("last_remind_ts", 0.0))
    if last_full > 0 and elapsed_days >= (args.interval_days + 3.0) and (now - last_rem) >= 3 * 86400.0:
        state["last_remind_ts"] = now
        save_scheduler_state(state)
        if not args.no_notify:
            send_windows_toast(
                "反重力清理提醒",
                f"已超过 {elapsed_days:.0f} 天未离线全量清理，下次退出反重力或重启电脑后将自动执行。",
            )
    return 0


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        description="Antigravity (反重力) 安全垃圾清理工具（默认 --dry-run 只读预演）",
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    p.add_argument("--dry-run", action="store_true", help="仅预演扫描，不删除任何文件（默认行为）")
    p.add_argument("--apply", action="store_true", help="真正执行清理（必须显式指定）")
    p.add_argument("--yes", "-y", action="store_true", help="跳过交互式 yes 确认（适合定时任务/批处理）")
    p.add_argument(
        "--online-api",
        action="store_true",
        help="允许在反重力运行时仅通过官方 ConversationService API 清理会话，并跳过已锁定的缓存与 SQLite 文件",
    )
    p.add_argument("--no-archived", action="store_true", help="跳过：已归档主会话及其子智能体")
    p.add_argument("--no-subagents", action="store_true", help="跳过：未归档会话的空闲子智能体与 Workflow 子任务")
    p.add_argument("--no-orphans", action="store_true", help="跳过：孤儿文件、畸形目录与死锁文件")
    p.add_argument("--no-updater", action="store_true", help="跳过：自动更新器残留安装包")
    p.add_argument("--no-legacy", action="store_true", help="跳过：AppData\\Roaming\\gemini 旧版遗留目录")
    p.add_argument("--no-caches", action="store_true", help="跳过：Electron 与内置浏览器纯缓存")
    p.add_argument("--no-vacuum", action="store_true", help="跳过：conversation_summaries.db 索引清理与 VACUUM")

    # Opt-in aggressive options (OFF by default)
    p.add_argument("--clean-active-scratch", action="store_true", help="[可选] 同时清理未归档主会话的 brain/<id>/scratch")
    p.add_argument("--clean-active-steps", action="store_true", help="[可选] 同时清理未归档主会话超期的 steps 碎片")
    p.add_argument("--clean-global-scratch", action="store_true", help="[可选] 同时清理顶层 .gemini\\antigravity\\scratch 项目")
    p.add_argument("--include-pinned", action="store_true", help="[可选] 允许清理已置顶/星标但归档的会话")

    # Reuse threshold & auto scheduler
    p.add_argument(
        "--min-reuse-keep",
        type=int,
        default=1,
        help="未归档会话的未终止子智能体：复用次数 >= N 则保留，< N（默认 0 次即从未复用）则删除；设为 0 表示无视复用次数全删（默认 1）",
    )
    p.add_argument(
        "--reuse-expire-days",
        type=float,
        default=0.0,
        help="已复用子智能体超过多少天未动也一并清理（默认 0 表示永不过期）",
    )
    p.add_argument(
        "--auto",
        action="store_true",
        help="7 天自动调度模式（供 Windows 计划任务静默调用：未满周期立刻退出，满周期且反重力关闭时全量清理）",
    )
    p.add_argument("--interval-days", type=float, default=7.0, help="--auto 模式的自动清理周期天数（默认 7 天）")
    p.add_argument("--no-notify", action="store_true", help="关闭 --auto 完成后的 Windows 气泡通知")

    # Safety tuning
    p.add_argument("--legacy-days", type=float, default=5.0, help="AppData\\Roaming\\gemini 停更满多少天才清理（默认 5 天）")
    p.add_argument("--steps-days", type=float, default=7.0, help="--clean-active-steps 的过期天数阈值（默认 7 天）")
    p.add_argument("--grace-minutes", type=float, default=15.0, help="在线模式下保护最近 N 分钟内修改过的会话（默认 15 分钟）")
    p.add_argument("--keep", action="append", help="额外保护的会话 UUID 或前缀（可重复传入）")
    p.add_argument("--keep-file", type=str, default="", help="保护名单文件路径（默认同目录 keep_ids.txt）")
    return p


def main() -> int:
    parser = build_parser()
    args = parser.parse_args()
    if args.auto:
        return run_auto_mode(args)
    cleaner = AntigravityCleaner(args)
    cleaner.scan()
    cleaner.print_report()
    if args.apply:
        return cleaner.apply()
    print("\n提示：当前为只读预演模式，未删除任何文件。确认无误后，请先关闭反重力再运行：")
    print(f'  python "{Path(__file__).resolve()}" --apply')
    return 0


if __name__ == "__main__":
    sys.exit(main())
