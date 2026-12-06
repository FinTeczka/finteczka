// Passkeys (WebAuthn) - logowanie bez hasła z PRF, drugi składnik po haśle i dodawanie passkeys w Ustawieniach (z bieżącym hasłem).
// Serwer (Endpoints/PasskeyEndpoints.cs) wydaje opcje w JSON (Base64url) i sprawdza odpowiedzi urządzenia; wynik rozszerzenia PRF (sekret
// urządzenia, którym zawinięty jest klucz danych) idzie osobnym polem i nie jest nigdzie zapisywany jawnie.
window.finteczkaPasskeys = (() => {
    const fromB64u = text => {
        let s = text.replace(/-/g, '+').replace(/_/g, '/');
        while (s.length % 4) s += '=';
        const binary = atob(s);
        const bytes = new Uint8Array(binary.length);
        for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
        return bytes.buffer;
    };
    const toB64u = buffer => {
        const bytes = new Uint8Array(buffer);
        let binary = '';
        for (const b of bytes) binary += String.fromCharCode(b);
        return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    };

    const supported = () => !!(window.PublicKeyCredential && navigator.credentials && window.isSecureContext);

    const creationOptions = json => {
        const o = JSON.parse(json);
        o.challenge = fromB64u(o.challenge);
        o.user.id = fromB64u(o.user.id);
        (o.excludeCredentials || []).forEach(c => c.id = fromB64u(c.id));
        return o;
    };
    const requestOptions = json => {
        const o = JSON.parse(json);
        o.challenge = fromB64u(o.challenge);
        (o.allowCredentials || []).forEach(c => c.id = fromB64u(c.id));
        if (o.extensions?.prf?.eval?.first) o.extensions.prf.eval.first = fromB64u(o.extensions.prf.eval.first);
        return o;
    };

    // Odpowiedź urządzenia w zapisie JSON z WebAuthn L3 (bez wyników rozszerzeń - wynik PRF idzie osobno).
    const credentialJson = credential => {
        const r = credential.response;
        const json = {
            id: credential.id, rawId: toB64u(credential.rawId), type: credential.type,
            authenticatorAttachment: credential.authenticatorAttachment ?? null, clientExtensionResults: {},
            response: { clientDataJSON: toB64u(r.clientDataJSON) },
        };
        if (r.attestationObject) {
            json.response.attestationObject = toB64u(r.attestationObject);
            json.response.transports = r.getTransports?.() ?? [];
        } else {
            json.response.authenticatorData = toB64u(r.authenticatorData);
            json.response.signature = toB64u(r.signature);
            json.response.userHandle = r.userHandle ? toB64u(r.userHandle) : null;
        }
        return JSON.stringify(json);
    };
    const prfResult = credential => {
        const first = credential.getClientExtensionResults?.()?.prf?.results?.first;
        return first ? toB64u(first) : null;
    };

    const post = async (url, body) => {
        const response = await fetch(url, {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}),
        });
        const data = await response.json().catch(() => ({}));
        // 401 bez opisu: wygasła sesja w Ustawieniach (zapytania z JSON w treści dostają 401 zamiast przekierowania do logowania).
        if (!response.ok) throw new Error(data.error || (response.status === 401
            ? 'Sesja wygasła - zaloguj się ponownie.'
            : 'Serwer nie przyjął passkeya - spróbuj jeszcze raz.'));
        return data;
    };
    const message = error => error?.name === 'NotAllowedError'
        ? 'Anulowano albo urządzenie nie potwierdziło passkeya.'
        : error?.name === 'InvalidStateError' ? 'Ten passkey jest już dodany do konta.' : (error?.message || 'Nie udało się użyć passkeya.');

    const get = async options => navigator.credentials.get({ publicKey: requestOptions(options.options) });

    // Przejście po zalogowaniu tylko w obrębie aplikacji, jak SignInFlow.SafeReturnUrl na serwerze: ścieżka od jednego „/”, bez „//” i „/\”,
    // bez znaków sterujących i białych (przeglądarka usuwa np. tabulator); inaczej strona główna.
    const local = url => typeof url === 'string' && /^\/(?![\/\\])[^\s\x00-\x1f\x7f-\x9f]*$/.test(url) ? url : '/';

    async function login(returnUrl, remember) {
        const options = await post('/api/passkeys/login/options');
        const credential = await get(options);
        const result = await post('/api/passkeys/login', {
            credential: credentialJson(credential), state: options.state, prf: prfResult(credential), returnUrl, remember,
        });
        location.href = local(result.redirect);
    }

    async function secondFactor() {
        const options = await post('/api/passkeys/second-factor/options');
        const credential = await get(options);
        const result = await post('/api/passkeys/second-factor', { credential: credentialJson(credential), state: options.state });
        location.href = local(result.redirect);
    }

    // Włączenie otwierania danych: ten sam passkey jeszcze raz, tym razem z wynikiem PRF (drugie dotknięcie lub odcisk palca).
    // Opcje wydaje serwer tylko po sprawdzeniu bieżącego hasła - samo ciasteczko sesji nie wystarcza.
    async function enablePrf(id, password) {
        try {
            const options = await post('/api/passkeys/prf/options', { id, password });
            const credential = await get(options);
            const prf = prfResult(credential);
            if (!prf) return { error: 'To urządzenie nie podało klucza PRF - passkey zostaje drugim składnikiem.' };
            await post('/api/passkeys/prf', { id, credential: credentialJson(credential), state: options.state, prf });
            return { opensData: true };
        } catch (error) {
            return { error: message(error) };
        }
    }

    async function register(name, password) {
        try {
            const options = await post('/api/passkeys/register/options', { password });
            const credential = await navigator.credentials.create({ publicKey: creationOptions(options.options) });
            const prfEnabled = !!credential.getClientExtensionResults?.()?.prf?.enabled;
            const result = await post('/api/passkeys/register', { credential: credentialJson(credential), state: options.state, name, prfEnabled });
            if (prfEnabled) {
                const prf = await enablePrf(result.id, password);
                result.opensData = !!prf.opensData;
                result.prfError = prf.error ?? null;
            }
            return result;
        } catch (error) {
            return { error: message(error) };
        }
    }

    // Przyciski na stronach logowania (statyczne strony bez Blazora): pokazanie przy obsłudze WebAuthn i błąd pod przyciskiem.
    async function run(button, action) {
        const box = button.closest('[data-passkey]');
        const error = box?.querySelector('[data-passkey-error]');
        if (error) error.hidden = true;
        button.disabled = true;
        try {
            await action();
        } catch (e) {
            if (error) { error.textContent = message(e); error.hidden = false; }
            button.disabled = false;
        }
    }

    const reveal = () => {
        if (supported()) document.querySelectorAll('[data-passkey]').forEach(e => e.hidden = false);
    };
    // Nawigacja rozszerzona Blazora (np. link „Zaloguj się” z /register albo „Zaloguj się ponownie” z /login/weryfikacja) podmienia stronę bez
    // ponownego uruchamiania skryptów - przyciski trzeba pokazać też po każdej takiej podmianie. Ten skrypt stoi przed blazor.web.js, więc
    // Blazora szukamy dopiero po wczytaniu dokumentu: blazor.web.js startuje sam już przy wczytaniu i od razu ma addEventListener.
    const start = () => {
        reveal();
        window.Blazor?.addEventListener?.('enhancedload', reveal);
    };
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
    else start();

    // Stan pola „Zapamiętaj mnie” wskazanego w data-remember (przycisk passkeya jest poza formularzem logowania) - odznaczone: ciasteczko
    // tylko na czas sesji przeglądarki, jak przy logowaniu hasłem; bez pola na stronie - zapamiętanie jak dotąd.
    const remember = button => {
        const box = button.dataset.remember ? document.getElementById(button.dataset.remember) : null;
        return box ? box.checked : true;
    };

    return {
        supported, register, enablePrf, reveal,
        loginButton: button => run(button, () => login(button.dataset.return || '/', remember(button))),
        secondFactorButton: button => run(button, () => secondFactor()),
    };
})();
