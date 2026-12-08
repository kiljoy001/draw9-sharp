# The present seam

Status: slice 1 implemented and tested (`Draw9.Tests/PresentTests.cs`, and
`NinePDeviceTests.DataWritePresentsAndStillRaisesFrameReady`); slice 2 implemented and tested
(`Draw9.Tests/BrowserPresenterTests.cs`, and `node --test 'js/test/*.test.mjs'`) except its
WebGPU path, which needs a browser; slice 3 implemented and tested
(`Draw9.Vulkan.Tests`, on an Intel Arc B50, an Intel UHD 770 and llvmpipe); slices 4 and 5
are open.

Harvey's draw9 stack keeps rendering and presenting apart. `draw9d` renders with
`draw9memdraw`, a `D9Target` that owns the screen surface and accumulates the damage each
command does to it; on a flush it calls `D9FlushFn(surface, damage)`, and draw9d hands the
surface and the damaged rectangle to `present9`, a separate service and the only one that
touches the framebuffer. present9 converts the pixel format and rotation and writes only the
damaged bands to scanout. A new way of putting pixels on a screen is a new present9, not a new
renderer.

draw9-sharp has the first half only. `Draw9MemoryTarget` records that something changed
(`Dirty`) but not where, and nothing presents: a host takes a full snapshot of image 0 after
every batch. `Draw9WebGpuTarget` both accelerates rendering and builds the frame its JavaScript
presenter shows. This spec adds the present seam as Harvey has it.

Sources: Harvey `sys/src/libdraw9/draw9memdraw.h` (`D9FlushFn`, `d9_memctx_surf`,
`d9_memctx_take_damage`), `sys/src/libdraw9/draw9ring.h` (`D9SurfDesc`, `D9PresentMsg`, the
`D9R_CTL_*` controls), `sys/src/cmd/draw9d/draw9d.c` (`on_flush`,
`push_surface_to_present9`), `sys/src/cmd/present9/present9.c`.

## Slice 1: surface, damage, presenter, flush

### Surface

`Draw9Surface` describes the screen as `D9SurfDesc` does: `Gen`, `Width`, `Height`, `Stride`
(bytes per row), `Chan` and `Rot` (0, 1, 2, 3 for 0, 90, 180, 270 degrees). A memory target's
surface is image 0. `Gen` starts at 1 and grows by one each time image 0 is allocated again
(a resize), so a presenter can tell a new surface from damage to the old one. The surface is
never rotated by the target; rotation is the presenter's job, as it is present9's.

### Damage

A memory target accumulates the damage done to image 0 since it was last taken, as
`d9_memctx_take_damage` does:

* D1. A new target's first damage is the whole screen.
* D2. `TakeDamage` returns the damage and clears it; with none, it returns false.
* D3. After any command, every pixel of image 0 whose value changed lies inside the damage.
  Damage may be larger than the changed pixels, never smaller. This holds for draw (both the
  solid-fill fast path and the general path), line, poly, fillpoly, ellipse, string and image
  write.
* D4. Commands that change no pixel of image 0 add no damage: drawing on any other image, a
  draw with the `D` operator, a draw clipped away entirely.
* D5. Allocating image 0 again damages the whole new screen and advances `Gen`.
* D6. Damage never extends outside the screen.

### Presenter

`IDraw9Presenter` is present9's interface:

| Call | present9 | Meaning |
| --- | --- | --- |
| `Resize(surface)` | `D9R_TRESIZE` | a new surface (first, or after a resize); the presenter sizes its output |
| `Present(surface, pixels, damage)` | `D9R_TPRESENT` | show the damaged rectangle of these pixels |
| `Control(control, arg)` | `D9R_CTL_BLANK`, `D9R_CTL_ORIENT`, `D9R_CTL_BRIGHT` | blank (0 or 1), orientation (0 to 3), brightness (0 to 255) |

`pixels` is image 0's buffer, row-major, `Width * Height` words in the target's channel format;
the presenter reads only the damaged rectangle and must not keep the span after the call. A
presenter converts format and rotation itself.

### Flush

* F1. A flush takes the target's damage and, if there is any, calls `Present` once with it.
  A flush with no damage calls nothing.
* F2. The first flush after a surface's `Gen` changes calls `Resize` before `Present`.
* F3. The server flushes a session's target after each batch that executed without error,
  when a presenter is attached to it.
* F4. `Draw9Device`'s `FrameReady` event still fires after every batch, so existing hosts keep
  working unchanged.
* F5. A `RecordingPresenter` records every call with a copy of the damaged pixels, for tests
  and as the reference every other presenter is compared with.

## Slice 2: the browser presenter

The page shows what the target rendered, and only the damaged part of it crosses from .NET to
JavaScript. Two halves, joined by three calls the host carries over JS interop.

### .NET: `Draw9BrowserPresenter`

`Draw9BrowserPresenter` implements `IDraw9Presenter` over an `IDraw9BrowserSink`, which the host
implements with JS interop (`resize`, `band`, `control` of the page's presenter):

* B1. `Resize(surface)` calls `sink.Resize(gen, width, height)`.
* B2. `Present(surface, pixels, damage)` calls `sink.Band(gen, x, y, w, h, rgba)` once, with the
  damage rectangle and its pixels only, as bytes in canvas order (R, G, B, A per pixel; the
  target's words are `0xRRGGBBAA`), rows packed with no padding.
* B3. `Control(control, arg)` calls `sink.Control((int)control, arg)`.

### JavaScript: `draw9present.js`

`js/draw9present.js` defines `draw9present.create(canvas, { gpu })`, returning a presenter with
`resize(gen, w, h)`, `band(gen, x, y, w, h, rgba)` and `control(c, arg)`. It keeps a backing copy
of the surface and shows it on the canvas:

* J1. `resize` sizes the backing copy and the canvas and makes `gen` current; a band for any
  other generation is ignored, as a present for a replaced surface is.
* J2. `band` writes its pixels into the backing copy at (x, y) and updates the canvas in that
  rectangle only: `putImageData` of the band on a 2D canvas, `writeTexture` of the band into
  the screen texture and one textured draw on WebGPU.
* J3. After any sequence of bands, the backing copy equals the target's surface: every band the
  .NET half sends, applied in order, reproduces image 0 exactly.
* J4. `control(Orient, r)` shows the surface rotated by `r` quarter turns clockwise (the canvas
  is `h x w` for 1 and 3); `control(Blank, 1)` shows black while bands still update the backing
  copy, and `control(Blank, 0)` shows the current surface; `control(Bright, b)` scales the shown
  brightness by `b / 255`.
* J5. Without WebGPU, or with `{ gpu: false }`, the presenter uses a 2D canvas, with the same
  results.
* J6. Before the first `resize` there is no surface: a control only records its setting, and
  neither the canvas nor the WebGPU context is sized or configured (a 0 x 0 WebGPU canvas is a
  validation error).

The WebGPU path is checked in a browser by `js/browser/webgpu-check.cjs`: Chromium replays the
fixture on its WebGPU adapter in each orientation, and a screenshot of the composited canvas
must equal the surface. Reading a WebGPU canvas back with `drawImage` is not a valid check:
Chromium may return an earlier frame.

J1 to J4 are tested in Node on the presenter's pure screen model and its 2D path, against a
fixture of real bands and the surface they must produce, which a .NET test writes from a real
session and checks is current. The WebGPU path runs in a browser only and is not tested here.

`Draw9WebGpuTarget` keeps its GPU replay of blits as an accelerating target and its own frame
for existing hosts; moving those hosts to the browser presenter is their change, not this one.

## Slice 3: the Vulkan presenter

`Draw9.Vulkan` (Silk.NET.Vulkan) presents on any Vulkan 1.3 device; the core library takes no
native dependency. `Draw9VulkanPresenter` implements `IDraw9Presenter` and draws into an
`IDraw9VulkanTarget`, of which there are two: `Draw9VulkanOffscreen`, an image that can be read
back, and `Draw9VulkanWindow`, a GLFW window with a swapchain.

The presenter keeps the surface in one device image (`R8G8B8A8_UNORM`, the target's
`0xRRGGBBAA` words as bytes in that order). Showing it is one full-screen draw whose fragment
shader reads the surface with `texelFetch` at the integer pixel the rotation maps to, so what
is shown is the surface exactly, with no filtering.

* V1. `Resize(surface)` recreates the surface image at `width x height`, cleared to zero, and
  makes `gen` current; the target is sized to the shown size, `height x width` for
  orientations 1 and 3.
* V2. `Present(surface, pixels, damage)` uploads the damage rectangle only: the bytes copied
  to the device for a present are `damage.Width * damage.Height * 4`
  (`Draw9VulkanPresenter.UploadedBytes` counts them). A present for a generation other than the
  current one is ignored.
* V3. After any sequence of batches in a session with the presenter attached, the offscreen
  target reads back exactly image 0 of the session's target, as R, G, B, A bytes.
* V4. `Control(Orient, r)` shows the surface turned `r` quarter turns clockwise, as J4;
  `Control(Blank, 1)` shows opaque black while presents still update the surface, and
  `Control(Blank, 0)` shows the current surface; `Control(Bright, b)` shows each colour
  channel scaled by `b / 255`, rounded to nearest (within 1), alpha unchanged.
* V5. Every present and control redraws the target once; the window target then presents
  its swapchain image, recreating the swapchain when it is out of date or the shown size
  changes.

The tests run V1 to V4 on whatever Vulkan device the machine has, a software one (Mesa's
llvmpipe) included, against the offscreen target. They are skipped where no Vulkan loader or
device exists, unless `DRAW9_REQUIRE_VULKAN=1`, which turns that into a failure. V5's window
is exercised by a test that runs only when asked for with `DRAW9_WINDOW_TESTS=1` and a display
is present, so an ordinary test run (or a mutation run, which repeats it hundreds of times)
never opens windows on a desktop someone is using: it opens a window, presents a session's
batches and a resize, and checks every frame was presented without a Vulkan error. What reaches
the glass was checked on an Intel Arc B50 by screenshots of the window in every orientation,
which equalled the surface, and by eye.

## Later slices

4. present9 presenter: `Resize` and `Present` sent to a Harvey display's present9, so a
   draw9-sharp server can present on Harvey hardware.
5. Damage by rectangle lists instead of one bounding rectangle, if measurement shows the
   bounding rectangle costs uploads.
