// docs/PRESENT.md, slice 2, the JavaScript half. Run: node --test 'js/test/*.test.mjs'
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
const draw9present = require("../draw9present.js");
const fixture = JSON.parse(readFileSync(new URL("./fixtures/bands.json", import.meta.url)));

const BLANK = 1, ORIENT = 2, BRIGHT = 3;

const bytes = (b64) => new Uint8ClampedArray(Buffer.from(b64, "base64"));

// Node has no ImageData; the presenter only needs its data, width and height.
globalThis.ImageData ??= class {
    constructor(data, width, height) {
        this.data = data;
        this.width = width;
        this.height = height;
    }
};

// A 2D canvas that keeps its pixels and every call made on it.
function fakeCanvas() {
    const canvas = { width: 0, height: 0, style: {}, puts: [], pixels: new Uint8ClampedArray(0) };
    const ctx = {
        fillStyle: "",
        putImageData(img, x, y) {
            canvas.puts.push({ x, y, w: img.width, h: img.height });
            for (let row = 0; row < img.height; row++)
                for (let col = 0; col < img.width; col++)
                    for (let k = 0; k < 4; k++)
                        canvas.pixels[((y + row) * canvas.width + x + col) * 4 + k] = img.data[(row * img.width + col) * 4 + k];
        },
        fillRect(x, y, w, h) {
            canvas.fills = (canvas.fills ?? 0) + 1;
            for (let row = y; row < y + h; row++)
                for (let col = x; col < x + w; col++)
                    canvas.pixels.set([0, 0, 0, 255], (row * canvas.width + col) * 4);
        },
    };
    canvas.getContext = (kind) => (kind === "2d" ? ctx : null);
    // The presenter resizes the canvas through these, which clears it, as a browser does.
    return new Proxy(canvas, {
        set(target, key, value) {
            target[key] = value;
            if (key === "width" || key === "height")
                target.pixels = new Uint8ClampedArray(target.width * target.height * 4);
            return true;
        },
    });
}

function replay(p, calls) {
    for (const c of calls) {
        if (c.op === "resize") p.resize(c.gen, c.w, c.h);
        else if (c.op === "band") p.band(c.gen, c.x, c.y, c.w, c.h, bytes(c.rgba));
        else p.control(c.c, c.arg);
    }
}

// Reference rotation by r quarter turns clockwise.
function rotate(rgba, w, h, r) {
    const dw = r % 2 ? h : w, dh = r % 2 ? w : h;
    const out = new Uint8ClampedArray(dw * dh * 4);
    for (let y = 0; y < h; y++)
        for (let x = 0; x < w; x++) {
            const [dx, dy] = r === 0 ? [x, y] : r === 1 ? [h - 1 - y, x] : r === 2 ? [w - 1 - x, h - 1 - y] : [y, w - 1 - x];
            for (let k = 0; k < 4; k++) out[(dy * dw + dx) * 4 + k] = rgba[(y * w + x) * 4 + k];
        }
    return { w: dw, h: dh, rgba: out };
}

test("J3: the fixture's bands, in order, rebuild the target's surface", () => {
    const m = draw9present.model();
    replay(m, fixture.calls);
    assert.equal(m.backing.w, fixture.expect.w);
    assert.equal(m.backing.h, fixture.expect.h);
    assert.deepEqual(m.backing.rgba, bytes(fixture.expect.rgba));
});

test("J1: a band for another generation is ignored", () => {
    const m = draw9present.model();
    m.resize(2, 4, 4);
    assert.equal(m.band(1, 0, 0, 1, 1, new Uint8ClampedArray([9, 9, 9, 9])), false);
    assert.deepEqual(m.backing.rgba, new Uint8ClampedArray(64));
    assert.equal(m.band(2, 0, 0, 1, 1, new Uint8ClampedArray([9, 9, 9, 9])), true);
    assert.deepEqual([...m.backing.rgba.slice(0, 4)], [9, 9, 9, 9]);
});

test("J2: on a 2D canvas each band is drawn in its own rectangle only", async () => {
    const canvas = fakeCanvas();
    const p = await draw9present.create(canvas, { gpu: false });
    replay(p, fixture.calls);
    const bands = fixture.calls.filter(c => c.op === "band");
    assert.deepEqual(canvas.puts, bands.map(c => ({ x: c.x, y: c.y, w: c.w, h: c.h })));
    assert.equal(canvas.width, fixture.expect.w);
    assert.equal(canvas.height, fixture.expect.h);
    assert.deepEqual(canvas.pixels, bytes(fixture.expect.rgba));
});

for (const r of [1, 2, 3]) {
    test(`J4: orientation ${r} shows the surface turned ${r} quarter turns clockwise`, async () => {
        const canvas = fakeCanvas();
        const p = await draw9present.create(canvas, { gpu: false });
        p.control(ORIENT, r);
        replay(p, fixture.calls);
        const want = rotate(bytes(fixture.expect.rgba), fixture.expect.w, fixture.expect.h, r);
        assert.equal(canvas.width, want.w);
        assert.equal(canvas.height, want.h);
        assert.deepEqual(canvas.pixels, want.rgba);
    });
}

test("J4: blank shows black, keeps taking bands, and unblanking shows the current surface", async () => {
    const canvas = fakeCanvas();
    const p = await draw9present.create(canvas, { gpu: false });
    const half = Math.floor(fixture.calls.length / 2);
    replay(p, fixture.calls.slice(0, half));
    p.control(BLANK, 1);
    replay(p, fixture.calls.slice(half));
    const black = new Uint8ClampedArray(canvas.width * canvas.height * 4);
    for (let i = 3; i < black.length; i += 4) black[i] = 255;
    assert.deepEqual(canvas.pixels, black);
    p.control(BLANK, 0);
    assert.deepEqual(canvas.pixels, bytes(fixture.expect.rgba));
});

test("J4: brightness scales what is shown", async () => {
    const canvas = fakeCanvas();
    const p = await draw9present.create(canvas, { gpu: false });
    p.control(BRIGHT, 51);
    assert.equal(canvas.style.filter, "brightness(0.2)");
    p.control(BRIGHT, 255);
    assert.equal(canvas.style.filter, "");
});

test("J6: a control before the first resize sizes nothing and still applies after it", async () => {
    const canvas = fakeCanvas();
    let sized = 0;
    const watched = new Proxy(canvas, {
        set(target, key, value) {
            if (key === "width" || key === "height") sized++;
            target[key] = value;
            return true;
        },
    });
    const p = await draw9present.create(watched, { gpu: false });
    p.control(ORIENT, 1);
    p.control(BLANK, 0);
    assert.equal(sized, 0);
    replay(p, fixture.calls);
    const want = rotate(bytes(fixture.expect.rgba), fixture.expect.w, fixture.expect.h, 1);
    assert.deepEqual(canvas.pixels, want.rgba);
});

test("J5: without WebGPU the presenter uses the 2D canvas", async () => {
    const canvas = fakeCanvas();
    const p = await draw9present.create(canvas, {});
    assert.equal(p.mode, "2d");
});
