# Third-Party Notices

This repository contains code and derived work from external projects.

## 1) fholger/RocksmithToTab

- Upstream: https://github.com/fholger/RocksmithToTab
- Detected upstream license: BSD-2-Clause
- Source of detection:
  - Repository API license field: `bsd-2-clause`
  - Upstream `LICENSE.md` contains BSD 2-Clause text

Portions of this repository are based on or derived from that project and remain subject to the BSD-2-Clause terms.

## 2) rscustom/rocksmith-custom-song-toolkit

- Upstream: https://github.com/rscustom/rocksmith-custom-song-toolkit
- Repository API license field: `null`
- No top-level `LICENSE`, `LICENSE.md`, or `COPYING` file was found at the upstream default branch at the time this notice was prepared.

Important:

- Some source files in `RocksmithToolkitLib/Toolkit/` originate from or are derived from this upstream project.
- If you redistribute this repository (source or binaries), you should verify permission and licensing status for those portions with the upstream rights holders.

## 3) hcs64/ww2ogg

- Upstream: https://github.com/hcs64/ww2ogg
- License: BSD-3-Clause
- Copyright (c) 2002, Xiph.org Foundation
- Copyright (c) 2009-2016, Adam Gashlin

`RocksmithToTabLib/Audio/WemToOggConverter.cs` is a C# port of the Wwise RIFF/RIFX Vorbis to Ogg Vorbis conversion logic from `ww2ogg`, and `RocksmithToTabLib/Resources/packed_codebooks*.bin` are the codebook tables distributed with `ww2ogg` under the BSD-3-Clause license.

## 4) NuGet Dependencies

This repository also uses third-party NuGet packages (for example `JonSkeet.MiscUtil`, `Newtonsoft.Json`, `zlib.net`, `Avalonia`, `CommandLineParser`).

When redistributing binaries, include third-party notices as required by each package license.
