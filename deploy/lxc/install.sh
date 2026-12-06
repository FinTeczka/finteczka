#!/usr/bin/env bash
# Instalacja FinTeczka w kontenerze LXC (Debian/Ubuntu) jako usługa systemd.
# Uruchom jako root w katalogu rozpakowanej paczki (deploy/publish-linux.sh).
set -euo pipefail
SRC="$(cd "$(dirname "$0")" && pwd)"

apt-get update -qq && apt-get install -y -qq libicu-dev tzdata ca-certificates >/dev/null || true

id finteczka >/dev/null 2>&1 || useradd --system --home /var/lib/finteczka --shell /usr/sbin/nologin finteczka
install -d -m 750 -o finteczka -g finteczka /var/lib/finteczka
install -d /etc/finteczka /opt/finteczka

systemctl stop finteczka 2>/dev/null || true
if [ "$SRC" != "/opt/finteczka" ]; then
  rm -rf /opt/finteczka/*
  cp -r "$SRC"/. /opt/finteczka/
fi
for bin in FinTeczka.Plus.Host FinTeczka.Web; do
  if [ -f "/opt/finteczka/$bin" ]; then
    chmod +x "/opt/finteczka/$bin"
  fi
done

if [ ! -f /etc/finteczka/finteczka.env ]; then
  cat > /etc/finteczka/finteczka.env <<'ENV'
# Feed wartości obligacji dla Portfolio Performance (puste = wyłączony)
FINTECZKA_BondFeed__ApiKey=
# Adres IP reverse proxy (np. kontenera z Caddy, 192.168.1.20), od którego przyjmować nagłówki X-Forwarded-* - zalecane za proxy.
# Puste = adresy lokalne i całe sieci prywatne: komputer z sieci domowej łączący się z pominięciem proxy poda wtedy dowolny adres klienta.
FINTECZKA_Hosting__TrustedProxies=
# Plik klucza z hosta otwierający sejf kluczy (instrukcja w README; puste = klucze jawnie w katalogu danych)
FINTECZKA_Secrets__HostKeyFile=
ENV
fi

# Dane i konfiguracja tylko dla usługi (i roota) - w kontenerze może działać inna usługa.
chmod 750 /var/lib/finteczka
chown root:finteczka /etc/finteczka/finteczka.env && chmod 640 /etc/finteczka/finteczka.env

cp /opt/finteczka/finteczka.service /etc/systemd/system/finteczka.service
systemctl daemon-reload
systemctl enable --now finteczka
echo "FinTeczka działa: http://$(hostname -I | awk '{print $1}'):8080"
grep -q '^FINTECZKA_Hosting__TrustedProxies=.' /etc/finteczka/finteczka.env \
  || echo "Za reverse proxy (np. Caddy) wpisz jego adres IP w /etc/finteczka/finteczka.env (FINTECZKA_Hosting__TrustedProxies=...) i uruchom: systemctl restart finteczka"
