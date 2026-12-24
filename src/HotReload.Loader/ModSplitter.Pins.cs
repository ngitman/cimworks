// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Collections.Generic;
using System.Linq;
using Colossal.Mono.Cecil;

namespace HotReload
{
    static partial class ModSplitter
    {
        static readonly string[] s_PinnedInterfaces =
        {
            "Unity.Entities.IComponentData",
            "Unity.Entities.IBufferElementData",
            "Unity.Entities.ISharedComponentData",
            "Unity.Entities.ICleanupComponentData",
            "Unity.Entities.ICleanupBufferElementData",
            "Unity.Entities.ICleanupSharedComponentData",
            "Unity.Entities.ISystem",
            kMod,
        };

        static readonly Dictionary<string, string> s_PinnedBases = new Dictionary<string, string>
        {
            { "Game.Settings.Setting", "the game holds your settings object" },
            { "UnityEngine.Object", "Unity holds objects of it" },
        };

        /// <summary>
        /// The types that stay the startup copies, in all DLLs that are split together, and why each one does. Everything
        /// else is replaced; DataCopier turns existing objects into ones of the new classes.
        /// </summary>
        sealed class Pins
        {
            readonly Side m_Build;
            readonly Dictionary<TypeDefinition, MemberUses> m_Uses;
            readonly Dictionary<TypeDefinition, string> m_Pinned = new Dictionary<TypeDefinition, string>();

            public Pins(Side build, Dictionary<TypeDefinition, MemberUses> uses)
            {
                m_Build = build;
                m_Uses = uses;
                foreach (TypeDefinition type in build.Types)
                    if (WhyPinned(type) is string why)
                        Pin(type, why);
                int before;
                do
                {
                    before = m_Pinned.Count;
                    foreach (TypeDefinition type in build.Types.Where(t => !Contains(t)))
                        PinWhatNewCodeShares(type);
                    foreach (TypeDefinition type in m_Pinned.Keys.ToList())
                        PinWhatItIsBasedOn(type);
                }
                while (m_Pinned.Count > before);
            }

            /// <summary>Each type with the reason, worded to follow "X changed, and ".</summary>
            public IEnumerable<KeyValuePair<TypeDefinition, string>> All => m_Pinned;

            public bool Contains(TypeDefinition type) => m_Pinned.ContainsKey(type);

            public string Why(TypeDefinition type) => m_Pinned[type];

            void Pin(TypeDefinition type, string why)
            {
                if (Contains(type))
                    return;
                m_Pinned.Add(type, why);
                foreach (TypeDefinition nested in type.NestedTypes)
                    Pin(nested, $"it is inside {type.Name}");
            }

            void Pin(IEnumerable<TypeReference> types, string why)
            {
                foreach (TypeDefinition type in m_Build.Find(types).ToList())
                    Pin(type, why);
            }

            static string WhyPinned(TypeDefinition type)
            {
                bool isSystem = false;
                string why = null;
                foreach (TypeDefinition t in BaseChain(type))
                {
                    isSystem |= t.FullName == kSystem;
                    if (why == null && t != type && s_PinnedBases.TryGetValue(t.FullName, out string because))
                        why = because;
                    foreach (InterfaceImplementation implemented in t.Interfaces)
                    {
                        string name = implemented.InterfaceType.FullName;
                        if (why == null && s_PinnedInterfaces.Contains(name))
                            why = name == kMod ? "the game holds it" : $"it implements {implemented.InterfaceType.Name}";
                    }
                }
                if (why != null)
                    return why;
                // On a system the attribute is about its data (see StateCarrier); the code reloads.
                if (!isSystem && type.CustomAttributes.Any(a => a.AttributeType.Name == KeepAttribute))
                    return "it is marked [KeepOnReload]";
                return type.CustomAttributes.Any(a => a.AttributeType.Name == "HarmonyPatch") ? "it is a Harmony patch, applied at startup" : null;
            }

            /// <summary>New code that hands a value to a pinned type's member, or gets one from it, has to mean the same type.</summary>
            void PinWhatNewCodeShares(TypeDefinition type)
            {
                foreach (MemberReference member in m_Uses[type].Members)
                    if (m_Build.Find(member.DeclaringType) is TypeDefinition owner && Contains(owner))
                        Pin(SignatureTypes(member), $"{Name(owner)}.{MemberName(member)} uses it");

                // So does a method that overrides or implements one of a pinned type.
                foreach (TypeDefinition parent in Parents(type).Where(Contains).ToList())
                    foreach (MethodDefinition method in parent.Methods.Where(m => m.IsVirtual))
                        if (parent.IsInterface || type.Methods.Any(m => m.IsVirtual && m.Name == method.Name && m.Parameters.Count == method.Parameters.Count))
                            Pin(SignatureTypes(method), $"{Name(parent)}.{MemberName(method)} uses it");
            }

            void PinWhatItIsBasedOn(TypeDefinition type)
            {
                Pin(type.Interfaces.Select(i => i.InterfaceType).Concat(new[] { type.BaseType })
                    .Concat(type.GenericParameters.SelectMany(p => p.Constraints).Select(c => c.ConstraintType)).SelectMany(Parts), $"{Name(type)} is based on it");
                if (type.BaseType?.FullName == "System.MulticastDelegate")
                    foreach (MethodDefinition invoke in type.Methods.Where(m => m.Name == "Invoke"))
                        Pin(SignatureTypes(invoke), $"{Name(type)} uses it");
            }

            IEnumerable<TypeDefinition> Parents(TypeDefinition type) =>
                m_Build.Find(BaseChain(type).SelectMany(t => t.Interfaces.Select(i => i.InterfaceType).Concat(new[] { t.BaseType })));
        }

        /// <summary>A member by the name its author knows: a property for its accessors and its hidden field.</summary>
        static string MemberName(MemberReference member)
        {
            string name = member.Name;
            if (name.StartsWith("<") && name.EndsWith(">k__BackingField"))
                return name.Substring(1, name.IndexOf('>') - 1);
            int accessor = name.IndexOf('_');
            return name == ".ctor" ? "constructor"
                : member is MethodReference && accessor > 0 && new[] { "get", "set", "add", "remove" }.Contains(name.Substring(0, accessor)) ? name.Substring(accessor + 1) : name;
        }
    }
}
