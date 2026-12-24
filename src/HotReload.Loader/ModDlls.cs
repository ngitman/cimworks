// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Colossal.Mono.Cecil;

namespace HotReload
{
    /// <summary>A DLL that was read into memory, and what its header says.</summary>
    sealed class DllFile
    {
        public readonly string FileName;
        public readonly byte[] Image;
        /// <summary>The .pdb next to it, or null.</summary>
        public readonly byte[] Symbols;
        /// <summary>The assembly's name.</summary>
        public readonly string Name;
        /// <summary>Different for every build that is different.</summary>
        public readonly Guid Id;
        /// <summary>The names of the assemblies it uses.</summary>
        public readonly string[] Uses;

        /// <exception cref="BadImageFormatException">It isn't a .NET assembly.</exception>
        public DllFile(string fileName, byte[] image, byte[] symbols)
        {
            (FileName, Image, Symbols) = (fileName, image, symbols);
            using (var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image), new ReaderParameters(ReadingMode.Deferred)))
            {
                Name = assembly.Name.Name;
                Id = assembly.MainModule.Mvid;
                Uses = assembly.MainModule.AssemblyReferences.Select(r => r.Name).ToArray();
            }
        }

        public static DllFile Read(string path)
        {
            string pdb = Path.ChangeExtension(path, ".pdb");
            return new DllFile(Path.GetFileName(path), File.ReadAllBytes(path), File.Exists(pdb) ? File.ReadAllBytes(pdb) : null);
        }
    }

    /// <summary>Works out which of a mod's DLLs a reload replaces.</summary>
    static class ModDlls
    {
        /// <summary>
        /// The mod's own DLL is always replaced. One that it brings along is if it's different from the one at startup or
        /// uses one that is; the rest go on running, so a library that nobody touched stays the one that the game loaded.
        /// </summary>
        /// <param name="mod">The name of the mod's own DLL.</param>
        /// <param name="builds">The new builds, by name.</param>
        /// <param name="startup">The mod's DLLs as the game loaded them, by name.</param>
        /// <param name="all">Replace every DLL there is a build of, so that nothing in them is left from before.</param>
        /// <returns>Every DLL of the mod, each after the ones it uses, so the mod's own is last.</returns>
        public static List<ModSplitter.Dll> Choose(string mod, IReadOnlyDictionary<string, DllFile> builds, IReadOnlyDictionary<string, DllFile> startup, bool all = false)
        {
            var chosen = new List<ModSplitter.Dll>();
            var isReplaced = new Dictionary<string, bool>();
            bool Add(string name)
            {
                if (isReplaced.TryGetValue(name, out bool known))
                    return known;
                isReplaced[name] = false;
                builds.TryGetValue(name, out DllFile build);
                startup.TryGetValue(name, out DllFile first);
                DllFile dll = build ?? first;
                if (dll == null)
                    return false; // the game's
                bool replace = name == mod || first == null || dll.Id != first.Id || all && build != null;
                foreach (string used in dll.Uses)
                    replace |= Add(used);
                chosen.Add(new ModSplitter.Dll { Name = name, Image = dll.Image, Symbols = dll.Symbols, StartupImage = first?.Image, IsReplaced = replace });
                return isReplaced[name] = replace;
            }
            Add(mod);
            return chosen;
        }
    }
}
