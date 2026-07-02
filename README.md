# hpm

The HCore Package Manager — install, list, remove, and pack HCore modules.

## Files

```
hpm/
├── HCore.Packages.Hpm.csproj   # Project — targets net10.0, refs Base only
├── Mod/                        # Module directory
│   ├── HpmImplement.cs         # IOneshotCommand impl (install/list/remove/pack)
│   └── ModDescriptor.cs        # IModuleDescriptor (name: HCore.Packages.Hpm.Mod)
├── manifest.json               # Declares 'hpm' command (oneshot)
├── mpd                         # HCore.Packages.Hpm.dll
└── README.md
```

## Build & Install

```bash
# 1. Clone alongside your hcore repo
git clone https://github.com/Ardumine/hpm.git
# Expected layout:
#   ardumine/hcore/   ← kernel
#   ardumine/hpm/     ← this module

# 2. Build (deploys to hcore/FS/packs/ via PostBuild)
dotnet build

# 3. (On fresh HCore boot, hpm must be pre-installed —
#    included in the base distribution tarball.)
```

## Commands

```
hpm install <path-to-hpk>    Extract a .hpk tar.gz into /packs/<name>/
hpm list                     List installed packages (reads /packs/*/manifest.json)
hpm remove <name>            Delete /packs/<name>/ recursively
hpm pack <project-directory> Build a package with dotnet publish, produce .hpk
```

## How It Works

`hpm` is a one-shot command — the shell spawns it as a child for each invocation:

1. `manifest.json` declares `hpm` as oneshot
2. Shell spawns `HCore.Packages.Hpm.Mod` as a child at `/proc/init/console/__cmd_hpm_<guid>`
3. `SetArguments(args)` receives the full argv
4. `Run()` dispatches to `install`/`list`/`remove`/`pack`
5. After `Run()` returns, the child is killed

Install uses `System.Formats.Tar` (in .NET 10 BCL) for `.hpk` extraction.
Pack shells out to `dotnet publish` via `Process.Start`.

See [PACKAGE_SYSTEM.md](https://github.com/Ardumine/hcore/blob/master/docs/packages/PACKAGE_SYSTEM.md).
