# XIV Instant Edit for Substance 3D Painter

A Python plugin for Adobe Substance 3D Painter (10.0.1 or newer). Instant Edit's On Screen list
sends a model and the exact textures your character uses to Painter, and this plugin's
**Send to game** button sends the painted textures back.

## Install

In Instant Edit's **Settings > Editors**, tick **Paint textures in Substance Painter** and press
**Install Painter plugin**. It copies this folder, with a `config.json` holding the ports, to
`Documents\Adobe\Adobe Substance 3D Painter\python\plugins\xiv_instant_edit`. The installed copy
always matches your Instant Edit build. When Settings offers **Update Painter plugin** (after an
Instant Edit update, or when the installed files differ from the build's), press it and restart
Painter.

To install it by hand, copy the `xiv_instant_edit` folder into that `plugins` folder.

Then enable the plugin once in Painter under **Python > xiv_instant_edit**; Painter remembers it.
The plugin adds an **XIV Instant Edit** panel and an **XIV** button to the plugins toolbar.

## Use

1. In game, press the paint roller on a model in Instant Edit's On Screen list, tick the textures to
   send back and press **Send to Painter**. Painter must have no other project open.
2. Painter creates the project: one texture set per material, sized for its textures, with the
   current textures as the bottom **XIV original** layer. Paint on layers above it, and keep that
   layer.
3. Press **Send to game** (panel or toolbar). The plugin exports every texture in FFXIV's channel
   layout and hands the files to Instant Edit, which applies the changed ones and redraws. The panel
   lists the result for each texture.
4. Save the project wherever you like. Reopening it later links it to Instant Edit again. Until the
   first save, Painter calls it "Untitled (Read only)"; saving works normally.

The plugin never exports on save and doesn't change Painter's own export dialog.

## What Painter shows

The project looks like your character does in game:

- It shows only what your character draws. Parts turned off by gear, customization or mod options
  stay out, and their texels keep what the texture has. The eye occlusion shading the game draws over the eyes
  stays out too.
- Transparency and back faces follow each material, through a shader instance of Painter's Adobe
  Standard Material per texture set: alpha blending for translucent materials (lashes, brows), alpha
  testing at the material's threshold for the others, and double-sided drawing where the game shows
  back faces. Brows, lashes and hair made of a front and a reversed back copy keep only one copy,
  drawn from both sides, so the two don't flicker against each other.
- Painter shows every texture set as a square, so non-square textures (like a 1024×2048 face) fill
  the top-left corner of a square set at their own proportions. Exports are
  cropped back to the texture's size.
- Colors the game doesn't take from a texture are filled in. Hair shaders (hair, brows, lashes) get
  your hair and highlight colors in base color, and gear colored by colorset gets the colorset colors its index
  texture picks. That base color is for preview only and isn't sent back: to change those
  materials, edit the channels that are (normal, mask, index).

Mirrored parts, such as left and right brows or teeth that share one area of the texture, overlap in
the 2D view. Switch it to a single channel to see the flat texture.

## Channels

Each FFXIV texture channel has one Painter channel:

| Shader | diffuse | normal | mask |
|---|---|---|---|
| gear (character, legacy, glass, …) | RGB base color, A user | RG normal, B opacity, A user | R specular level, G roughness (legacy: glossiness), B AO, A user |
| skin | RGB base color, A opacity | RG normal, B/A user | R specular level, G roughness, B scattering, A user |
| hair | RGB base color, A user | RG normal, B user, A opacity | R specular level, G roughness, B scattering, A AO |

User channels are labelled with their source, for example `normal.a`. Normals use OpenGL (Y+)
orientation, as FFXIV does. Channels the texture's format doesn't store (for example B/A of a BC5
normal map) are not added.

## Ports

The plugin listens on `127.0.0.1:42426` and calls Instant Edit on `42428`. Change both in Instant
Edit's Settings; an installed plugin's `config.json` follows.

## Tests

From the repository root:

```bash
python -m unittest discover Tools/SubstancePainter/tests
```
