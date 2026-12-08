/* draw9 browser presenter (docs/PRESENT.md, slice 2).
 *
 * The .NET Draw9BrowserPresenter sends resize(gen, w, h), band(gen, x, y, w, h, rgba) and
 * control(c, arg). The presenter keeps a backing copy of the surface and shows it on a canvas,
 * updating only each band's rectangle: putImageData on a 2D canvas, writeTexture and one
 * textured draw on WebGPU. Orientation, blanking and brightness are present9's controls.
 */
(function (root) {
    "use strict";

    const BLANK = 1, ORIENT = 2, BRIGHT = 3;

    // Where surface pixel (x, y) is shown after r quarter turns clockwise.
    function turn(r, w, h, x, y) {
        switch (r) {
            case 1: return [h - 1 - y, x];
            case 2: return [w - 1 - x, h - 1 - y];
            case 3: return [y, w - 1 - x];
            default: return [x, y];
        }
    }

    // The pure screen: the backing copy, the generation and the controls.
    function model() {
        const m = {
            gen: 0,
            rot: 0,
            blank: false,
            bright: 255,
            backing: { w: 0, h: 0, rgba: new Uint8ClampedArray(0) },

            resize(gen, w, h) {
                m.gen = gen;
                m.backing = { w, h, rgba: new Uint8ClampedArray(w * h * 4) };
            },

            // Returns false for a band of another generation, which is dropped.
            band(gen, x, y, w, h, rgba) {
                if (gen !== m.gen) return false;
                const b = m.backing;
                for (let row = 0; row < h; row++)
                    b.rgba.set(rgba.subarray(row * w * 4, (row + 1) * w * 4), ((y + row) * b.w + x) * 4);
                return true;
            },

            control(c, arg) {
                if (c === BLANK) m.blank = arg !== 0;
                else if (c === ORIENT) m.rot = ((arg % 4) + 4) % 4;
                else if (c === BRIGHT) m.bright = Math.max(0, Math.min(255, arg));
            },

            // The size the surface is shown at.
            shown() {
                const b = m.backing;
                return m.rot % 2 ? { w: b.h, h: b.w } : { w: b.w, h: b.h };
            },

            // A surface rectangle as shown: its rectangle and its pixels, turned.
            turned(x, y, w, h) {
                const b = m.backing;
                const [ax, ay] = turn(m.rot, b.w, b.h, x, y);
                const [bx, by] = turn(m.rot, b.w, b.h, x + w - 1, y + h - 1);
                const dx = Math.min(ax, bx), dy = Math.min(ay, by);
                const dw = Math.abs(bx - ax) + 1, dh = Math.abs(by - ay) + 1;
                const out = new Uint8ClampedArray(dw * dh * 4);
                for (let row = 0; row < h; row++)
                    for (let col = 0; col < w; col++) {
                        const [sx, sy] = turn(m.rot, b.w, b.h, x + col, y + row);
                        out.set(b.rgba.subarray(((y + row) * b.w + x + col) * 4, ((y + row) * b.w + x + col) * 4 + 4),
                            ((sy - dy) * dw + (sx - dx)) * 4);
                    }
                return { x: dx, y: dy, w: dw, h: dh, rgba: out };
            },
        };
        return m;
    }

    // 2D canvas output.
    function twoD(canvas) {
        const ctx = canvas.getContext("2d");
        return {
            mode: "2d",
            size(w, h) {
                canvas.width = w;
                canvas.height = h;
            },
            put(r) {
                ctx.putImageData(new ImageData(r.rgba, r.w, r.h), r.x, r.y);
            },
            black(w, h) {
                ctx.fillStyle = "#000";
                ctx.fillRect(0, 0, w, h);
            },
        };
    }

    const WGSL = `
@group(0) @binding(0) var screen: texture_2d<f32>;
@group(0) @binding(1) var samp: sampler;
struct U { rot: u32, bright: f32, blank: u32, pad: u32 };
@group(0) @binding(2) var<uniform> u: U;
struct VOut { @builtin(position) pos: vec4f, @location(0) uv: vec2f };
@vertex fn vs(@builtin(vertex_index) i: u32) -> VOut {
    var p = array<vec2f, 6>(vec2f(-1, -1), vec2f(1, -1), vec2f(-1, 1), vec2f(-1, 1), vec2f(1, -1), vec2f(1, 1));
    var o: VOut;
    o.pos = vec4f(p[i], 0, 1);
    let s = vec2f(p[i].x * 0.5 + 0.5, 0.5 - p[i].y * 0.5);
    // shown (s) to surface (uv): the inverse of r quarter turns clockwise
    switch u.rot {
        case 1u: { o.uv = vec2f(s.y, 1 - s.x); }
        case 2u: { o.uv = vec2f(1 - s.x, 1 - s.y); }
        case 3u: { o.uv = vec2f(1 - s.y, s.x); }
        default: { o.uv = s; }
    }
    return o;
}
@fragment fn fs(i: VOut) -> @location(0) vec4f {
    if (u.blank != 0u) { return vec4f(0, 0, 0, 1); }
    let c = textureSample(screen, samp, i.uv);
    return vec4f(c.rgb * u.bright, c.a);
}`;

    // WebGPU output: the surface is one texture; a band is a writeTexture, then one draw.
    async function gpu(canvas) {
        const adapter = await navigator.gpu.requestAdapter();
        if (!adapter) return null;
        const device = await adapter.requestDevice();
        const context = canvas.getContext("webgpu");
        const format = navigator.gpu.getPreferredCanvasFormat();
        const module = device.createShaderModule({ code: WGSL });
        const pipeline = device.createRenderPipeline({
            layout: "auto",
            vertex: { module, entryPoint: "vs" },
            fragment: { module, entryPoint: "fs", targets: [{ format }] },
            primitive: { topology: "triangle-list" },
        });
        const sampler = device.createSampler({ magFilter: "nearest", minFilter: "nearest" });
        const uniform = device.createBuffer({ size: 16, usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST });
        let texture = null, bind = null;

        const out = {
            mode: "gpu",
            surface(w, h) {
                texture?.destroy();
                texture = device.createTexture({
                    size: [w, h],
                    format: "rgba8unorm",
                    usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
                });
                bind = device.createBindGroup({
                    layout: pipeline.getBindGroupLayout(0),
                    entries: [
                        { binding: 0, resource: texture.createView() },
                        { binding: 1, resource: sampler },
                        { binding: 2, resource: { buffer: uniform } },
                    ],
                });
            },
            size(w, h) {
                canvas.width = w;
                canvas.height = h;
                context.configure({ device, format, alphaMode: "opaque" });
            },
            write(x, y, w, h, rgba) {
                device.queue.writeTexture({ texture, origin: [x, y] }, rgba, { bytesPerRow: w * 4 }, [w, h]);
            },
            draw(m) {
                if (!bind) return;
                const u = new ArrayBuffer(16);
                new Uint32Array(u, 0, 1)[0] = m.rot;
                new Float32Array(u, 4, 1)[0] = m.bright / 255;
                new Uint32Array(u, 8, 1)[0] = m.blank ? 1 : 0;
                device.queue.writeBuffer(uniform, 0, u);
                const enc = device.createCommandEncoder();
                const pass = enc.beginRenderPass({
                    colorAttachments: [{ view: context.getCurrentTexture().createView(), loadOp: "clear", storeOp: "store", clearValue: [0, 0, 0, 1] }],
                });
                pass.setPipeline(pipeline);
                pass.setBindGroup(0, bind);
                pass.draw(6);
                pass.end();
                device.queue.submit([enc.finish()]);
            },
        };
        return out;
    }

    async function create(canvas, options) {
        const m = model();
        let out = null;
        if (options?.gpu !== false && typeof navigator !== "undefined" && navigator.gpu) {
            try {
                out = await gpu(canvas);
            } catch (error) {
                console.warn("draw9present: WebGPU unavailable, using a 2D canvas", error);
            }
        }
        out ??= twoD(canvas);

        // 2D: show everything again (after orientation, unblanking or a resize).
        function full() {
            const s = m.shown();
            if (m.blank) out.black(s.w, s.h);
            else if (s.w > 0 && s.h > 0) out.put(m.turned(0, 0, m.backing.w, m.backing.h));
        }

        return {
            mode: out.mode,
            model: m,
            resize(gen, w, h) {
                m.resize(gen, w, h);
                const s = m.shown();
                out.size(s.w, s.h);
                // Sizing the canvas cleared it, and the new surface is empty until its first band.
                if (out.mode === "gpu") {
                    out.surface(w, h);
                    out.draw(m);
                } else if (m.blank) out.black(s.w, s.h);
            },
            band(gen, x, y, w, h, rgba) {
                if (!m.band(gen, x, y, w, h, rgba)) return;
                if (out.mode === "gpu") {
                    out.write(x, y, w, h, rgba);
                    out.draw(m);
                } else if (!m.blank) out.put(m.turned(x, y, w, h));
            },
            control(c, arg) {
                const rot = m.rot;
                m.control(c, arg);
                // No surface yet: the setting applies from the first resize on.
                const surface = m.backing.w > 0 && m.backing.h > 0;
                if (c === BRIGHT) {
                    if (out.mode === "2d") canvas.style.filter = m.bright === 255 ? "" : `brightness(${m.bright / 255})`;
                    else if (surface) out.draw(m);
                    return;
                }
                if (!surface) return;
                if (c === ORIENT && m.rot !== rot) {
                    const s = m.shown();
                    out.size(s.w, s.h);
                }
                if (out.mode === "gpu") out.draw(m);
                else full();
            },
        };
    }

    const api = { model, create, BLANK, ORIENT, BRIGHT };
    if (typeof module !== "undefined" && module.exports) module.exports = api;
    else root.draw9present = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
