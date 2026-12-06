#!/usr/bin/env bash
# Aktualizacja działającej instalacji FinTeczka w kontenerze LXC (Debian/Ubuntu) do nowej paczki z deploy/publish-linux.sh.
# Uruchom jako root:
#   ./update.sh                              - w katalogu rozpakowanej paczki
#   ./update.sh finteczka-linux-x64.tar.gz    - wprost z archiwum
# Przebieg: kopia danych i poprzedniej wersji -> podmiana aplikacji -> start -> sprawdzenie /health.
# Gdy nowa wersja nie wstanie, skrypt przywraca poprzednią wersję i dane sprzed aktualizacji (migracje bazy mogły je już zmienić).
set -euo pipefail

APP=/opt/finteczka
DATA=/var/lib/finteczka
BACKUPS=/var/backups/finteczka
KEEP=5                                   # ile ostatnich kopii danych zostawić
PORT="${FINTECZKA_PORT:-8080}"

[ "$(id -u)" -eq 0 ] || { echo "Uruchom jako root."; exit 1; }
[ -x "$APP/FinTeczka.Plus.Host" ] || [ -x "$APP/FinTeczka.Web" ] || { echo "Brak instalacji w $APP - najpierw ./install.sh."; exit 1; }

SRC="$(cd "$(dirname "$0")" && pwd)"
if [ "${1:-}" != "" ]; then
  TMP="$(mktemp -d)"
  trap 'rm -rf "$TMP"' EXIT
  tar -xzf "$1" -C "$TMP"
  SRC="$(find "$TMP" -maxdepth 2 \( -name FinTeczka.Plus.Host -o -name FinTeczka.Web \) -type f -printf '%h\n' -quit)"
fi
[ -n "$SRC" ] && { [ -f "$SRC/FinTeczka.Plus.Host" ] || [ -f "$SRC/FinTeczka.Web" ]; } || { echo "W $SRC nie ma paczki FinTeczka (FinTeczka.Plus.Host / FinTeczka.Web)."; exit 1; }
[ "$SRC" != "$APP" ] || { echo "Uruchom update.sh z katalogu nowej paczki lub podaj ścieżkę do archiwum .tar.gz."; exit 1; }

STAMP="$(date +%Y%m%d-%H%M%S)"
install -d -m 700 "$BACKUPS"

echo "Zatrzymuję usługę..."
systemctl stop finteczka

# Kopia danych przy zatrzymanej usłudze - plik SQLite (z WAL) jest wtedy spójny.
echo "Kopia danych: $BACKUPS/data-$STAMP.tar.gz"
tar -czf "$BACKUPS/data-$STAMP.tar.gz" -C "$(dirname "$DATA")" "$(basename "$DATA")"

# Uprawnienia jak w install.sh (instalacje sprzed tej wersji): dane i konfiguracja tylko dla usługi.
chmod 750 "$DATA"
[ -f /etc/finteczka/finteczka.env ] && chown root:finteczka /etc/finteczka/finteczka.env && chmod 640 /etc/finteczka/finteczka.env

echo "Podmieniam aplikację (poprzednia wersja w $APP.prev)..."
rm -rf "$APP.prev"
mv "$APP" "$APP.prev"
install -d "$APP"
cp -r "$SRC"/. "$APP"/
for bin in FinTeczka.Plus.Host FinTeczka.Web; do
  if [ -f "$APP/$bin" ]; then
    chmod +x "$APP/$bin"
  fi
done
if [ -f "$APP/finteczka.service" ] && ! cmp -s "$APP/finteczka.service" /etc/systemd/system/finteczka.service; then
  cp "$APP/finteczka.service" /etc/systemd/system/finteczka.service
  systemctl daemon-reload
fi

healthy() {
  for _ in $(seq 1 60); do
    if (exec 3<>"/dev/tcp/127.0.0.1/$PORT" && printf 'GET /health HTTP/1.0\r\nHost: localhost\r\n\r\n' >&3 && head -n1 <&3 | grep -q ' 200 ') 2>/dev/null; then
      return 0
    fi
    sleep 1
  done
  return 1
}

echo "Uruchamiam nową wersję..."
systemctl start finteczka
if healthy; then
  echo "Aktualizacja zakończona: http://$(hostname -I | awk '{print $1}'):$PORT"
  # Starsze kopie danych - zostaje $KEEP najnowszych.
  ls -1t "$BACKUPS"/data-*.tar.gz 2>/dev/null | tail -n +$((KEEP + 1)) | xargs -r rm -f
  exit 0
fi

echo "Nowa wersja nie odpowiada na /health - przywracam poprzednią wersję i dane z $BACKUPS/data-$STAMP.tar.gz." >&2
journalctl -u finteczka -n 30 --no-pager >&2 || true
systemctl stop finteczka || true
rm -rf "$APP"
mv "$APP.prev" "$APP"
cp "$APP/finteczka.service" /etc/systemd/system/finteczka.service 2>/dev/null && systemctl daemon-reload || true
rm -rf "$DATA"
tar -xzf "$BACKUPS/data-$STAMP.tar.gz" -C "$(dirname "$DATA")"
systemctl start finteczka
exit 1
