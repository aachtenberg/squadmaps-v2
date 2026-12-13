@echo off
REM Headless Squad Editor minimap export.
REM
REM Runs LevelScript\export_minimaps.py (a copy of
REM scripts\extraction\export_minimaps_from_sdk.py) in the editor in
REM -nullrhi -unattended mode. It writes every minimap texture as a PNG
REM plus manifest.json into <SDK_ROOT>\Squad\Saved\SquadMapsExport\minimaps\.
REM
REM Invoke from WSL with:
REM   cp scripts/extraction/export_minimaps_from_sdk.py \
REM      /mnt/e/epic/SquadEditor/Squad/Content/Python/LevelScript/export_minimaps.py
REM   cp scripts/extraction/run_minimap_export.bat /mnt/e/epic/SquadEditor/_minimap_export.bat
REM   cd /mnt/e/epic/SquadEditor && cmd.exe /d /c "pushd E:\epic\SquadEditor && _minimap_export.bat"

set SDK_ROOT=E:\epic\SquadEditor
"%SDK_ROOT%\UnrealEngine\Engine\Binaries\Win64\UnrealEditor-Cmd.exe" "%SDK_ROOT%\Squad\SquadGame.uproject" -ExecutePythonScript="%SDK_ROOT%\Squad\Content\Python\LevelScript\export_minimaps.py" -stdout -unattended -nosplash -nullrhi
exit /b %ERRORLEVEL%
