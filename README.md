# FinTeczka

[![Ostatnia wersja](https://img.shields.io/github/v/release/finteczka/finteczka?style=flat-square&label=Wersja&color=1D3B6E&labelColor=141B26)](https://github.com/finteczka/finteczka/releases/latest)
[![Pobrania](https://img.shields.io/github/downloads/finteczka/finteczka/total?style=flat-square&label=Downloads&color=165B3F&labelColor=141B26)](https://github.com/finteczka/finteczka/releases)
[![Linux x64 / ARM64](https://img.shields.io/badge/Linux-x64%20%7C%20ARM64-164B70?style=flat-square&logo=linux&logoColor=white&labelColor=141B26)](#2-debian--ubuntu--istniejący-kontener-lxc--mały-vps-x64-oraz-arm64)
[![Proxmox VE LXC](https://img.shields.io/badge/Proxmox%20VE-LXC-2B549A?style=flat-square&logo=proxmox&logoColor=white&labelColor=141B26)](#1-proxmox-ve---kontener-lxc-zalecane-jedno-polecenie-na-hoście)
[![Docker / Podman](https://img.shields.io/badge/Docker%20%2F%20Podman-amd64%20%7C%20arm64-164B70?style=flat-square&logo=docker&logoColor=white&labelColor=141B26)](#3-docker--podman-multi-arch-linuxamd64-linuxarm64)

**Twoje finanse. Wreszcie czytelnie. Zaszyfrowane dla innych.**

Osobisty monitor finansów na Twoim serwerze: portfel inwestycyjny (akcje, ETF-y, obligacje skarbowe, kryptowaluty), pomocnicze zestawienia do PIT-38 i symulator podatkowy, wydatki z wyciągów bankowych, nieruchomości i media, majątek netto oraz czerwona teczka dla bliskich.

- Strona programu i zrzuty ekranu: **https://finteczka.pl**
- Instrukcja użytkownika: **https://finteczka.pl/instrukcja/**
- Wszystkie wydania i lista zmian: [Releases](https://github.com/finteczka/finteczka/releases)

---

## Szybka instalacja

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

## Ręczne pobranie paczki

Paczki dla Linuksa (`finteczka-linux-x64.tar.gz`, `finteczka-linux-arm64.tar.gz`) oraz plik sum kontrolnych `SHA256SUMS` znajdziesz na stronie [Releases](https://github.com/finteczka/finteczka/releases/latest).

```bash
tar xzf finteczka-linux-x64.tar.gz
cd finteczka-linux-x64 && sudo ./install.sh
```

Za serwerem pośredniczącym (Caddy, nginx, Traefik) wymagana jest obsługa WebSocketów oraz wpisanie adresu IP proxy w `FINTECZKA_Hosting__TrustedProxies`.

---

## Zgłaszanie błędów i brakujących formatów importu

Znalazłeś błąd albo masz plik z banku/biura maklerskiego, którego FinTeczka jeszcze nie rozpoznaje? Dodaj zgłoszenie w [GitHub Issues](https://github.com/FinTeczka/finteczka/issues) (zgłoszenia są publiczne - pamiętaj o usunięciu danych osobowych i zastąpieniu prawdziwych kwot zmyślonymi w przykładowych plikach).

## Licencja i zastrzeżenia

Program udostępniany jest w postaci skompilowanej na zasadach licencji do użytku osobistego - szczegóły w [LICENSE.md](LICENSE.md). Wykaz składników osób trzecich znajduje się w [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

FinTeczka nie jest doradztwem inwestycyjnym ani podatkowym - wyliczenia mają charakter pomocniczy, a za decyzje i treść zeznań podatkowych odpowiada użytkownik.
