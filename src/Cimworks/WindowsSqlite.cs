// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Runtime.InteropServices;

namespace Cimworks;

/// <summary>Reads an SQLite file with the SQLite that is part of Windows, so that cimworks doesn't have to bring one.</summary>
sealed partial class WindowsSqlite : IDisposable
{
    const string kDll = "winsqlite3.dll";
    const int kOk = 0, kRow = 100, kDone = 101;

    readonly nint m_Database;

    public WindowsSqlite(string file)
    {
        if (sqlite3_open16(file, out m_Database) == kOk)
            return;
        string problem = Problem();
        Dispose();
        throw new IOException(problem);
    }

    /// <param name="row">Called for each row, with a function that gives a column's text, or null if it has none.</param>
    public void Query(string sql, Action<Func<int, string?>> row)
    {
        if (sqlite3_prepare16_v2(m_Database, sql, -1, out nint query, 0) != kOk)
            throw new IOException(Problem());
        try
        {
            int result;
            while ((result = sqlite3_step(query)) == kRow)
                row(column => Marshal.PtrToStringUni(sqlite3_column_text16(query, column)));
            if (result != kDone)
                throw new IOException(Problem());
        }
        finally
        {
            sqlite3_finalize(query);
        }
    }

    public void Dispose() => sqlite3_close(m_Database);

    string Problem() => Marshal.PtrToStringUni(sqlite3_errmsg16(m_Database)) ?? "SQLite failed";

    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int sqlite3_open16(string file, out nint database);
    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int sqlite3_prepare16_v2(nint database, string sql, int bytes, out nint query, nint rest);
    [LibraryImport(kDll)]
    private static partial int sqlite3_step(nint query);
    [LibraryImport(kDll)]
    private static partial nint sqlite3_column_text16(nint query, int column);
    [LibraryImport(kDll)]
    private static partial int sqlite3_finalize(nint query);
    [LibraryImport(kDll)]
    private static partial int sqlite3_close(nint database);
    [LibraryImport(kDll)]
    private static partial nint sqlite3_errmsg16(nint database);
}
