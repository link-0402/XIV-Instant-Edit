![XIV Instant Edit](docs/images/banner.png)

# XIV Instant Edit

A Final Fantasy XIV Dalamud plugin that sends in-game models, textures, and animations directly to your editing software and writes changes back into Penumbra mods without manual importing or exporting. Model editing uses a Blender add-on and supports both Penumbra mods and vanilla game files.

Step-by-step guides are on the [wiki](https://github.com/link-0402/XIV-Instant-Edit/wiki).

## Installation

1. In FFXIV, run `/xlsettings`, open **Experimental**, and add this under **Custom Plugin Repositories**:
   ```
   https://raw.githubusercontent.com/link-0402/DalamudPlugins/main/repo.json
   ```
2. Save, open `/xlplugins`, and install **XIV Instant Edit**.
3. Open it with `/ie` to run first-time setup (cache folder, detected editors, and the Blender add-on).

To install the Blender add-on manually, add this remote repository under **Edit > Preferences > Get Extensions > Repositories** and enable **Check for Updates on Startup**:

```
https://raw.githubusercontent.com/link-0402/XIV-Instant-Edit/main/Blender-Addon/blender_repo/index.json
```

See [Installation and setup](https://github.com/link-0402/XIV-Instant-Edit/wiki/Installation-and-Setup) for supported editor versions and manual setup, and the add-on's [README](Blender-Addon/README.md) for its sidebar.

## Features

- **[Models in Blender](https://github.com/link-0402/XIV-Instant-Edit/wiki/Editing-a-Model-in-Blender)**: Send character, minion, mount, or summon models to Blender with a generated skeleton, then export edits back in place, into another mod option, a new mod, or a mashup.
- **[Textures](https://github.com/link-0402/XIV-Instant-Edit/wiki/Editing-Textures)**: Edit textures in Photoshop, GIMP, Krita, Paint.NET, or any TGA editor and save variants directly as Penumbra option groups.
- **[Substance Painter](https://github.com/link-0402/XIV-Instant-Edit/wiki/Painting-in-Substance-Painter)**: Paint directly on any model using its active textures and save edits back in one click, or send your full character with "Paint my skin" to make skin, tattoo, and makeup mods.
- **[Animations](https://github.com/link-0402/XIV-Instant-Edit/wiki/Editing-Animations)**: Capture your character's active animation or load emotes, idles, movement tracks, and expressions in the [Timeline](https://github.com/link-0402/XIV-Instant-Edit/wiki/Editing-the-Timeline) to edit length, sounds, lip sync, effects, props, and motion layers (time-ranged offsets, amplitude, and pose blending) with GPose preview. You can also send motions to [edit in Blender](https://github.com/link-0402/XIV-Instant-Edit/wiki/Animations-in-Blender) and bring them back.
- **[Body physics](https://github.com/link-0402/XIV-Instant-Edit/wiki/Body-Physics)** (Beta): Generate fitted physics for the chest and IVCS/YAS skeleton bones with a live character preview before saving.
- **[Game Files](https://github.com/link-0402/XIV-Instant-Edit/wiki/Game-Files)**: Browse vanilla game models to edit them or batch-export their files and skeletons.
- **[Mod Browser](https://github.com/link-0402/XIV-Instant-Edit/wiki/The-Mod-Browser)**: Inspect any Penumbra mod's options and assets, replace files via drag-and-drop, send them to editors, and run checks or cleanup with every change backed up.
- **[Build a mod](https://github.com/link-0402/XIV-Instant-Edit/wiki/Building-a-New-Mod)** (Beta): Import Sims 4 packages, Unity packages, or loose files, map their models and textures onto a target item, and build a new Penumbra mod.
- **Quick Actions**: Character-wide tools.
  - **[Fix skin seams](https://github.com/link-0402/XIV-Instant-Edit/wiki/Fixing-the-Neck-Seam)**: Automatically blend textures and materials between models and face parts (such as the neck or ears) to remove visible seams.
  - **Optimize character textures**: Compress uncompressed mod textures on load without visual quality loss (reducing VRAM use by 75%) and crop unused texture space and UVs on hair mods, with originals backed up to restore anytime.
  - **Fix [Simple Heels](https://github.com/Caraxi/SimpleHeels) offsets**: Measure how far shoes sink below the ground and write the offset into the model file as an attribute.
  - **Add body parts**: Add the piercings and pubes of your body mod to tops and bottoms that leave them out, with an optional on/off option in Penumbra.

## Requirements

- [XIVLauncher](https://goatcorp.github.io/) with Dalamud enabled
- [Penumbra](https://github.com/xivdev/Penumbra) 1.7.1.0 or newer
- [Blender](https://www.blender.org/) 4.5.0 or newer for model editing
- Optional: an image editor that saves 32-bit TGA files, and [Substance 3D Painter](https://www.adobe.com/products/substance3d/apps/painter.html) 10.0.1 or newer

## Credits and links

- Blender add-on: derived from [Yet Another Addon](https://github.com/Arrenval/Yet-Another-Addon) and [XIVPy](https://github.com/Arrenval/XIVPy) by Arrenval; see [its credits](Blender-Addon/README.md#credits-and-license).
- Animation tools: adapt code from [VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor) by 0ceal0t and read [LivePose](https://github.com/Caraxi/LivePose) files as Caraxi's plugin writes them; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- Motion editor Bones window and on-character bones: adapt [Brio](https://github.com/Etheirys/Brio) by Etheirys and contributors, including its posing artwork.

## Contributing

Bug reports and feature ideas are welcome. To contribute code, see [CONTRIBUTING.md](CONTRIBUTING.md) for setup, testing, and submission guidance.

## License

This is an unofficial community tool and is not affiliated with or endorsed by Square Enix, Dalamud, Penumbra, or Blender. The project is licensed under the [GNU GPL-3.0-or-later](LICENSE).
