# VLC D3D11 output source

Vendored from VideoLAN VLC tag `3.0.24`, commit
`6de05adcbaf2e8b85fe86aad4169393098628119`:
https://github.com/videolan/vlc-3.0/tree/6de05adcbaf2e8b85fe86aad4169393098628119

This is the core revision bundled by `VideoLAN.LibVLC.Windows` NuGet **3.0.24**.
The x64 `libvlccore.dll` SHA-256 is
`c089f281affe1e85c61edd5996c2b496191f82fa5cdc7ef709b0c09bf754cdbe`.
Build and managed loader reject other cores because VLC's output ABI is private.

Copyright and author notices remain in each source file. These files are licensed
under LGPL-2.1-or-later; see `COPYING.LIB`. ClypDat's modifications to this output
and its native bridge/compositor are also available under LGPL-2.1-or-later.
Complete modified source and build instructions are in `native/video-output-native`
in https://github.com/ClypLabs/ClypDat (fallback: https://gitlab.com/clypdat-group1/ClypDat-App).

ClypDat modifications (from September 2026):

- `direct3d11.c`: editor context selection, original-size decoded texture retention,
  composition before presentation, paused redraw, status reporting and failure handling.
- `common.c`: taskbar thumbnail clipping disabled; the video is one control inside
  ClypDat's window, so VLC must not crop the app's taskbar preview to it.
- Private D3D11, chroma and window helpers: MSVC-compatible array parameters,
  variadic macros, stack allocation and nonempty structs.
- `compat/vlc_atomic.h`: copy of the bundled SDK header with MSVC C11 atomics enabled.
- `compat/msvc.h`: SDK compatibility definitions and allocator routing. Vendored C
  allocations use `msvcrt.dll`, matching bundled MinGW VLC. C++ compositor allocations
  remain owned by the MSVC runtime. Crossing these heaps corrupts picture pools.

No VLC core binary is modified. The bridge loads the same plugin path used by VLC,
keeps the module loaded for process lifetime, and releases per-editor contexts at teardown.
