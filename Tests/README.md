# Regression suite

Run from the repository root. Use Blender 4.5.0 or newer and .NET 10 with the
local Dalamud development assemblies installed. CI runs the Blender cases on
4.5.0 and 5.2.0; standalone Python tests do not require Blender.

```powershell
python Blender-Addon/testing/run_blender_suites.py
python Blender-Addon/testing/cache_regression.py
python Blender-Addon/testing/diagnostics_regression.py
python Blender-Addon/testing/server_diagnostics_regression.py
python Blender-Addon/testing/worker_regression.py
dotnet run --project Tests/ExportContextRegression -c Release -p:SkipDistributionPackage=true
dotnet run --project Tests/BlenderStatusRegression -c Release -p:SkipDistributionPackage=true
dotnet run --project Tests/AnimationRegression -c Release -p:SkipDistributionPackage=true
dotnet build Dalamud-Plugin/InstantEdit.csproj -c Release -p:SkipDistributionPackage=true
```

PowerShell users should check `$LASTEXITCODE` after each command.

The C# suites print `[PASS]` or `[FAIL]` for every check. A failed check doesn't
stop the suite, and a scenario that throws is reported with its stack trace
before the next one runs. Each suite ends with a summary of the failures and
exits non-zero if there was one, with its slowest scenarios. After `--`, `--only Name[,Name]`
runs the scenarios whose name holds one of these and `--list` names them. `--part 1/3`, `2/3` and `3/3`
split a long suite into three runs that can go at once (build it first, then `dotnet run --no-build`).
`HouseRuleScenarios` checks the plugin's source against the house rules.
`.github/workflows/csharp-regression.yml` runs
the three C# suites in Debug on Windows with Dalamud's downloaded assemblies. It
has no game install, so the physics checks against vanilla files are skipped.

`run_blender_suites.py` runs `bridge_regression`, `smoke_export`,
`correctness_regression`, `animation_regression`, `skeleton_regression`,
`character_regression`, `vertex_tools_regression`, `racial_scaling_regression`,
`sizes_regression`, or the suite names and script paths you pass, as
`blender --background --factory-startup --python-exit-code 1 --python <script>`.
Pass `--blender <path>` to test a Blender that is not on PATH. Each script gets
a new temporary Blender user profile. The fixtures call
`bpy.ops.wm.read_factory_settings`, which, with no extensions enabled, rewrites
`extensions/.cache/compat.dat` and deletes every wheel from `extensions/.local`.
In your own profile that removes libraries such as SciPy from the extensions
you have installed. `addon_session` therefore refuses to run unless all of
Blender's user directories are inside the `XIV_IE_TEST_PROFILE` directory.

To launch Blender directly, set `BLENDER_USER_RESOURCES` and
`XIV_IE_TEST_PROFILE` to the same new, empty directory and clear any other
`BLENDER_USER_*` variable. Keep `--python-exit-code 1` before `--python`;
without it a Python assertion can print a traceback while Blender exits
successfully.

The Blender fixtures register a test add-on with an isolated temporary cache,
point `APPDATA` into the same temporary directory so cache settings and
diagnostic reports stay out of the Dalamud plugin's configuration folder, stub
listener startup, and clean scene data after each run. HTTP contracts are
tested through explicit transport stubs. The bridge suite is in
`Blender-Addon/testing`, which packaging excludes. None of these commands
updates the distribution archives or extension repository index.

## Coverage organization

- `bridge_regression.py`: manifest status, model limits and zero flow values,
  isolated material previews, then the import/context/target-selection workflow.
  It checks the add-on's context field table against `TestSupport/context-protocol.json`,
  which `ExportContextRegression` and `BlenderStatusRegression` check the plugin's
  context and import payload against. The same file lists the fields of the export
  requests: `ExportContextRegression` checks the plugin's request types against it,
  this suite, `sizes_regression.py` and `smoke_export.py` what the add-on sends.
- `smoke_export.py`: UV seams, mesh IDs and naming, isolated Simple Import folder
  handling, Mesh Studio operations, combined rest rigs and visible mesh bindings,
  and actual MDL export/round-trip workflows (including newly weighted bones).
- `correctness_regression.py`: injected transparency and shape-key
  preparation failures; armature-combination validation and rollback; scheduled
  and active workers across file loads; durable
  revocation retries and stale-result rejection; vertex-group cleanup, export
  copies keeping their rig, bounding-box merging, import stream conversion,
  Quick Export backup clearing, failed-import cache release, and Simple Export
  format preservation.
- `animation_regression.py`: animations from the plugin. Take validation, the
  game-to-armature conversion (checked against the game's model-space pose through
  arbitrary rest orientations, a scaled and rotated armature object, reparented and
  missing bones, and Euler and axis-angle bones), resampling to the scene frame
  rate, target armature selection, rollback of a failed keying, and the
  `/animation` endpoint. Motion reads back on moved, turned and scaled armature
  objects, and a read without a name takes the active armature when there are two.
- `skeleton_regression.py`: the game skeleton sent with imports. Skeleton
  validation, rest matrices (the bind pose turned Z up, including bones pointing
  along -Y and bones below a bone scaled to nothing), the generated armature's
  bones and parents, model bones the skeleton lacks, placeholder bones without a
  skeleton, posing, exports of a posed armature, YAS groups kept as bones, combining
  generated armatures, animation takes keyed on it, the import bridge (validation,
  staging, the operator) and Import Model File asking the plugin.
- `vertex_tools_regression.py`: the Vertex Data tools checked in exported MDL
  streams (UV2, vertex colors and alpha, zero flow and its import round trip),
  the triangulation and bone-weight export checks, the Pose section's armature,
  actions and rest pose toggle, the shortcuts, the listener taking over a freed
  port, and that every sidebar icon exists.
- `sizes_regression.py`: exports at Magic Fit's sizes. Against a stand-in for
  Magic Fit's API: finding it by add-on name, the `/export/sizes` request, each
  exported model's shape, the targets that can't take sizes, Edit Mode, Simple
  Export's file per size, and a model's copy of a devkit part exported as the part
  (Magic Fit's API version 3). Weights a modifier switches between sizes are written
  as a fresh export has them. Then against Magic Fit itself, when `MAGIC_FIT_ROOT` (or
  a `Magic Fit` folder beside the repository) holds its repository; otherwise that
  part is skipped.
- `ExportContextRegression`: named session-store and variant-export scenarios,
  the option group of an export at Magic Fit's sizes and its request
  (`SizesExportScenarios.cs`), plus authorization, backups, resource bundling, migration, mod metadata, and
  collection activation (`CollectionActivationScenarios.cs`: enabling a new mod
  must not depend on the redraw step), and the window view models
  (`UiViewModelScenarios.cs`: kind filters, search, expansion keys, status feed,
  session grouping and the mod-view builder, all without ImGui), and which `.pap`
  files the browsers list as sendable character animations (`AnimationRowScenarios.cs`).
  `ToolSetupScenarios.cs` covers setup's tool detection and installers without
  touching the machine: Steam library lists, open commands, Painter's log (install
  and plugin folders), the add-on copies in Blender's extension folders and the
  Blender setup script's report, Magic Fit's package and Blender 5.2 gate, `kritarc` edits, and that the Blender setup script
  and the Photoshop, GIMP and Krita save scripts are embedded byte for byte. The
  real Blender install (`install_blender_addon.py`) is checked by hand against a
  throwaway profile: create the folder first and point `BLENDER_USER_RESOURCES`
  at it, since Blender falls back to your real preferences when that folder
  doesn't exist yet. The Mod Browser's scenarios are named by feature: `ModLibrary`,
  `ModBuild`, `ModEditing`, `ModResource`, `SimsImport`, `ModCheck`, `ModCleanUp` and
  `FreeSet` (modded items and the free set finder).
- `BlenderStatusRegression`: grouped connection states and bridge response,
  import handoff, diagnostic behavior, cache synchronization, and texture-session
  regressions in `TextureEditScenarios.cs`. Texture tests exercise the production
  validators, filesystem watcher, atomic replacement, and backup store with a
  simulated conversion/IPC backend; they do not test Penumbra's actual codecs.
  `PreviewScenarios.cs` covers the hover-preview cache policy (LRU, byte budget,
  invalidation, failure caching, disposal with loads in flight) and the CPU
  texture decoder, without a GPU. Animation sends cover Blender's keyed, queued
  and refused responses and the transport failure. `ModWriterScenarios.cs` runs
  the Mod Browser's writer, builder and folder watcher against temp mods.
- Standalone Python suites: cache ownership and cleanup, diagnostic sanitation
  and limits, import validation, asynchronous failure reporting, cache-job
  release after failed imports, rejection of browser-originated listener
  requests, malformed plugin replies surfacing as transport errors, and the
  revocation and recovery workers reporting back after unexpected failures.
- `AnimationRegression`: PAP/SKLB envelopes, complete pose-stack shape fixtures,
  component filtering, timeline/VFX dependencies, metadata scope, durable recovery,
  and PAP backup conflict protection, plus the binary take sent to Blender and the
  resampling of recordings, On Screen rows for detected animations, and action
  names for Mod Browser files. Native Havok and actual IPC acceptance are
  checked by hand in game. Also the
  game skeletons sent with imports: which skeleton files a model uses, EST tables
  and a collection's EST edits, the connect bone in skeleton file headers, merging
  partial skeletons, and the JSON the add-on reads.
  `PlaybackTraceFixture`: the Timeline playback trace, what it stores, calls from a job's thread, and its text read back.
  `PlaybackRulesFixture`: the Timeline playback rules' state, the loop that carries their orders out, and the recorded traces (`Fixtures/Traces3`) replayed through the loop. Set `IE_TRACE_COMPARE` to a folder of new recordings to compare them with `Fixtures/Traces3`.
  `ClippingFixture`: Fix clipping, with the spread of a measured body's points over its triangles, a partner's body at another size and moving, a palm deep in a body coming out on one side, the way out weighed over the contact, what an append, a still pose and Blender take of such a layer, a partner's link, look and pin on a corrected hand, and the clips layers saved before both gave, compared by hash.
  `PosingLibraryFixture`: a recovery record and a cached skeleton written before the posing solvers moved to APE (`Fixtures/Posing`) load and are written back the same, and pin refusals keep their texts.

## Test design

To check that the plugin's binary take and the add-on's reader still agree, write
the fixture take and parse it with `animation.parse_take` in Blender:

```powershell
dotnet run --project Tests/AnimationRegression -c Release -p:SkipDistributionPackage=true -- --write-sample-take "sample.take"
```

Likewise, `--write-sample-skeleton "skeleton.json"` writes the fixture skeleton as
an import request carries it, for `skeleton.parse_skeleton` and
`skeleton.create_armature` in Blender.

The automated suites check compilation, serialized contracts, validation,
state transitions, export/import results, authorization, path safety, backup
protection, and failure restoration. They leave UI wording, labels, tooltips, icons,
colours, layout and menu order alone: a check must fail because of a code mistake that
matters to the user, not because a text was reworded. Test the decision behind a text
(allowed or refused, which file, which row), against a code, a constant or `null`. A few
refusals have no code yet, so some checks still match their sentence; grep `Tests/` before
rewording one. Live FFXIV/Penumbra integration is checked by hand.
