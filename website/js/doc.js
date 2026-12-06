/* FinTeczka - dokumenty (regulamin, prywatność): otwieranie z dysku (file://) dopisuje index.html do linków na katalog. */
(() => {
    "use strict";
    if (location.protocol !== "file:") return;
    for (const a of document.querySelectorAll("a[href]")) {
        const h = a.getAttribute("href");
        if (h && !/^(?:[a-z][a-z0-9+.-]*:|\/\/)/i.test(h) && /\/(?:#|$)/.test(h)) {
            a.setAttribute("href", h.replace(/\/(?=#|$)/, "/index.html"));
        }
    }
})();
