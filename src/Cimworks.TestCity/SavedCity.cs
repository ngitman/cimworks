// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.IO;
using System.Linq;
using System.Text;
using Colossal.IO.AssetDatabase;

namespace Cimworks
{
    /// <summary>A test needs a saved city that isn't on this PC, which is no reason to fail. src/Cimworks.TestRunner knows the name.</summary>
    sealed class MissingSaveException : Exception
    {
        public MissingSaveException(string message) : base(message) { }
    }

    /// <summary>Cities that were saved in the game. They are only read.</summary>
    static class SavedCity
    {
        public const string Extension = ".cok";

        /// <param name="name">The name that the player gave it.</param>
        /// <param name="folder">With the city files. If it isn't in there, it's one of the player's own.</param>
        public static string Find(string name, string folder)
        {
            string path = Path.Combine(folder, name + Extension), saves = Environment.GetEnvironmentVariable("CIMWORKS_SAVES");
            if (File.Exists(path))
                return path;
            return (Directory.Exists(saves) ? Directory.GetFiles(saves, name + Extension, SearchOption.AllDirectories) : Array.Empty<string>())
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                ?? throw new MissingSaveException($"There is no saved city \"{name}\" on this PC. It would be {path}, or in {saves}.");
        }

        /// <param name="path">A .cok, which is a ZIP archive with the city as one of its files, or only that file.</param>
        public static AsyncReadDescriptor Open(string path)
        {
            using var file = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            (long start, long size) = Path.GetExtension(path) == Extension ? FindInArchive(file, ".SaveGameData") : (0, file.BaseStream.Length);
            return new AsyncReadDescriptor("city", path, start, size, true);
        }

        /// <summary>The game reads the file itself, so it has to know where in the archive it is.</summary>
        static (long Start, long Size) FindInArchive(BinaryReader file, string extension)
        {
            const int kEnd = 0x06054b50, kEndSize = 22, kMaxComment = ushort.MaxValue, kEntry = 0x02014b50;
            Stream stream = file.BaseStream;
            long end = stream.Length - kEndSize;
            for (long first = Math.Max(0, end - kMaxComment); end >= first && At(end, file.ReadInt32) != kEnd;)
                end--;
            int count = end < 0 ? 0 : At(end + 10, file.ReadUInt16);
            for (long entry = end < 0 ? 0 : At(end + 16, file.ReadUInt32); count > 0 && At(entry, file.ReadInt32) == kEntry; count--)
            {
                int nameLength = At(entry + 28, file.ReadUInt16);
                string name = At(entry + 46, () => Encoding.UTF8.GetString(file.ReadBytes(nameLength)));
                bool isStored = At(entry + 10, file.ReadUInt16) == 0;
                if (name.EndsWith(extension, StringComparison.Ordinal) && isStored)
                {
                    long local = At(entry + 42, file.ReadUInt32);
                    return (local + 30 + At(local + 26, file.ReadUInt16) + At(local + 28, file.ReadUInt16), At(entry + 24, file.ReadUInt32));
                }
                entry += 46 + nameLength + At(entry + 30, file.ReadUInt16) + At(entry + 32, file.ReadUInt16);
            }
            throw new InvalidDataException("This isn't a saved city.");

            T At<T>(long position, Func<T> read)
            {
                stream.Position = position;
                return read();
            }
        }
    }
}
