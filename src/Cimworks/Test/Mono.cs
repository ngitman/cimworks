// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// The game's own Mono runtime, through its embedding API. Pointers to managed objects are safe to keep for the length
/// of a call: this Mono never moves an object.
/// </summary>
static unsafe partial class Mono
{
    const string kDll = "mono";

    /// <summary>MonoDebugSourceLocation.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SourceLine
    {
        public nint File;
        public int Row;
        public int Column;
        public int Offset;
    }

    /// <summary>Loads the runtime. Nothing below works before this.</summary>
    public static void Load(string dll)
    {
        nint library = NativeLibrary.Load(dll);
        NativeLibrary.SetDllImportResolver(typeof(Mono).Assembly, (name, _, _) => name == kDll ? library : 0);
    }

    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void mono_set_dirs(string assemblies, string config);
    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void mono_set_assemblies_path(string folders);
    /// <param name="format">1 reads .pdb files, for line numbers in stack traces.</param>
    [LibraryImport(kDll)]
    public static partial void mono_debug_init(int format);
    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint mono_jit_init_version(string domainName, string version);
    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void mono_domain_set_config(nint domain, string baseFolder, string configFile);
    [LibraryImport(kDll)]
    public static partial nint mono_domain_get();
    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint mono_domain_assembly_open(nint domain, string file);
    [LibraryImport(kDll)]
    public static partial nint mono_assembly_get_image(nint assembly);
    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint mono_class_from_name(nint image, string space, string name);
    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint mono_class_get_method_from_name(nint type, string name, int parameters);
    [LibraryImport(kDll)]
    public static partial nint mono_runtime_invoke(nint method, nint target, void** args, nint* exception);
    [LibraryImport(kDll)]
    public static partial nint mono_runtime_delegate_invoke(nint function, void** args, nint* exception);

    /// <summary>The exception is thrown as soon as the internal call returns.</summary>
    [LibraryImport(kDll)]
    public static partial int mono_runtime_set_pending_exception(nint exception, int overwrite);

    /// <summary>Gives Mono the code of a method that is declared as an internal call. The latest one counts.</summary>
    /// <param name="name">For example Unity.Jobs.JobHandle::ScheduleBatchedJobs, or Outer/Inner::Method.</param>
    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void mono_add_internal_call(string name, nint function);

    [LibraryImport(kDll, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint mono_string_new(nint domain, string text);
    [LibraryImport(kDll)]
    private static partial char* mono_string_chars(nint text);
    [LibraryImport(kDll)]
    private static partial int mono_string_length(nint text);
    [LibraryImport(kDll)]
    private static partial nint mono_object_to_string(nint obj, nint* exception);
    [LibraryImport(kDll)]
    public static partial nint mono_array_new(nint domain, nint type, nuint length);
    [LibraryImport(kDll)]
    public static partial nuint mono_array_length(nint array);
    [LibraryImport(kDll)]
    public static partial void* mono_array_addr_with_size(nint array, int elementSize, nuint index);
    [LibraryImport(kDll)]
    public static partial nint mono_object_get_class(nint obj);
    [LibraryImport(kDll)]
    public static partial nint mono_class_get_image(nint type);
    [LibraryImport(kDll)]
    public static partial nint mono_method_get_class(nint method);
    [LibraryImport(kDll)]
    public static partial byte* mono_image_get_filename(nint image);
    [LibraryImport(kDll)]
    public static partial nint mono_method_full_name(nint method, int signature);
    /// <param name="visit">Gets each method that was running, from the innermost, and returns 1 to stop.</param>
    /// <param name="registers">Windows' CONTEXT at that moment.</param>
    /// <param name="data">Passed on to it.</param>
    [LibraryImport(kDll)]
    public static partial void mono_stack_walk_async_safe(delegate* unmanaged<nint, nint, nint, int, void*, int> visit, void* registers, void* data);
    /// <param name="offset">In the method's machine code.</param>
    /// <returns>Null if the method's DLL has no .pdb.</returns>
    [LibraryImport(kDll)]
    public static partial SourceLine* mono_debug_lookup_source_location(nint method, int offset, nint domain);
    /// <param name="visit">Gets each method that is running, from the innermost, and returns 1 to stop.</param>
    /// <param name="data">Passed on to it.</param>
    [LibraryImport(kDll)]
    public static partial void mono_stack_walk_no_il(delegate* unmanaged<nint, int, int, int, void*, int> visit, void* data);

    [LibraryImport(kDll)]
    public static partial uint mono_gchandle_new(nint obj, int pinned);
    [LibraryImport(kDll)]
    public static partial nint mono_gchandle_get_target(uint handle);
    [LibraryImport(kDll)]
    public static partial void mono_gchandle_free(uint handle);

    [LibraryImport(kDll)]
    public static partial nint mono_reflection_type_get_type(nint reflectionType);
    [LibraryImport(kDll)]
    public static partial nint mono_class_from_mono_type(nint type);
    [LibraryImport(kDll)]
    public static partial int mono_type_get_type(nint type);
    [LibraryImport(kDll)]
    public static partial byte mono_type_is_reference(nint type);
    [LibraryImport(kDll)]
    public static partial int mono_class_value_size(nint type, uint* align);
    [LibraryImport(kDll)]
    public static partial int mono_class_is_blittable(nint type);
    [LibraryImport(kDll)]
    public static partial byte* mono_class_get_name(nint type);
    [LibraryImport(kDll)]
    public static partial byte* mono_class_get_namespace(nint type);
    [LibraryImport(kDll)]
    public static partial nint mono_class_get_fields(nint type, nint* iterator);
    [LibraryImport(kDll)]
    public static partial uint mono_field_get_flags(nint field);
    [LibraryImport(kDll)]
    public static partial nint mono_field_get_type(nint field);
    [LibraryImport(kDll)]
    public static partial uint mono_field_get_offset(nint field);

    public static nint NewString(string text) => mono_string_new(mono_domain_get(), text);

    public static string? ReadString(nint text) => text == 0 ? null : new string(mono_string_chars(text), 0, mono_string_length(text));

    /// <summary>What ToString() returns, or what went wrong in it.</summary>
    public static string? ReadObject(nint obj)
    {
        nint exception = 0;
        nint text = obj == 0 ? 0 : mono_object_to_string(obj, &exception);
        return exception == 0 ? ReadString(text) : ReadObject(exception);
    }

    /// <summary>The fields an object of this type has, with their offsets in a struct.</summary>
    public static List<(nint Type, int Offset)> Fields(nint type)
    {
        const int kObjectHeader = 16; // Mono counts field offsets from the start of the boxed object
        const uint kStatic = 0x10;
        var fields = new List<(nint, int)>();
        nint iterator = 0;
        while (mono_class_get_fields(type, &iterator) is var field && field != 0)
            if ((mono_field_get_flags(field) & kStatic) == 0)
                fields.Add((mono_field_get_type(field), (int)mono_field_get_offset(field) - kObjectHeader));
        return fields;
    }

    /// <summary>True for a struct (or an enum) as opposed to a number, a pointer or a class.</summary>
    public static bool IsStruct(nint type) => mono_type_is_reference(type) == 0 && mono_type_get_type(type) is 0x11 or 0x15;
}
