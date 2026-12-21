const REPO = "Miruku-H/Shima";
const TAG_RE = /^v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/;
const ALLOWED_FILES = new Map([
  ["Shima-Setup.exe", { contentType: "application/octet-stream", attachment: true }],
  ["Shima.exe", { contentType: "application/octet-stream", attachment: true }],
  ["Shima.exe.br", { contentType: "application/octet-stream", attachment: true }],
  ["Shima-arm64.exe", { contentType: "application/octet-stream", attachment: true }],
  ["Shima-arm64.exe.br", { contentType: "application/octet-stream", attachment: true }],
  ["SHA256SUMS.txt", { contentType: "text/plain; charset=utf-8", attachment: false }],
  ["update.json", { contentType: "application/json; charset=utf-8", attachment: false }],
  ["update.json.sig", { contentType: "application/octet-stream", attachment: true }],
]);

const PASS_REQUEST_HEADERS = [
  "range",
  "if-range",
  "if-none-match",
  "if-modified-since",
];

const PASS_RESPONSE_HEADERS = [
  "content-length",
  "content-range",
  "accept-ranges",
  "etag",
  "last-modified",
];

function textError(status, message, extraHeaders) {
  const headers = new Headers({
    "Content-Type": "text/plain; charset=utf-8",
    "Cache-Control": "no-store",
    "X-Shima-Mirror": "cf-pages",
  });
  if (extraHeaders) {
    for (const [k, v] of Object.entries(extraHeaders)) {
      headers.set(k, v);
    }
  }
  return new Response(message + "\n", { status, headers });
}

export async function onRequest(context) {
  const { request, params } = context;
  const method = request.method.toUpperCase();

  if (method !== "GET" && method !== "HEAD") {
    return textError(405, "Method Not Allowed", { Allow: "GET, HEAD" });
  }

  const rawPath = Array.isArray(params.path) ? params.path : [];
  if (rawPath.length !== 2) {
    return textError(404, "Not Found");
  }

  let versionSeg;
  let fileName;
  try {
    versionSeg = decodeURIComponent(rawPath[0]);
    fileName = decodeURIComponent(rawPath[1]);
  } catch {
    return textError(400, "Bad Request");
  }

  const isLatest = versionSeg === "latest";
  if (!isLatest && !TAG_RE.test(versionSeg)) {
    return textError(404, "Not Found");
  }

  const fileMeta = ALLOWED_FILES.get(fileName);
  if (!fileMeta) {
    return textError(404, "Not Found");
  }

  const upstreamUrl = isLatest
    ? `https://github.com/${REPO}/releases/latest/download/${encodeURIComponent(fileName)}`
    : `https://github.com/${REPO}/releases/download/${encodeURIComponent(versionSeg)}/${encodeURIComponent(fileName)}`;

  const upstreamHeaders = new Headers({
    "User-Agent": "Shima-Mirror/1.0 (+https://shima.miruku.tech)",
    Accept: "*/*",
  });
  for (const name of PASS_REQUEST_HEADERS) {
    const value = request.headers.get(name);
    if (value) {
      upstreamHeaders.set(name, value);
    }
  }

  let upstream;
  try {
    upstream = await fetch(upstreamUrl, {
      method,
      headers: upstreamHeaders,
      redirect: "follow",
    });
  } catch (err) {
    return textError(502, "Upstream fetch failed");
  }

  if (upstream.status === 404) {
    return textError(404, "Release asset not found");
  }

  if (!upstream.ok && upstream.status !== 206 && upstream.status !== 304 && upstream.status !== 416) {
    return textError(502, `Upstream returned HTTP ${upstream.status}`);
  }

  const responseHeaders = new Headers();
  for (const name of PASS_RESPONSE_HEADERS) {
    const value = upstream.headers.get(name);
    if (value) {
      responseHeaders.set(name, value);
    }
  }

  responseHeaders.set("Content-Type", fileMeta.contentType);
  responseHeaders.set("X-Content-Type-Options", "nosniff");
  responseHeaders.set("X-Shima-Mirror", "cf-pages");
  responseHeaders.set(
    "Cache-Control",
    isLatest ? "public, max-age=300" : "public, max-age=86400"
  );

  if (fileMeta.attachment) {
    responseHeaders.set(
      "Content-Disposition",
      `attachment; filename="${fileName}"`
    );
  }

  return new Response(method === "HEAD" ? null : upstream.body, {
    status: upstream.status,
    headers: responseHeaders,
  });
}
