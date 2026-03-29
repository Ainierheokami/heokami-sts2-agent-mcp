@echo off
echo Initializing conda environment foxran...
call conda activate foxran

echo Starting CLI interactive mode...
cd /d "%~dp0python"
python test_agent.py

echo.
pause
