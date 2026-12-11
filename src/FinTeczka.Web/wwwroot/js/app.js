// FinTeczka - pomocnicze funkcje JS (motyw, pobieranie plików, PWA)
window.finteczka = {
    setTheme(theme) {
        document.cookie = "finteczka.theme=" + theme + ";path=/;max-age=31536000;samesite=lax";
        document.documentElement.setAttribute("data-theme", theme);
        // Arkusze motywu Radzen: jasny i ciemny (App.razor), „auto” - według ustawienia systemu.
        const light = document.getElementById("rz-theme-light");
        const dark = document.getElementById("rz-theme-dark");
        if (light && dark) {
            if (theme === "light") { light.media = "all"; dark.media = "not all"; }
            else if (theme === "dark") { light.media = "not all"; dark.media = "all"; }
            else { light.media = "(prefers-color-scheme: light)"; dark.media = "(prefers-color-scheme: dark)"; }
        }
        this.syncDarkCookie();
    },
    isDark() {
        const t = document.documentElement.getAttribute("data-theme");
        return t === "dark" || (t !== "light" && window.matchMedia("(prefers-color-scheme: dark)").matches);
    },
    syncDarkCookie() {
        document.cookie = "finteczka.dark=" + (this.isDark() ? "1" : "0") + ";path=/;max-age=31536000;samesite=lax";
    },
    // Szerokość strony (Ustawienia → Profil, przycisk w górnym pasku): pełna - treść na całe okno (monitory 4K bez pustych pasów po
    // bokach); zapamiętana w tej przeglądarce, a ciasteczko czyta serwer przy pierwszym renderze (bez przeskoku układu).
    setWidth(wide) {
        document.cookie = "finteczka.width=" + (wide ? "wide" : "standard") + ";path=/;max-age=31536000;samesite=lax";
        document.documentElement.setAttribute("data-width", wide ? "wide" : "standard");
        // Wykresy przeliczają rozmiar przy zmianie rozmiaru okna - bez tego zostałyby w starej szerokości.
        requestAnimationFrame(() => window.dispatchEvent(new Event("resize")));
    },
    isWide() { return document.documentElement.getAttribute("data-width") === "wide"; },
    // Tabela (AppGrid): Ctrl, Shift albo Cmd przy kliknięciu nagłówka dokłada kolumnę do sortowania, zwykłe kliknięcie sortuje po jednej -
    // jak w SfGrid. Nasłuch w fazie przechwytywania, więc wiadomość idzie do serwera przed obsługą kliknięcia przez tabelę.
    gridSortKeys(grid, dotnet) {
        grid?.addEventListener("click", e => {
            if (e.target.closest?.("th.rz-sortable-column") && !e.target.closest(".rz-cell-filter, .rz-grid-filter-icon, .rz-column-resizer")) {
                dotnet.invokeMethodAsync("SetMultiSort", e.ctrlKey || e.shiftKey || e.metaKey);
            }
        }, true);
    },
    blur(el) { el?.blur(); },
    // Podświetlona podpowiedź (strzałki) widoczna w przewijanej liście.
    revealActive(list) { list?.querySelector(".active")?.scrollIntoView({ block: "nearest" }); },
    // Element, którego nie można przeoczyć (np. nowe kody zapasowe do zanotowania), przewinięty do widoku.
    reveal(el) { el?.scrollIntoView({ block: "nearest", behavior: "smooth" }); },
    // Początek sekcji na górze okna (np. szczegóły po wyborze wiersza w tabeli nad nimi).
    revealTop(el) { el?.scrollIntoView({ block: "start", behavior: "smooth" }); },
    open(url) { window.open(url, "_blank", "noopener"); },
    navigate(url) { window.location.href = url; },
    async copyText(text) {
        try { await navigator.clipboard.writeText(text); return true; } catch { return false; }
    },
    downloadText(fileName, content, mime) {
        const blob = new Blob([content], { type: mime || "text/plain;charset=utf-8" });
        const a = document.createElement("a");
        a.href = URL.createObjectURL(blob);
        a.download = fileName;
        document.body.appendChild(a);
        a.click();
        setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 500);
    },
    print() { window.print(); },
    // Strona pod adresem z serwera jest już wyrenderowana (MainLayout po każdym renderze z nowym adresem) - gaśnie pasek przejścia.
    navigated(uri) { navProgress.navigated(uri); },
    // Rodzaj logo walorów do doboru tła kafelka (data-tone, style w app.css): „filled” - logo z własnym tłem (bez kafelka; jasny kafelek
    // prześwitywał na zaokrąglonych rogach jako obwódka), „dark” - ciemny znak na przezroczystym tle (jasny kafelek w motywie ciemnym),
    // „light” - jasny znak (ciemny kafelek w motywie jasnym), „mid” - pośrednie barwy (widoczne na obu tłach).
    logoTone(img) {
        try {
            const size = 32, canvas = document.createElement("canvas");
            canvas.width = canvas.height = size;
            const ctx = canvas.getContext("2d", { willReadFrequently: true });
            const scale = img.naturalWidth && img.naturalHeight ? Math.min(size / img.naturalWidth, size / img.naturalHeight) : 1;
            const w = (img.naturalWidth || size) * scale, h = (img.naturalHeight || size) * scale;
            ctx.drawImage(img, (size - w) / 2, (size - h) / 2, w, h);
            const d = ctx.getImageData(0, 0, size, size).data;
            let opaque = 0, lum = 0;
            for (let i = 0; i < d.length; i += 4) {
                if (d[i + 3] > 128) { opaque++; lum += (0.2126 * d[i] + 0.7152 * d[i + 1] + 0.0722 * d[i + 2]) / 255; }
            }
            const share = opaque / (size * size), mean = opaque ? lum / opaque : 0;
            img.dataset.tone = share >= 0.5 ? (mean >= 0.8 ? "filled-light" : "filled") : mean < 0.4 ? "dark" : mean > 0.75 ? "light" : "mid";
        } catch { /* obraz nieczytelny dla canvas - zostaje domyślne tło kafelka */ }
    },
    // Menu przycisku (Components/Ui/MenuButton): fokus na pierwszej pozycji, strzałki między pozycjami, Enter wybiera, Esc zamyka (tło menu).
    menu(list) {
        if (!list) return;
        const items = () => [...list.querySelectorAll('[role="menuitem"]')];
        items()[0]?.focus();
        list.onkeydown = e => {
            const all = items(), i = all.indexOf(document.activeElement);
            if (e.key === "ArrowDown") { e.preventDefault(); all[(i + 1) % all.length]?.focus(); }
            else if (e.key === "ArrowUp") { e.preventDefault(); all[(i - 1 + all.length) % all.length]?.focus(); }
            else if (e.key === "Enter" || e.key === " ") { e.preventDefault(); document.activeElement?.click(); }
            else if (e.key === "Escape" || e.key === "Tab") {
                const toggle = list.previousElementSibling;
                toggle?.click();
                if (e.key === "Escape") toggle?.focus(); // fokus wraca na przycisk menu, a nie znika razem z pozycjami
            }
        };
    },
    // Mapa świata (Components/Analytics/WorldMapCard - kraje jako ścieżki SVG): przybliżanie rolką wokół kursora, dwuklikiem, dwoma palcami
    // i przyciskami [data-map-action], przesuwanie przeciąganiem - przez viewBox, bez wywołań serwera; dymek z [data-tip] kraju, podświetlenie
    // kraju po najechaniu na wiersz listy z tym samym [data-code]. Wywoływane po każdym renderze mapy - drugi raz dla tego samego SVG nic nie robi.
    // Przybliżanie wykresów czasowych (Components/Ui/ChartZoomArea): kółko wokół kursora, przeciągnięcie przesuwa, dwa palce przybliżają, dwuklik
    // wraca do wybranego okresu. Kółko działa dopiero po kliknięciu wykresu albo po chwili z kursorem nad nim (klasa is-armed) - wcześniej przewija
    // stronę, a nad wykresem pojawia się podpowiedź; przewijanie strony nad wykresem odlicza tę chwilę od nowa. Położenie liczone względem
    // obszaru serii wykresu Radzen (linia osi dat), wywołania .NET po jednym naraz - zdarzenia między nimi się sumują. Kółko w dół przy całym
    // zakresie (bez atrybutu data-zoomed i bez przybliżenia w drodze) przewija stronę jak zwykle - ale nie dalszy ciąg gestu, którym właśnie
    // oddalono (szybki obrót kółka, rozpęd touchpada): ten kończy się na wykresie, a stronę przewija dopiero następny ruch kółka.
    chartZoom: {
        armDelay: 700,
        gestureGap: 300,
        init(el, dotnet) {
            if (!el || el.__fmZoom) return;
            const state = { busy: false, zoom: null, pan: 0, reset: false };
            let armTimer = null, hint = null, hintTimer = null, lastZoomWheel = -Infinity;
            const arm = on => {
                clearTimeout(armTimer);
                armTimer = null;
                el.classList.toggle("is-armed", on);
                if (on && hint) hint.hidden = true;
            };
            const startArming = () => { clearTimeout(armTimer); armTimer = setTimeout(() => arm(true), this.armDelay); };
            const showHint = () => {
                if (!hint) {
                    hint = document.createElement("div");
                    hint.className = "fm-zoom-hint";
                    hint.textContent = "Kliknij wykres albo zatrzymaj na nim kursor, żeby przybliżać kółkiem";
                    el.appendChild(hint);
                }
                hint.hidden = false;
                clearTimeout(hintTimer);
                hintTimer = setTimeout(() => { hint.hidden = true; }, 1600);
            };
            const plot = () => {
                const line = el.querySelector("svg .rz-category-axis > .rz-line") ?? el.querySelector("svg");
                if (!line) return null;
                const box = line.getBoundingClientRect();
                return { left: box.left, width: Math.max(1, box.width) };
            };
            const at = clientX => {
                const p = plot();
                return p ? Math.min(1, Math.max(0, (clientX - p.left) / p.width)) : 0.5;
            };
            const flush = async () => {
                if (state.busy) return;
                state.busy = true;
                try {
                    while (state.zoom || state.pan || state.reset) {
                        if (state.reset) { state.reset = false; state.zoom = null; state.pan = 0; await dotnet.invokeMethodAsync("ResetZoom"); continue; }
                        if (state.zoom) { const z = state.zoom; state.zoom = null; await dotnet.invokeMethodAsync("ZoomAt", z.at, z.factor); continue; }
                        const delta = state.pan; state.pan = 0;
                        await dotnet.invokeMethodAsync("PanBy", delta);
                    }
                } catch { /* obwód zamknięty albo komponent usunięty */ }
                finally { state.busy = false; }
            };
            const zoom = (factor, clientX) => {
                const position = at(clientX);
                state.zoom = state.zoom ? { at: position, factor: state.zoom.factor * factor } : { at: position, factor };
                flush();
            };
            // Siła z wielkości obrotu: ząbek kółka (ok. 100 px, w Firefoksie 3 linie) to ×1,25; touchpad daje wiele drobnych zdarzeń.
            const onWheel = e => {
                if (e.deltaY === 0) return;
                const now = performance.now();
                const gesture = now - lastZoomWheel < this.gestureGap;
                if (e.deltaY > 0 && !el.hasAttribute("data-zoomed") && !state.busy && !state.zoom) {
                    if (gesture) { e.preventDefault(); lastZoomWheel = now; }
                    return;
                }
                if (!el.classList.contains("is-armed")) { startArming(); showHint(); return; }
                e.preventDefault();
                lastZoomWheel = now;
                const px = e.deltaMode === 1 ? e.deltaY * 33 : e.deltaMode === 2 ? e.deltaY * 400 : e.deltaY;
                zoom(Math.min(2, Math.max(0.5, Math.exp(-px * 0.00223))), e.clientX);
            };
            const pointers = new Map();
            let pinch = null, dragged = false;
            const onEnter = e => { if (e.pointerType === "mouse") { forgetReleased(e); startArming(); } };
            const onLeave = e => { if (e.pointerType === "mouse" && (e.buttons === 0 || pointers.size === 0)) { forgetReleased(e); arm(false); } };
            const onDown = e => {
                if (e.button !== 0 && e.pointerType === "mouse") return;
                arm(true);
                pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
                dragged = false;
                if (pointers.size === 2) {
                    const [a, b] = [...pointers.values()];
                    pinch = Math.abs(a.x - b.x);
                }
            };
            // Mysz puszczona poza wykresem: pointerup tam nie dociera (bez przechwycenia przy wciśnięciu - przechwycenie zabrałoby kliknięcia
            // legendzie), więc wpis znika przy pierwszym ruchu bez wciśniętego przycisku - inaczej samo najechanie przesuwałoby wykres.
            const forgetReleased = e => {
                if (e.pointerType !== "mouse" || e.buttons !== 0 || !pointers.has(e.pointerId)) return false;
                pointers.delete(e.pointerId);
                pinch = null;
                el.classList.remove("is-panning");
                return true;
            };
            const onMove = e => {
                if (forgetReleased(e)) return;
                const previous = pointers.get(e.pointerId);
                if (!previous) return;
                const current = { x: e.clientX, y: e.clientY };
                if (pointers.size === 2 && pinch !== null) {
                    pointers.set(e.pointerId, current);
                    const [a, b] = [...pointers.values()];
                    const distance = Math.abs(a.x - b.x);
                    if (pinch > 10 && distance > 10) zoom(distance / pinch, (a.x + b.x) / 2);
                    pinch = distance;
                    return;
                }
                const dx = current.x - previous.x;
                if (!dragged && Math.abs(dx) < 4) return;
                if (!dragged) { dragged = true; el.setPointerCapture?.(e.pointerId); el.classList.add("is-panning"); }
                pointers.set(e.pointerId, current);
                state.pan += dx / (plot()?.width ?? 1);
                flush();
            };
            const onUp = e => {
                pointers.delete(e.pointerId);
                if (pointers.size < 2) pinch = null;
                if (pointers.size === 0) el.classList.remove("is-panning");
            };
            const onDouble = e => { e.preventDefault(); state.reset = true; flush(); };
            el.addEventListener("wheel", onWheel, { passive: false });
            el.addEventListener("pointerenter", onEnter);
            el.addEventListener("pointerleave", onLeave);
            el.addEventListener("pointerdown", onDown);
            el.addEventListener("pointermove", onMove);
            el.addEventListener("pointerup", onUp);
            el.addEventListener("pointercancel", onUp);
            el.addEventListener("dblclick", onDouble);
            el.__fmZoom = () => {
                clearTimeout(armTimer);
                clearTimeout(hintTimer);
                el.removeEventListener("wheel", onWheel);
                el.removeEventListener("pointerenter", onEnter);
                el.removeEventListener("pointerleave", onLeave);
                el.removeEventListener("pointerdown", onDown);
                el.removeEventListener("pointermove", onMove);
                el.removeEventListener("pointerup", onUp);
                el.removeEventListener("pointercancel", onUp);
                el.removeEventListener("dblclick", onDouble);
            };
        },
        dispose(el) {
            el?.__fmZoom?.();
            if (el) delete el.__fmZoom;
        },
    },
    worldMap: {
        init(root) {
            const svg = root?.querySelector("svg.fm-map-svg");
            if (!svg || svg.__fmMap) return;
            svg.__fmMap = true;
            const full = { x: 0, y: 0, w: svg.viewBox.baseVal.width, h: svg.viewBox.baseVal.height };
            const view = { ...full };
            const maxZoom = 10;
            const tip = root.querySelector(".fm-map-tip");
            const clampView = () => {
                view.w = Math.min(full.w, Math.max(full.w / maxZoom, view.w));
                view.h = view.w * full.h / full.w;
                view.x = Math.min(full.w - view.w, Math.max(0, view.x));
                view.y = Math.min(full.h - view.h, Math.max(0, view.y));
            };
            const apply = () => {
                clampView();
                svg.setAttribute("viewBox", `${view.x.toFixed(2)} ${view.y.toFixed(2)} ${view.w.toFixed(2)} ${view.h.toFixed(2)}`);
                root.classList.toggle("is-zoomed", view.w < full.w - 0.5);
            };
            // Punkt ekranu → współrzędne mapy (SVG wpisane w ramkę z zachowaniem proporcji, wyśrodkowane).
            const toMap = (clientX, clientY) => {
                const r = svg.getBoundingClientRect();
                const scale = Math.min(r.width / view.w, r.height / view.h);
                const offsetX = (r.width - view.w * scale) / 2, offsetY = (r.height - view.h * scale) / 2;
                return { x: view.x + (clientX - r.left - offsetX) / scale, y: view.y + (clientY - r.top - offsetY) / scale, scale };
            };
            const zoomAt = (factor, p) => {
                const w = Math.min(full.w, Math.max(full.w / maxZoom, view.w / factor));
                const k = w / view.w;
                view.x = p.x - (p.x - view.x) * k;
                view.y = p.y - (p.y - view.y) * k;
                view.w = w;
                apply();
            };
            const center = () => ({ x: view.x + view.w / 2, y: view.y + view.h / 2 });
            root.querySelectorAll("[data-map-action]").forEach(b => b.addEventListener("click", () => {
                const action = b.getAttribute("data-map-action");
                if (action === "in") zoomAt(1.5, center());
                else if (action === "out") zoomAt(1 / 1.5, center());
                else { Object.assign(view, full); apply(); }
            }));
            svg.addEventListener("wheel", e => { e.preventDefault(); zoomAt(e.deltaY < 0 ? 1.25 : 0.8, toMap(e.clientX, e.clientY)); }, { passive: false });
            svg.addEventListener("dblclick", e => { e.preventDefault(); zoomAt(2, toMap(e.clientX, e.clientY)); });
            const pointers = new Map();
            let pinch = null;
            svg.addEventListener("pointerdown", e => {
                pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
                svg.setPointerCapture(e.pointerId);
                if (pointers.size === 2) {
                    const [a, b] = [...pointers.values()];
                    pinch = { distance: Math.hypot(a.x - b.x, a.y - b.y) };
                }
            });
            svg.addEventListener("pointermove", e => {
                const previous = pointers.get(e.pointerId);
                if (!previous) return;
                const current = { x: e.clientX, y: e.clientY };
                pointers.set(e.pointerId, current);
                if (pointers.size === 2 && pinch) {
                    const [a, b] = [...pointers.values()];
                    const distance = Math.hypot(a.x - b.x, a.y - b.y);
                    if (pinch.distance > 0) zoomAt(distance / pinch.distance, toMap((a.x + b.x) / 2, (a.y + b.y) / 2));
                    pinch.distance = distance;
                } else if (pointers.size === 1) {
                    const { scale } = toMap(current.x, current.y);
                    view.x -= (current.x - previous.x) / scale;
                    view.y -= (current.y - previous.y) / scale;
                    if (current.x !== previous.x || current.y !== previous.y) root.classList.add("is-panning");
                    apply();
                }
            });
            const release = e => {
                pointers.delete(e.pointerId);
                if (pointers.size < 2) pinch = null;
                if (pointers.size === 0) root.classList.remove("is-panning");
            };
            svg.addEventListener("pointerup", release);
            svg.addEventListener("pointercancel", release);
            if (tip) {
                svg.addEventListener("pointermove", e => {
                    const shape = e.target.closest?.("[data-tip]");
                    if (!shape || pointers.size > 0) { tip.hidden = true; return; }
                    const r = root.getBoundingClientRect();
                    tip.textContent = shape.getAttribute("data-tip");
                    tip.hidden = false;
                    const left = Math.min(e.clientX - r.left + 14, r.width - tip.offsetWidth - 4);
                    tip.style.transform = `translate(${Math.max(4, left)}px, ${e.clientY - r.top - tip.offsetHeight - 10}px)`;
                });
                svg.addEventListener("pointerleave", () => { tip.hidden = true; });
            }
            // Karta zostaje przy przełączaniu Mapa/Tabela, a mapa powstaje od nowa - jeden nasłuch na karcie, dla bieżącej mapy.
            const card = root.closest(".card") ?? root;
            if (card.__fmMapHover) card.removeEventListener("pointerover", card.__fmMapHover);
            card.__fmMapHover = e => {
                const code = e.target.closest?.("[data-code]:not(path)")?.getAttribute("data-code");
                svg.querySelectorAll("path.is-hl").forEach(p => p.classList.remove("is-hl"));
                if (code) svg.querySelector(`path[data-code="${CSS.escape(code)}"]`)?.classList.add("is-hl");
            };
            card.addEventListener("pointerover", card.__fmMapHover);
        },
    },
    // Okno aplikacji (Components/Ui/AppDialog, jak SfDialog): fokus na pierwszym polu, Tab nie wychodzi poza okno, Esc zamyka (najwyższe
    // okno - zdarzenie nie idzie do okna pod spodem; otwarta lista Radzen zamyka się sama), przeciąganie za nagłówek, przewijanie strony
    // wstrzymane, a po zamknięciu fokus wraca tam, skąd okno otwarto.
    dialog: {
        openCount: 0,
        viewportHandler: null,
        lastViewportHeight: 0,
        syncViewport() {
            // Na telefonach 100vh obejmuje ukryty dolny pasek przeglądarki i klawiaturę ekranową - visualViewport daje dokładnie widoczny
            // obszar, więc nagłówek (X), przewijana treść i stopka z przyciskami zawsze mieszczą się nad paskiem przeglądarki.
            const vv = window.visualViewport;
            const h = Math.round(vv ? vv.height : window.innerHeight);
            const top = Math.round(vv ? Math.max(0, vv.offsetTop) : 0);
            const root = document.documentElement;
            root.style.setProperty("--app-dialog-vh", `${h}px`);
            root.style.setProperty("--app-dialog-top", `${top}px`);
            const shrank = this.lastViewportHeight > 0 && h < this.lastViewportHeight - 80;
            this.lastViewportHeight = h;
            if (shrank && document.activeElement?.closest?.(".app-dialog-content")) {
                document.activeElement.scrollIntoView({ block: "nearest" });
            }
        },
        bindViewport() {
            if (this.viewportHandler) return;
            this.lastViewportHeight = 0;
            this.viewportHandler = () => this.syncViewport();
            this.syncViewport();
            window.addEventListener("resize", this.viewportHandler);
            window.visualViewport?.addEventListener("resize", this.viewportHandler);
            window.visualViewport?.addEventListener("scroll", this.viewportHandler);
        },
        unbindViewport() {
            if (!this.viewportHandler) return;
            window.removeEventListener("resize", this.viewportHandler);
            window.visualViewport?.removeEventListener("resize", this.viewportHandler);
            window.visualViewport?.removeEventListener("scroll", this.viewportHandler);
            this.viewportHandler = null;
            this.lastViewportHeight = 0;
            const root = document.documentElement;
            root.style.removeProperty("--app-dialog-vh");
            root.style.removeProperty("--app-dialog-top");
        },
        focusables(el) {
            return [...el.querySelectorAll('a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])')]
                .filter(x => x.offsetParent !== null);
        },
        open(el, dotnet, closeOnEscape, draggable) {
            if (!el || el.__fmOpen) return;
            el.__fmOpen = true;
            el.__fmPrev = document.activeElement;
            el.style.transform = "";
            this.openCount++;
            document.documentElement.classList.add("app-dialog-open");
            document.body.classList.add("app-dialog-open");
            this.bindViewport();
            el.__fmKey = e => {
                if (e.key === "Escape" && closeOnEscape) {
                    // Otwarta lista albo filtr kolumny tabeli zamykają się same - Esc nie zamyka całego okna.
                    if (document.querySelector('.rz-popup[style*="display: block"], .rz-dropdown-panel[style*="display: block"], .rz-overlaypanel[style*="display: block"]')) return;
                    e.preventDefault();
                    e.stopPropagation();
                    dotnet.invokeMethodAsync("CloseFromScript");
                } else if (e.key === "Tab") {
                    const f = this.focusables(el);
                    if (!f.length) { e.preventDefault(); return; }
                    const first = f[0], last = f[f.length - 1];
                    if (e.shiftKey && (document.activeElement === first || !el.contains(document.activeElement))) { e.preventDefault(); last.focus(); }
                    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
                }
            };
            el.addEventListener("keydown", el.__fmKey);
            const content = el.querySelector(".app-dialog-content");
            if (content) content.scrollTop = 0;
            // Pierwsze widoczne pole - ukryte pole filtra zwiniętej listy Radzen nie przyjęłoby fokusu (zostałby pod oknem).
            // Na ekranie dotykowym fokus dostaje samo okno, żeby klawiatura ekranowa nie zasłaniała formularza od razu przy otwarciu.
            const coarse = window.matchMedia?.("(pointer: coarse)")?.matches;
            const target = coarse ? el
                : [...(content?.querySelectorAll('input:not([disabled]):not([type="hidden"]):not([readonly]), select:not([disabled]), textarea:not([disabled])') ?? [])]
                    .find(x => x.offsetParent !== null && !x.closest(".rz-popup, .rz-dropdown-panel, .rz-overlaypanel"))
                ?? this.focusables(el).find(x => !x.classList.contains("app-dialog-close")) ?? el;
            requestAnimationFrame(() => target.focus({ preventScroll: true }));
            if (draggable) {
                const header = el.querySelector(".app-dialog-header");
                let x = 0, y = 0;
                el.__fmDrag = e => {
                    if (e.button !== 0 || e.target.closest("button")) return;
                    const startX = e.clientX - x, startY = e.clientY - y;
                    const move = m => { x = m.clientX - startX; y = m.clientY - startY; el.style.transform = `translate(${x}px, ${y}px)`; };
                    const up = () => { document.removeEventListener("pointermove", move); document.removeEventListener("pointerup", up); };
                    document.addEventListener("pointermove", move);
                    document.addEventListener("pointerup", up);
                };
                header?.addEventListener("pointerdown", el.__fmDrag);
            }
        },
        close(el) {
            if (!el || !el.__fmOpen) return;
            el.__fmOpen = false;
            el.removeEventListener("keydown", el.__fmKey);
            el.querySelector(".app-dialog-header")?.removeEventListener("pointerdown", el.__fmDrag);
            this.openCount = Math.max(0, this.openCount - 1);
            if (this.openCount === 0) {
                document.documentElement.classList.remove("app-dialog-open");
                document.body.classList.remove("app-dialog-open");
                this.unbindViewport();
            }
            if (el.__fmPrev && document.contains(el.__fmPrev)) el.__fmPrev.focus({ preventScroll: true });
        }
    }
};

// Ciasteczko z aktualnym trybem ciemnym dla kolejnego otwarcia / F5 (App.razor przekazuje je do UserContext przed pierwszym renderem wykresów).
window.finteczka.syncDarkCookie();
window.matchMedia?.("(prefers-color-scheme: dark)").addEventListener?.("change", () => window.finteczka.syncDarkCookie());

// Przejście na inną stronę: cienki pasek u góry i przygaszona treść od razu po zmianie adresu (html.navigating w app.css). Nowa strona wczytuje
// dane, zanim cokolwiek wyrenderuje (zapytania SQLite kończą się synchronicznie), a do tego czasu widać poprzednią - bez paska nie wiadomo, czy
// kliknięcie zadziałało. Pasek gaśnie po wyrenderowaniu strony pod nowym adresem (finteczka.navigated), po nawigacji rozszerzonej stron
// statycznych (logowanie) albo najpóźniej po 20 s.
const navProgress = (() => {
    const root = document.documentElement;
    const here = () => location.pathname + location.search;
    let timer = 0, enterTimer = 0, shown = here(), inFlight = false;
    const stop = () => {
        clearTimeout(timer);
        const wasNavigating = inFlight;
        inFlight = false;
        root.classList.remove("navigating");
        for (const a of document.querySelectorAll(".nav-item.nav-pending")) a.classList.remove("nav-pending");
        // Łagodne rozjaśnienie nowej treści wyłącznie po rzeczywistym przejściu między stronami - nigdy na starcie / F5.
        if (wasNavigating) {
            root.classList.add("page-enter");
            clearTimeout(enterTimer);
            enterTimer = setTimeout(() => root.classList.remove("page-enter"), 260);
        }
    };
    const trim = path => path.replace(/\/+$/, "") || "/";
    // Pozycja menu nowego adresu podświetla się od razu po kliknięciu - serwer ustawi ją jako aktywną dopiero z nową stroną.
    const markPending = () => {
        const path = trim(location.pathname);
        for (const a of document.querySelectorAll(".sidebar a.nav-item")) {
            const target = trim(new URL(a.href, location.href).pathname);
            a.classList.toggle("nav-pending", target === path || (target !== "/" && path.startsWith(target + "/")));
        }
    };
    const changed = () => {
        if (here() === shown) return; // ten sam adres albo sama kotwica (#)
        shown = here();
        inFlight = true;
        root.classList.remove("page-enter");
        root.classList.add("navigating");
        markPending();
        clearTimeout(timer);
        timer = setTimeout(stop, 20000);
    };
    for (const name of ["pushState", "replaceState"]) {
        const original = history[name];
        history[name] = function (...args) { const result = original.apply(this, args); changed(); return result; };
    }
    window.addEventListener("popstate", changed);
    window.addEventListener("load", () => window.Blazor?.addEventListener?.("enhancedload", stop));
    return {
        navigated(uri) {
            const url = new URL(uri, location.href);
            if (url.pathname + url.search === here()) stop();
        },
    };
})();

// Aktywność w otwartym oknie (czerwona teczka): kliknięcie, dotknięcie albo klawisz - sygnał do serwera najwyżej co 15 minut. Samo otwarte okno
// bez ruchu się nie liczy - komputer zostawiony z otwartą kartą nie wstrzyma powiadomienia bliskich.
(() => {
    if (location.pathname.startsWith("/login") || location.pathname.startsWith("/teczka")) return;
    let last = 0;
    const ping = () => {
        const now = Date.now();
        if (now - last < 15 * 60 * 1000) return;
        last = now;
        fetch("/api/activity", { method: "POST", credentials: "same-origin", redirect: "manual", keepalive: true }).catch(() => { });
    };
    for (const name of ["pointerdown", "keydown"]) document.addEventListener(name, ping, { capture: true, passive: true });
})();

// Wklejanie kwot do pól liczbowych (Components/Ui/NumberField): „1 234,56 zł”, „4,25 %” (spacje tysięcy, także twarde, waluta, procent)
// jako „1234,56” - Radzen w polu z Min/Max odrzuca wklejony tekst, którego nie umie przeczytać, i nic się nie wkleja.
document.addEventListener("paste", e => {
    const input = e.target;
    if (!(input instanceof HTMLInputElement) || !input.closest(".fm-number")) return;
    const text = e.clipboardData?.getData("text") ?? "";
    const cleaned = text.replace(/[\s\u00A0\u202F%]|zł|PLN/gi, "");
    if (cleaned === text || !/^[-+]?[\d.,]+$/.test(cleaned)) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    input.setRangeText(cleaned, input.selectionStart ?? 0, input.selectionEnd ?? input.value.length, "end");
    input.dispatchEvent(new Event("input", { bubbles: true }));
    input.dispatchEvent(new Event("change", { bubbles: true })); // zmiana z kodu nie zgłasza się sama przy wyjściu z pola
}, true);

// Logo z prerenderowanej strony mogło się wczytać przed tym skryptem (onload bez finteczka) - ton dla już wczytanych.
document.querySelectorAll("img.instrument-logo").forEach(img => { if (img.complete && img.naturalWidth) window.finteczka.logoTone(img); });

if ("serviceWorker" in navigator) {
    window.addEventListener("load", () => navigator.serviceWorker.register("sw.js").catch(() => { }));
}

// Układanie Pulpitu (przeciąganie kafelków): Firefox zaczyna przeciąganie dopiero, gdy zdarzenie niesie dane. Kolejność zmienia serwer
// (zdarzenia dragenter kafelków), tu tylko start przeciągania.
document.addEventListener("dragstart", e => {
    if (e.target instanceof Element && e.target.closest(".dash.is-editing .dash-tile") && e.dataTransfer) {
        e.dataTransfer.setData("text/plain", "kafelek");
        e.dataTransfer.effectAllowed = "move";
    }
});
