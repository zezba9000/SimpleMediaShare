@echo off
setlocal
rem Publish for the current machine or pass dotnet publish options, e.g. -r win-arm64.
dotnet publish "%~dp0SimpleMediaShare\SimpleMediaShare.csproj" -c Release --self-contained true %*
exit /b %errorlevel%
