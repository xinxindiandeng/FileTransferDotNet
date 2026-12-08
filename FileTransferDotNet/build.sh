#!/bin/bash

# 文件快传 .NET版本构建脚本
# 用于构建完整的应用程序

set -e

echo "=== 文件快传 .NET版本构建脚本 ==="
echo "开始时间: $(date)"

# 项目根目录
PROJECT_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUTPUT_DIR="$PROJECT_ROOT/dist"

echo "项目根目录: $PROJECT_ROOT"
echo "输出目录: $OUTPUT_DIR"

# 清理输出目录
if [ -d "$OUTPUT_DIR" ]; then
    echo "清理输出目录..."
    rm -rf "$OUTPUT_DIR"
fi

mkdir -p "$OUTPUT_DIR"

# 检查.NET版本
echo "检查.NET环境..."
if ! command -v dotnet &> /dev/null; then
    echo "错误: 未找到.NET SDK，请安装.NET 10 SDK"
    exit 1
fi

DOTNET_VERSION=$(dotnet --version)
echo ".NET版本: $DOTNET_VERSION"

# 还原依赖
echo "还原NuGet包..."
dotnet restore

# 构建项目
echo "构建项目..."
dotnet build -c Release

# 发布项目
echo "发布项目..."
dotnet publish -c Release -o "$OUTPUT_DIR" --no-build

# 复制必要文件
echo "复制配置文件..."
cp docker-compose.yml "$OUTPUT_DIR/"
cp Dockerfile "$OUTPUT_DIR/"
cp .dockerignore "$OUTPUT_DIR/"

# 创建启动脚本
echo "创建启动脚本..."
cat > "$OUTPUT_DIR/start.sh" << 'EOF'
#!/bin/bash
echo "启动文件快传服务器 (.NET版本)"
echo "访问地址: http://localhost:8080"
echo "按 Ctrl+C 停止服务器"
dotnet FileTransferDotNet.dll
EOF

cat > "$OUTPUT_DIR/start.bat" << 'EOF'
@echo off
echo 启动文件快传服务器 (.NET版本)
echo 访问地址: http://localhost:8080
echo 按 Ctrl+C 停止服务器
dotnet FileTransferDotNet.dll
pause
EOF

chmod +x "$OUTPUT_DIR/start.sh"

# 创建Docker构建脚本
cat > "$OUTPUT_DIR/build-docker.sh" << 'EOF'
#!/bin/bash
echo "构建Docker镜像..."
docker build -t file-transfer-dotnet .
echo "Docker镜像构建完成！"
echo "运行命令: docker run -p 8080:8080 file-transfer-dotnet"
EOF

cat > "$OUTPUT_DIR/build-docker.bat" << 'EOF'
@echo off
echo 构建Docker镜像...
docker build -t file-transfer-dotnet .
echo Docker镜像构建完成！
echo 运行命令: docker run -p 8080:8080 file-transfer-dotnet
pause
EOF

chmod +x "$OUTPUT_DIR/build-docker.sh"

# 检查输出文件
echo "检查输出文件..."
if [ -f "$OUTPUT_DIR/FileTransferDotNet.dll" ]; then
    echo "✅ 主程序文件已生成"
else
    echo "❌ 主程序文件生成失败"
    exit 1
fi

if [ -f "$OUTPUT_DIR/FileTransferDotNet.exe" ]; then
    echo "✅ Windows可执行文件已生成"
fi

# 显示输出目录内容
echo "输出文件列表:"
ls -la "$OUTPUT_DIR"

# 计算文件大小
OUTPUT_SIZE=$(du -sh "$OUTPUT_DIR" | cut -f1)
echo "总大小: $OUTPUT_SIZE"

echo ""
echo "🎉 构建完成！"
echo "输出目录: $OUTPUT_DIR"
echo ""
echo "运行方式:"
echo "1. 直接运行: cd $OUTPUT_DIR && ./start.sh"
echo "2. Docker运行: cd $OUTPUT_DIR && ./build-docker.sh"
echo "3. Docker Compose: cd $OUTPUT_DIR && docker-compose up"
echo ""
echo "访问地址: http://localhost:8080"
echo "完成时间: $(date)"