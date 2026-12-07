# SaveFlattenedTGA.scm (GIMP)

The Script-Fu version of `Tools/Photoshop/SaveFlattenedTGA.jsx`. It overwrites the open `.tga` with a
flattened, 32-bit (8bpc RGBA) copy at the image's own path, and leaves your image's layers alone.

## How it works

GIMP can't export a flattened copy and leave the image as it is, so the script:

1. Duplicates the image (`gimp-image-duplicate`). The original stays open with all its layers.
2. Merges the duplicate's visible layers (`gimp-image-merge-visible-layers`). `gimp-image-flatten`
   would drop the alpha channel a 32-bit TGA needs.
3. Sets 8 bits per channel and makes sure the result has an alpha channel.
4. Exports over the image's own file, read with `gimp-image-get-filename`.
5. Deletes the duplicate.

## Install from Instant Edit

Setup and **Settings > Editors** find GIMP. **Install save scripts** copies `SaveFlattenedTGA.scm`
into the scripts folder of that GIMP version (`%APPDATA%\GIMP\<version>\scripts\`). Restart GIMP
afterwards.

## Install by hand

1. Copy `SaveFlattenedTGA.scm` into GIMP's scripts folder, named after GIMP's major and minor
   version:
   - Windows: `%APPDATA%\GIMP\3.0\scripts\` (GIMP 3.0), `%APPDATA%\GIMP\2.10\scripts\` (GIMP 2.10)
   - macOS/Linux: `~/.config/GIMP/3.0/scripts/`, `~/.config/GIMP/2.10/scripts/`
2. Restart GIMP (GIMP 2.10 can also use `Filters > Script-Fu > Refresh Scripts`).
3. It's now under `File > Export > Save Flattened TGA (In Place)`, next to
   `Save Flattened TGA As Variant...`.
4. Optional: search for "Save Flattened" in `Edit > Keyboard Shortcuts...` and assign a shortcut.

## Before first use

The script hasn't been run on a live GIMP install yet. Run it once on a spare copy of a texture,
from `Filters > Script-Fu > Console`. If it errors, the line most likely to need changing for your
GIMP version is the `PRECISION-U8-NON-LINEAR` constant on the `gimp-image-convert-precision` call.
The script's header comment explains how to find the right name in the Procedure Browser.

It works in GIMP 2.10 and 3. Where their scripting APIs differ, it checks which procedure exists
before calling it.
