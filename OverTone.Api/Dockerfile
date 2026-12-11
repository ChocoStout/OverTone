# OverTone HTTP API. Build from the repository root:
#   docker build -f OverTone.Api/Dockerfile -t overtone-api .
#   docker run -p 8080:8080 -e OverTone__ApiKey=change-me overtone-api
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore first, from the project files alone, so code edits don't invalidate the package layer.
COPY global.json Directory.Build.props Directory.Packages.props icon.png ./
COPY OverTone/OverTone.csproj OverTone/
COPY OverTone.Api/OverTone.Api.csproj OverTone.Api/
RUN dotnet restore OverTone.Api/OverTone.Api.csproj
COPY OverTone/ OverTone/
COPY OverTone.Api/ OverTone.Api/
RUN dotnet publish OverTone.Api/OverTone.Api.csproj -c Release -f net10.0 --no-restore -o /app /p:UseAppHost=false

# Chiseled: no shell or package manager, non-root by default. The API needs no ICU or tzdata
# (InvariantGlobalization), so the plain variant is enough.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /app .
# The base image already listens on 8080 (ASPNETCORE_HTTP_PORTS).
EXPOSE 8080
ENTRYPOINT ["dotnet", "OverTone.Api.dll"]
