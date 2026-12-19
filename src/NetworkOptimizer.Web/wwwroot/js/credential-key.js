// The Download Credential Key sheet's browser side: verify (passkey, code, or password), then copy or save the key.
// Verification posts to the server from here, not the circuit: a passkey assertion needs the HTTP request.

// Each answer is { keyId, keyText } on success, { error } when it did not verify, or { cancelled: true }.
async function disclose(method, value) {
    let response;
    try {
        response = await fetch('/api/credential-key/disclosures', {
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
    if (response.ok && body && body.keyText) return { keyId: body.keyId, keyText: body.keyText };
    if (response.status === 429) return { error: 'Too many tries. Wait a minute, then try again.' };
    return { error: (body && body.error) || 'That did not verify. Try again.' };
}

export function verifyWith(method, value) {
    return disclose(method, value ?? null);
}

export async function verifyWithPasskey() {
    if (!window.isSecureContext || !window.PublicKeyCredential) return { error: 'Passkeys need HTTPS.' };
    let options;
    try {
        const response = await fetch('/api/credential-key/verification-options', { credentials: 'same-origin' });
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
    return disclose('Passkey', JSON.stringify(assertion.toJSON()));
}

export async function copy(text) {
    try {
        if (navigator.clipboard && window.isSecureContext) {
            await navigator.clipboard.writeText(text);
            return true;
        }
        const scratch = document.createElement('textarea');
        scratch.value = text;
        scratch.setAttribute('readonly', '');
        scratch.style.position = 'absolute';
        scratch.style.left = '-9999px';
        document.body.appendChild(scratch);
        scratch.select();
        const ok = document.execCommand('copy');
        document.body.removeChild(scratch);
        return ok;
    } catch {
        return false;
    }
}

// The same text the sheet shows, so a saved file pastes back into Restore as it is.
export function download(text, fileName) {
    window.saveBlob(new Blob([text + '\n'], { type: 'text/plain' }), fileName);
}
