// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;

namespace Cimworks.TestRunner
{
    /// <summary>The process around this runtime: src/Cimworks/Test/TestHost.cs. It prints the results.</summary>
    static class Host
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void Started(string test);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void Finished(string? failure);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void Skipped(string why);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void Logged(string text, bool isError, bool isGames);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern Exception? TakeJobException();
    }

    static class Runner
    {
        const BindingFlags kAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        static readonly ConcurrentQueue<Exception> s_LoggedExceptions = new ConcurrentQueue<Exception>();
        static string s_ShownFrom = "";
        static bool s_ShowsAllCalls;
        static string s_Managed = "";
        static Action s_DisposeWorlds = null!;

        /// <summary>From src/Cimworks.TestCity, which is only there if the tests use it.</summary>
        static Func<bool> s_IsInCity = () => false;
        static Action s_EndCity = () => { };

        /// <param name="testDll">The tests. The mod's DLL is next to it.</param>
        /// <param name="gameDlls">The game's DLLs with component types, separated by "|".</param>
        /// <param name="shownFrom">Files in this folder are shown with a relative path.</param>
        /// <param name="only">Leave out the tests without this text in their name.</param>
        /// <param name="verbose">Empty, or a problem comes with every call that led to it.</param>
        static void Run(string testDll, string gameDlls, string shownFrom, string only, string verbose)
        {
            s_ShownFrom = shownFrom.TrimEnd('\\') + "\\";
            s_ShowsAllCalls = verbose != "";
            Dictionary<string, Assembly> game = gameDlls.Split('|').Select(Assembly.LoadFrom).ToDictionary(a => a.GetName().Name);
            s_Managed = Path.GetDirectoryName(game["Game"].Location);
            ListenToLog(Assembly.Load("Colossal.Logging"));

            // The same order as in the game: ECS first learns the game's own types, then those of each mod.
            Type types = game["Unity.Entities"].GetType("Unity.Entities.TypeManager", throwOnError: true);
            types.GetMethod("Initialize", kAny, null, Type.EmptyTypes, null).Invoke(null, null);
            var addTypes = (Action<Assembly>)types.GetMethod("InitializeAdditionalTypes", kAny, null, new[] { typeof(Assembly) }, null)
                .CreateDelegate(typeof(Action<Assembly>));
            List<Assembly> loaded = LoadWithReferences(testDll);
            loaded.ForEach(KeepInStackTraces);
            foreach (Assembly assembly in loaded.Where(a => a.GetReferencedAssemblies().Any(r => r.Name == "Unity.Entities")))
                addTypes(assembly);

            s_DisposeWorlds = (Action)game["Unity.Entities"].GetType("Unity.Entities.World", throwOnError: true)
                .GetMethod("DisposeAllWorlds", kAny).CreateDelegate(typeof(Action));
            AddGameManager(game["Game"].GetType("Game.SceneFlow.GameManager", throwOnError: true));
            if (loaded.FirstOrDefault(a => a.GetName().Name == "Cimworks.TestCity")?.GetType("Cimworks.TestCity", throwOnError: true) is { } city)
            {
                s_IsInCity = (Func<bool>)city.GetMethod("IsInUse", kAny).CreateDelegate(typeof(Func<bool>));
                s_EndCity = (Action)city.GetMethod("End", kAny).CreateDelegate(typeof(Action));
            }

            foreach (Type type in loaded.Last().GetTypes().Where(t => !t.ContainsGenericParameters && (!t.IsAbstract || t.IsSealed)))
                foreach (MethodInfo test in type.GetMethods(kAny).Where(m => Has(m, "TestAttribute")))
                {
                    string name = $"{type.Name}.{test.Name}";
                    if (name.IndexOf(only, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    Host.Started(name);
                    string? failure = Try(type, test, out string? missing);
                    if (missing == null)
                        Host.Finished(failure);
                    else
                        Host.Skipped(missing);
                }
        }

        /// <summary>Everything that is logged goes through the game's UnityLogger: Debug.Log as well as a mod's own logger.</summary>
        static void ListenToLog(Assembly logging)
        {
            TextWriter console = Console.Out;
            Console.SetOut(TextWriter.Null); // it announces the folder of its files
            RuntimeHelpers.RunClassConstructor(logging.GetType("Colossal.Logging.LogManager", throwOnError: true).TypeHandle);
            Console.SetOut(console);

            var error = (IComparable)Field(logging.GetType("Colossal.Logging.Level", throwOnError: true), "Error").GetValue(null);
            Type logger = logging.GetType("Colossal.Logging.UnityLogger", throwOnError: true);
            Listen("OnMessage", (Action<object?, object, string, Exception?, object?>)((log, level, message, exception, context) =>
            {
                StackFrame[] callers = new StackTrace().GetFrames();
                // The game catches what a system throws in one of its phases, and goes on.
                bool isCaught = exception != null && !IsGames(Frames(exception)) && callers.Select(AssemblyOf)
                    .First(a => a != null && a != typeof(Runner).Assembly && a != logging && a != typeof(object).Assembly) is { } caller && IsFromGame(caller);
                if (isCaught)
                    s_LoggedExceptions.Enqueue(exception!);
                // A logger puts the level in front, Debug.Log doesn't.
                Host.Logged((log == null ? $"[{level}] {message}" : message) + (exception == null || isCaught ? "" : "\n" + Describe(exception)),
                    error.CompareTo(level) <= 0, IsGames(exception == null || isCaught ? callers : Frames(exception)));
            }));
            Listen("OnException", (Action<Exception, object?>)((exception, context) => s_LoggedExceptions.Enqueue(exception)));

            void Listen(string name, Delegate handler)
            {
                EventInfo e = logger.GetEvent(name);
                e.AddEventHandler(null, Delegate.CreateDelegate(e.EventHandlerType, handler.Target, handler.Method));
            }
        }

        /// <summary>
        /// Every system of the game expects a GameManager and subscribes to its events. This one is empty: no
        /// constructor ran, and whatever a system asks it for is null.
        /// </summary>
        static void AddGameManager(Type type)
        {
            object manager = FormatterServices.GetUninitializedObject(type);
            // Unity calls an object null when it has no engine object behind it. In the game this one always has.
            IntPtr engineObject = Marshal.AllocHGlobal(1024);
            Marshal.Copy(new byte[1024], 0, engineObject, 1024);
            Field(type, "m_CachedPtr").SetValue(manager, engineObject);
            Field(type, "<instance>k__BackingField").SetValue(null, manager);
        }

        /// <summary>The method that runs a kind of job, in the way that Unity's Burst compiler writes it.</summary>
        static string Signature(Delegate execute) =>
            $"{execute.Method.DeclaringType.AssemblyQualifiedName}::{execute.Method.Name}({string.Join("|", execute.Method.GetParameters().Select(p => p.ParameterType.AssemblyQualifiedName))})";

        /// <summary>ScriptableObject.CreateInstance: the engine makes the object and calls these two by name.</summary>
        static object NewScriptableObject(Type type)
        {
            object made = Activator.CreateInstance(type, nonPublic: true);
            foreach (string name in new[] { "Awake", "OnEnable" })
                for (Type? t = type; t != null; t = t.BaseType)
                    if (t.GetMethod(name, kAny | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null) is { } method)
                    {
                        try
                        {
                            method.Invoke(made, null);
                        }
                        catch (TargetInvocationException e)
                        {
                            s_LoggedExceptions.Enqueue(e.InnerException);
                        }
                        break;
                    }
            return made;
        }

        static string ToJson(object value, bool pretty) => UnityJson.Write(value, pretty);
        static object FromJson(string json, object? target, Type type) => UnityJson.Read(json, target, type);

        static FieldInfo Field(Type type, string name)
        {
            for (Type? t = type; t != null; t = t.BaseType)
                if (t.GetField(name, kAny) is { } field)
                    return field;
            throw new MissingFieldException(type.FullName, name);
        }

        /// <summary>A DLL after those in its folder that it uses: its libraries, the mod, the tests.</summary>
        static List<Assembly> LoadWithReferences(string dll)
        {
            var loaded = new List<Assembly>();
            var seen = new HashSet<string>(AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name), StringComparer.OrdinalIgnoreCase);
            Load(dll);
            return loaded;

            void Load(string file)
            {
                // What comes with the game is the game's, also if a copy of it is next to the tests.
                if (!seen.Add(Path.GetFileNameWithoutExtension(file)) || !File.Exists(file) || File.Exists(Path.Combine(s_Managed, Path.GetFileName(file))))
                    return;
                Assembly assembly = Assembly.LoadFrom(file);
                foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
                    Load(Path.Combine(Path.GetDirectoryName(dll), reference.Name + ".dll"));
                loaded.Add(assembly);
            }
        }

        /// <summary>
        /// Mono puts a short method, such as a job's, into the one that calls it. The game's code is a lot faster that way,
        /// but a stack trace no longer has the line. So the methods of the mod and the tests ask not to be inlined.
        /// </summary>
        static void KeepInStackTraces(Assembly assembly)
        {
            const int kFlags = 2; // where Mono has them in its MonoMethod
            foreach (Type type in assembly.GetTypes())
                foreach (MethodBase method in type.GetMethods(kAny | BindingFlags.DeclaredOnly).Concat<MethodBase>(type.GetConstructors(kAny)))
                {
                    IntPtr place = method.MethodHandle.Value + kFlags;
                    var flags = (short)method.GetMethodImplementationFlags();
                    if (Marshal.ReadInt16(place) == flags)
                        Marshal.WriteInt16(place, (short)(flags | (short)MethodImplAttributes.NoInlining));
                }
        }

        static bool Has(MethodInfo method, string attribute) => method.GetCustomAttributesData().Any(a => a.AttributeType.Name == attribute);

        /// <summary>Runs one test, in an object and with worlds of its own.</summary>
        /// <param name="type">The class with the test.</param>
        /// <param name="test">The test.</param>
        /// <param name="missing">What the test needs that isn't on this PC, or null.</param>
        /// <returns>What went wrong, or null.</returns>
        static string? Try(Type type, MethodInfo test, out string? missing)
        {
            var problems = new List<Exception>();
            object? target = null;

            void Call(MethodInfo method)
            {
                var action = (Action?)Delegate.CreateDelegate(typeof(Action), method.IsStatic ? null : target, method, throwOnBindFailure: false);
                if (action == null || method.IsDefined(typeof(AsyncStateMachineAttribute), false))
                    throw new InvalidOperationException($"{method.Name} has to be a method that returns void, has no parameters and isn't async.");
                action();
            }

            void Catch(Action action)
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    problems.Add(e);
                }
            }

            Catch(() =>
            {
                if (!type.IsAbstract)
                    target = Activator.CreateInstance(type, nonPublic: true);
                foreach (MethodInfo prepare in type.GetMethods(kAny).Where(m => Has(m, "TestPrepareAttribute")))
                    Call(prepare);
                Call(test);
            });
            foreach (MethodInfo cleanup in type.GetMethods(kAny).Where(m => Has(m, "TestCleanupAttribute")))
                Catch(() => Call(cleanup));
            missing = problems.FirstOrDefault(p => p.GetType().Name == "MissingSaveException")?.Message;

            bool isInCity = s_IsInCity();
            Catch(s_EndCity);
            Catch(s_DisposeWorlds);
            // The game goes on after an exception in a job, or in a system that a group updates, and only logs it.
            var logged = new List<Exception>();
            while (Host.TakeJobException() is { } inJob)
                logged.Add(inJob);
            while (s_LoggedExceptions.TryDequeue(out Exception exception))
                logged.Add(exception);
            // In a city, some of the game's systems can't do all of their work.
            ILookup<bool, Exception> ofGame = logged.ToLookup(e => isInCity && IsGames(Frames(e)));
            problems.AddRange(ofGame[false]);
            foreach (Exception exception in ofGame[true])
                Host.Logged(Describe(exception), isError: true, isGames: true);
            return problems.Count == 0 ? null : string.Join("\n", problems.Select(Describe).GroupBy(text => text)
                .Select(same => same.Count() == 1 ? same.Key : $"{same.Count()} times: {same.Key}")); // in each frame of a city
        }

        /// <summary>
        /// Whether the mod and the tests have nothing to do with it: outside of the game's DLLs, the innermost caller is
        /// src/Cimworks.TestCity, which runs the game's systems, or nobody.
        /// </summary>
        static bool IsGames(IEnumerable<StackFrame> frames)
        {
            Assembly? caller = frames.Select(AssemblyOf).FirstOrDefault(a => a != null && a != typeof(Runner).Assembly && !IsFromGame(a));
            return caller == null || caller.GetName().Name == "Cimworks.TestCity";
        }

        static Assembly? AssemblyOf(StackFrame frame) => frame.GetMethod()?.DeclaringType?.Assembly is { IsDynamic: false } assembly ? assembly : null;

        static bool IsFromGame(Assembly assembly) => Path.GetDirectoryName(assembly.Location) == s_Managed;

        /// <summary>The calls that led to a problem, from the innermost.</summary>
        static List<StackFrame> Frames(Exception problem) =>
            Causes(problem).Reverse().SelectMany(e => new StackTrace(e, fNeedFileInfo: true).GetFrames() ?? Array.Empty<StackFrame>()).ToList();

        /// <summary>The message, then the calls that led there: the innermost, and each one whose line is known. With --verbose, all.</summary>
        static string Describe(Exception problem)
        {
            Exception cause = problem.GetBaseException();
            bool isAssert = cause.GetType().Name == "AssertionException";
            var text = new StringBuilder(isAssert ? cause.Message : $"{cause.GetType().Name}: {cause.Message}");
            // Some of the runtime's own frames have no method, and this class is nobody's concern.
            List<StackFrame> frames = Frames(problem)
                .Where(frame => frame.GetMethod() is { } method && method.DeclaringType?.Assembly != typeof(Runner).Assembly).ToList();
            foreach (StackFrame frame in frames)
            {
                string? file = frame.GetFileName();
                MethodBase method = frame.GetMethod();
                if (file == null && !s_ShowsAllCalls && (isAssert || frame != frames[0]))
                    continue;
                text.Append($"\n  at {method.DeclaringType}.{method.Name}");
                if (file != null)
                    text.Append($" in {(file.StartsWith(s_ShownFrom, StringComparison.OrdinalIgnoreCase) ? file.Substring(s_ShownFrom.Length) : file)}:{frame.GetFileLineNumber()}");
            }
            if (cause is NullReferenceException && frames.Count > 0
                && frames[0].GetMethod().Module.Assembly.GetName().Name is { } dll && (dll == "Game" || dll.StartsWith("Colossal.", StringComparison.Ordinal)))
                text.Append("\nThis is the game's own code. It probably needs something that only the running game has.");
            return text.ToString();
        }

        static IEnumerable<Exception> Causes(Exception? problem)
        {
            for (; problem != null; problem = problem.InnerException)
                yield return problem;
        }
    }
}
