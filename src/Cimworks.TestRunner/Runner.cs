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
        internal static extern void Logged(string text, bool isError);

        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern Exception? TakeJobException();
    }

    static class Runner
    {
        const BindingFlags kAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        static readonly ConcurrentQueue<Exception> s_LoggedExceptions = new ConcurrentQueue<Exception>();
        static string s_ShownFrom = "";
        static string s_Managed = "";
        static Action s_DisposeWorlds = null!;

        /// <param name="testDll">The tests. The mod's DLL is next to it.</param>
        /// <param name="gameDlls">The game's DLLs with component types, separated by "|".</param>
        /// <param name="shownFrom">Files in this folder are shown with a relative path.</param>
        static void Run(string testDll, string gameDlls, string shownFrom)
        {
            s_ShownFrom = shownFrom.TrimEnd('\\') + "\\";
            Dictionary<string, Assembly> game = gameDlls.Split('|').Select(Assembly.LoadFrom).ToDictionary(a => a.GetName().Name);
            s_Managed = Path.GetDirectoryName(game["Game"].Location);
            ListenToLog(Assembly.Load("Colossal.Logging"));

            // The same order as in the game: ECS first learns the game's own types, then those of each mod.
            Type types = game["Unity.Entities"].GetType("Unity.Entities.TypeManager", throwOnError: true);
            types.GetMethod("Initialize", kAny, null, Type.EmptyTypes, null).Invoke(null, null);
            var addTypes = (Action<Assembly>)types.GetMethod("InitializeAdditionalTypes", kAny, null, new[] { typeof(Assembly) }, null)
                .CreateDelegate(typeof(Action<Assembly>));
            List<Assembly> loaded = LoadWithReferences(testDll);
            foreach (Assembly assembly in loaded.Where(a => a.GetReferencedAssemblies().Any(r => r.Name == "Unity.Entities")))
                addTypes(assembly);

            s_DisposeWorlds = (Action)game["Unity.Entities"].GetType("Unity.Entities.World", throwOnError: true)
                .GetMethod("DisposeAllWorlds", kAny).CreateDelegate(typeof(Action));
            AddGameManager(game["Game"].GetType("Game.SceneFlow.GameManager", throwOnError: true));

            foreach (Type type in loaded.Last().GetTypes().Where(t => !t.ContainsGenericParameters && (!t.IsAbstract || t.IsSealed)))
                foreach (MethodInfo test in type.GetMethods(kAny).Where(m => Has(m, "TestAttribute")))
                {
                    Host.Started($"{type.Name}.{test.Name}");
                    Host.Finished(Try(type, test));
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
                // A logger puts the level in front, Debug.Log doesn't.
                Host.Logged((log == null ? $"[{level}] {message}" : message) + (exception == null ? "" : "\n" + Describe(exception)), error.CompareTo(level) <= 0)));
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

        static bool Has(MethodInfo method, string attribute) => method.GetCustomAttributesData().Any(a => a.AttributeType.Name == attribute);

        /// <summary>Runs one test, in an object and with worlds of its own.</summary>
        /// <returns>What went wrong, or null.</returns>
        static string? Try(Type type, MethodInfo test)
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
            Catch(s_DisposeWorlds);
            // The game goes on after an exception in a job, or in a system that a group updates, and only logs it.
            while (Host.TakeJobException() is { } inJob)
                problems.Add(inJob);
            while (s_LoggedExceptions.TryDequeue(out Exception logged))
                problems.Add(logged);
            return problems.Count == 0 ? null : string.Join("\n", problems.Select(Describe));
        }

        /// <summary>The message, then the calls that led there: the innermost, and each one whose line is known.</summary>
        static string Describe(Exception problem)
        {
            Exception cause = problem.GetBaseException();
            bool isAssert = cause.GetType().Name == "AssertionException";
            var text = new StringBuilder(isAssert ? cause.Message : $"{cause.GetType().Name}: {cause.Message}");
            // Some of the runtime's own frames have no method, and this class is nobody's concern.
            List<StackFrame> frames = Causes(problem).Reverse()
                .SelectMany(e => new StackTrace(e, fNeedFileInfo: true).GetFrames() ?? Array.Empty<StackFrame>())
                .Where(frame => frame.GetMethod() is { } method && method.DeclaringType?.Assembly != typeof(Runner).Assembly).ToList();
            foreach (StackFrame frame in frames)
            {
                string? file = frame.GetFileName();
                MethodBase method = frame.GetMethod();
                if (file == null && (isAssert || frame != frames[0]))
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
