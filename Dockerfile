# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# 先只複製專案檔還原套件以重用快取；注意 Blazor 的前端腳本資產要等原始碼（.razor）進來後才會被加入，所以 publish 時會再還原一次，不可加 --no-restore
COPY LlmRagMcpFull.slnx ./
COPY src/Core/*.csproj src/Core/
COPY src/Web/*.csproj src/Web/
COPY src/McpServer/*.csproj src/McpServer/
RUN dotnet restore src/Web/LlmRag.Web.csproj && dotnet restore src/McpServer/LlmRag.McpServer.csproj

COPY src/ src/
RUN dotnet publish src/Web/LlmRag.Web.csproj -c Release -o /out/web \
 && dotnet publish src/McpServer/LlmRag.McpServer.csproj -c Release -o /out/mcp

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /out/web ./
COPY --from=build /out/mcp ./mcp
ENV ASPNETCORE_URLS=http://+:8080 \
    McpServer__Dll=/app/mcp/LlmRag.McpServer.dll
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "LlmRag.Web.dll"]
