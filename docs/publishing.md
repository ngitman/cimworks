[← Back to Contributing](../CONTRIBUTING.md)

# Publishing Cimworks

For the maintainer: how a new version gets to [nuget.org](https://www.nuget.org), where people install `cimworks` from. The hot
reload loader and the test cities in the package are compiled against the game, so the package can only be made on a PC that has
the game.

**Status:** nothing has been uploaded yet. Until then, everybody [builds it from source](command-line.md#installing-it).

## A new version

Publish one when there is something new, and after a game update: the loader is made for one version of the game, and
`cimworks dev` says so to everybody whose game is another one.

1. **Raise the number:** `<Version>` in `src/Cimworks/Cimworks.csproj`. Merge that to `main`. An uploaded version can't be changed
   or deleted, only hidden, so every upload needs a new number.
2. **After a game update,** check in the game that hot reload still works, with the [sample](../README.md#quick-start), and run
   `tests/test/run.sh` for `cimworks test`.
3. **Make the package** from an up-to-date `main`, in Git Bash and with the game closed:

   ```bash
   src/Cimworks/pack.sh
   ```

   It builds the last commit from scratch. Then it checks that everything is in the package, but nothing of the game and no
   folder names of your PC. In the end it installs the package into a temporary folder and tries it there, without starting the
   game. All of that takes about a minute, and the result is `bin/Cimworks.<version>.nupkg`.
4. **Upload it:** sign in at [nuget.org](https://www.nuget.org), choose **Upload**, pick the file, look at the preview, and
   choose **Submit**.
5. **Wait for the email.** NuGet checks the package first, usually in less than 15 minutes. Then try what everybody else will do:

   ```powershell
   dotnet tool update --global Cimworks
   cimworks --version
   ```

6. **Tag the commit** with that number, so that the source of every version can be found:

   ```powershell
   git tag v0.3.0
   git push origin v0.3.0
   ```

## Before the first upload

- You need an account at nuget.org, which you create with a Microsoft account. The name you choose there is public. Uploading in
  the browser needs no API key.
- The author that the package shows is `<Authors>` in the project file.
- If somebody else has the name `Cimworks` by then, the upload says so. Another `<PackageId>` solves that, and the command can
  still be `cimworks`. The new name then also has to go into the install commands, in the docs and in `nuget-readme.md`.

## After the first upload

**Only then is this true, so it isn't in the README yet:** the install becomes one line. Put these two texts in place, and delete
this section and the status at the top.

[README](../README.md#quick-start), steps 1 and 2:

````markdown
1. **Install the `cimworks` command**, in a terminal that you opened after installing those:

   ```powershell
   dotnet tool install --global Cimworks
   ```

2. **Start it in your mod's folder**, with the game closed:

   ```powershell
   cimworks dev
   ```

   It builds the mod, puts it and the hot reload loader into the game's `Mods` folder, and starts the game through Steam.

   No mod yet? Take the sample:

   ```powershell
   git clone https://github.com/ngitman/cimworks.git
   cd cimworks/samples/HotReload.ToyMod
   cimworks dev
   ```
````

[The cimworks command](command-line.md#installing-it), "Installing it". What is there now moves under "Building it yourself":

````markdown
## Installing it

You need the game's modding toolchain (in the game: Options > Modding) and the
[.NET SDK](https://dotnet.microsoft.com/download) 8 or later. In a terminal that you opened after installing them:

```powershell
dotnet tool install --global Cimworks
```

`cimworks` then works in any folder. `cimworks --version` says which version you have, and which version of the game its hot
reload loader was made for.

To update it, run `dotnet tool update --global Cimworks`. The next `cimworks dev` also updates the loader in the game's `Mods`
folder. To remove it, run `dotnet tool uninstall --global Cimworks`, and delete `HotReloadLoader` from `Mods`.

### Building it yourself
````
