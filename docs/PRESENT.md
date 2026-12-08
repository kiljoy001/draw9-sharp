# The present seam

Status: slice 1 implemented and tested (`Draw9.Tests/PresentTests.cs`, and
`NinePDeviceTests.DataWritePresentsAndStillRaisesFrameReady`); slice 2 implemented and tested
(`Draw9.Tests/BrowserPresenterTests.cs`, and `node --test 'js/test/*.test.mjs'`) except its
WebGPU path, which needs a browser; slice 3 implemented and tested
(`Draw9.Vulkan.Tests`, on an Intel Arc B50, an Intel UHD 770 and llvmpipe); slice 4 implemented
and tested (`Draw9.Tests/Present9Tests.cs`, against Harvey's C when `HARVEY_SRC` is set), with
the `present9` program (`Draw9.Vulkan.Tests/Present9ProgramTests.cs`); slice 5 is open.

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

## Slice 4: present9 over 9ring

On Harvey, draw9d and present9 are two processes. They talk over 9ring (`#~`), a local service
device, with the messages of `draw9ring.h`, and share the pixels through a `#g` shared segment:
draw9d renders into segment `d9scr`, and the messages carry only the surface descriptor, the
damage rectangle and controls. No pixel crosses the message channel. This slice ports both ends,
byte-compatible with Harvey's, so the renderer and the presenter can be separate processes here
too, and a draw9-sharp presenter process can sit behind any `IDraw9Presenter`.

Sources: Harvey `sys/src/libdraw9/draw9ring.h` and `draw9ring.c` (envelope, `d9r_rpc`, segments),
`sys/src/cmd/present9/present9.c` (`handle_conn`, `do_present`, `attach_surface`),
`sys/src/cmd/draw9d/draw9d.c` (`push_surface_to_present9`, `on_flush`).

### Wire

* W1. Every message is `len[4] type[1] tag[2] payload[len-7]`, integers little-endian, `len`
  counting the whole message, `7 <= len <= 32768`. A reply carries its request's tag.
* W2. The payloads are Harvey's structs laid out as on its little-endian targets:
  `D9SurfDesc` (60 bytes: `gen buf_id w h stride chan rot`, each 4 bytes, then `segname[32]`,
  NUL-padded), `D9PresentMsg` (28 bytes: `gen buf_id minx miny maxx maxy rot`), `D9CtlMsg`
  (8 bytes: `op arg`).
* W3. Types are Harvey's: `TINFO` 140, `RINFO` 141, `TPRESENT` 144, `RPRESENT` 145 (payload: the
  present count, 4 bytes), `TRESIZE` 146, `RRESIZE` 147 (payload: the attached `D9SurfDesc`),
  `TCTL` 148, `RCTL` 149 (payload: the orientation, 4 bytes), `RERROR` 157 (payload: the error
  text, no terminator).

The wire is checked against Harvey's own C: a test compiles Harvey's `draw9ring.c` with the host
C compiler and has it exchange messages with both ends. It needs a Harvey checkout, named by
`HARVEY_SRC` (the directory holding `sys/src/libdraw9`), and `cc`, and is skipped without them.

### Segments

A segment is named shared memory, as `#g/<name>` is. `IDraw9SegmentStore` creates, attaches and
removes segments by name:

* G1. `Draw9MemorySegments` keeps them in the process, as Harvey's host stubs do, for tests and
  for both ends in one process.
* G2. `Draw9ShmSegments` keeps each in a file of a directory (`/dev/shm` by default, so in
  memory) mapped into both processes, so a write by one is seen by the other without a copy.
* G3. The surface lives in a segment as Harvey's `RGBA32` does: `stride * height` bytes, each
  pixel R, G, B, A in that order, `stride = width * 4`.

### The presenter: `Draw9Present9Presenter` (draw9d's side)

It implements `IDraw9Presenter` over a connection to present9 (a `Func<Stream>` that connects)
and a segment store:

* C1. `Resize(surface)` creates segment `d9scr` (the name is a constructor argument) of
  `stride * height` bytes, cleared, and sends `TRESIZE` with the surface's `D9SurfDesc`
  (`buf_id` 0, `segname` the segment).
* C2. `Present(surface, pixels, damage)` writes only the damage rectangle into the segment, then
  sends `TPRESENT` with the surface's gen and the damage; its `rot` is the last orientation
  sent with `Control`, so a Harvey present9, which takes the orientation from `TPRESENT`, shows
  what `Control` asked for.
* C3. `Control(c, arg)` sends `TCTL`.
* C4. Every request waits for its reply. An `RERROR` reply, or a reply of another tag, counts in
  `Errors` and sets `LastError`; nothing is thrown into the session's batch, as draw9d does not
  fail a batch because present9 is unwell.
* C5. When the connection fails, the call counts an error and the connection is dropped; the
  segment is still updated. The next call connects again and first sends `TRESIZE`, a
  `TPRESENT` of the whole surface and its current `Blank`, `Orient` and `Bright` (0, 0 and 255
  until a `Control` sets them), so a
  restarted present9 shows the current surface and settings, and damage presented while it was
  away is not lost.

### The server: `Draw9Present9Server` (present9's side)

It serves 9ring connections and shows what they present on any `IDraw9Presenter` (the Vulkan
window, the browser, a recording):

* S1. `TINFO` replies `RINFO` with the panel's descriptor: the current gen, the panel size given
  at construction (width and height exchanged for orientations 1 and 3), `stride` `width * 4`,
  `chan` `RGBA32`, `rot` the orientation (0, or the one given at construction, until a
  `TCTL` changes it).
* S2. `TRESIZE` attaches the named segment and calls the presenter's `Resize`, then replies
  `RRESIZE` with the descriptor. A descriptor whose size is not positive, whose `stride` is less
  than `w * 4`, whose `chan` is not `RGBA32`, or whose segment does not exist or is smaller than
  `stride * h`, is refused with `RERROR`, and the current surface is kept.
* S3. `TPRESENT` for the current gen calls the presenter's `Present` with the damage clamped to
  the surface; the pixels passed are the surface as words (`0xRRGGBBAA`), of which only the
  damage was read from the segment. A present for another gen, an empty damage, or before any
  surface, presents nothing. Each replies `RPRESENT` with the number of presents made.
* S4. `TCTL` calls the presenter's `Control` with an op from 1 to 3 (orientation masked to 0..3,
  as Harvey does) and replies `RCTL` with the orientation; another op is refused with `RERROR`.
* S5. A payload of the wrong length, or an unknown type, is answered with `RERROR` and the
  connection goes on. A `len` outside W1's bounds ends the connection, as Harvey's `d9r_recv`
  does.
* S6. The surface outlives connections: draw9d connects for each message, and a new connection
  presents onto the surface the last one attached.
* S7. No input, however malformed, makes the server throw.

Where this differs from Harvey's present9, on purpose: present9 ignores presents while blanked
and does not show the surface again when unblanked; here the presenter behind the server
handles blanking (J4, V4), so presents while blanked are passed on and unblanking shows the
current surface. And present9 takes the orientation from each `TPRESENT`'s `rot`, which draw9d
fills from its surface, undoing `CTL_ORIENT`; this server takes orientation from `TCTL` only.

### Transport

`Draw9Present9.Listen(path, server)` serves a Unix domain socket at `path`, one connection at a
time as present9's listen loop does, and `Draw9Present9.Connect(path)` connects to one, so a
renderer and a presenter run as two processes on one machine, as on Harvey. On Harvey itself
the same messages travel over `#~present9`.

### The program: `present9`

`Draw9.Present9` builds `present9`, the presenter process, as Harvey's `present9 [-m WxH] [-r 0..3]`
is. Usage: `present9 [-s socket] [-d segdir] [-m WxH] [-r 0..3] [-o file]`.

* P1. It serves present9 (the server above) on the Unix socket `-s`, by default
  `$XDG_RUNTIME_DIR/draw9/present9` (the temporary directory when that is unset; the
  directory is created), with segments in `-d`, by default `/dev/shm`, and
  shows what it is sent on the Vulkan presenter in a window titled `present9`, whose panel is
  1024 x 768 as Harvey's default is. When it is listening it prints
  `present9: listening on <socket> (<w>x<h> rot=<r>)`, with ` mock` before the `)` in mock mode.
* P2. `-m WxH` is Harvey's mock mode: no window; the panel is `W x H` and presents go to an
  offscreen Vulkan target. With `-o file`, at exit it writes what is shown there to the file as
  R, G, B, A bytes (nothing shown, an empty file), so the program can be tested end to end
  without a display.
* P3. `-r r` is the starting orientation: the presenter starts turned `r` quarter turns and
  `TINFO` reports it.
* P4. Every presenter call runs on the program's main thread, which owns the window and pumps
  its events; the socket is served on another thread, which hands each message to the main
  thread and waits for its reply (`Draw9Present9Pump`). A message still waiting when the
  program stops is answered with `RERROR`.
* P5. It exits 0 when its window is closed or on SIGINT or SIGTERM, removing its socket; 1 on a
  usage error; 2 when there is no Vulkan device, no window, or the socket cannot be served; the
  reason goes to standard error. A socket path where a present9 is listening is not taken over;
  a stale socket left by one that died (an empty file nothing listens on) is replaced.

### Tests

* The end-to-end oracle: a session whose presenter is `Draw9Present9Presenter`, connected to a
  `Draw9Present9Server` over a pipe, in front of a `RecordingPresenter`, makes the same calls
  with the same pixels as the session presenting to a `RecordingPresenter` directly, for any
  sequence of batches (a property test).
* The same over a Unix socket and `Draw9ShmSegments`, with the server in another thread.
* C5 by closing the server's connection and restarting it.
* S2, S5 and S7 by malformed messages, and S7 by seeded random input as a fuzz regression.
* W1 to W3 against Harvey's C, as above.
* The program (`Draw9.Vulkan.Tests`): its options; P4 by a pump whose handler records the
  thread it runs on; P2, P3 and P5 by running `present9 -m` as a process, presenting a session's
  batches to it from the test and stopping it with SIGTERM, then comparing its output with the
  session's surface turned; a second present9 on the same socket exits 2. P1's window is run
  only with `DRAW9_WINDOW_TESTS=1`, as V5's is.

## Later slices

5. Damage by rectangle lists instead of one bounding rectangle, if measurement shows the
   bounding rectangle costs uploads.
