[← Back to the README](../README.md)

# Releasing a mod

`cimworks release` takes a mod from source to its Paradox Mods page. It works with any C# mod made with the game's modding
toolchain, with nothing to add to the mod.

**Status:** builds and packages the toolchain's template mod and a full-size mod. The upload step has been tested with a
stand-in for the game's publisher; no real upload has gone through it yet.

## The three steps

Run these in the mod's folder or its repository. Until you [install `cimworks`](command-line.md), write
`dotnet run --project <path to>/src/Cimworks --` instead of `cimworks`.

**1. Start a version.** This sets `ModVersion` in `Properties/PublishConfiguration.xml` and drafts the change log. In a Git
repository, the draft lists the pull requests merged since the last release. Rewrite it for players and delete `DRAFT: `.

```powershell
cimworks release version 1.2.0
```

**2. Build it.** This checks the listing, runs the repository's test projects, makes a Release build and packages it in
`dist\<Mod>-<version>`. The game's `Mods` folder isn't touched. Copy the mod's folder there yourself to test it.

```powershell
cimworks release
```

**3. Upload it.** This shows what will go up and asks you to type the version. It uploads the build you tested. If the
source changed since, it builds again and says so.

```powershell
cimworks release publish
```

Add `--dry-run` to see everything except the upload. Run `cimworks help` for the other options.

## Signing in

The upload goes through the game's own `ModPublisher`, which uses the Paradox account you last signed in with in the game.
`cimworks` never asks for a password. If the publisher says you aren't signed in, start the game, sign in and quit.

## Your first upload

With `ModId` empty, the upload creates a new page, so you're asked to type `new 1.0.0` instead of just the version. The ID
of the new page is then saved in `PublishConfiguration.xml`. Keep it: without it, the next upload would create a second page.

## What it checks

| Stops the release | Why |
| --- | --- |
| A missing thumbnail | The publisher would use a stock picture without telling you |
| Missing or placeholder listing text, or a draft change log | Players would see it |
| A version that was already uploaded or tagged (only stops the upload) | Each release needs its own version |
| The game's own DLLs in the build | They aren't yours to distribute. Add `<Private>false</Private>` to the reference |
| A folder path from your computer inside a file | It can give away your Windows user name |
| The game running (only stops the upload) | The game and the publisher use the same sign-in files |

It also does these for you:

- Debug symbols (`.pdb`) stay out of the upload. They're in the `symbols` folder next to the build.
- Your folder paths are removed from the compiled DLLs and the Burst libraries.

Other things are only mentioned, such as uncommitted changes or a `GameVersion` that doesn't match your game.

## Git

Git is optional. In a repository you also get the change log draft, a note of which commit a build came from, and, after an
upload, an offer to commit the listing and tag the release (`v1.2.0`, or `MyMod-v1.2.0` if the repository has several mods).
`cimworks` never pushes or fetches.

## If the mod has a UI

A UI built during `dotnet build` is included. Otherwise, a UI made from the toolchain's template is built with
`npm run build`, if its `mod.json` has the same `id` as the mod's DLL. Run `npm ci` in its folder first.

## Not supported yet

- Mods without a C# project, such as UI-only mods and asset packs
- Changing only the page's text without a new version: use the toolchain's `UpdatePublishedConfiguration` profile
- Creating a GitHub release
