# draw9-sharp

A C# port of **draw9**, the display stack of Harvey's `draw9d`: the draw9 wire protocol, the
target boundary that renders it, and a 9P device that serves it as `/dev/draw`. A program
draws by writing files. It needs no graphics library, no VM support and no knowledge of the
screen it ends up on, because the display is a name in its namespace.

This is what lets a Dis program (or any program that can open and write a file) draw on a
browser canvas, a native window or a Harvey display, locally or across the network, unchanged:
bind a different `/dev/draw` and the same program draws somewhere else.

## Why it matters

Plan 9 made 2D graphics network transparent: `draw` was a file server, so a program on a CPU
server drew on the terminal in front of you. draw9 keeps that and adds accelerated 3D. A
program writes draw9 batches and scene records; the machine that owns the screen renders them
on its own GPU. Only commands cross the wire, never pixels and never the program's data.

That puts the rendering where the viewer is and the program where its data is. A cluster
application draws its own data; the viewer runs no application code and has nothing to
interpret, only commands to execute. One viewer serves every application.

## Projects

| Project | Contents |
|---|---|
| `Draw9` | types, wire codec, the `Draw9Target` boundary, the CPU reference target, the WebGPU target, client batching, the server session table, the present seam and its browser and present9 presenters |
| `Draw9.NineP` | a small asynchronous 9P2000 file server, the `/dev/draw` + `/dev/mouse` + `/dev/kbd` device, and the scene state |
| `Draw9.Tests` | codec, target, client, server, 9P device, scene and present tests |
| `Draw9.Vulkan` | the Vulkan presenter, its offscreen and window targets (Silk.NET) |
| `Draw9.Present9` | `present9`, the presenter process: serves present9's messages on a Unix socket and shows them in a Vulkan window |
| `Draw9.Vulkan.Tests` | Vulkan presenter and `present9` tests, run offscreen on any Vulkan 1.3 device |
| `js` | the browser presenter, `draw9present.js`, and its Node tests |

`Draw9` and `Draw9.NineP` depend only on NinePSharp. The tests also use DisVM, from a sibling
[disvm-sharp](../disvm-sharp) checkout, to drive the device from real Dis code.

## The device

| Path | Use |
|---|---|
| `/draw/new` | open allocates a session; read returns `id 0 0 0 0 0 w h` |
| `/draw/<id>/data` | draw9 batches; a batch split across 9P writes is buffered and each complete command decoded once |
| `/draw/<id>/ctl`, `/draw/<id>/refresh` | session control and refresh |
| `/draw/<id>/scene` | 3D scene records (below) |
| `/mouse`, `/kbd` | blocking line devices the host posts input to |

Mount it at `/dev` and a client opens `/dev/draw/new`. `NinePFileServer` serves version,
attach, walk, open, read, write, clunk, stat and flush over any duplex stream, with
handler-based nodes, so the same server can host other trees beside the device.

## The protocol

draw9 is one stream of little-endian messages (`b`, `d`, `L`, `p`, `P`, `e`, `i`, `l`, `s`, `x`,
`t`, `v`, `y`, `r`) dispatched to a target. Image 0 is the client's screen; the drawing operator
is set by `O` and resets to `SoverD` after each drawing command. It is Harvey's protocol, not
Plan 9's or Inferno's `devdraw`; see [Draw9/README.md](Draw9/README.md) for the port's status
against the C sources and the details of Vaultfall's dialect.

## 3D

A session's `scene` file takes text records, with coordinates in integer milli-units so a
Limbo program needs no float formatter. Today the records are Vaultfall's: `kind` (dungeon,
town or trail), `map` and `row` (a grid of at most 96 x 96), `room`, `camera` and `light`. The
renderer that draws them is a WebGPU renderer with depth, shadow maps, several lights and
loaded meshes, which currently lives in the Online_Resume site beside the game.

A general scene device, with meshes, textures (as draw9 images), materials, nodes, lights and
cameras as resources and per-frame changes as records, is the next design step. It is
specified as part of Fog's Dis profile (`docs/specifications/fog-v1-profiles/Dis.md` in Fog).

## Backends

Harvey's stack has two seams, and this port follows them:

1. **Rendering**: `Draw9Target` (Harvey's `D9Target`) executes draw9 commands. The CPU reference
   target `Draw9MemoryTarget` (Harvey's `draw9memdraw`) is the oracle every other target is
   tested against.
2. **Presenting**: putting the rendered surface on a screen. On Harvey the renderer flushes
   damaged surfaces to `present9`, a separate service that owns the panel.

Status today:

| Backend | Status |
|---|---|
| CPU reference (`Draw9MemoryTarget`) | done, tested against Harvey's `draw9mem` cases |
| WebGPU (`Draw9WebGpuTarget`) | done; records GPU uploads and draws per frame for a JavaScript presenter, which falls back to a 2D canvas without a WebGPU adapter |
| Present seam | done: the memory target reports its surface and damage, `IDraw9Presenter` is present9's interface, a session flushes to its presenter after each batch, and `RecordingPresenter` is the reference ([docs/PRESENT.md](docs/PRESENT.md)) |
| Browser presenter | done: `Draw9BrowserPresenter` sends only the damaged band to the page, where `js/draw9present.js` shows it on WebGPU or a 2D canvas, with present9's orientation, blanking and brightness; the WebGPU target still builds its own frame for hosts not yet moved over |
| Vulkan presenter (`Draw9.Vulkan`) | done: `Draw9VulkanPresenter` uploads only the damage into a device image and shows it with one full-screen draw, exactly, turned, blanked and dimmed; it draws into `Draw9VulkanOffscreen` (read back in tests) or `Draw9VulkanWindow` (a GLFW window and swapchain). Tested on an Intel Arc B50, an Intel UHD 770 and Mesa's llvmpipe |
| present9 over 9ring | done: `Draw9Present9Presenter` keeps the surface in a shared segment and sends present9 only the damage, and `Draw9Present9Server` serves those messages onto any presenter, so rendering and presenting can be two processes as on Harvey; the messages and segment layout are Harvey's `draw9ring.h`, checked against Harvey's own C |

With the present seam in place, a new way of putting pixels on a screen is a new
`IDraw9Presenter`, not a new target. Vaultfall adapts to the browser presenter next.

## Build and test

```sh
dotnet test Draw9.slnx
node --test 'js/test/*.test.mjs'
```

The JavaScript tests replay `js/test/fixtures/bands.json`, which a .NET test writes from a real
session and checks is current; after an intended change, rewrite it with
`UPDATE_FIXTURES=1 dotnet test Draw9.slnx`.

The browser presenter's WebGPU path is checked in Chromium by `node js/browser/webgpu-check.cjs`
(needs `playwright-core`, named by `PLAYWRIGHT`, and a Chromium, named by `CHROMIUM`): the
fixture is replayed in each orientation and a screenshot of the canvas must equal the surface.

The Vulkan tests run on any Vulkan 1.3 device, a software one included, and skip where there is
none; `DRAW9_REQUIRE_VULKAN=1` makes a missing device a failure, and `DRAW9_VULKAN_DEVICE=<name>`
picks a device by name (for example `llvmpipe`). The window test opens a window, so it runs
only when asked for: `DRAW9_WINDOW_TESTS=1`, with a display. The
shaders are GLSL in `Draw9.Vulkan/Shaders`, compiled with `glslc -O` to the `.spv` files beside
them, which are committed; a test checks they are current when `glslc` is installed.

## Running present9

```sh
dotnet run --project Draw9.Present9 -- [-s socket] [-d segdir] [-m WxH] [-r 0..3] [-o file]
```

It listens on `$XDG_RUNTIME_DIR/draw9/present9` and opens a 1024 x 768 window; a renderer presents
to it with `new Draw9Present9Presenter(() => Draw9Present9.Connect(path), new Draw9ShmSegments())`
attached to a session. `-m WxH` runs it without a window (Harvey's mock mode), and with `-o file`
writes what it showed at exit. SIGINT, SIGTERM or closing the window stops it.

The present9 tests include two against Harvey's C: they compile Harvey's `draw9ring.c` with
`Draw9.Tests/Interop/ring_peer.c` and run it as present9 and as draw9d against the C# ends. They
need `cc` and a Harvey checkout named by `HARVEY_SRC` (the directory holding
`sys/src/libdraw9`), and are skipped without them.

Target framework `net10.0`. The tests expect `../disvm-sharp` to exist.

## Origin

Ported from Harveytablet's draw9 (`hellatablet` at `704b1c0`: `draw9.h`, `draw9.c`,
`draw9mem.c`, `draw9c.c`, the core of `draw9d.c`), then forked out of disvm-sharp, where it
was first written, into this repository. `draw9d`'s POSIX sockets, threads, EGL and tablet HWC
are not ported; the 9P device replaces the socket server.

## License

MIT; see [LICENSE](LICENSE).
