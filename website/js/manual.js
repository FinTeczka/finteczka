/* FinTeczka - instrukcja użytkownika. Treść stron czyta się bez tego pliku; skrypt dokłada: spis rozdziałów (z listy poniżej),
   spis sekcji bieżącej strony, przejścia poprzedni / następny, szukanie w całej instrukcji i wybór motywu.
   Nowy rozdział = plik instrukcja/<id>.html (z <body data-chapter="<id>">) i wiersz w CHAPTERS (oraz kafelek w instrukcja/index.html). */
(() => {
    "use strict";

    // [id pliku, tytuł w spisie, grupa]
    const CHAPTERS = [
        ["index", "Początek", null],
        ["pierwsze-kroki", "Pierwsze kroki", "Na start"],
        ["bezpieczenstwo", "Logowanie i ochrona danych", "Na start"],
        ["pulpit", "Pulpit i kalendarz", "Przegląd"],
        ["konta", "Konta i instytucje", "Przegląd"],
        ["majatek-i-cele", "Majątek i cele", "Przegląd"],
        ["portfel", "Portfel i transakcje", "Inwestycje"],
        ["obligacje", "Obligacje skarbowe", "Inwestycje"],
        ["rynek", "Notowania i instrumenty", "Rynek"],
        ["wskazniki", "Wskaźniki: wyniki i ryzyko", "Analiza"],
        ["wskazniki-struktura", "Wskaźniki: struktura i dochód", "Analiza"],
        ["podatki", "Podatki i symulator podatkowy", "Analiza"],
        ["wydatki", "Wydatki", "Dom i budżet"],
        ["nieruchomosci", "Nieruchomości", "Dom i budżet"],
        ["media", "Media i fotowoltaika", "Dom i budżet"],
        ["dla-bliskich", "Czerwona teczka i udostępnianie", "Dla bliskich"],
        ["import", "Import, eksport i raporty", "Dane"],
        ["ustawienia", "Ustawienia", "Dane"],
        ["administracja", "Instalacja i administracja", "Dane"],
        ["nowosci", "Co nowego", "Na koniec"],
        ["slownik", "Słownik pojęć", "Na koniec"],
    ];

    const doc = document, root = doc.documentElement, body = doc.body;
    const isFile = location.protocol === "file:";
    const indexUrl = (doc.currentScript?.getAttribute("src") || "../js/manual.js").replace(/manual\.js.*$/, "manual-index.js");
    const current = body.dataset.chapter || "index";
    const fileOf = id => id === "index" ? (isFile ? "index.html" : "./") : id + ".html";
    if (isFile) {
        for (const a of doc.querySelectorAll("a[href]")) {
            const h = a.getAttribute("href");
            if (h && !/^(?:[a-z][a-z0-9+.-]*:|\/\/)/i.test(h) && /\/(?:#|$)/.test(h)) {
                a.setAttribute("href", h.replace(/\/(?=#|$)/, "/index.html"));
            }
        }
    }
    const el = (tag, attrs, ...children) => {
        const node = doc.createElement(tag);
        for (const [k, v] of Object.entries(attrs || {})) {
            if (k === "text") node.textContent = v; else node.setAttribute(k, v);
        }
        node.append(...children);
        return node;
    };
    const icon = path => {
        const svg = doc.createElementNS("http://www.w3.org/2000/svg", "svg");
        svg.setAttribute("class", "ic"); svg.setAttribute("viewBox", "0 0 24 24"); svg.setAttribute("aria-hidden", "true");
        svg.innerHTML = path;
        return svg;
    };
    const ICONS = {
        search: "<circle cx='11' cy='11' r='7'/><path d='m20 20-4-4'/>",
        menu: "<path d='M4 7h16M4 12h16M4 17h16'/>",
        sun: "<circle cx='12' cy='12' r='4'/><path d='M12 2v3M12 19v3M2 12h3M19 12h3M5 5l2 2M17 17l2 2M19 5l-2 2M7 17l-2 2'/>",
        moon: "<path d='M20 14.5A8 8 0 0 1 9.5 4 8 8 0 1 0 20 14.5z'/>",
    };
    // Tekst do porównań: małe litery bez znaków diakrytycznych („ł” nie rozkłada się w NFD - osobno).
    const plain = text => text.toLowerCase().normalize("NFD").replace(/[̀-ͯ]/g, "").replace(/ł/g, "l");

    /* ── Motyw: z systemu, a po kliknięciu przycisku - wybrany (zapamiętany w tej przeglądarce). ── */
    const stored = (() => { try { return localStorage.getItem("finteczka.instrukcja.motyw"); } catch { return null; } })();
    if (stored === "light" || stored === "dark") root.dataset.theme = stored;
    const isLight = () => root.dataset.theme ? root.dataset.theme === "light" : matchMedia("(prefers-color-scheme: light)").matches;

    /* ── Pasek górny: przycisk rozdziałów (telefon), szukanie, motyw. ── */
    const tools = doc.querySelector(".m-tools");
    const top = doc.querySelector(".m-top");
    if (top && tools) {
        const menu = el("button", { class: "m-btn m-menu", type: "button", "aria-label": "Rozdziały", "aria-expanded": "false" }, icon(ICONS.menu));
        menu.addEventListener("click", () => {
            const open = body.classList.toggle("side-open");
            menu.setAttribute("aria-expanded", String(open));
        });
        top.prepend(menu);

        const theme = el("button", { class: "m-btn", type: "button" });
        const paint = () => {
            theme.replaceChildren(icon(isLight() ? ICONS.moon : ICONS.sun));
            theme.setAttribute("aria-label", isLight() ? "Motyw ciemny" : "Motyw jasny");
            theme.title = isLight() ? "Motyw ciemny" : "Motyw jasny";
        };
        theme.addEventListener("click", () => {
            const next = isLight() ? "dark" : "light";
            root.dataset.theme = next;
            try { localStorage.setItem("finteczka.instrukcja.motyw", next); } catch { /* tryb prywatny - wybór do zamknięcia karty */ }
            paint();
        });
        paint();
        tools.prepend(theme);
    }

    /* ── Spis rozdziałów. ── */
    const side = doc.querySelector(".m-side");
    if (side) {
        const items = [];
        let group = null;
        for (const [id, title, g] of CHAPTERS) {
            if (g && g !== group) items.push(el("div", { class: "g", text: g }));
            group = g;
            const link = el("a", { href: fileOf(id), text: title });
            if (id === current) link.setAttribute("aria-current", "page");
            items.push(link);
        }
        side.replaceChildren(...items);
        side.addEventListener("click", e => { if (e.target.closest("a")) body.classList.remove("side-open"); });
        side.querySelector("[aria-current]")?.scrollIntoView({ block: "nearest" });
    }

    /* ── Nagłówki z odnośnikiem, spis sekcji z zaznaczaniem bieżącej. ── */
    const article = doc.querySelector(".m-doc");
    const heads = article ? [...article.querySelectorAll("h2[id], h3[id], section[id] > h2, section[id] > h3, .ind[id] > h3")] : [];
    const idOf = h => h.id || h.parentElement.id;
    for (const h of heads) {
        h.append(el("a", { class: "anchor", href: "#" + idOf(h), "aria-label": "Odnośnik do tej sekcji", text: "#" }));
    }
    const toc = doc.querySelector(".m-toc");
    const tocHeads = heads.filter(h => h.tagName === "H2" || h.closest(".m-doc").querySelectorAll("h2").length < 4);
    if (toc && tocHeads.length > 1) {
        const links = tocHeads.map(h => {
            const a = el("a", { href: "#" + idOf(h), text: h.firstChild.textContent.trim() });
            if (h.tagName === "H3") a.className = "sub";
            return a;
        });
        toc.replaceChildren(el("div", { class: "g", text: "Na tej stronie" }), ...links);
        const mark = () => {
            let on = 0;
            tocHeads.forEach((h, i) => { if (h.getBoundingClientRect().top < 120) on = i; });
            links.forEach((a, i) => a.classList.toggle("on", i === on));
        };
        let waiting = false;
        addEventListener("scroll", () => {
            if (waiting) return;
            waiting = true;
            requestAnimationFrame(() => { waiting = false; mark(); });
        }, { passive: true });
        mark();
    }

    /* ── Poprzedni i następny rozdział. ── */
    const at = CHAPTERS.findIndex(c => c[0] === current);
    if (article && at >= 0) {
        const nav = el("nav", { class: "m-nav", "aria-label": "Sąsiednie rozdziały" });
        const prev = CHAPTERS[at - 1], next = CHAPTERS[at + 1];
        if (prev) nav.append(el("a", { class: "prev", href: fileOf(prev[0]) }, el("small", { text: "Poprzedni rozdział" }), prev[1]));
        if (next) nav.append(el("a", { class: "next", href: fileOf(next[0]) }, el("small", { text: "Następny rozdział" }), next[1]));
        article.append(nav);
    }

    /* ── Szukanie: przy pierwszym użyciu dociąga gotowy indeks sekcji (js/manual-index.js - robi go tools/manual-check.py --indeks).
       Indeks jest skryptem, a nie plikiem pobieranym przez fetch, więc szukanie działa także ze stron otwartych z dysku. ── */
    if (tools) {
        const input = el("input", { type: "search", placeholder: "Szukaj w instrukcji", "aria-label": "Szukaj w instrukcji", autocomplete: "off" });
        const results = el("ul", { class: "m-results", hidden: "" });
        const box = el("div", { class: "m-search", role: "search" }, icon(ICONS.search), input, results);
        tools.prepend(box);

        const titles = new Map(CHAPTERS.map(([id, title]) => [id, title]));
        let index = null, loading = null, picked = -1;
        const load = () => loading ??= new Promise(done => {
            const script = el("script", { src: indexUrl });
            script.onload = script.onerror = done;
            doc.head.append(script);
        }).then(() => (index = (window.FinTeczkaManualIndex || []).map(([id, anchor, heading, text]) =>
            ({ id, title: titles.get(id) || "", anchor, heading, text, h: plain(heading), t: plain(text) }))));

        const escapeHtml = s => s.replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
        const snippet = (entry, words) => {
            const pos = Math.max(0, ...words.map(w => entry.t.indexOf(w)).filter(i => i >= 0).slice(0, 1));
            const from = Math.max(0, pos - 50);
            const text = (from > 0 ? "…" : "") + entry.text.slice(from, from + 150) + "…";
            return escapeHtml(text);
        };
        const show = () => {
            const words = plain(input.value).split(/\s+/).filter(w => w.length > 1);
            picked = -1;
            if (!index || words.length === 0) { results.hidden = true; return; }
            if (index.length === 0) {
                results.replaceChildren(el("li", { class: "r-none", text: "Szukanie nie działa - brakuje pliku indeksu (js/manual-index.js)." }));
                results.hidden = false;
                return;
            }
            const found = index
                .map(e => ({ e, score: words.every(w => e.h.includes(w) || e.t.includes(w)) ? words.reduce((s, w) => s + (e.h.includes(w) ? 10 : 0) + (e.h.startsWith(w) ? 5 : 0) + 1, 0) : 0 }))
                .filter(x => x.score > 0).sort((a, b) => b.score - a.score).slice(0, 12);
            results.replaceChildren(...(found.length === 0
                ? [el("li", { class: "r-none", text: "Nic nie znaleziono - spróbuj innego słowa albo zajrzyj do słownika pojęć." })]
                : found.map(({ e }) => {
                    const a = el("a", { href: fileOf(e.id) + (e.anchor ? "#" + e.anchor : "") },
                        el("span", { class: "r-ch", text: e.title }), el("span", { class: "r-h", text: e.heading }));
                    const s = el("span", { class: "r-s" });
                    s.innerHTML = snippet(e, words);
                    a.append(s);
                    return el("li", {}, a);
                })));
            results.hidden = false;
        };
        input.addEventListener("focus", () => load().then(show), { once: false });
        input.addEventListener("input", () => load().then(show));
        input.addEventListener("keydown", e => {
            const links = [...results.querySelectorAll("a")];
            if (e.key === "Escape") { results.hidden = true; input.blur(); return; }
            if (e.key !== "ArrowDown" && e.key !== "ArrowUp" && e.key !== "Enter") return;
            if (links.length === 0) return;
            e.preventDefault();
            if (e.key === "Enter") { (links[Math.max(picked, 0)]).click(); return; }
            picked = (picked + (e.key === "ArrowDown" ? 1 : -1) + links.length) % links.length;
            links.forEach((a, i) => a.classList.toggle("on", i === picked));
            links[picked].scrollIntoView({ block: "nearest" });
        });
        doc.addEventListener("click", e => { if (!box.contains(e.target)) results.hidden = true; });
        doc.addEventListener("keydown", e => {
            if (e.key === "/" && !/^(INPUT|TEXTAREA)$/.test(doc.activeElement?.tagName || "")) { e.preventDefault(); input.focus(); }
        });
    }
})();
