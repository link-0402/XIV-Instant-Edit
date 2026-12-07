# Save Flattened TGA (In Place) for Krita

The Krita version of the Photoshop and GIMP scripts in this repository. It exports the open document
as a flattened, 32-bit (8bpc RGBA) TGA over the file it was opened from, and leaves the document's
layers alone.

## How it works

1. `doc.clone()` duplicates the document in memory. The original stays open with all its layers.
2. `clone.flatten()` flattens the clone only.
3. Sets 8 bits per channel if the document has a higher depth.
4. `clone.exportImage(filename, InfoObject())` writes to the path read from `doc.fileName()`.
5. `clone.close()` discards the clone.

It works in Krita 5.x and 6.x. Krita 5 ships PyQt5 and Krita 6 PyQt6, and the plugin imports
whichever is there. It hasn't been run on a live Krita install yet, so try it on a spare copy of a
texture first.

## Install from Instant Edit

Setup and **Settings > Editors** find Krita. **Install save scripts** copies the plugin into the
`pykrita` folder of Krita's resource folder (the one set in Krita's settings, `%APPDATA%\krita` by
default) and enables it in `kritarc`, so it's active after the next Krita start without the Python
Plugin Manager.

## Run it once without installing

Open `Tools > Scripting > Scripter`, paste in `ScripterSaveFlattenedTGA.py` and click Run.

## Install by hand

1. Copy the contents of the `Plugin/` folder into Krita's `pykrita` resource folder, so you have:
   - `<resource folder>/pykrita/save_flattened_tga.desktop`
   - `<resource folder>/pykrita/save_flattened_tga/__init__.py`
   - `<resource folder>/pykrita/save_flattened_tga/save_flattened_tga.py`

   `Settings > Manage Resources > Open Resource Folder` in Krita shows where it is (on Windows
   usually `%APPDATA%\krita\pykrita\`).
2. Restart Krita.
3. Enable "Save Flattened TGA" in `Settings > Configure Krita > Python Plugin Manager` and restart
   Krita again.
4. It's now under `Tools > Scripts > Save Flattened TGA (In Place)`.
5. Optional: search for "Save Flattened TGA" in `Settings > Configure Shortcuts` and assign a key,
   for example `Ctrl+Alt+S`.
