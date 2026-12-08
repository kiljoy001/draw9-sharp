# Draw9

A C# port of the Harveytablet draw9 stack (`hellatablet` at `704b1c0`):
the Plan 9 `dev/draw` wire codec, the `D9Target` boundary, the CPU
reference target, the client, the display server, the 9P device, and a
WebGPU target.

This is deliberately not `libdraw`. Draw9 is the wire format and target
boundary Wada uses: one stream of little-endian messages
(`b`, `d`, `L`, `p`, `P`, `e`, `i`, `l`, `s`, `x`, `t`, `v`, `y`, `r`,
plus Vaultfall's legacy image write `w`) dispatched to a target. Image 0
is the client screen; the drawop is set by `O` and resets to `SoverD`
after each drawing command.

## Projects

| project | contents |
|---|---|
| `Draw9` | types, codec, CPU target, client, session table, WebGPU target |
| `Draw9.NineP` | 9P2000 file server and `/dev/draw` + `/dev/mouse` device |
| `Draw9.Tests` | codec, target, client, 9P and Vaultfall integration tests |

## Status

| piece | source | status |
|---|---|---|
| types, commands, boundary | `draw9.h` | ported |
| wire codec and encoders | `draw9.c` | ported |
| CPU reference target | `draw9mem.c` | ported |
| client batching | `draw9c.c` | ported |
| server session/table | `draw9d.c` core | ported, no sockets/threads |
| 9P `/dev/draw`, `/dev/mouse` | — | ported |
| WebGPU target + WGSL presenter | `draw9gles.c` semantics | ported |
| DisVM integration | — | ported |
| Vaultfall | `dungeon_crawler` | running unchanged (64-bit) |

The codec and target are platform-free. `draw9d`'s POSIX sockets,
threads, EGL and tablet HWC are not copied; in the browser the server is
a 9P file server (`/dev/draw`, `/dev/mouse`, `/data`) and the target is
`Draw9WebGpuTarget` with `Draw9MemoryTarget` as the reference and
fallback. The JavaScript presenter uses WebGPU when an adapter exists and
an ordinary 2D canvas otherwise.

## 9P device

`Draw9Device` exposes:

* `/draw/new` — open allocates a session; read returns `id 0 0 0 0 0 w h`
* `/draw/<id>/data` — accepts draw9 batches; a batch split across 9P
  writes is buffered and each complete command is decoded once
* `/draw/<id>/ctl`, `/draw/<id>/refresh`
* `/mouse`, `/kbd` — blocking line devices

`NinePFileServer` is a small asynchronous 9P2000 server (version,
attach, walk, open, read, write, clunk, stat, flush) with handler-based
nodes, so the same server also hosts the static `/data` table mount.

## Vaultfall compatibility

The game is unchanged. Its dialect differs from the C reference in a few
places, and the target accounts for them:

* image write is `w` as well as `y`;
* a 1×1 image is a paint source and replicates even when `repl` is 0;
* `i`/`l` use a font namespace independent of image ids (the game reuses
  image 1 for both a 1×1 palette colour and font 1);
* glyph `l` carries the atlas cell in the rect and `p=(0,0)`, so the
  rect is both the source and destination cell;
* `s` with `src=0` paints with the glyph colour;
* font ids may address code points above the declared `nchars`.

## Tests

```
dotnet test Draw9.Tests/Draw9.Tests.csproj
```

41 tests cover the codec (all `draw9_test.c` cases), the CPU target
(`draw9mem_test.c`), the client scene (`draw9c_test.c`), the 9P device,
WebGPU command/fallback behavior, and a full Vaultfall run against
`/dev/draw` and `/data`.
