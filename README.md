# FinTeczka

[![Ostatnia wersja](https://img.shields.io/github/v/release/finteczka/finteczka?style=flat-square&label=Wersja&color=1D3B6E&labelColor=141B26)](https://github.com/finteczka/finteczka/releases/latest)
[![Licencja Core](https://img.shields.io/badge/Core-AGPL--3.0-165B3F?style=flat-square&labelColor=141B26)](LICENSE)
[![Pobrania](https://img.shields.io/github/downloads/finteczka/finteczka/total?style=flat-square&label=Downloads&color=165B3F&labelColor=141B26)](https://github.com/finteczka/finteczka/releases)
[![Linux x64 / ARM64](https://img.shields.io/badge/Linux-x64%20%7C%20ARM64-164B70?style=flat-square&logo=linux&logoColor=white&labelColor=141B26)](#2-debian--ubuntu--istniejący-kontener-lxc--mały-vps-x64-oraz-arm64)
[![Windows x64](https://img.shields.io/badge/Windows-x64-1D3B6E?style=flat-square&logo=windows&logoColor=white&labelColor=141B26)](#4-windows-x64---gotowa-paczka-zip-bez-instalacji-net)
[![Proxmox VE LXC](https://img.shields.io/badge/Proxmox%20VE-LXC-2B549A?style=flat-square&logo=proxmox&logoColor=white&labelColor=141B26)](#1-proxmox-ve---kontener-lxc-zalecane-jedno-polecenie-na-hoście)
[![Docker / Podman](https://img.shields.io/badge/Docker%20%2F%20Podman-amd64%20%7C%20arm64-164B70?style=flat-square&logo=docker&logoColor=white&labelColor=141B26)](#3-docker--podman-multi-arch-linuxamd64-linuxarm64)

**Twoje finanse. Wreszcie czytelnie. Zaszyfrowane dla innych.**

Osobisty monitor finansów uruchamiany na własnym sprzęcie (self-hosted): portfel inwestycyjny (akcje, ETF-y, obligacje skarbowe, kryptowaluty), ponad 30 importerów wyciągów z biur maklerskich i banków, wydatki domowe, nieruchomości i media/PV, majątek netto, cele, OKI, powiadomienia e-mail i Pushover, szyfrowanie danych użytkowników, 2FA/klucze dostępu (passkeys), kopie `.ftkopia` oraz czerwona teczka dla bliskich.

- Strona programu i zrzuty ekranu: **https://finteczka.pl**
- Instrukcja użytkownika: **https://finteczka.pl/instrukcja/**
- Wszystkie wydania i lista zmian: [Releases](https://github.com/finteczka/finteczka/releases)

---

## Szybka instalacja gotowego wydania

Oficjalne paczki i obraz Dockera z [Releases](https://github.com/finteczka/finteczka/releases) zawierają kompletny program gotowy do uruchomienia na własnym serwerze.

### 1. Proxmox VE - kontener LXC (zalecane, jedno polecenie na hoście)

Uruchom w powłoce hosta Proxmox jako `root` (tworzy nieuprzywilejowany kontener LXC na Debianie, instaluje FinTeczkę i opcjonalnie konfiguruje plik klucza sejfu poza kopią kontenera):

```bash
bash -c "$(curl -fsSL https://raw.githubusercontent.com/finteczka/finteczka/main/proxmox-lxc.sh)"
```

Kolejne aktualizacje z hosta Proxmox:
```bash
pct exec <CTID> -- finteczka-update
```

---

### 2. Debian / Ubuntu / istniejący kontener LXC / mały VPS (x64 oraz ARM64)

Jedno polecenie rozpoznaje architekturę (`linux-x64` lub `linux-arm64`), sprawdza sumę kontrolną SHA-256 i instaluje usługę systemową `finteczka` (port `8080`). W tym wariancie program działa sprawnie już na małym serwerze VPS z 1 GB RAM i 10 GB dysku:

```bash
curl -fsSL https://raw.githubusercontent.com/finteczka/finteczka/main/install.sh | sudo bash
```

Kolejne aktualizacje (z automatyczną kopią danych i przywracaniem poprzedniej wersji w razie błędu):
```bash
sudo finteczka-update
```

---

### 3. Docker / Podman (multi-arch: `linux/amd64`, `linux/arm64`)

```bash
mkdir -p finteczka && cd finteczka
curl -fsSLO https://raw.githubusercontent.com/finteczka/finteczka/main/docker-compose.yml
docker compose up -d
```

Po chwili program działa pod adresem `http://<adres-serwera>:8080`.

Aktualizacja w Dockerze:
```bash
docker compose pull && docker compose up -d
```

---

### 4. Windows (x64 - gotowa paczka ZIP, bez instalacji .NET)

Jeśli chcesz szybko przetestować FinTeczkę albo korzystać z niej lokalnie na swoim komputerze z Windows 10/11 bez stawiania serwera:

1. Pobierz [`finteczka-win-x64.zip`](https://github.com/finteczka/finteczka/releases/latest/download/finteczka-win-x64.zip) z [Releases](https://github.com/finteczka/finteczka/releases/latest) i rozpakuj do wybranego folderu (np. `C:\FinTeczka`).
2. Kliknij dwukrotnie `Uruchom-FinTeczke.bat` — program uruchomi się lokalnie i otworzy przeglądarkę pod adresem `http://localhost:8080`.
3. Wszystkie dane zapisują się w podfolderze `data\` obok programu (później możesz je w każdej chwili przenieść na serwer plikiem kopii `.ftkopia`).

> **Ostrzeżenie Windows SmartScreen:** przy pierwszym uruchomieniu Windows może wyświetlić komunikat *„System Windows ochronił ten komputer”* (nieznany wydawca), ponieważ paczka nie jest podpisana płatnym certyfikatem wydawcy. Kliknij **Więcej informacji → Uruchom mimo to** (sumę SHA-256 paczki możesz porównać z plikiem `SHA256SUMS` w wydaniu). Jeśli wolisz nie uruchamiać gotowego `.exe`, możesz skompilować otwartą wersję Podstawową samodzielnie ze źródeł poniżej.

---

### Ręczne pobranie paczki (Linux i Windows)

Paczki dla Linuksa (`finteczka-linux-x64.tar.gz`, `finteczka-linux-arm64.tar.gz`), paczkę dla Windows (`finteczka-win-x64.zip`) oraz plik sum kontrolnych `SHA256SUMS` znajdziesz na stronie [Releases](https://github.com/finteczka/finteczka/releases/latest).

```bash
tar xzf finteczka-linux-x64.tar.gz
cd finteczka-linux-x64 && sudo ./install.sh
```

Za serwerem pośredniczącym (Caddy, nginx, Traefik) wymagana jest obsługa WebSocketów oraz wpisanie adresu IP proxy w `FINTECZKA_Hosting__TrustedProxies`.

---

## Kod źródłowy i budowanie ze źródeł (Open-Core)

To repozytorium zawiera **pełny, samodzielny kod źródłowy edycji Podstawowej (Core)** w .NET 10 / Blazor na licencji **GNU AGPL-3.0** ([LICENSE](LICENSE)).

Możesz zweryfikować działanie szyfrowania, importerów, kopii zapasowych i braku telemetrii, a także samodzielnie zbudować oraz uruchomić edycję Podstawową bez żadnych zamkniętych zależności:

### Uruchomienie, testy i własna paczka z .NET 10 SDK (Linux / Windows / macOS)

```bash
git clone https://github.com/finteczka/finteczka.git
cd finteczka
dotnet test FinTeczka.slnx
FINTECZKA_TEST_ENCRYPTION=1 dotnet test FinTeczka.slnx
dotnet run --project src/FinTeczka.Web
```

Zbudowanie samodzielnej paczki dla Windows (bez konieczności posiadania .NET na docelowym komputerze):
```powershell
# PowerShell na Windows:
.\deploy\publish-windows.ps1
```
```bash
# albo cross-publish z Linuksa:
./deploy/publish-windows.sh win-x64 core
```

### Zbudowanie własnego obrazu Dockera (edycja Podstawowa)

```bash
docker build -t finteczka-core .
docker run -d -p 8080:8080 -v finteczka-data:/data --name finteczka finteczka-core
```

### Co jest w Core (open-source), a co w module dodatkowym (Plus)?

- **Core (ten kod źródłowy, AGPL-3.0):** kompletny monitoring portfela (akcje, ETF-y, obligacje skarbowe, krypto), 30+ importerów wyciągów maklerskich i bankowych, ręczne pobieranie IBKR Flex, powiadomienia e-mail i Pushover, budżet i wydatki, nieruchomości i media/PV, majątek netto, cele, OKI, analiza AI na własnym kluczu, szyfrowanie danych, 2FA/passkeys, kopie `.ftkopia`, konta domowników i czerwona teczka.
- **Moduł FinTeczka Plus (zamknięte źródła w oficjalnych wydaniach z Releases / GHCR):** opcjonalne narzędzia specjalistyczne — pomocnicze zestawienia do PIT-38 (PDF/XLSX), symulator podatkowy, kalkulator wykupu i zamiany obligacji, raport roczny PDF, eksport dla księgowego, przekroje zrealizowanych sprzedaży w tabeli przestawnej oraz automatyczny harmonogram pobierania IBKR.

Schemat bazy danych SQLite i format kopii `.ftkopia` są w pełni zgodne między obiema wersjami.

---

## Zgłaszanie błędów i współpraca

Znalazłeś błąd albo masz plik z banku/biura maklerskiego, którego FinTeczka jeszcze nie rozpoznaje? Dodaj zgłoszenie w [GitHub Issues](https://github.com/FinTeczka/finteczka/issues) (zgłoszenia są publiczne — pamiętaj o usunięciu danych osobowych i zastąpieniu prawdziwych kwot zmyślonymi w przykładowych plikach).

Zasady zgłaszania zmian w kodzie i umowa kontrybutora (CLA) opisane są w [CONTRIBUTING.md](CONTRIBUTING.md).

## Licencja i zastrzeżenia

- **Kod źródłowy w tym repozytorium (FinTeczka Podstawowa / Core):** udostępniany na licencji **GNU Affero General Public License v3.0 (AGPL-3.0)** — pełny tekst w [LICENSE](LICENSE).
- **Oficjalne gotowe wydania (paczki w Releases oraz obraz GHCR z modułem Plus):** udostępniane w postaci skompilowanej do użytku osobistego na warunkach [LICENSE.md](LICENSE.md).
- **Znak towarowy, grafiki i treść instrukcji:** licencja AGPL-3.0 obejmuje kod źródłowy i nie udziela prawa do posługiwania się nazwą **FinTeczka**, jej logo ani zrzutami ekranu w zmodyfikowanych lub pochodnych wydaniach (zasady korzystania z instrukcji: `website/instrukcja/index.html#prawa`).
- **Składniki osób trzecich:** wykaz w [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- **Źródła danych rynkowych:** FinTeczka działa lokalnie na Twoim sprzęcie. To użytkownik decyduje, z jakich źródeł notowań i kursów korzysta (własne pliki CSV, własne adresy źródeł, NBP, GUS, oficjalne oferty obligacji, opcjonalne zewnętrzne serwisy notowań) i odpowiada za zgodność korzystania z zewnętrznych serwisów z ich regulaminami.
- **Charakter pomocniczy:** FinTeczka nie jest doradztwem inwestycyjnym ani podatkowym — wyliczenia mają charakter pomocniczy, a za decyzje i treść zeznań podatkowych odpowiada użytkownik.
