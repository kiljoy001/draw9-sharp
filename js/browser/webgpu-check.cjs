#!/usr/bin/env node
/* The WebGPU path of draw9present.js in a real browser (docs/PRESENT.md, J2 to J6).
 *
 * Chromium replays js/test/fixtures/bands.json on its WebGPU adapter in each orientation; a
 * screenshot of the composited canvas must equal the fixture's surface, turned, and the browser
 * must log no WebGPU validation error. A screenshot is used because reading a WebGPU canvas back
 * with drawImage may return an earlier frame.
 *
 * Needs playwright-core and a Chromium: PLAYWRIGHT names the playwright-core module (default:
 * require("playwright-core")), CHROMIUM the browser executable (default: Playwright's own).
 * Run: node js/browser/webgpu-check.cjs. Exits 0 when every orientation matches, 2 when the
 * browser has no WebGPU adapter, 1 otherwise.
 */
"use strict";
const fs = require("fs");
const http = require("http");
const path = require("path");
const zlib = require("zlib");

const { chromium } = require(process.env.PLAYWRIGHT || "playwright-core");
const root = path.resolve(__dirname, "..");
const lib = fs.readFileSync(path.join(root, "draw9present.js"), "utf8");
const fixture = JSON.parse(fs.readFileSync(path.join(root, "test", "fixtures", "bands.json"), "utf8"));

// Enough of PNG for Chromium's screenshots: 8-bit RGB or RGBA, not interlaced.
function decodePng(buf) {
    let pos = 8, width = 0, height = 0, type = 0;
    const idat = [];
    while (pos < buf.length) {
        const len = buf.readUInt32BE(pos), kind = buf.toString("latin1", pos + 4, pos + 8);
        const data = buf.subarray(pos + 8, pos + 8 + len);
        if (kind === "IHDR") {
            width = data.readUInt32BE(0);
            height = data.readUInt32BE(4);
            type = data[9];
            if (data[8] !== 8 || (type !== 2 && type !== 6) || data[12] !== 0)
                throw new Error("unsupported PNG");
        } else if (kind === "IDAT") idat.push(data);
        pos += 12 + len;
    }
    const bpp = type === 6 ? 4 : 3, stride = width * bpp;
    const raw = zlib.inflateSync(Buffer.concat(idat));
    const px = Buffer.alloc(stride * height);
    for (let y = 0; y < height; y++) {
        const filter = raw[y * (stride + 1)];
        const line = raw.subarray(y * (stride + 1) + 1, (y + 1) * (stride + 1));
        for (let i = 0; i < stride; i++) {
            const a = i >= bpp ? px[y * stride + i - bpp] : 0;
            const b = y > 0 ? px[(y - 1) * stride + i] : 0;
            const c = i >= bpp && y > 0 ? px[(y - 1) * stride + i - bpp] : 0;
            let v = line[i];
            if (filter === 1) v += a;
            else if (filter === 2) v += b;
            else if (filter === 3) v += (a + b) >> 1;
            else if (filter === 4) {
                const p = a + b - c, pa = Math.abs(p - a), pb = Math.abs(p - b), pc = Math.abs(p - c);
                v += pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
            }
            px[y * stride + i] = v & 255;
        }
    }
    const rgba = Buffer.alloc(width * height * 4);
    for (let i = 0; i < width * height; i++) {
        px.copy(rgba, i * 4, i * bpp, i * bpp + 3);
        rgba[i * 4 + 3] = bpp === 4 ? px[i * 4 + 3] : 255;
    }
    return { width, height, rgba };
}

function turn(r, w, h, x, y) {
    return r === 1 ? [h - 1 - y, x] : r === 2 ? [w - 1 - x, h - 1 - y] : r === 3 ? [y, w - 1 - x] : [x, y];
}

async function main() {
    // WebGPU needs a secure context: serve a blank page from localhost.
    const server = http.createServer((_, res) => res.end("<!DOCTYPE html><title>draw9</title>"));
    await new Promise(ok => server.listen(0, "127.0.0.1", ok));
    const url = `http://127.0.0.1:${server.address().port}/`;
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM || undefined,
        args: ["--enable-unsafe-webgpu", "--enable-features=Vulkan", "--use-angle=vulkan", "--ignore-gpu-blocklist"],
    });
    let failed = false;
    try {
        for (const r of [0, 1, 2, 3]) {
            const page = await browser.newPage({ deviceScaleFactor: 1 });
            const errors = [];
            page.on("console", m => { if (m.type() === "error" || m.type() === "warning") errors.push(m.text()); });
            await page.goto(url);
            await page.setContent("<style>body{margin:0}canvas{display:block}</style><canvas id=c></canvas><script>" + lib + "</script>");
            const run = await page.evaluate(async ({ calls, r }) => {
                const adapter = navigator.gpu && await navigator.gpu.requestAdapter();
                if (!adapter) return { adapter: null };
                const bytes = b64 => Uint8ClampedArray.from(atob(b64), c => c.charCodeAt(0));
                const p = await draw9present.create(document.getElementById("c"), { gpu: true });
                // Before the first resize: J6 says this sizes and configures nothing.
                if (r) p.control(draw9present.ORIENT, r);
                for (const c of calls) {
                    if (c.op === "resize") p.resize(c.gen, c.w, c.h);
                    else if (c.op === "band") p.band(c.gen, c.x, c.y, c.w, c.h, bytes(c.rgba));
                }
                for (let i = 0; i < 3; i++) await new Promise(requestAnimationFrame);
                const info = adapter.info || {};
                return { adapter: `${info.vendor || "?"} ${info.architecture || ""} ${info.description || ""}`.trim(), mode: p.mode };
            }, { calls: fixture.calls, r });
            if (!run.adapter) {
                console.log("no WebGPU adapter in this browser");
                process.exitCode = 2;
                return;
            }
            const shot = decodePng(await page.locator("#c").screenshot());
            const { w, h } = fixture.expect, want = Buffer.from(fixture.expect.rgba, "base64");
            const [sw, sh] = r % 2 ? [h, w] : [w, h];
            let diff = 0;
            if (shot.width !== sw || shot.height !== sh) diff = -1;
            else
                for (let y = 0; y < h; y++)
                    for (let x = 0; x < w; x++) {
                        const [dx, dy] = turn(r, w, h, x, y);
                        // An opaque canvas shows colour only: compare R, G, B.
                        for (let k = 0; k < 3; k++)
                            if (shot.rgba[(dy * sw + dx) * 4 + k] !== want[(y * w + x) * 4 + k]) diff++;
                    }
            const ok = run.mode === "gpu" && diff === 0 && errors.length === 0;
            failed ||= !ok;
            console.log(`${ok ? "ok  " : "FAIL"} orientation ${r}: ${run.mode} on ${run.adapter}, ` +
                `${diff < 0 ? `size ${shot.width}x${shot.height}, want ${sw}x${sh}` : `${diff} values differ`}` +
                (errors.length ? `, ${errors.length} console errors: ${errors[0].split("\n")[0]}` : ""));
            await page.close();
        }
    } finally {
        await browser.close();
        server.close();
    }
    if (failed) process.exitCode = 1;
}

main().catch(e => {
    console.error(e);
    process.exitCode = 1;
});
