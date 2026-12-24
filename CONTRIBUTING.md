# Contributing

Bug reports, feature requests and focused pull requests are welcome.

## Reporting issues

Use [GitHub Issues](https://github.com/link-0402/XIV-Instant-Edit/issues) and include:

- the XIV Instant Edit version;
- the Blender, FFXIV, Dalamud and Penumbra versions;
- steps to reproduce the problem;
- error messages or logs; and
- what you expected and what happened instead.

Remove personal paths, account information and other private data from logs before sharing them.

## Development setup

- Add-on development needs Blender 4.5.0 or newer. CI uses Blender 4.5.0 LTS and 5.2.0 LTS.
- Plugin development needs the .NET 10 SDK and a local Dalamud development install.
- The add-on source is in `Blender-Addon`, the Dalamud plugin source in `Dalamud-Plugin`.
- The plugin uses the `LinkUi` and `Ape` submodules. A fresh clone or worktree needs `git submodule update --init`, or clone with `git clone --recurse-submodules`.

## Tests and pull requests

For add-on changes, run the regression commands in
`.github/workflows/blender-extension-repository.yml`. For plugin changes, build the Release
configuration with `-p:SkipDistributionPackage=true` and run all three .NET regression projects under
`Tests` with the same property. [Test commands and coverage](Tests/README.md) has the full local
suite and why the Blender tests use a throwaway profile.

Run Blender tests through `Blender-Addon/testing/run_blender_suites.py`. It passes
`--factory-startup --python-exit-code 1` before `--python` so failures reach CI, and gives each
script a throwaway Blender user profile so the tests can't delete the wheels your installed
extensions use.

Keep pull requests focused, explain behavior changes, and update the README or third-party notices
when user-facing behavior or attribution changes. Release archives are never committed:
`scripts/prepare-release.ps1` builds them into the ignored `dist/` folder and updates the Blender
repository index, and they ship as GitHub release assets. See
[release packaging](docs/release-packaging.md).
