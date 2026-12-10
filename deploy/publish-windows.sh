#!/usr/bin/env bash
# Buduje samodzielną paczkę FinTeczka dla systemu Windows (nie wymaga zainstalowanego .NET na komputerze użytkownika).
# Działa z Linuksa (cross-publish .NET) oraz w GitHub Actions.
# Użycie: ./deploy/publish-windows.sh [win-x64] [auto|full|core]
set -euo pipefail
RID="${1:-win-x64}"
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
rm -rf "$OUT" "$ROOT/deploy/out/finteczka-$RID.zip"
dotnet publish "$PROJECT" -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true -o "$OUT"

cp "$ROOT/deploy/windows/Uruchom-FinTeczke.bat" "$ROOT/deploy/windows/CZYTAJ-TO.txt" "$OUT/"
sed -i "s|FinTeczka\.Web\.exe|${BIN_NAME}.exe|g" "$OUT/Uruchom-FinTeczke.bat"

# Końce wiersza CRLF w plikach dla Windows (cmd.exe i Notatnik).
sed -i 's/\r$//; s/$/\r/' "$OUT/Uruchom-FinTeczke.bat" "$OUT/CZYTAJ-TO.txt"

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

if command -v zip >/dev/null 2>&1; then
  (cd "$ROOT/deploy/out" && zip -qr "finteczka-$RID.zip" "finteczka-$RID")
else
  python3 - "$ROOT/deploy/out" "finteczka-$RID" <<'PY'
import os, sys, zipfile
base, folder = sys.argv[1], sys.argv[2]
src = os.path.join(base, folder)
dst = os.path.join(base, f"{folder}.zip")
with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED) as zf:
    for root, _, files in os.walk(src):
        for name in sorted(files):
            full = os.path.join(root, name)
            zf.write(full, os.path.relpath(full, base))
PY
fi

echo "Gotowe ($EDITION): $ROOT/deploy/out/finteczka-$RID.zip"
