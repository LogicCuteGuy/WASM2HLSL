# Changelog

## 0.2.5 - 2026-12-10

### Added
- **Bake from source** (the `.wasm` import settings, or `WasmImporter.Bake(path)` from editor scripts): stores each export's
  `@size`, `@traps`, argument names and doc in the import settings (`.meta`). A baked `.wasm` imports the same without its
  source, so a package can ship the `.wasm` and keep the `.rs` / `.c` sources out. Bake again after the source changes
  (it reimports only when something changed); **Clear** goes back to reading the source.

## 0.2.4 - 2026-12-09

### Fixed
- Vulkan (Quest/Android): some kernels failed to compile because Unity's HLSLcc translator dropped a variable declaration
  ("undeclared identifier", "vector swizzle selection out of range"). Generated shaders now use DXC on Vulkan
  (`#pragma use_dxc vulkan`), which compiles them to SPIR-V directly. Other platforms are unchanged.
- Importer version 11: every `.wasm` reimports once to pick up the new shader code.

## 0.2.3 - 2026-12-09

### Changed
- f64 add/subtract is one code path instead of two (each with its own rounding): ~170 GPU instructions instead of ~490.
  fxc's compile time grows with the square of shader size, so f64 kernels compile much faster: `Example/DeepZoom`
  23.5 s → 7.1 s (6902 → 3853 instructions), 16 chained adds 15.7 s → 2.3 s. Results are unchanged, bit for bit
  (`Tests~/types.sh`, f64 tests at 16384 cases).
- Importer version 10: every `.wasm` reimports once to pick up the new shader code.

## 0.2.2 - 2026-11-03

### Changed
- Supports VRChat Worlds SDK 3.10.5 and newer (3.10.6+).

## 0.2.1 - 2026-10-31

### Changed
- Works with the UdonSharp included in the VRChat Worlds SDK; LCGUdonSharp is no longer required.
- Renamed the package display name to **WASM2HLSL for UdonSharp**.

## 0.2.0 - 2026-10-22

### Added
- Big constant tables: `.rodata` of 1 KB or more (`static` / `const` tables, `include_bytes!`) is read from a texture
  instead of GPU registers, so it no longer counts toward the 64000-byte memory limit. No source changes needed.
  The `.wasm` asset gets a `rom` texture, already set as `_WasmRom` on every export's material.
- Import setting **Texture Constants From (bytes)** (default 1024; 0 = keep everything in registers).
- The asset summary shows the ROM texture size.
- `Tests~/run.sh` mode 8: a 96 KB table read through the ROM texture, checked bit-for-bit against Node.
  `run.sh` falls back to d3dcompiler when `fxc.exe` is missing.

### Changed
- Example/Mandelbrot: smooth colouring through a 64 KB palette in the ROM texture; exports return packed RGBA.
- Importer version 9: every `.wasm` reimports once. Modules without large `.rodata` produce the same HLSL as before.

### Fixed
- Audio examples dropping out in busy instances: player voices and avatar sounds go over Unity's voice limit (32), and
  Unity silenced our sources first (default priority 128; Chroma's inputs are also the quietest at -60 dB).
  AudioDsp, Juno-6 voices and every Chroma input/output now set priority 0 at Start.
- Chroma: after a hitch that let the play head pass the write position, the write-ahead resynced without growing, so the next
  hitch dropped out again. It now grows by the gap, up to the new `maxLead` field (16384 frames). The output ring is 131072 frames.
- `WasmGpuRunner`: no more Udon exception (`Material.GetInteger`, runner halted) when leaving or quitting a world. The client
  delivers in-flight readbacks after the material is destroyed; the callback now ignores them.

## 0.1.0

- First release.
