#!/usr/bin/env bash
# Buduje samodzielną paczkę FinTeczka dla Linuksa (nie wymaga zainstalowanego .NET na serwerze).
# Użycie: ./deploy/publish-linux.sh [linux-x64|linux-arm64] [auto|full|core]
set -euo pipefail
RID="${1:-linux-x64}"
EDITION="${2:-auto}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"

PLUS_HOST="$ROOT/plus/src/FinTeczka.Plus.Host/FinTeczka.Plus.Host.csproj"
CORE_HOST="$ROOT/src/FinTeczka.Web/FinTeczka.Web.csproj"

if [ "$EDITION" = "auto" ]; then
  if [ -f "$PLUS_HOST" ]; then
    EDITION="full"
  else
    EDITION="core"
  fi
fi

case "$EDITION" in
  full)
    if [ ! -f "$PLUS_HOST" ]; then
      echo "Błąd: wariant 'full' wymaga projektu $PLUS_HOST (w repozytorium Core użyj 'core')." >&2
      exit 1
    fi
    PROJECT="$PLUS_HOST"
    BIN_NAME="FinTeczka.Plus.Host"
    LICENSE_FILE="$ROOT/LICENSE.md"
    ;;
  core)
    PROJECT="$CORE_HOST"
    BIN_NAME="FinTeczka.Web"
    LICENSE_FILE="$ROOT/LICENSE"
    ;;
  *)
    echo "Nieznany wariant: $EDITION (dozwolone: auto, full, core)" >&2
    exit 1
    ;;
esac

OUT="$ROOT/deploy/out/finteczka-$RID"
rm -rf "$OUT"
dotnet publish "$PROJECT" -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true -o "$OUT"

cp "$ROOT/deploy/lxc/finteczka.service" "$ROOT/deploy/lxc/install.sh" "$ROOT/deploy/lxc/update.sh" "$OUT/"
sed -i "s|ExecStart=/opt/finteczka/FinTeczka\.Web|ExecStart=/opt/finteczka/${BIN_NAME}|g" "$OUT/finteczka.service"

# Licencja i licencje składników osób trzecich (MIT, Apache 2.0, OFL, AGPL wymagają dołączenia ich tekstów do paczki).
cp "$LICENSE_FILE" "$ROOT/THIRD-PARTY-NOTICES.md" "$OUT/"

# Paczka samodzielna zawiera środowisko .NET i ASP.NET Core - ich wykazy składników osób trzecich z paczek runtime (wersja z deps.json).
NUGET="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
for pack in Microsoft.NETCore.App Microsoft.AspNetCore.App; do
  ver="$(grep -oE "\"runtimepack\.$pack\.Runtime\.$RID/[^\"]+\"" "$OUT/${BIN_NAME}.deps.json" | head -n 1 | sed -E 's|.*/([^"]+)"|\1|' || true)"
  notice="$NUGET/$(echo "$pack.Runtime.$RID" | tr '[:upper:]' '[:lower:]')/$ver/THIRD-PARTY-NOTICES.TXT"
  if [ -n "$ver" ] && [ -f "$notice" ]; then
    cp "$notice" "$OUT/THIRD-PARTY-NOTICES-$pack.txt"
  else
    echo "Uwaga: brak wykazu składników osób trzecich $pack ($notice)" >&2
  fi
done

tar -C "$ROOT/deploy/out" -czf "$ROOT/deploy/out/finteczka-$RID.tar.gz" "finteczka-$RID"
echo "Gotowe ($EDITION): $ROOT/deploy/out/finteczka-$RID.tar.gz"
