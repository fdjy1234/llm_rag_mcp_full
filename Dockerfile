# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# 先只複製專案檔還原套件，原始碼改動時可重用這一層快取
COPY LlmRagMcpFull.slnx ./
COPY src/Core/*.csproj src/Core/
COPY src/Web/*.csproj src/Web/
COPY src/McpServer/*.csproj src/McpServer/
RUN dotnet restore src/Web/LlmRag.Web.csproj && dotnet restore src/McpServer/LlmRag.McpServer.csproj

COPY src/ src/
RUN dotnet publish src/Web/LlmRag.Web.csproj -c Release -o /out/web --no-restore \
 && dotnet publish src/McpServer/LlmRag.McpServer.csproj -c Release -o /out/mcp --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /out/web ./
COPY --from=build /out/mcp ./mcp
ENV ASPNETCORE_URLS=http://+:8080 \
    McpServer__Dll=/app/mcp/LlmRag.McpServer.dll
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "LlmRag.Web.dll"]
