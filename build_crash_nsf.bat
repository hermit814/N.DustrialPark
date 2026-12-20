@echo off
:: Builds Industrial Park with Edit > Import Crash NSF...
cd /d "%~dp0"
git submodule update --init --recursive || goto :failed
dotnet build IndustrialPark.sln -c Release || goto :failed
echo.
echo Built: IndustrialPark\bin\Release\net10.0-windows\IndustrialPark.exe
pause
exit /b 0
:failed
echo.
echo The build failed: see the messages above.
pause
exit /b 1
