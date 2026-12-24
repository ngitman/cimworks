// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace HotReload
{
    /// <summary>
    /// The builds that were replaced. .NET can't unload their code, so what their static fields lead to would stay in memory
    /// until the game ends: caches, and old systems, because many have a "static MySystem Instance". This clears those
    /// fields, a minute later, because work that the build had started in the background may still use them.
    /// Not for the version from startup: it may run again, and the mod's IMod goes on using it.
    /// </summary>
    sealed class EndedBuilds
    {
        const BindingFlags kStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static readonly TimeSpan kStillInUse = TimeSpan.FromMinutes(1);

        sealed class Ended
        {
            public ICollection<Assembly> Dlls;
            public Func<Type, Type> Now;
            public DateTime Since;
        }

        readonly Queue<Ended> m_Builds = new Queue<Ended>();

        /// <param name="dlls">Every assembly that only this build had.</param>
        /// <param name="now">For one of its classes, the one that has its place when this is called, or null.</param>
        public void Add(IEnumerable<Assembly> dlls, Func<Type, Type> now)
        {
            var own = new HashSet<Assembly>(dlls);
            if (own.Count > 0) // none, if it was the same as the version from startup
                m_Builds.Enqueue(new Ended { Dlls = own, Now = now, Since = DateTime.UtcNow });
        }

        /// <summary>Clears the next build whose time has come. Returns the name of its first DLL, or null if there was none.</summary>
        public string ClearNext(DateTime time, out int cleared, out List<Exception> problems)
        {
            (cleared, problems) = (0, null);
            if (m_Builds.Count == 0 || time - m_Builds.Peek().Since < kStillInUse)
                return null;
            Ended build = m_Builds.Dequeue();
            var left = new LeftBehind(type => build.Dlls.Contains(type.Assembly), _ => false);
            left.RemoveUpdaters(); // that its background work has added since
            problems = left.Problems;
            cleared = Clear(build.Dlls, build.Now, problems);
            return build.Dlls.First().GetName().Name;
        }

        /// <summary>Returns how many fields led to something that the running build doesn't have.</summary>
        public static int Clear(ICollection<Assembly> dlls, Func<Type, Type> now, ICollection<Exception> problems)
        {
            int cleared = 0;
            foreach (Type type in dlls.SelectMany(BuildTypes.In).Where(t => !t.ContainsGenericParameters && !t.Name.Contains("<")))
            {
                foreach (FieldInfo field in type.GetFields(kStatic).Where(f => !f.IsLiteral && HasReferences(f.FieldType)))
                {
                    try { cleared += Clear(field, now(type)?.GetField(field.Name, kStatic), dlls) ? 1 : 0; }
                    catch (Exception e) { problems.Add(e); }
                }
            }
            return cleared;
        }

        static bool Clear(FieldInfo field, FieldInfo running, ICollection<Assembly> dlls)
        {
            object value = field.GetValue(null);
            if (value == null || running != null && ReferenceEquals(running.GetValue(null), value))
                return false; // what both have takes no extra memory
            if (field.IsInitOnly && !field.FieldType.IsValueType)
                // Compiled code has the address of this object in it, where the garbage collector doesn't look, so the object
                // must stay and is only emptied. One of a class that isn't this build's may be in use elsewhere.
                return IsFrom(dlls, value.GetType()) && Empty(value, dlls);
            field.SetValue(null, null); // for a struct, that sets its fields to nothing
            return true;
        }

        static bool Empty(object value, ICollection<Assembly> dlls)
        {
            if (value is Array array)
                Array.Clear(array, 0, array.Length);
            else if (Collections.Knows(value))
                Collections.Fill(value, new object[0]);
            else if (dlls.Contains(value.GetType().Assembly) || DataCopier.IsPlain(value.GetType()))
                foreach (FieldInfo field in DataCopier.Fields(value.GetType()).Where(f => HasReferences(f.FieldType)))
                    field.SetValue(value, null);
            else
                return false;
            return true;
        }

        static bool IsFrom(ICollection<Assembly> dlls, Type type) => type.IsArray ? IsFrom(dlls, type.GetElementType())
            : dlls.Contains(type.Assembly) || type.IsGenericType && type.GetGenericArguments().Any(t => IsFrom(dlls, t));

        static bool HasReferences(Type type) => !type.IsPrimitive && !type.IsEnum && !type.IsPointer
            && (!type.IsValueType || DataCopier.Fields(type).Any(f => HasReferences(f.FieldType)));
    }
}
