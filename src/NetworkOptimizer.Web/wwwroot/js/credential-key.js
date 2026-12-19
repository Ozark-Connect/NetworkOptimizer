// The Download Credential Key sheet's browser side: copy or save the key once it is shown.
// Verifying again lives in step-up.js.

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
