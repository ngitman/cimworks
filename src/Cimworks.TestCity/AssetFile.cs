// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Cimworks
{
    /// <summary>One of the files in which Unity keeps the game's objects: where each of them is, and its bytes.</summary>
    sealed class AssetFile : IDisposable
    {
        public struct Entry
        {
            public long Id, Offset;
            public int Size;
            /// <summary>Unity's number for its own class: 114 is an object of a class of the game, 115 the name of such a class.</summary>
            public int Class;
            /// <summary>For 114: which of <see cref="Scripts"/> is its class.</summary>
            public int Script;
        }

        const int kVersion = 22;
        const int kWindow = 1 << 24;

        readonly string m_Path;
        readonly FileStream m_Stream;
        byte[] m_Bytes = Array.Empty<byte>(); // a piece of the file, since reading object by object is slow
        long m_From;
        int m_Filled, m_Start, m_At, m_End;

        public readonly List<Entry> Objects = new List<Entry>();
        public readonly List<long> Scripts = new List<long>();

        public AssetFile(string path)
        {
            m_Path = path;
            m_Stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            MoveTo(0, 48);
            long version = BigEndian(8, 4), tableSize = BigEndian(20, 4), data = BigEndian(32, 8);
            if (version != kVersion)
                throw Unknown($"it has version {version} of Unity's format instead of {kVersion}");
            MoveTo(48, (int)tableSize);
            while (Byte() != 0) { } // Unity's version
            Skip(4); // the platform
            if (Byte() != 0)
                throw Unknown("it describes the types of its objects");
            var types = new (int Class, int Script)[Int()];
            for (int i = 0; i < types.Length; i++)
            {
                int type = Int();
                Skip(1);
                types[i] = (type, (short)UShort());
                Skip(type == 114 ? 32 : 16); // hashes
            }
            for (int left = Int(); left > 0; left--)
            {
                Align();
                var entry = new Entry { Id = Long(), Offset = data + Long(), Size = Int() };
                (entry.Class, entry.Script) = types[Int()];
                Objects.Add(entry);
            }
            for (int left = Int(); left > 0; left--)
            {
                Skip(4);
                Align();
                Scripts.Add(Long());
            }
        }

        public void Dispose() => m_Stream.Dispose();

        public void MoveTo(Entry entry) => MoveTo(entry.Offset, entry.Size);

        void MoveTo(long offset, int size)
        {
            if (offset < m_From || offset + size > m_From + m_Filled)
            {
                m_From = offset & ~15L; // so that aligned in the file is also aligned here
                int wanted = Math.Max(size + 16, kWindow);
                if (m_Bytes.Length < wanted)
                    m_Bytes = new byte[wanted];
                m_Stream.Position = m_From;
                m_Filled = 0;
                for (int read; m_Filled < m_Bytes.Length && (read = m_Stream.Read(m_Bytes, m_Filled, m_Bytes.Length - m_Filled)) > 0;)
                    m_Filled += read;
            }
            m_Start = m_At = (int)(offset - m_From);
            m_End = m_At + size;
        }

        /// <summary>How many bytes of the object are left.</summary>
        public int Left => m_End - m_At;

        public void Skip(int bytes) => Take(bytes);

        public void Align() => m_At = (m_At + 3) & ~3;

        int Take(int bytes)
        {
            if (bytes < 0 || bytes > Left)
                throw new EndOfStreamException();
            int at = m_At;
            m_At += bytes;
            return at;
        }

        public byte Byte() => m_Bytes[Take(1)];
        public ushort UShort() => BitConverter.ToUInt16(m_Bytes, Take(2));
        public int Int() => BitConverter.ToInt32(m_Bytes, Take(4));
        public long Long() => BitConverter.ToInt64(m_Bytes, Take(8));
        public float Float() => BitConverter.ToSingle(m_Bytes, Take(4));

        public string Text()
        {
            int length = Int();
            string text = Encoding.UTF8.GetString(m_Bytes, Take(length), length);
            Align();
            return text;
        }

        /// <summary>The length of a list whose items take at least so many bytes.</summary>
        public int Count(int itemSize)
        {
            int count = Int();
            if (count < 0 || (long)count * itemSize > Left)
                throw new EndOfStreamException();
            return count;
        }

        public void Copy(Array to, int bytes) => Buffer.BlockCopy(m_Bytes, Take(bytes), to, 0, bytes);

        long BigEndian(int at, int bytes)
        {
            long value = 0;
            for (int i = 0; i < bytes; i++)
                value = value << 8 | m_Bytes[m_Start + at + i];
            return value;
        }

        Exception Unknown(string what) =>
            new NotSupportedException($"Cimworks can't read this version of the game's {Path.GetFileName(m_Path)}: {what}.");
    }
}
