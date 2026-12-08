# 管片养护监控系统 Web 端（Blazor Server）
# 本机：docker build -t segment-curing . && docker run -d -p 8090:8090 -v curing-data:/app/Data segment-curing
# Render：直接连接 GitHub 仓库，runtime 选 Docker，自动读取本文件；端口由平台注入的 PORT 环境变量决定。

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/SegmentCuring.Web/SegmentCuring.Web.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .

# 数据持久化目录：SQLite 数据库 + Data Protection 密钥环（Data/keys）。
# 密钥环不持久化会导致每次重建容器后所有登录 Cookie 失效。
VOLUME ["/app/Data"]

# 端口：本地默认 8090；Render 会注入 PORT（通常 10000），Program.cs 优先读取该变量
ENV PORT=8090
# 免费层内存有限，关闭服务端 GC 降低内存占用
ENV DOTNET_gcServer=0
ENV ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8090

ENTRYPOINT ["dotnet", "SegmentCuring.Web.dll"]
