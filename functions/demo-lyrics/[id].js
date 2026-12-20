// Only the five recordings in the silent demo. Never forward visitor headers or search terms.
const songs = new Set(["18637990", "36990266", "1998384188", "506092035", "415792222"]);

function parseLrc(text) {
  const lines = new Map();
  for (const row of (text || "").split("\n")) {
    const value = row.replace(/^(\[\d+:\d+(?:\.\d+)?\])+/,"").trim();
    if (!value || value.length > 300) continue;
    for (const stamp of row.matchAll(/\[(\d+):(\d+(?:\.\d+)?)\]/g)) {
      const ms = Number(stamp[1]) * 60000 + Math.round(Number(stamp[2]) * 1000);
      if (ms < 240000) lines.set(ms, value);
    }
  }
  return lines;
}

export async function onRequestGet({ params }) {
  if (!songs.has(params.id)) return new Response(null, { status: 404 });
  try {
    const response = await fetch("https://music.163.com/api/song/lyric?id=" + params.id + "&lv=-1&tv=-1", {
      signal: AbortSignal.timeout(5500),
      cf: { cacheEverything: true, cacheTtlByStatus: { "200": 3600, "400-599": 0 } }
    });
    if (response.ok) {
      const data = await response.json();
      const original = parseLrc(data.lrc?.lyric);
      const translation = parseLrc(data.tlyric?.lyric);
      const lines = [...original]
        .filter(([, text]) => /[a-z]/i.test(text) && !/[\u3400-\u9fff]|^(?:produced|written|composed|published) by\b/i.test(text))
        .sort(([a], [b]) => a - b)
        .map(([ms, text]) => [ms / 1000, text, translation.get(ms) || ""]);
      if (lines.length) return Response.json(lines, { headers: { "Cache-Control": "public, max-age=3600" } });
    }
  } catch {
    // Missing lyrics, upstream timeout or invalid response: the page keeps title and artist.
  }
  return new Response(null, { status: 503, headers: { "Cache-Control": "no-store" } });
}
