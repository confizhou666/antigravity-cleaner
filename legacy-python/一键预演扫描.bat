@echo off
chcp 65001 >nul
set PYTHONUTF8=1
echo ============================================================
echo   Antigravity (反重力) 垃圾清理 — 只读预演扫描 (Dry-Run)
echo ============================================================
echo.
python "%~dp0antigravity_cleaner.py" --dry-run %*
echo.
pause
