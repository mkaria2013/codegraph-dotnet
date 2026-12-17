#!/usr/bin/env node
'use strict';
/**
 * Mock receiver for CodeGraph.exe --publish --url. For local tests only.
 * Follows docs/PROTOCOL.md of the Forge repo:
 *  - POST, UTF-8 JSON body, at most 2 MiB (413 above).
 *  - Header x-codegraph-signature: sha256=<hex HMAC-SHA256(secret, raw body)>. Bad or missing: 401.
 *  - Chunks are stored under (sourceId, uploadId, index). A repeated chunk replaces the old copy.
 *  - When all chunks are stored, the response says activated: true.
 *
 * Usage: node mock-upload-server.js [--port 8787] [--secret test-secret] [--fail-first N] [--out report.json]
 *   --fail-first N  answer the first N requests with HTTP 503 (tests the retry rule).
 *   GET /stats      returns the counters as JSON.
 * The secret is never printed.
 */
const http = require('http');
const crypto = require('crypto');
const fs = require('fs');

function arg(name, fallback) {
  const i = process.argv.indexOf(name);
  return i >= 0 && i + 1 < process.argv.length ? process.argv[i + 1] : fallback;
}

const PORT = Number(arg('--port', process.env.MOCK_PORT || 8787));
const SECRET = arg('--secret', process.env.MOCK_SECRET || 'test-secret');
const FAIL_FIRST = Number(arg('--fail-first', 0));
const REPORT = arg('--out', '');
const MAX_BYTES = 2 * 1024 * 1024;

const stats = { requests: 0, accepted: 0, rejectedBadSignature: 0, rejectedTooLarge: 0, rejectedBadJson: 0, simulated503: 0, activated: 0, nodes: 0, edges: 0, commits: 0 };
const uploads = new Map(); // uploadId -> { sourceId, total, chunks: Map(index -> {nodes, edges, commits}), meta }

function send(res, status, body) {
  const text = JSON.stringify(body);
  res.writeHead(status, { 'Content-Type': 'application/json' });
  res.end(text);
}

function signatureOk(raw, header) {
  if (typeof header !== 'string' || !header.startsWith('sha256=')) return false;
  const want = crypto.createHmac('sha256', SECRET).update(raw).digest('hex');
  const got = header.slice('sha256='.length);
  const a = Buffer.from(want, 'utf8');
  const b = Buffer.from(got, 'utf8');
  return a.length === b.length && crypto.timingSafeEqual(a, b);
}

const server = http.createServer((req, res) => {
  if (req.method === 'GET' && req.url === '/stats') return send(res, 200, stats);
  if (req.method !== 'POST') return send(res, 405, { ok: false, error: 'POST only' });

  const parts = [];
  let size = 0;
  let tooLarge = false;
  req.on('data', (chunk) => {
    size += chunk.length;
    if (size > MAX_BYTES) { tooLarge = true; return; }
    parts.push(chunk);
  });
  req.on('end', () => {
    stats.requests += 1;
    if (tooLarge) { stats.rejectedTooLarge += 1; return send(res, 413, { ok: false, error: 'body too large' }); }
    if (stats.requests <= FAIL_FIRST) { stats.simulated503 += 1; return send(res, 503, { ok: false, error: 'simulated outage' }); }

    const raw = Buffer.concat(parts);
    if (!signatureOk(raw, req.headers['x-codegraph-signature'])) {
      stats.rejectedBadSignature += 1;
      return send(res, 401, { ok: false, error: 'bad signature' });
    }

    let body;
    try { body = JSON.parse(raw.toString('utf8')); } catch (e) { stats.rejectedBadJson += 1; return send(res, 400, { ok: false, error: 'bad json' }); }
    if (body.protocol !== 1 || typeof body.uploadId !== 'string' || !Number.isInteger(body.index) || !Number.isInteger(body.total)
      || body.index < 0 || body.index >= body.total || (body.index === 0 && !body.meta)) {
      stats.rejectedBadJson += 1;
      return send(res, 400, { ok: false, error: 'bad shape' });
    }

    let upload = uploads.get(body.uploadId);
    if (!upload) { upload = { sourceId: body.sourceId, total: body.total, chunks: new Map(), meta: null }; uploads.set(body.uploadId, upload); }
    if (body.meta) upload.meta = body.meta;
    upload.chunks.set(body.index, { nodes: (body.nodes || []).length, edges: (body.edges || []).length, commits: (body.commits || []).length, bytes: raw.length });
    stats.accepted += 1;

    const activated = upload.chunks.size === upload.total;
    if (activated) {
      let n = 0, e = 0, c = 0;
      for (const v of upload.chunks.values()) { n += v.nodes; e += v.edges; c += v.commits; }
      stats.activated += 1; stats.nodes = n; stats.edges = e; stats.commits = c;
      const countsOk = upload.meta && upload.meta.counts && upload.meta.counts.nodes === n && upload.meta.counts.edges === e && upload.meta.counts.commits === c;
      console.log(`[mock] upload ${body.uploadId} activated: ${upload.total} chunks, ${n} nodes, ${e} edges, ${c} commits, meta counts ${countsOk ? 'match' : 'DO NOT MATCH'}`);
      if (REPORT) fs.writeFileSync(REPORT, JSON.stringify({ stats, uploadId: body.uploadId, chunks: [...upload.chunks.entries()], countsOk }, null, 2));
    } else {
      console.log(`[mock] chunk ${body.index + 1}/${body.total} stored (${raw.length} bytes)`);
    }
    return send(res, 200, { ok: true, received: upload.chunks.size, total: upload.total, activated });
  });
});

server.listen(PORT, '127.0.0.1', () => console.log(`[mock] listening on http://127.0.0.1:${PORT}`));
