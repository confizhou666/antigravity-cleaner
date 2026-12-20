@echo off
chcp 65001 >nul
set PYTHONUTF8=1
echo ============================================================
echo   Antigravity (反重力) 一键安全清理 (请先完全退出反重力)
echo ============================================================
echo.
python "%~dp0antigravity_cleaner.py" --apply %*
echo.
pause
