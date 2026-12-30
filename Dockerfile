# 多阶段构建：SDK 里 publish，运行时镜像里只放产物
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY FileTransferDotNet/FileTransferDotNet.csproj FileTransferDotNet/
RUN dotnet restore FileTransferDotNet/FileTransferDotNet.csproj
COPY FileTransferDotNet/ FileTransferDotNet/
RUN dotnet publish FileTransferDotNet/FileTransferDotNet.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
# 上传、临时分片、房间状态都在程序目录下，需要持久化时挂卷：
#   docker run -p 8080:8080 -v ft-uploads:/app/uploads -v ft-temp:/app/temp -v ft-state:/app/state ...
EXPOSE 8080
ENTRYPOINT ["dotnet", "FileTransferDotNet.dll"]
