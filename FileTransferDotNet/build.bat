@echo off
REM 文件快传 .NET版本构建脚本 (Windows)
REM 用于构建完整的应用程序

echo === 文件快传 .NET版本构建脚本 ===
echo 开始时间: %date% %time%

REM 项目根目录
set PROJECT_ROOT=%~dp0
set OUTPUT_DIR=%PROJECT_ROOT%dist

echo 项目根目录: %PROJECT_ROOT%
echo 输出目录: %OUTPUT_DIR%

REM 清理输出目录
if exist "%OUTPUT_DIR%" (
    echo 清理输出目录...
    rmdir /s /q "%OUTPUT_DIR%"
)

mkdir "%OUTPUT_DIR%"

REM 检查.NET版本
echo 检查.NET环境...
dotnet --version >nul 2>&1
if errorlevel 1 (
    echo 错误: 未找到.NET SDK，请安装.NET 10 SDK
    pause
    exit /b 1
)

for /f "tokens=*" %%i in ('dotnet --version') do set DOTNET_VERSION=%%i
echo .NET版本: %DOTNET_VERSION%

REM 还原依赖
echo 还原NuGet包...
dotnet restore
if errorlevel 1 (
    echo 错误: NuGet包还原失败
    pause
    exit /b 1
)

REM 构建项目
echo 构建项目...
dotnet build -c Release
if errorlevel 1 (
    echo 错误: 项目构建失败
    pause
    exit /b 1
)

REM 发布项目
echo 发布项目...
dotnet publish -c Release -o "%OUTPUT_DIR%" --no-build
if errorlevel 1 (
    echo 错误: 项目发布失败
    pause
    exit /b 1
)

REM 复制必要文件
echo 复制配置文件...
copy docker-compose.yml "%OUTPUT_DIR%\"
copy Dockerfile "%OUTPUT_DIR%\"
copy .dockerignore "%OUTPUT_DIR%\"

REM 创建启动脚本
echo 创建启动脚本...

echo @echo off > "%OUTPUT_DIR%\start.bat"
echo echo 启动文件快传服务器 (.NET版本) >> "%OUTPUT_DIR%\start.bat"
echo echo 访问地址: http://localhost:8080 >> "%OUTPUT_DIR%\start.bat"
echo echo 按 Ctrl+C 停止服务器 >> "%OUTPUT_DIR%\start.bat"
echo dotnet FileTransferDotNet.dll >> "%OUTPUT_DIR%\start.bat"
echo pause >> "%OUTPUT_DIR%\start.bat"

echo #!/bin/bash > "%OUTPUT_DIR%\start.sh"
echo echo "启动文件快传服务器 (.NET版本)" >> "%OUTPUT_DIR%\start.sh"
echo echo "访问地址: http://localhost:8080" >> "%OUTPUT_DIR%\start.sh"
echo echo "按 Ctrl+C 停止服务器" >> "%OUTPUT_DIR%\start.sh"
echo dotnet FileTransferDotNet.dll >> "%OUTPUT_DIR%\start.sh"

REM 创建Docker构建脚本
echo @echo off > "%OUTPUT_DIR%\build-docker.bat"
echo echo 构建Docker镜像... >> "%OUTPUT_DIR%\build-docker.bat"
echo docker build -t file-transfer-dotnet . >> "%OUTPUT_DIR%\build-docker.bat"
echo echo Docker镜像构建完成！ >> "%OUTPUT_DIR%\build-docker.bat"
echo echo 运行命令: docker run -p 8080:8080 file-transfer-dotnet >> "%OUTPUT_DIR%\build-docker.bat"
echo pause >> "%OUTPUT_DIR%\build-docker.bat"

echo #!/bin/bash > "%OUTPUT_DIR%\build-docker.sh"
echo echo "构建Docker镜像..." >> "%OUTPUT_DIR%\build-docker.sh"
echo docker build -t file-transfer-dotnet . >> "%OUTPUT_DIR%\build-docker.sh"
echo echo "Docker镜像构建完成！" >> "%OUTPUT_DIR%\build-docker.sh"
echo echo "运行命令: docker run -p 8080:8080 file-transfer-dotnet" >> "%OUTPUT_DIR%\build-docker.sh"

REM 检查输出文件
echo 检查输出文件...
if exist "%OUTPUT_DIR%\FileTransferDotNet.dll" (
    echo ✅ 主程序文件已生成
) else (
    echo ❌ 主程序文件生成失败
    pause
    exit /b 1
)

if exist "%OUTPUT_DIR%\FileTransferDotNet.exe" (
    echo ✅ Windows可执行文件已生成
)

REM 显示输出目录内容
echo 输出文件列表:
dir "%OUTPUT_DIR%"

echo.
echo 🎉 构建完成！
echo 输出目录: %OUTPUT_DIR%
echo.
echo 运行方式:
echo 1. 直接运行: cd %OUTPUT_DIR% ^&^& start.bat
echo 2. Docker运行: cd %OUTPUT_DIR% ^&^& build-docker.bat
echo 3. Docker Compose: cd %OUTPUT_DIR% ^&^& docker-compose up
echo.
echo 访问地址: http://localhost:8080
echo 完成时间: %date% %time%
pause