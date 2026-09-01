@echo off
rem Autostart wrapper for the BnS Data Studio GUI (Scheduled Task "BnS Data Studio GUI").
rem Task Scheduler gives us neither a working directory nor environment, so both live here.
cd /d D:\BnSFindings\scripts\bns-data-studio\bns-data-gui
set ASPNETCORE_URLS=http://127.0.0.1:5212
set DOTNET_ROOT=C:\RE\dotnet10sdk
set PATH=%PATH%;C:\Program Files\Microsoft SQL Server\Client SDK\ODBC\170\Tools\Binn
bin\Release\net10.0\bns-data-gui.exe > D:\BnSFindings\scratch\gui-5212-boot.log 2>&1
