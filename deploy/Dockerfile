# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props Mailien.slnx ./
COPY src/Mailien.Domain/Mailien.Domain.csproj src/Mailien.Domain/
COPY src/Mailien.Specs/Mailien.Specs.csproj src/Mailien.Specs/
COPY src/Mailien.Scripting/Mailien.Scripting.csproj src/Mailien.Scripting/
COPY src/Mailien.AI/Mailien.AI.csproj src/Mailien.AI/
COPY src/Mailien.UI/Mailien.UI.csproj src/Mailien.UI/
COPY src/Mailien.Server/Mailien.Server.csproj src/Mailien.Server/

RUN dotnet restore src/Mailien.Server/Mailien.Server.csproj

COPY packs/ packs/
COPY src/ src/
RUN dotnet publish src/Mailien.Server/Mailien.Server.csproj \
    -c Release \
    --no-restore \
    -o /out

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine AS runtime

RUN apk add --no-cache ca-certificates tzdata icu-libs \
 && adduser -D -u 10001 -H -s /sbin/nologin mailien \
 && mkdir -p /data \
 && chown mailien:mailien /data

ENV DOTNET_gcServer=0 \
    DOTNET_GCHeapHardLimit=0x12000000 \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    TMPDIR=/tmp \
    PORT=8080

WORKDIR /app
COPY --from=build /out/ ./

USER mailien

EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --retries=3 --start-period=15s \
  CMD ["dotnet", "/app/Mailien.Server.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "/app/Mailien.Server.dll"]
