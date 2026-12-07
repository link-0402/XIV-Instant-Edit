# SaveFlattenedTGA.jsx

Overwrites the open `.tga` with a flattened, 32-bit (8bpc RGBA) copy, without asking for a path and
without flattening your document's layers.

A Photoshop Action can't do this: a recorded Save As step always saves to the path you had open while
recording. The script reads `activeDocument` when it runs, so it saves to the open document's own
file.

Works in Photoshop CC or newer (developed with Photoshop 2025). Photoshop Elements has no scripting
and can't run it.

## Install from Instant Edit

Setup and **Settings > Editors** find Photoshop. **Install save scripts** copies
`SaveFlattenedTGA.jsx` and `SaveFlattenedTGAVariant.jsx` into Photoshop's `Presets\Scripts` folder.
That folder is in Program Files, so Windows asks for administrator permission first. Restart
Photoshop afterwards; the scripts are under `File > Scripts`. When the installed copies differ from
the ones your Instant Edit version ships, setup offers **Update save scripts**.

## Run it once without installing

`File > Scripts > Browse...`, then pick `SaveFlattenedTGA.jsx`. It runs on the active document right
away.

## Install by hand

1. Copy `SaveFlattenedTGA.jsx` into Photoshop's Scripts folder:
   - Windows: `C:\Program Files\Adobe\Adobe Photoshop <version>\Presets\Scripts\`
   - macOS: `/Applications/Adobe Photoshop <version>/Presets/Scripts/`
2. Restart Photoshop. It's now under `File > Scripts > SaveFlattenedTGA`.
3. Optional: in `Edit > Keyboard Shortcuts...`, open App Menus, find the entry under
   `File > Scripts` and assign a shortcut, for example `Ctrl+Alt+S` / `Cmd+Opt+S`.

## Using it in an Action

An Action can bind the script to an F-key or run it with other steps.

1. In the Actions panel, make a new Action and start recording.
2. `File > Scripts > Browse...` and pick `SaveFlattenedTGA.jsx`, or `File > Scripts > SaveFlattenedTGA`
   if you installed it.
3. Stop recording.

The Action stores the script file's path, not its code. To share the `.atn`, send
`SaveFlattenedTGA.jsx` with it at the same relative location the Action was recorded with, or have
the other person install the script and record the step again.
