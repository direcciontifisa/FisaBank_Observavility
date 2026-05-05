# ── Stage 1: build ────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY src/FisaBank.Api/FisaBank.Api.csproj ./FisaBank.Api/
RUN dotnet restore ./FisaBank.Api/FisaBank.Api.csproj

COPY src/FisaBank.Api/ ./FisaBank.Api/

# Sin --no-restore: publish hace su propio restore si algo falta
RUN dotnet publish ./FisaBank.Api/FisaBank.Api.csproj \
    -c Release \
    -o /app/publish

# ── Stage 2: runtime ──────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

RUN mkdir -p /app/logs

COPY --from=build /app/publish .

EXPOSE 5000

ENV ASPNETCORE_URLS=http://+:5000
ENV ASPNETCORE_ENVIRONMENT=Development

ENTRYPOINT ["dotnet", "FisaBank.Api.dll"]
