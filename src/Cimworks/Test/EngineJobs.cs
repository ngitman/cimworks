// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// Unity's job system for tests: a job runs to its end while it is being scheduled, on the thread that schedules it. All
/// jobs it depends on have run by then, so the results are those of a correct mod. Mistakes that need two jobs at the
/// same time don't show.
/// </summary>
static unsafe class EngineJobs
{
    /// <summary>What the engine keeps for each kind of job.</summary>
    /// <param name="Execute">Handle of the delegate that runs it.</param>
    /// <param name="Compiled">The same as machine code, or 0. See <see cref="CompiledJobs"/>.</param>
    /// <param name="Name">Of the job's type.</param>
    /// <param name="Size">Of its data.</param>
    /// <param name="Arrays">Where its data has NativeArrays. See <see cref="Resolve"/>.</param>
    sealed record JobKind(uint Execute, nint Compiled, string Name, int Size, int[] Arrays);

    /// <summary>Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobScheduleParameters.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct Parameters
    {
        public Handle Dependency;
        public int Mode;
        public nint Kind;
        public byte* Data;
    }

    /// <summary>Unity.Jobs.JobHandle. All zero stands for a job that is done, which every job here is.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct Handle
    {
        public ulong Group;
        public ulong Version;
    }

    /// <summary>Unity.Jobs.LowLevel.Unsafe.JobRanges. Unity's code reads the first and last index from Range itself.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct Ranges
    {
        public int BatchSize;
        public int Jobs;
        public int Length;
        public int* Range;
    }

    const int kModeRun = 0;

    static readonly List<JobKind> s_Kinds = new();
    static readonly Queue<uint> s_Exceptions = new();
    static int s_Running;

    /// <summary>The job that runs as machine code now. It isn't in a stack trace.</summary>
    public static string? Compiled { get; private set; }

    public static void Register(EngineCalls engine)
    {
        const string kJobs = "Unity.Jobs.LowLevel.Unsafe.JobsUtility::";
        engine.Answer(kJobs + "CreateJobReflectionData", (delegate* unmanaged<nint, nint, nint, nint, nint, nint>)&CreateKind);
        engine.Answer(kJobs + "Schedule_Injected", (delegate* unmanaged<Parameters*, Handle*, void>)&Schedule);
        engine.Answer(kJobs + "ScheduleParallelFor_Injected", (delegate* unmanaged<Parameters*, int, int, Handle*, void>)&ScheduleFor);
        engine.Answer(kJobs + "ScheduleParallelForDeferArraySize_Injected", (delegate* unmanaged<Parameters*, int, byte*, void*, Handle*, void>)&ScheduleDeferred);
        engine.Answer(kJobs + "GetWorkStealingRange", (delegate* unmanaged<Ranges*, int, int*, int*, byte>)&NextBatch);
        engine.Answer(kJobs + "get_IsExecutingJob", (delegate* unmanaged<byte>)&IsRunning);
        // One worker next to the main thread, which has index 0 and does all the work.
        engine.Answer(kJobs + "GetJobQueueWorkerThreadCount", (delegate* unmanaged<int>)&One);
        engine.Answer(kJobs + "get_JobWorkerMaximumCount", (delegate* unmanaged<int>)&One);
        engine.Ignore(kJobs + "get_ThreadIndex");
        engine.Answer(kJobs + "get_ThreadIndexCount", (delegate* unmanaged<int>)&Two);
        engine.Ignore(kJobs + "set_JobCompilerEnabled"); // Burst is off
        engine.Ignore(kJobs + "set_JobDebuggerEnabled"); // and so are the checks that Unity has in its editor only

        const string kHandle = "Unity.Jobs.JobHandle::";
        engine.Ignore(kHandle); // waiting for jobs, or for several: they are done
        engine.Answer(kHandle + "ScheduleBatchedJobsAndIsCompleted", (delegate* unmanaged<Handle*, byte>)&IsDone);
        engine.Answer(kHandle + "CheckFenceIsDependencyOrDidSyncFence_Injected", (delegate* unmanaged<Handle*, Handle*, byte>)&IsDependency);
    }

    /// <summary>An exception that a job threw since the last call, as a Mono object, or 0.</summary>
    public static nint TakeException()
    {
        if (!s_Exceptions.TryDequeue(out uint handle))
            return 0;
        nint exception = Mono.mono_gchandle_get_target(handle);
        Mono.mono_gchandle_free(handle);
        return exception;
    }

    /// <param name="data">The type of the job's data: the job itself, or a struct around it.</param>
    [UnmanagedCallersOnly]
    static nint CreateKind(nint data, nint job, nint execute, nint function1, nint function2)
    {
        nint type = Mono.mono_class_from_mono_type(Mono.mono_reflection_type_get_type(data));
        uint align;
        var arrays = new List<int>();
        FindArrays(type, 0, arrays);
        string signature = Mono.ReadString(TestHost.CallRunner("Signature", execute))!;
        s_Kinds.Add(new JobKind(Mono.mono_gchandle_new(execute, pinned: 0), CompiledJobs.Find(signature), Mono.ReadObject(job)!.Replace('+', '.'),
            Mono.mono_class_value_size(type, &align), arrays.ToArray()));
        return s_Kinds.Count;
    }

    static void FindArrays(nint type, int start, List<int> arrays)
    {
        if (Is(Mono.mono_class_get_name(type), "NativeArray`1"u8) && Is(Mono.mono_class_get_namespace(type), "Unity.Collections"u8))
            arrays.Add(start);
        else
            foreach ((nint field, int offset) in Mono.Fields(type))
                if (Mono.IsStruct(field))
                    FindArrays(Mono.mono_class_from_mono_type(field), start + offset, arrays);

        static bool Is(byte* name, ReadOnlySpan<byte> expected) => MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name).SequenceEqual(expected);
    }

    [UnmanagedCallersOnly]
    static void Schedule(Parameters* job, Handle* handle) => Run(job, 1, 1, handle);

    [UnmanagedCallersOnly]
    static void ScheduleFor(Parameters* job, int length, int batch, Handle* handle) => Run(job, length, batch, handle);

    /// <param name="list">A list that was filled after the job was scheduled: a pointer, then its length.</param>
    [UnmanagedCallersOnly]
    static void ScheduleDeferred(Parameters* job, int batch, byte* list, void* safety, Handle* handle)
    {
        int length;
        EngineMemory.Copy(&length, list + sizeof(nint), sizeof(int));
        Run(job, length, batch, handle);
    }

    static void Run(Parameters* job, int length, int batch, Handle* handle)
    {
        *handle = default;
        JobKind kind = s_Kinds[(int)job->Kind - 1];
        // As in the game, what a scheduled job writes to its own fields is lost. Run() works on the original.
        byte* copy = null;
        byte* data = job->Data;
        if (job->Mode != kModeRun)
        {
            data = copy = (byte*)NativeMemory.AlignedAlloc((nuint)kind.Size, 16);
            NativeMemory.Copy(job->Data, copy, (nuint)kind.Size);
        }
        foreach (int offset in kind.Arrays)
            Resolve(data + offset);

        int* range = stackalloc int[] { 0, length, 0 };
        var ranges = new Ranges { BatchSize = Math.Max(batch, 1), Jobs = 1, Length = length, Range = range };
        nint nothing = 0;
        int index = 0;
        nint exception = 0;
        string? before = Compiled; // a job can run others
        Compiled = kind.Compiled == 0 ? null : kind.Name;
        s_Running++;
        if (kind.Compiled != 0)
            ((delegate* unmanaged<void*, nint, nint, Ranges*, int, void>)kind.Compiled)(data, nothing, nothing, &ranges, index);
        else
        {
            void** args = stackalloc void*[] { data, &nothing, &nothing, &ranges, &index };
            Mono.mono_runtime_delegate_invoke(Mono.mono_gchandle_get_target(kind.Execute), args, &exception);
        }
        s_Running--;
        Compiled = before;
        if (exception != 0)
            s_Exceptions.Enqueue(Mono.mono_gchandle_new(exception, pinned: 0));
        NativeMemory.AlignedFree(copy);
    }

    /// <summary>
    /// A NativeArray from NativeList.AsDeferredJobArray() points to the list plus one byte, because the list may still
    /// grow until the job starts. The engine fills in the real pointer and length at that moment.
    /// </summary>
    static void Resolve(byte* array)
    {
        nint pointer = *(nint*)array;
        if ((pointer & 1) == 0)
            return;
        EngineMemory.Copy(array, (void*)(pointer - 1), sizeof(nint) + sizeof(int));
    }

    /// <summary>Hands out a parallel job's indices in batches, as the engine does.</summary>
    [UnmanagedCallersOnly]
    static byte NextBatch(Ranges* ranges, int job, int* begin, int* end)
    {
        int* next = &ranges->Range[2];
        *begin = *next;
        *end = *next = Math.Min(*next + ranges->BatchSize, ranges->Length);
        return (byte)(*begin < *end ? 1 : 0);
    }

    [UnmanagedCallersOnly]
    static byte IsRunning() => (byte)(s_Running > 0 ? 1 : 0);

    [UnmanagedCallersOnly]
    static byte IsDone(Handle* job) => 1;

    [UnmanagedCallersOnly]
    static byte IsDependency(Handle* job, Handle* dependsOn) => 1;

    [UnmanagedCallersOnly]
    static int One() => 1;

    [UnmanagedCallersOnly]
    static int Two() => 2;
}
