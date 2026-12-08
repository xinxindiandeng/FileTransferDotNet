# 使用官方 .NET 10 运行时镜像作为基础镜像
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 8080

# 使用官方 .NET 10 SDK 镜像进行构建
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# 复制项目文件
COPY ["FileTransferDotNet.csproj", "./"]
RUN dotnet restore "FileTransferDotNet.csproj"

# 复制所有源代码
COPY . .

# 构建应用
RUN dotnet build "FileTransferDotNet.csproj" -c Release -o /app/build

# 发布应用
FROM build AS publish
RUN dotnet publish "FileTransferDotNet.csproj" -c Release -o /app/publish

# 最终阶段
FROM base AS final
WORKDIR /app

# 复制发布的应用
COPY --from=publish /app/publish .

# 设置环境变量
ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production

# 健康检查依赖 curl，runtime 镜像默认不带
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

# 创建非root用户
RUN groupadd -r appuser && useradd -r -g appuser appuser
RUN chown -R appuser:appuser /app
USER appuser

# 健康检查：/Login 匿名可访问，不依赖鉴权
HEALTHCHECK --interval=30s --timeout=10s --start-period=20s --retries=3 \
    CMD curl -f http://localhost:8080/Login || exit 1

# 启动应用
ENTRYPOINT ["dotnet", "FileTransferDotNet.dll"]