# XIV Instant Edit for Blender

The Blender side of [XIV Instant Edit](../README.md). The Dalamud plugin sends a model to Blender,
whether your character wears it, it's a file in a mod or it's one of the game's own, and
**Quick Export** writes your edit back into the Penumbra mod and redraws your character. Without the
plugin, the add-on still imports and exports MDL, FBX and glTF files.

![A sweater and jeans sent from the game, with the add-on's sidebar](../docs/images/blender/overview.png)

## Requirements

- Blender 4.5 or newer. Blender 4.5 LTS and 5.2 LTS are tested.
- To edit models from the game: the XIV Instant Edit Dalamud plugin, and Penumbra 1.7.1 or newer.
  Simple Export / Import works without them.

## Installation

The plugin's first-time setup, or **Settings > Editors** in the plugin, installs the add-on. Close
Blender while it does. To install it by hand:

1. In Blender, open **Edit > Preferences > Get Extensions**, then **Repositories > + > Add Remote
   Repository**.
2. Enter this URL and tick **Check for Updates on Startup**:

   `https://raw.githubusercontent.com/link-0402/XIV-Instant-Edit/main/Blender-Addon/blender_repo/index.json`
3. Find **XIV Instant Edit** in the list and click **Install**.

The plugin tells you when it needs a newer add-on (**Settings > Editors**). Blender's updater
sometimes misses an update, so check there before reporting a bug.

Everything is in the **IE - Instant Edit** tab of the 3D Viewport's sidebar (press **N**).

## Features

### Instant Edit

<img src="../docs/images/blender/export-targets.png" alt="The export target menu" width="400" align="right">

- Every model sent from the plugin is a **Context**: a collection that remembers the mod and file
  it came from. With several Contexts, the eye hides one and the radio button picks the one Quick
  Export writes back. The **⋮** button shows its source mod and paths.
- The export target: **In Place** (the imported file), another option of the mod, a new option or
  group, **Save as New Mod**, or **Create Mashup** when models from two or more mods are visible.
  A mashup is a new mod or group with the combined model and the materials and textures it needs.
  Exporting over the imported file asks first when the import had to leave out parts it couldn't read.
- Meshes reshaped for another race (a racially scaled import or **Apply Racial Scaling**) only go
  into a model of that race. For gear and accessories, the target list then offers
  **Save as c0801 Model** (the race they're shaped for). The plugin writes the model next to the
  imported file as `c0801e6000_top.mdl`, maps it beside the original in every option that uses the
  imported model, and turns on the race's EQDP model flag so that race loads it. For a game model,
  the first export creates its mod with that file.
- The panel lists anything that blocks or weakens the export, such as untriangulated meshes,
  vertices without bone weights or missing materials.
- **Quick Export** writes the model, sets up Penumbra, and redraws your character and its minions,
  mounts and summons. The gear next to it picks the meshes to export (all visible, all but one, or
  only the Context's collection) and can add a Penumbra attribute toggle group.
- Game files you edit go into a new mod the first time you export them.

<br clear="right">

### Mesh Groups

<img src="../docs/images/blender/mesh-groups-drag.gif" alt="Dragging a mesh part into an empty slot" width="400" align="right">

- One box per mesh group shows its parts, attributes, material and vertex count, and warns as it
  nears the 65,536-vertex limit. Below them are the triangle counts of the model and the selection.
- Click a part's name to select it (Shift-click adds or removes it). **+** adds an attribute, and
  clicking an attribute removes it. The material button sets the group's material path, with the
  materials of the model's other groups one click away.
- To reorder, click a part's or group's grip, move the pointer, and click again to drop it. The list
  shows the new order under the pointer. Parts whose material doesn't match their group turn red.
- **Untangle Mesh Groups** at the top moves parts with another material than their group to a new
  group, and gives parts that share a number their own, keeping each collection's parts together.
  It also closes gaps in the part numbers.
- Right-click a part's name for **Duplicate with Backfaces**, or for **Remove Hidden
  Vertices** on that part alone.
- New meshes join a group by name: `group.part Name`, for example `2.1 Collar`, as in Yet Another
  Addon. **Tools > Move Mesh IDs to Front** converts TexTools' `Collar 2.1` names.
- Prefer `Collar 2.1`? Tick **Options > Import > Mesh IDs at End**. Imported and renumbered meshes
  are then named that way, and the Tools button moves the IDs to the end instead. Blender's own
  Duplicate gives such a mesh another part number, since the number is at the end of the name.

<br clear="right">

### Pose, Simple Export / Import, Backups and Tools

<p>
<img src="../docs/images/blender/panels.png" alt="The Pose, Simple Export / Import, Backups and Tools panels" width="400">
</p>

- **Pose** shows an armature in one of its actions at the timeline's frame, or in its rest pose, to
  check clipping or paint weights in a pose. Animations sent from the plugin's **Animations** tab
  arrive as actions: recordings of your character's live pose (bone physics included) or a mod's
  animation file. The Timeline window's **Send motion to Blender** sends an animation to edit, and
  its **Motion from Blender** lists the actions Pose offers, shows the one picked and reads it back
  into the Timeline, which saves it into the animation.
- **Simple Export / Import** reads and writes MDL, FBX and glTF files without the plugin. Import
  also reads COLLADA (.dae) files. Blender 5 needs a COLLADA add-on for those.
- **Backups**: an MDL or FBX export always keeps a copy of a model before replacing it. The list
  imports or restores them. glTF exports aren't backed up.
- **Tools**:
  - **Remove Hidden Vertices** deletes what other meshes cover on the selected meshes, such as skin
    under a top. The cut follows the edge of the clothes and runs through the faces. A bare fold
    such as an armpit stays. The body's shape keys count as currently set. Its redo panel picks
    whether other visible meshes or only the mesh itself can cover it, and how far the skin
    reaches under the edge of the clothes.
  - **Apply Racial Scaling** reshapes the selected meshes for another race, like c0201 gear for a
    Miqo'te, as the game's racial deformer does, shape keys and normals included. It uses the
    deformer your character's collection loads, so the plugin must be running. The result exports
    as that race's model, like a scaled import. Applying another race replaces the scaling, and the
    model's own race takes it off.
  - **Combine Armatures**, **Move Mesh IDs to Front**, **Clear All Contexts**, and the cache and
    diagnostics folders.

### Also

- Imported models get the game's skeleton as their armature: the race's rest pose and bone
  hierarchy, with your skeleton mods and the hair, face, headgear or top skeleton the model uses.
  Bones point along the game bone's Y axis, as in TexTools FBX exports and devkits.
- **Send my character to Blender** (Quick Actions in the plugin) puts the character in one
  `XIV Instant Edit Character [name]` collection:
  - one armature with the character's whole skeleton, which every body model is bound to;
  - each model in its own collection, named after its mod, so it still exports on its own;
  - weapons on armatures of their own, hung from the bone that holds them.

  A pose or animation sent with it is an action on that armature. Sending the character again
  replaces the collection, and objects you added to it move to the scene.
- The character arrives as the game draws it:
  - Parts the game hides, such as a mod's other variants or skin under gear, come in hidden
    (`xiv_ie_game_hidden`) and still export with the rest of their model, so Quick Export keeps the
    model whole. Delete a part to leave it out.
  - The shape keys the game has on are turned on. Exports write the model without them, since the
    game turns them on itself.
  - Models made for another race, like the c0201 gear most female races wear, come in reshaped for
    the character's race (`xiv_racial_scaling`). Quick Export writes them only as that race's own
    model (**Save as c0801 Model**), not back into the file they came from.
- Exports give meshes the vertex data the game's own models have, without changing your meshes:
  - Hair gets UV2 copied from UV1 when it has none, and flow along its UVs when it has none.
  - Irises without vertex colors get the colors that mark each eye's side.
  - Parts joined into a mesh that lack its vertex colors, flow or hair UV2 take their neighbours'
    instead of what Blender fills in.
  - A part without UV2 in a mesh that has one gets the game's empty value.
- Optional material previews, built from the materials and textures the game uses for the model,
  with colorsets, masks, normal maps and transparency. They're for preview only: Quick Export
  doesn't write them, and editing them doesn't change anything in game.
- Hair weighted with [Magic Fit's](https://github.com/link-0402/MagicFit) **Hair Weights** carries
  the hair skeleton it was weighted to (`xiv_est_hair` and `xiv_est_race` on the mesh objects).
  - Quick Export sets that skeleton as the hair's EST entry (Penumbra's Extra Skeleton Parameters)
    in every option of the mod that uses the model, for the tag's race only. The export options
    show "Sets hair EST entry".
  - It warns when the parts disagree, the tag is another race's, or the model isn't hair.
  - Exporting the hair without a tag takes back only the entries Quick Export set, and restoring a
    Quick Export backup restores its EST entries too. Simple Export never changes EST.
- Sizes from Magic Fit: with Magic Fit installed, **Export Magic Fit Sizes** in the Quick Export
  options exports the model at every size picked under **Sizes** in Magic Fit's **Auto Resize** panel.
  - Magic Fit first resizes the clothing to each size, as shape keys it keeps for next time.
  - The devkit's body parts go out with each size's own weights (the Rue weights at Rue sizes).
    With a Magic Fit newer than 1.1.1, the model's copies of them (the skin under a top, a navel
    piercing) are exported as the devkit's parts at each size.
  - Each size becomes an option of one group (**New Group** or the group picked as the target),
    named after the size (`Medium Rue`), with the size the body shows turned on. Exporting again
    replaces those options' models.
  - Each model goes next to the imported one, named after it and the size. **Simple Export** writes
    a file per size.
  - The clothing's `shp_` keys keep the offsets they have at the size it was made for.
- SimpleHeels offsets: give a mesh part the attribute `heels_offset=0.15` with its **+** button, or
  turn on **Options > Export > Calculate Heels Offset**.
- Keyboard shortcuts for Quick Export and the rest pose toggle. They start without a key: set one in
  the Quick Export options, the Pose panel or the add-on preferences.

## Good to know

- Each model arrives in a collection named after its mod. Don't delete it until you've exported:
  that removes the Context. Hiding it hides the Context.
- Every export needs triangulated meshes (an active Triangulate modifier also works and is applied
  on export) and every vertex weighted to at least one bone. The export names the meshes to fix.
  Vertex groups that aren't bones are left out.
- Exports always use the rest pose. Meshes of one export may use different armatures; their bones
  are merged into one list.
- Blender listens for the plugin on local port 42424. While another program, such as a second
  Blender, holds it, Blender retries every few seconds. The port can be changed in the add-on
  preferences. The link icon in the **Instant Edit** header shows whether Blender is listening.
- The cache folder and its cleanup are set in the plugin's settings.

## Links

<img src="../docs/images/blender/links.png" alt="The links menu" width="400">

The globe at the right end of the **Instant Edit** header opens these pages:

- [Luci_xiv on XIV Mod Archive](https://www.xivmodarchive.com/user/124593)
- [XIV Instant Edit on GitHub](https://github.com/link-0402/XIV-Instant-Edit)
- [Discord](https://discord.gg/w5vzsPXsE7)
- [Ko-fi](https://ko-fi.com/luci_xiv)

## Credits and license

Made by Luci_xiv.

- The model import and export and the mesh tools are derived from
  [Yet Another Addon](https://github.com/Arrenval/Yet-Another-Addon) by Arrenval.
- `xivpy` is a subset of [XIVPy](https://github.com/Arrenval/XIVPy) by Arrenval; its own credits
  are in `xivpy/README.md`.
- Material previews follow how
  [xivModdingFramework](https://github.com/TexTools/xivModdingFramework) (TexTools) and
  [MeddleTools](https://github.com/PassiveModding/MeddleTools) read FFXIV materials and vertex
  data.

The add-on is licensed under the GNU General Public License version 3 or later. See `LICENSE`,
`xivpy/LICENSE` and `THIRD_PARTY_NOTICES.md`. It is an unofficial community tool, not affiliated
with or endorsed by Square Enix, Dalamud, Penumbra or the Blender Foundation.
