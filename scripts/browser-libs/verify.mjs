// Fails when a library under wwwroot/lib differs from its npm package, or an unpkg URL is not pinned to
// the version in package.json. Without this, npm audit could pass on versions the app does not ship.
//   npm ci --ignore-scripts --omit=optional && node verify.mjs
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const web = join(here, '../../src/NetworkOptimizer.Web');
const lib = join(web, 'wwwroot/lib');
const versions = JSON.parse(readFileSync(join(here, 'package.json'), 'utf8')).dependencies;

// Longest prefix first: three/addons/ and three/ come from different folders of the package.
const sources = [
    ['three/addons/', 'three/examples/jsm/'],
    ['three/', 'three/build/'],
    ['fontawesome/', '@fortawesome/fontawesome-free/'],
    ['popper/', '@popperjs/core/dist/umd/'],
    ['tippy/', 'tippy.js/dist/'],
    ['pdf.', 'pdfjs-dist/build/pdf.'],
    ['heic2any.', 'heic2any/dist/heic2any.'],
];
// Fonts have no npm package here. CodeMirror is a bundle we build: its own lock file is audited instead.
const exempt = /^(barlow|twemoji-country-flags|codemirror)\/|(^|\/)LICENSE[^/]*$/;

const files = (dir) => readdirSync(dir, { recursive: true, withFileTypes: true })
    .filter((e) => e.isFile())
    .map((e) => join(e.parentPath, e.name));
const slashed = (from, path) => relative(from, path).replaceAll('\\', '/');
// Line endings differ between a Windows checkout, git, and npm; the code is what has to match.
const content = (path) => /\.(js|mjs|css)$/.test(path)
    ? readFileSync(path, 'utf8').replaceAll('\r\n', '\n').trimEnd()
    : readFileSync(path, 'base64');

const problems = [];
let checked = 0;
for (const path of files(lib)) {
    const name = slashed(lib, path);
    if (exempt.test(name)) continue;
    const source = sources.find(([prefix]) => name.startsWith(prefix));
    if (!source) {
        problems.push(`${name}: not listed in package.json and verify.mjs`);
        continue;
    }
    const original = source[1] + name.slice(source[0].length);
    try {
        if (content(path) !== content(join(here, 'node_modules', original))) problems.push(`${name}: differs from ${original}`);
    } catch (e) {
        problems.push(`${name}: cannot compare with ${original} (${e.code ?? e.message})`);
    }
    checked++;
}

let urls = 0;
for (const path of files(web)) {
    const name = slashed(web, path);
    if (!/\.(razor|cs|js|mjs|html)$/.test(name) || /^(bin|obj|wwwroot\/lib)\//.test(name)) continue;
    // Razor writes a literal @ as @@.
    for (const [url, pkg, version] of readFileSync(path, 'utf8').matchAll(/unpkg\.com\/((?:@{1,2}[\w.-]+\/)?[\w.-]+)(?:@{1,2}([\w.-]+))?/g)) {
        const expected = versions[pkg.replace('@@', '@')];
        if (!expected || version !== expected) problems.push(`${name}: ${url} is not pinned to the package.json version (${expected ?? 'not listed'})`);
        urls++;
    }
}

// A wrong path would otherwise pass with nothing compared.
if (checked === 0) problems.push('no library files were compared');
if (problems.length) {
    console.error(problems.join('\n'));
    process.exit(1);
}
console.log(`${checked} library files match npm, ${urls} unpkg URLs pinned.`);
