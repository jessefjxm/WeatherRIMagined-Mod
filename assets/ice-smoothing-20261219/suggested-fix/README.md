# Ice smoothing: reference implementation (worked example)

This folder contains the tested reference snippets from the standalone workaround plugin `WrSmoothCompat` v0.4.0 (RimWorld 1.7). It is **not** a drop-in patch for this repository: the public repository currently has no C# source, and `main` predates the `Eisdecke` / `WR_Ice` code present in the current Steam Workshop build. It is provided so the fix can be ported into the real source.

## What the workaround does

1. Render-only temporary terrain hiding (`IceHideRuntime.cs`)
   - Harmony prefix on `Verse.SectionLayer_Terrain.Regenerate` (priority 950, before SmoothTerrain's 800).
   - For the section's `CellRect.ExpandedBy(6)`, temporarily nulls `TerrainGrid.tempGrid` entries whose def is `WR_Ice` or `WR_IceDeep`.
   - Restores the entries in the postfix and finalizer, idempotently.
   - `tempGrid` data, saves, movement, temperature and ticking are untouched. The terrain layer draws the base water/land; WR's `Eisdecke` sheet is no longer covered.

2. Smooth ice overlay (`EisdeckeMaskRuntime.cs`, `WrSmoothIce.frag.glsl`, `WrSmoothIce.xml`)
   - Skips WR's host `Eisdecke.Zeichnen` draw while the workaround is active.
   - Builds a 4x (1200x1200) mask directly from `TempTerrainAt`/`TerrainIgnoreTempAt`: R = ice, G = deep ice, B = water; 3-tap blur + two-octave value-noise warp; Bilinear/Clamp.
   - Draws one full-map quad with `WrSmoothIce` (flat pipeline: transparent, depthWrite false, queue 2400), reusing `Terrain/WR_Ice` as `_MainTex`; private sampler/uniform names (`_WrSmoothMask`, `_WrSmoothEis`) and explicit material binding.
   - Falls back to WR's original drawing on any missing type/field/shader or exception.

## Observed result (RimWorld 1.7, 1080p, test map)

- WR original drawing: 1-cell square ice edge (see issue screenshots).
- Hiding only the temporary terrain: the terrain-layer `WR_Ice` submeshes disappear, but the `Eisdecke` squares remain.
- Setting `Eisdecke.An = false`: every ice square disappears.
- Workaround with the 4x noisy mask + private shader: smooth curved ice edge, 66 FPS / 63 TPS; `rex-wr-smooth-mask-off` returns to WR's original squares.

## Suggested upstream shape

- In WR, skip rendering the temporary ice terrain cells while `Eisdecke` is active (or draw the sheet above them). A render-only flag/prefix is enough; keep `tempGrid` and gameplay unchanged.
- For the ice edge, either:
  - generate a blurred, noise-warped high-resolution mask for `Eisdecke` (the workaround approach), or
  - make `WR_Ice` sample a smoothed field from the existing 1-cell mask, instead of displaying 1-cell blocks.
- While debugging the mask path, note that with WR's `WR_Ice` material the 1200x1200 mask was reported as bound yet still appeared as 1-cell squares; the plugin's own material/shader with private uniform/sampler names rendered the same mask as smooth curves. That may point to a material/global binding issue in the WR path.

Full standalone source is available on request (the reference files here are the two runtimes and the shader).
