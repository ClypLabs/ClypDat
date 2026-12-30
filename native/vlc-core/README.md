# Patched libvlccore

ClypDat ships its own build of `libvlccore.dll` in place of the one in the
`VideoLAN.LibVLC.Windows` 3.0.24 package. Every plugin and `libvlc.dll` still
come from the package.

- Source: VLC 3.0.24 release tarball, revision `3.0.24-rc1-0-g6de05adcba`, the
  same revision the package was built from.
- Changes: `patches/` (applied in order).
- Binary: `prebuilt/libvlccore.dll`, built by `build-libvlccore.sh` in an MSYS2
  MINGW64 shell. Its SHA-256 is pinned in `NativeVideoOutput.CoreSha256`.
- Exports: identical to the package's (764 symbols). Imports: the same system
  DLLs and `msvcrt.dll`, plus `IPHLPAPI.DLL`.

## Patches

`0001-decoder-flush-cancels-pending-drain.patch`: a seek in a clip's last
second lets the demuxer read ahead to end of file, which queues a decoder drain.
VLC 3.0's flush on the next seek left that drain pending; it ran once the
post-seek blocks were decoded, discarded the codec's reference pictures, and
every following P-frame decoded grey or ghosted until the end of the clip.
`EditorEndSeekTests` reproduces it (red on the package's libvlccore, green on
this one).

## Moving to a later 3.x

An October 2026 test of 3.0.24 (its first release on FFmpeg 8.1) measured 12.1 s
to the first picture with software H.264 decoding, so the update was held back.
In December 2026 it could not be reproduced with the 3.0.24 package: across
640x360 24fps and 1080p60 clips and 0 to 32 decode threads, the first picture
arrived within 1.9 s, the same as 3.0.23.1 on the same machine, on both VLC's
stock output and ours.

Before the next move, repeat that measurement (libvlc's "Decoder wait done"
debug message), run `EditorEndSeekTests` on the unpatched core to see whether the
patch is still needed, and port upstream's changes to the files under
`video-output-native/vendor/vlc`.

## Rebuilding

```sh
# MSYS2 MINGW64 shell
pacman -S mingw-w64-x86_64-gcc mingw-w64-x86_64-pkgconf make autoconf automake libtool tar xz patch
./build-libvlccore.sh
```

Then update `CoreSha256` in `NativeVideoOutput.cs` to the printed hash.

libvlccore is LGPL-2.1-or-later; the patches here and the public VLC 3.0.24
source are its corresponding source.
