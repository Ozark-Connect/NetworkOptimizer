// Verifying again before a sensitive action: passkey, authenticator code, or password. Posts from here, not
// the circuit, because a passkey assertion needs the HTTP request. A success answers with a single-use grant
// the page redeems to open its window.

// Each answer is { grant } on success, { error } when it did not verify, or { cancelled: true }.
async function verify(method, value) {
    let response;
    try {
        response = await fetch('/api/step-up/verifications', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            credentials: 'same-origin',
            body: JSON.stringify({ method, value }),
        });
    } catch {
        return { error: 'The server could not be reached. Try again.' };
    }
    let body = null;
    try { body = await response.json(); } catch { /* no JSON body */ }
    if (response.ok && body && typeof body.grant === 'string') return { grant: body.grant };
    if (response.status === 429) return { error: 'Too many attempts. Try again in a few minutes.' };
    return { error: (body && body.error) || 'That did not verify. Try again.' };
}

export function verifyWith(method, value) {
    return verify(method, value ?? null);
}

export async function verifyWithPasskey() {
    if (!window.isSecureContext || !window.PublicKeyCredential) return { error: 'Passkeys need HTTPS.' };
    let options;
    try {
        const response = await fetch('/api/step-up/passkey-options', { credentials: 'same-origin' });
        const text = await response.text();
        if (!response.ok) {
            let error = null;
            try { error = JSON.parse(text).error; } catch { /* not JSON */ }
            return { error: error || 'Passkey verification could not start.' };
        }
        const json = JSON.parse(text);
        options = PublicKeyCredential.parseRequestOptionsFromJSON(json.publicKey ?? json);
    } catch {
        return { error: 'Passkey verification could not start.' };
    }

    // Cancelling the browser's prompt rejects here; the browser has already said so on screen.
    let assertion;
    try {
        assertion = await navigator.credentials.get({ publicKey: options });
    } catch {
        return { cancelled: true };
    }
    if (!assertion) return { cancelled: true };
    return verify('Passkey', JSON.stringify(assertion.toJSON()));
}
