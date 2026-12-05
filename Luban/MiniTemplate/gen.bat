@echo off
setlocal
set "WORKSPACE=%~dp0.."
set "LUBAN_DLL=%WORKSPACE%\Tools\Luban\Luban.dll"
set "CONF_ROOT=%WORKSPACE%\MiniTemplate"
set "UNITY_OUTPUT=%WORKSPACE%\..\Assets\Luban"

dotnet "%LUBAN_DLL%" --conf "%CONF_ROOT%\luban.conf" -t client --strict -f -x outputSaver=null
if errorlevel 1 exit /b 1

dotnet "%LUBAN_DLL%" ^
    -t client ^
    -c cs-bin ^
    -d bin ^
    --strict ^
    --conf "%CONF_ROOT%\luban.conf" ^
    -x "outputCodeDir=%UNITY_OUTPUT%\Gen" ^
    -x "outputDataDir=%UNITY_OUTPUT%\OutputData" ^
    -x bin.fileExt=bytes ^
    -x code.lineEnding=LF
if errorlevel 1 exit /b 1

dotnet "%LUBAN_DLL%" ^
    -t client ^
    -d json ^
    --strict ^
    --conf "%CONF_ROOT%\luban.conf" ^
    -x "outputDataDir=%CONF_ROOT%\OutputJson" ^
    -x data.lineEnding=LF