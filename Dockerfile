# syntax=docker/dockerfile:1
# FinTeczka (edycja Podstawowa / Core, AGPL-3.0) - obraz kontenera multi-arch (linux/amd64, linux/arm64).
# Etap build zawsze działa na natywnej architekturze hosta ($BUILDPLATFORM) i publikuje pod docelowy $TARGETARCH - bez powolnej emulacji .NET.

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Build.targets Directory.Packages.props ./
COPY src/FinTeczka.Domain/FinTeczka.Domain.csproj src/FinTeczka.Domain/
COPY src/FinTeczka.Application/FinTeczka.Application.csproj src/FinTeczka.Application/
COPY src/FinTeczka.Infrastructure/FinTeczka.Infrastructure.csproj src/FinTeczka.Infrastructure/
COPY src/FinTeczka.Web/FinTeczka.Web.csproj src/FinTeczka.Web/
RUN arch="${TARGETARCH:-$(uname -m)}" \
    && case "$arch" in arm64|aarch64) rid="linux-arm64" ;; *) rid="linux-x64" ;; esac \
    && dotnet restore src/FinTeczka.Web/FinTeczka.Web.csproj -r "$rid"
COPY src/ src/
COPY website/instrukcja/ website/instrukcja/
COPY website/regulamin.html website/prywatnosc.html website/
COPY website/css/manual.css website/css/manual.css
COPY website/js/doc.js website/js/manual.js website/js/manual-index.js website/js/
COPY website/img/logo.svg website/img/logo.svg
COPY website/img/instrukcja/ website/img/instrukcja/
RUN arch="${TARGETARCH:-$(uname -m)}" \
    && case "$arch" in arm64|aarch64) rid="linux-arm64" ;; *) rid="linux-x64" ;; esac \
    && dotnet publish src/FinTeczka.Web/FinTeczka.Web.csproj -c Release -r "$rid" --no-self-contained \
       -o /app --no-restore -p:UseAppHost=false -p:DebugType=none -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG FINTECZKA_VERSION=dev
ARG PUBLIC_REPO=finteczka/finteczka
LABEL org.opencontainers.image.title="FinTeczka Core" \
      org.opencontainers.image.description="Osobisty monitor finansów na Twoim serwerze (edycja Podstawowa, AGPL-3.0) - portfel, obligacje skarbowe, wydatki, nieruchomości i czerwona teczka." \
      org.opencontainers.image.url="https://finteczka.pl" \
      org.opencontainers.image.source="https://github.com/${PUBLIC_REPO}" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.version="${FINTECZKA_VERSION}"
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    FINTECZKA_DataDirectory=/data \
    TZ=Europe/Warsaw
RUN mkdir -p /data && chown app:app /data
COPY --from=build --chown=app:app /app .
# Licencja (AGPL-3.0) i wykazy składników osób trzecich obok programu.
COPY --chown=app:app LICENSE THIRD-PARTY-NOTICES.md ./
USER app
VOLUME ["/data"]
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
  CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -n1 <&3 | grep -q ' 200 '"]
ENTRYPOINT ["dotnet", "FinTeczka.Web.dll"]
