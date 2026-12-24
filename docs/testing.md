[← Back to the README](../README.md)

# Testing a mod without the game

`cimworks test` builds your mod's tests and runs them, in 5 to 10 seconds for a small mod. There is no game to start and no
city to load: the tests run on the game's own code, in a process of their own.

```
> cimworks test
Building MyMod.Tests
Running MyMod.Tests
PASS TaxTests.EveryHouseholdPays
FAIL TaxTests.NobodyPaysTwice
     Assertion failure. Values are not equal.
     Expected: 80 == 90
       at MyMod.Tests.TaxTests.NobodyPaysTwice in MyMod.Tests\TaxTests.cs:34
     logged: [INFO]  Collected 10
     logged: [INFO]  Collected 20

1 passed, 1 failed
```

A test makes a world, puts entities in it, updates one of your systems and checks what came out. That covers your mod's own
logic, as long as it doesn't need the game's systems. [What these tests can't show](#what-these-tests-cant-show) is a long
list, so still play your mod before you release it.

- [Your first test](#your-first-test)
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

## Writing tests

- **A test is a method with `[Test]`.** It returns `void`, takes no parameters and isn't `async`. `Assert` has the checks. Both
  come from `Colossal.TestFramework`, which is [part of the game](#why-the-games-own-test-framework).
- **Every test starts fresh.** It runs in a new object of its class, and all worlds are disposed of afterwards. Only static
  fields and files keep what an earlier test left there.
- **Before and after.** Methods with `[TestPrepare]` run before each test of their class, those with `[TestCleanup]` after it.
- **`internal` members of your mod work in tests.** `cimworks test` builds the mod so that the tests can use them. Your editor
  doesn't know that and marks them as errors. If that bothers you, [there is a way around it](#internal-members-in-your-editor).
- **Files go to a temporary folder,** which is removed afterwards. The game's user data folder, its temporary folder, Documents
  and AppData all lead there. A path spelled out in your code, such as `C:\notes.txt`, is used as it is.
- **Use entities in place of prefabs.** Prefabs can't be created here, but an entity with the components that your system reads
  does the same.
- **`SystemAPI`, `IJobEntity` and `Entities.ForEach` work in the mod only.** The toolchain writes code for them, and it doesn't
  process the test project.

You can run tests while the game is open: nothing is copied to its `Mods` folder. Only if you build the test project yourself,
for example in your editor, the mod is built and installed as usual.

## Reading the results

`PASS` or `FAIL` for each test, and for a failure the file and line. The command returns 0 if every test passed and 1 if not,
for use in scripts. These lines can follow a test:

| Line | Meaning |
| --- | --- |
| `logged: …` | What your mod, or anything else, wrote to a log. A failed test shows the last 30 entries, a passed one only errors. `cimworks test --verbose` shows everything |
| `only the game can answer: …` | The test asked Unity's engine for something that isn't there without the game, such as the frame time or a random number, and got 0 or nothing. If the result depends on it, the test doesn't show what the game would do |
| `This is the game's own code. …` | The failure is inside the game, usually in one of its systems that can't start here. See below |

An exception that the game would only write to its log also fails the test. That happens in jobs, and in systems that a group
updates.

## What these tests can't show

| | Without the game |
| --- | --- |
| **The game's own systems** | Most can't start, and those that do have no city to work on. If your system asks for one in `OnCreate`, it can't start either, and the test fails there. `PrefabSystem`, `ResourceSystem`, `UpdateSystem` and the modification barriers start. `SimulationSystem`, `TimeSystem`, `ToolSystem`, `CitySystem`, `CityConfigurationSystem` and `NameSystem` don't. In all, 323 of 1,088 did, in version 1.7.0 |
| **The UI** | Systems with bindings (`UISystemBase`) can't start |
| **Saves** | Nothing is saved or loaded |
| **Burst** | All code runs as plain C#. Code that Burst can't compile goes unnoticed, and so does its speed |
| **Jobs that get in each other's way** | A job runs to its end as soon as it is scheduled, and alone. A forgotten dependency goes unnoticed |
| **Wrong indices** | As in the game, native arrays aren't checked. A wrong index can read nonsense without an error, or end the whole run. Then you see which test ran |
| **Unity's engine** | Time, random numbers from `UnityEngine.Random`, some of `Quaternion` and `Mathf`, physics, textures, input and game objects return 0 or nothing. `Unity.Mathematics` works |
| **Unmanaged systems** (`ISystem`) | Can't be created |
| **Your mod's `OnLoad`** | Isn't called. Settings, translations and Harmony patches aren't there |

If one of your systems can't start because of the game's systems, the logic may still be testable: move it to a system or a method
that only needs components.

## How it works

1. **It builds the tests and the mod** with the toolchain, into `obj\cimworks` in the tests' folder. Your normal builds aren't
   affected. Burst is left out, and the toolchain's post processor only runs if the mod has changed.
2. **It starts the game's Mono runtime,** the one from your installation, in a process of its own, with the game's DLLs. Unity's
   engine isn't C# and only runs as the game, so Cimworks stands in for its almost 9,000 functions. Fewer than 40 get a real
   answer: memory, jobs, facts about types, and folders. The others return 0 or nothing, and are counted.
3. **It registers the component types** of the game and your mod as the game does, and puts an empty `GameManager` in place,
   because every system of the game expects one. Then it runs the tests, one after the other.
4. **It removes the temporary folder,** also after a crash or Ctrl+C.

The game's code really runs, with real access to your files. That is why every folder it can ask for is in the temporary one.

### Why the game's own test framework

`[Test]` and `Assert` come from a DLL of the game that Colossal Order made for their own tests:

- There's nothing to download, and it always fits your version of the game.
- `Assert` knows the game's types. It compares native arrays, for example, and can check what was logged.
- The test project needs nothing from Cimworks. `cimworks test` finds tests by the attribute's name.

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
runtime: it finds and runs the tests. `src/Cimworks/build/Cimworks.Test.*` is what a test build does differently.

After a change, run `tests/test/run.sh` in Git Bash. It needs the toolchain, but not the game, and takes less than a minute. It
checks that the sample's tests pass, that failures and crashes are reported, and that nothing is left behind.
