[← Back to the README](../README.md)

# Testing a mod without the game

`cimworks test` builds your mod's tests and runs them, without starting the game. A test can work in one of two places:

- **A world of its own.** The test makes a few entities, updates one of your systems and checks what came out. That suits
  logic of your mod that doesn't need the game's systems.
- **A test city.** It has the game's own systems, and your mod as its `OnLoad` sets it up. You describe the city in a small
  file, or take one that you saved in the game. That shows whether your mod works together with the game.

```
> cimworks test
Building MyMod.Tests
Running MyMod.Tests
PASS CityTests.HarbourIsRicher
PASS TaxTests.EveryHouseholdPays
FAIL TaxTests.NobodyPaysTwice
     Assertion failure. Values are not equal.
     Expected: 80 == 90
       at MyMod.Tests.TaxTests.NobodyPaysTwice in MyMod.Tests\TaxTests.cs:34
     logged: [INFO]  Collected 10
     logged: [INFO]  Collected 20

2 passed, 1 failed
```

For a small mod, that takes about ten seconds, and only two or three if no test needs a city. Neither kind of test has a
screen, and there is more that [only the game can show](#what-these-tests-cant-show). So still play your mod before you
release it.

- [Your first test](#your-first-test)
- [Test cities](#test-cities)
- [Writing tests](#writing-tests)
- [Reading the results](#reading-the-results)
- [What these tests can't show](#what-these-tests-cant-show)
- [How it works](#how-it-works)

## Your first test

You need `cimworks` ([installing it](command-line.md#installing-it)), and a mod made with the game's modding toolchain. The mod
itself stays as it is: nothing about tests goes into its code or project.

Say your mod has a `TaxSystem` that takes 10 from every `Household` and adds it to `Collected`.

**1. Make a project for the tests** next to your mod's folder: `MyMod.Tests\MyMod.Tests.csproj`. Not inside the mod's folder,
or the mod's project would compile the tests too.

```xml
<Project Sdk="Microsoft.NET.Sdk">
	<!-- Says where the game's DLLs are. Without the toolchain's Mod.targets, this project isn't a mod and never gets installed. -->
	<Import Project="$([System.Environment]::GetEnvironmentVariable('CSII_TOOLPATH', 'EnvironmentVariableTarget.User'))\Mod.props" />

	<ItemGroup>
		<ProjectReference Include="..\MyMod\MyMod.csproj" />
	</ItemGroup>

	<ItemGroup>
		<Reference Include="Colossal.TestFramework"><Private>false</Private></Reference>
		<Reference Include="Colossal.Core"><Private>false</Private></Reference>
		<Reference Include="Game"><Private>false</Private></Reference>
		<Reference Include="Unity.Collections"><Private>false</Private></Reference>
		<Reference Include="Unity.Entities"><Private>false</Private></Reference>
		<Reference Include="Unity.Mathematics"><Private>false</Private></Reference>
		<Reference Include="UnityEngine.CoreModule"><Private>false</Private></Reference>
	</ItemGroup>
</Project>
```

**2. Write a test** in `MyMod.Tests\TaxTests.cs`:

```csharp
using Colossal.Assertions;
using Colossal.TestFramework;
using Unity.Entities;

namespace MyMod.Tests
{
    public class TaxTests
    {
        readonly World m_World = new World("Test");

        [Test]
        public void EveryHouseholdPays()
        {
            TaxSystem taxes = m_World.GetOrCreateSystemManaged<TaxSystem>();
            Entity household = m_World.EntityManager.CreateEntity(typeof(Household));
            m_World.EntityManager.SetComponentData(household, new Household { Money = 100 });

            taxes.Update();

            Assert.AreEqual(90, m_World.EntityManager.GetComponentData<Household>(household).Money);
            Assert.AreEqual(10, taxes.Collected);
        }
    }
}
```

**3. Run it** in the mod's folder, the tests' folder, or the one around both:

```powershell
cimworks test
```

The sample mod has tests to copy from, too: [`samples/HotReload.ToyMod.Tests`](../samples/HotReload.ToyMod.Tests).

## Test cities

> [!NOTE]
> Test cities are new. They run the game's own code, but their results haven't been compared with the running game yet. After
> an update of the game, they may need a newer version of Cimworks.

Say your mod also has a `WealthSystem`, which works out the average savings of the households in each district.

**1. Describe a city** in `MyMod.Tests\Cities\two-districts.json`:

```json
{
	"date": "2026-03",
	"money": 250000,
	"districts": [
		{ "name": "Old Town", "households": 300, "savings": [100, 4000], "happiness": 35 },
		{ "name": "Harbour", "households": 120, "savings": [5000, 90000], "happiness": [60, 90] }
	]
}
```

**2. Load it in a test:**

```csharp
using Cimworks;
using Colossal.Assertions;
using Colossal.TestFramework;

namespace MyMod.Tests
{
    public class CityTests
    {
        [Test]
        public void HarbourIsRicher()
        {
            TestCity city = TestCity.Load("two-districts");

            city.Run(16);

            WealthSystem wealth = city.System<WealthSystem>();
            Assert.IsTrue(wealth.AverageIn(city.District("Harbour")) > wealth.AverageIn(city.District("Old Town")));
        }
    }
}
```

`cimworks test` adds the class `TestCity` to your tests, so there is no reference to set. Your editor knows it, too, once you have
run `cimworks test` for the first time. This is what it can do:

| | |
| --- | --- |
| `TestCity.Load("name")` | The city from `Cities\name.json`, or a saved one from `Cities\name.cok` |
| `TestCity.Empty()` | A new city, where nobody lives yet |
| `city.Run(frames)` | Lets time pass: so many frames of the game, of which a second has 60. All systems run, yours and the game's |
| `city.SkipTo(year, month, hour)` | Moves the clock forward. Nothing happens in the time between. A month has 262,144 frames, so this is the way to the next one |
| `city.System<T>()` | One of your systems, or one of the game's |
| `city.District("name")` | The entity of a district |
| `city.SaveAndLoad()` | Saves the city and loads it into a new world with a new `OnLoad`, as if the game had been closed in between. Go on with the city that it returns |
| `city.World`, `city.EntityManager`, `city.Date` | For everything else |

### What a city file can say

All of it is optional:

| Key | Meaning | Without it |
| --- | --- | --- |
| `date` | Year and month, such as `"2026-03"` | June 2021 |
| `money` | What the city has | 1,000,000 |
| `districts` | Districts, and the households that live there | Nobody lives in the city |
| `save` | [A city that you saved in the game](#a-city-from-the-game) | A new city |
| `prefabs` | `"all"` for all of the game's prefabs, also buildings, vehicles and roads. A saved city always has them | Only what the people need, which loads faster: settings, zones, companies, policies and the like |

And for each district:

| Key | Meaning | Without it |
| --- | --- | --- |
| `name` | Its name. Two entries with the same name are two kinds of households in one district | The households don't live in a district |
| `households` | How many | 0 |
| `people` | People in a household | 2.5 on average |
| `savings` | The money of a household | 5,000 |
| `happiness` | From 0 to 100 | 60 |
| `ages` | Shares of `child`, `teen`, `adult` and `elderly` | 20, 10, 55 and 15 |
| `education` | Shares of `uneducated`, `poorly`, `educated`, `well` and `highly` among adults and elderly people | 20, 30, 30, 15 and 5 |

- `people`, `savings` and `happiness` are one number for all, or a list from the lowest to the highest. `[100, 500, 9000]`
  means that half of the households have 100 to 500, and the other half 500 to 9,000.
- Shares don't have to add up to 100, and whoever isn't named isn't there: `{ "adult": 3, "child": 1 }` is a city of adults
  and children.
- An unknown key is an error. Otherwise, a typo would quietly give you another city.
- The same file gives the same city in every run, down to the last citizen.

### A city from the game

`{ "save": "My city" }` loads the city that you saved under this name. In the same file, `date` and `money` replace the
city's own, and `districts` are added to it.

- **Your saves are only read.** The file is looked for next to the JSON first, then in the game's `Saves` folder.
- **Without the save, the test is skipped,** not failed. So others can run your tests, too. To give them the city, put a copy
  of its `.cok` file into `Cities`. Know what you share: the file also names your city and the mods you had on.
- **A small city is enough.** One with 5,000 people loaded in 12 seconds and took 1.1 GB of memory, one with 96,000 people 17 seconds
  and 2.5 GB. With 470,000 people, it was 26 seconds, 3.8 GB, and more than half a second for each frame.

### How a test city differs

- **Your mod is alone.** Other mods don't run. Buildings from DLCs, region packs and other mods are missing, also in a saved
  city.
- **The land is flat and dry** everywhere, also in a saved city, and has no natural resources.
- **People in a described city have a home and nothing else:** no jobs, shops, power or water. The game's own simulation runs,
  so with time they get unhappy and leave, and the city gets money for its milestones. Check exact numbers right after
  loading, and changes after `Run`.

## Writing tests

- **A test is a method with `[Test]`.** It returns `void`, takes no parameters and isn't `async`. `Assert` has the checks. Both
  come from `Colossal.TestFramework`, which is [part of the game](#why-the-games-own-test-framework).
- **Every test starts fresh.** It runs in a new object of its class, and all worlds are disposed of afterwards. Only static
  fields and files keep what an earlier test left there. A test has one city at a time: the next one takes its place.
- **Before and after.** Methods with `[TestPrepare]` run before each test of their class, those with `[TestCleanup]` after it.
- **`internal` members of your mod work in tests.** `cimworks test` builds the mod so that the tests can use them. Your editor
  doesn't know that and marks them as errors. If that bothers you, [there is a way around it](#internal-members-in-your-editor).
- **Files go to a temporary folder,** which is removed afterwards. The game's user data folder, its temporary folder, Documents
  and AppData all lead there. A path spelled out in your code, such as `C:\notes.txt`, is used as it is.
- **Use entities in place of prefabs.** A world of its own has no prefabs, but an entity with the components that your system
  reads does the same. A test city has the game's own.
- **`SystemAPI`, `IJobEntity` and `Entities.ForEach` work in the mod only.** The toolchain writes code for them, and it doesn't
  process the test project.

You can run tests while the game is open: nothing is copied to its `Mods` folder. Only if you build the test project yourself,
for example in your editor, the mod is built and installed as usual.

## Reading the results

`PASS`, `FAIL` or `SKIP` for each test, and for a failure the file and line. For use in scripts, the command returns 0 if every
test passed or was skipped, and otherwise 1. These lines can follow a test:

| Line | Meaning |
| --- | --- |
| `logged: …` | What your mod or the test wrote to a log. A failed test shows the last 30 entries, a passed one only errors |
| `logged by the game: …` | An error in the game's own code, while a test city was running. It doesn't fail the test, but your mod may be the reason |
| `only the game can answer: …` | Your mod or the test asked Unity's engine for something that isn't there without the game, such as `Quaternion.Euler` or a texture, and got 0 or nothing. If the result depends on it, the test doesn't show what the game would do |
| `This is the game's own code. …` | The failure is inside the game, usually because something is missing that only the running game has |

An exception in a job or a system fails the test, too, although the game would only log it and go on. One that your mod
catches and logs itself doesn't.

If your mod uses memory that isn't its own, such as an array that was disposed of, the run ends there and the tests after it
don't run. You see the test and the line.

Three options show less or more:

| Option | What it does |
| --- | --- |
| `--only Tax` | Runs only the tests with `Tax` in their class or name |
| `--verbose` | Shows everything that your mod and the tests logged, and for a failure all calls that led there |
| `--game-log` | The same, with everything that the game's own code logged in a test city |

## What these tests can't show

| | In a world of its own | In a test city |
| --- | --- | --- |
| **The game's own systems** | Most can't start. If your system asks for one in `OnCreate`, it can't start either, and the test fails there. `PrefabSystem`, `ResourceSystem`, `UpdateSystem` and the modification barriers start. `SimulationSystem`, `TimeSystem`, `ToolSystem`, `CitySystem` and `NameSystem` don't. In all, 323 of 1,088 did, in version 1.7.0 | All but 24 can start. Those 24 draw, play sounds, belong to the editor or the photo mode, or keep the land and the water on the graphics card. Your systems find an empty stand-in for them. The game's systems for the UI, sound and drawing are there, but nothing updates them |
| **Your mod's `OnLoad`** | Isn't called. Settings, translations and Harmony patches aren't there | Runs as in the game. Settings have their defaults |
| **The UI** | Systems with bindings (`UISystemBase`) can't start | Yours run, but there is no page that shows their values, and nobody who clicks |
| **Saves** | Nothing is saved or loaded | `SaveAndLoad` and saved cities go through the game's own code |
| **Time** | Unity's clock stands still | Each frame takes a sixtieth of a second, however long your PC needs for it |

And in both:

| | Without the game |
| --- | --- |
| **Burst** | Your code runs as plain C#. Code that Burst can't compile goes unnoticed, and so does its speed |
| **Jobs that get in each other's way** | A job runs to its end as soon as it is scheduled, and alone. A forgotten dependency goes unnoticed |
| **Some wrong indices** | As in the game, native arrays aren't checked. An index past the end of an array ends the run, but one that is only a few bytes past it can go unnoticed, and so can one below 0 |
| **Unity's engine** | Physics, textures, input, game objects, and some of `Quaternion` and `Mathf` return 0 or nothing. `Unity.Mathematics` works. `UnityEngine.Random` gives the same numbers in every run |
| **Unmanaged systems** (`ISystem`) | Can't be created |

If one of your systems can't start in a world of its own, test it in a city, or move its logic to a system or a method that only
needs components.

## How it works

1. **It builds the tests and the mod** with the toolchain, into `obj\cimworks` in the tests' folder. Your normal builds aren't
   affected. Burst is left out, and the toolchain's post processor only runs if the mod has changed.
2. **It starts the game's Mono runtime,** the one from your installation, in a process of its own, with the game's DLLs. Unity's
   engine isn't C# and only runs as the game, so Cimworks stands in for its almost 9,000 functions. Fewer than 80 get a real
   answer: memory, jobs, facts about types, folders, time, random numbers, some arithmetic, reading files, and objects that only
   hold data. The others return 0 or nothing, and are counted.
3. **It registers the component types** of the game and your mod as the game does, and puts an empty `GameManager` in place,
   because every system of the game expects one. Then it runs the tests, one after the other.
4. **It removes the temporary folder,** also after a crash or Ctrl+C.

The game's code really runs, with real access to your files. That is why every folder it can ask for is in the temporary one.

### How a test city is made

1. **The prefabs** come from the game's own files, which Cimworks reads without Unity.
2. **The world** gets the game's systems, in the game's own order. Which of them can't start is found by trying them once in each
   run. An empty object of the same type takes their place, so that other systems can still ask for them.
3. **Your mod's `OnLoad` runs,** with a `GameManager` that has settings, key bindings and a UI without a page.
4. **The game's own code loads the city,** a saved one or a new one. Right after that, before any system looks at it, Cimworks
   adds the people from the city file. To the game and to your mod, they were loaded with the city.
5. **`Run` goes through a frame as the game does,** phase by phase. It leaves out the game's systems for drawing, sound and the UI.

The game comes with its jobs compiled to machine code, and that is what runs in a test city. Your mod's jobs run as C#, so that a
mistake in one has a line number.

### Why the game's own test framework

`[Test]` and `Assert` come from a DLL of the game that Colossal Order made for their own tests:

- There's nothing to download, and it always fits your version of the game.
- `Assert` knows the game's types. It compares native arrays, for example, and can check what was logged.
- Your test project doesn't mention Cimworks. `cimworks test` finds tests by the attribute's name, and brings `TestCity` along.

xUnit or NUnit would need packages, and a runner of their own inside the game's runtime.

### Internal members in your editor

`cimworks test` lets the tests use the mod's `internal` members, but your editor builds the mod without that. To tell it, put
this `Directory.Build.targets` in the folder around both projects:

```xml
<Project>
	<ItemGroup Condition="'$(MSBuildProjectName)' == 'MyMod'">
		<InternalsVisibleTo Include="MyMod.Tests" />
	</ItemGroup>
</Project>
```

### Working on cimworks test

`src/Cimworks/Test` has the command and the stand-ins for Unity's engine. `src/Cimworks.TestRunner` runs inside the game's
runtime: it finds and runs the tests. `src/Cimworks.TestCity` has the test cities, and is the only one of them that is built
against the game. `src/Cimworks/build/Cimworks.Test.*` is what a test build does differently.

After a change, run `tests/test/run.sh` in Git Bash. It needs the toolchain, but not the game, and takes less than a minute. It
checks that the sample's tests pass, that failures and crashes are reported, that test cities are what their files say, and that
nothing is left behind. If you have saved cities of up to 100 MB, it also loads the smallest of them. That takes 1 to 2 GB of
memory, and only reads the file.
