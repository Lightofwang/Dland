// Verify release assets either from a locally downloaded directory (full binary SHA-256)
// or in zero-download --remote mode (downloads only tiny manifest/checksum/sig files and
// cross-checks Shima.exe size + server-computed SHA-256 digest via GitHub Releases API).
//
// Usage:
//   node tools/verify-release.mjs vX.Y.Z <downloaded-draft-dir> [--skip-site-check]
//   node tools/verify-release.mjs vX.Y.Z --remote [--repo owner/name] [--dir <small-files-dir>] [--skip-site-check]
import { checkDistribution } from './check-distribution.mjs';
import { createHash } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { createReadStream, mkdtempSync, readFileSync, rmSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

function parseArgs(argv) {
  const opts = {
    tag: null,
    directory: null,
    remote: false,
    repo: 'Miruku-H/Shima',
    skipSiteCheck: false,
  };

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--remote') {
      opts.remote = true;
    } else if (arg === '--skip-site-check') {
      opts.skipSiteCheck = true;
    } else if (arg === '--repo') {
      opts.repo = argv[++i] ?? '';
      if (!opts.repo) throw new Error('Missing value for --repo');
    } else if (arg === '--dir') {
      opts.directory = argv[++i] ?? '';
      if (!opts.directory) throw new Error('Missing value for --dir');
    } else if (!arg.startsWith('-') && !opts.tag) {
      opts.tag = arg;
    } else if (!arg.startsWith('-') && !opts.directory) {
      opts.directory = arg;
    } else {
      throw new Error(`Unknown argument: ${arg}`);
    }
  }

  if (!opts.tag || !/^v\d+\.\d+\.\d+$/.test(opts.tag)) {
    throw new Error(
      'Usage:\n' +
        '  node tools/verify-release.mjs vX.Y.Z <downloaded-draft-dir> [--skip-site-check]\n' +
        '  node tools/verify-release.mjs vX.Y.Z --remote [--repo owner/name] [--dir <small-files-dir>] [--skip-site-check]'
    );
  }
  if (!opts.remote && !opts.directory) {
    throw new Error('Provide either <downloaded-draft-dir> or --remote');
  }
  return opts;
}

async function sha256File(filePath) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(filePath)) hash.update(chunk);
  return hash.digest('hex');
}

function sha256Buffer(buf) {
  return createHash('sha256').update(buf).digest('hex');
}

function fetchReleaseMetadata(repo, tag) {
  const raw = execFileSync(
    'gh',
    ['api', `repos/${repo}/releases?per_page=30`],
    { encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit'] }
  );
  const releases = JSON.parse(raw);
  const rel = Array.isArray(releases) ? releases.find(r => r.tag_name === tag) : null;
  if (!rel) {
    throw new Error(`Release ${tag} not found in ${repo} (checked latest 30 releases including drafts)`);
  }
  return rel;
}

function requireAsset(release, name) {
  const asset = (release.assets ?? []).find(a => a.name === name);
  if (!asset) {
    throw new Error(`Release ${release.tag_name} is missing required asset: ${name}`);
  }
  return asset;
}

function parseSha256Digest(asset) {
  const digest = typeof asset.digest === 'string' ? asset.digest.trim().toLowerCase() : '';
  const m = /^sha256:([0-9a-f]{64})$/.exec(digest);
  if (!m) {
    throw new Error(`Asset ${asset.name} lacks a valid server sha256 digest (got: ${asset.digest ?? 'none'})`);
  }
  return m[1];
}

const opts = parseArgs(process.argv.slice(2));
const site = name => fileURLToPath(new URL('../site/' + name, import.meta.url));
const verifyScript = fileURLToPath(new URL('./sign-update.mjs', import.meta.url));

let workDir = opts.directory ? resolve(opts.directory) : null;
let tempDir = null;

try {
  let releaseMeta = null;
  if (opts.remote) {
    releaseMeta = fetchReleaseMetadata(opts.repo, opts.tag);
    if (!workDir) {
      tempDir = mkdtempSync(join(tmpdir(), `shima-verify-${opts.tag}-`));
      workDir = tempDir;
      execFileSync(
        'gh',
        [
          'release',
          'download',
          opts.tag,
          '--repo',
          opts.repo,
          '-D',
          workDir,
          '-p',
          'update.json',
          '-p',
          'update.json.sig',
          '-p',
          'SHA256SUMS.txt',
        ],
        { stdio: 'inherit' }
      );
    }
  }

  const file = name => resolve(workDir, name);

  // 1. Verify Ed25519 signature over raw update.json bytes
  execFileSync(
    process.execPath,
    [verifyScript, '--verify', '--in', file('update.json'), '--sig', file('update.json.sig')],
    { stdio: 'inherit' }
  );

  // 2. Verify exact byte-for-byte parity with site/ copies (unless --skip-site-check)
  if (!opts.skipSiteCheck) {
    for (const name of ['update.json', 'update.json.sig']) {
      if (!readFileSync(file(name)).equals(readFileSync(site(name)))) {
        throw new Error(name + ' differs from the site copy');
      }
    }
  }

  // 3. Validate manifest fields & download URLs
  const manifestBytes = readFileSync(file('update.json'));
  const sigBytes = readFileSync(file('update.json.sig'));
  const sumsBytes = readFileSync(file('SHA256SUMS.txt'));
  const manifest = JSON.parse(manifestBytes.toString('utf8'));
  const expectedGhUrl = `https://github.com/${opts.repo}/releases/download/${opts.tag}/Shima.exe`;
  const expectedMirrorUrl = `https://shima.miruku.tech/download/${opts.tag}/Shima.exe`;

  if (
    manifest.tag !== opts.tag ||
    manifest.version !== opts.tag.slice(1) ||
    !Array.isArray(manifest.urls) ||
    !manifest.urls.includes(expectedGhUrl) ||
    !manifest.urls.includes(expectedMirrorUrl)
  ) {
    throw new Error('Manifest release target or download URLs mismatch');
  }

  const sumsLines = sumsBytes.toString('utf8').split(/\r?\n/);

  if (manifest.setupSize != null || manifest.brSize || manifest.brSha256 ||
      releaseMeta?.assets?.some(a => ['Shima-Setup.exe', 'Shima.exe.br'].includes(a.name))) {
    await checkDistribution(workDir, releaseMeta);
  }

  if (opts.remote) {
    // 4a. Zero-download verification against GitHub Releases server-computed digests & sizes
    const exeAsset = requireAsset(releaseMeta, 'Shima.exe');
    const manifestAsset = requireAsset(releaseMeta, 'update.json');
    const sigAsset = requireAsset(releaseMeta, 'update.json.sig');
    const sumsAsset = requireAsset(releaseMeta, 'SHA256SUMS.txt');

    if (exeAsset.size !== manifest.exeSize) {
      throw new Error(`Remote Shima.exe size mismatch: api=${exeAsset.size}, manifest=${manifest.exeSize}`);
    }
    const remoteExeSha = parseSha256Digest(exeAsset);
    if (
      remoteExeSha !== manifest.exeSha256 ||
      !sumsLines.some(line => line.trim() === `${remoteExeSha}  Shima.exe`)
    ) {
      throw new Error(`Remote Shima.exe digest mismatch: api=${remoteExeSha}, manifest=${manifest.exeSha256}`);
    }

    if (parseSha256Digest(manifestAsset) !== sha256Buffer(manifestBytes)) {
      throw new Error('Downloaded update.json digest does not match GitHub release asset digest');
    }
    if (parseSha256Digest(sigAsset) !== sha256Buffer(sigBytes)) {
      throw new Error('Downloaded update.json.sig digest does not match GitHub release asset digest');
    }
    if (parseSha256Digest(sumsAsset) !== sha256Buffer(sumsBytes)) {
      throw new Error('Downloaded SHA256SUMS.txt digest does not match GitHub release asset digest');
    }

    console.log(
      `Verified signed release assets for ${opts.tag} (remote zero-download mode: ` +
        `Shima.exe size=${exeAsset.size}, sha256=${remoteExeSha}, draft=${Boolean(releaseMeta.draft)})`
    );
  } else {
    // 4b. Full local binary streaming SHA-256 verification
    const binary = file('Shima.exe');
    if (statSync(binary).size !== manifest.exeSize) {
      throw new Error('Release file size mismatch');
    }
    const digest = await sha256File(binary);
    if (
      digest !== manifest.exeSha256 ||
      !sumsLines.some(line => line.trim() === `${digest}  Shima.exe`)
    ) {
      throw new Error('Release file hash mismatch');
    }
    console.log(
      `Verified signed release assets for ${opts.tag} (full binary mode: ` +
        `Shima.exe size=${manifest.exeSize}, sha256=${digest})`
    );
  }
} finally {
  if (tempDir) {
    rmSync(tempDir, { recursive: true, force: true });
  }
}
