# syntax=docker/dockerfile:1
# Build: docker build -t seance .
# Run:   docker run --rm -p 8080:8080 seance
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY Directory.Build.props Seance.sln ./
COPY src/Seance.Core/Seance.Core.csproj src/Seance.Core/
COPY src/Seance.Api/Seance.Api.csproj src/Seance.Api/
RUN dotnet restore src/Seance.Api/Seance.Api.csproj
COPY src/Seance.Core/ src/Seance.Core/
COPY src/Seance.Api/ src/Seance.Api/
RUN dotnet publish src/Seance.Api/Seance.Api.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# Chiseled image: no shell, no package manager, runs as non-root user "app" (uid 1654).
FROM mcr.microsoft.com/dotnet/aspnet:9.0-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /app ./
# SEANCE_BEHIND_PROXY is off by default: only enable it behind exactly one trusted proxy (the
# App Runner template sets it), otherwise clients could spoof X-Forwarded-For to dodge rate limits.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=true
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "Seance.Api.dll"]
