using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Onisha.Compiler;

namespace Onisha;

/// <summary>
/// Lock-free, fixed-size compilation caches copied from Regine using inline XxHash64:
/// <list type="bullet">
///   <item><b>Bytecode / Core cache</b> (<see cref="MaxSize"/>, default 1024): direct-mapped cache for parsed AST, prefilters, specialized SIMD matchers, and Tier-0 bytecode.</item>
///   <item><b>Tier-1 IL cache</b> (<see cref="IlMaxSize"/>, default 256): 4-way set-associative cache bounding live <c>DynamicMethod</c> artifacts so native JIT code-heap memory stays strictly capped.</item>
/// </list>
/// </summary>
public static class OnigCache
{
    public const int DefaultMaxSize = 1024;
    public const int DefaultIlMaxSize = 512;

    private sealed class BytecodeCacheEntry
    {
        public readonly ulong Hash;
        public readonly string Pattern;
        public readonly OnigPatternOptions PatternOptions;
        public readonly OnigExecutionMode Mode;
        public readonly bool DisableIl;
        public readonly int MaxIlExpandedNodes;
        public readonly int BacktrackBudget;
        public readonly int TierUpThreshold;
        public readonly long MaxWork;
        public readonly int MaxPatternLength;
        public readonly int MaxNestingDepth;
        public readonly int MaxCaptureGroups;
        public readonly CompiledOnigCore Core;

        public BytecodeCacheEntry(
            ulong hash,
            string pattern,
            OnigPatternOptions patternOptions,
            OnigOptions options,
            CompiledOnigCore core)
        {
            Hash = hash;
            Pattern = pattern;
            PatternOptions = patternOptions;
            Mode = options.ExecutionMode;
            DisableIl = options.DisableIlCompilation;
            MaxIlExpandedNodes = options.MaxIlExpandedNodes;
            BacktrackBudget = options.BacktrackBudget;
            TierUpThreshold = options.TierUpThreshold;
            MaxWork = options.MaxWork;
            MaxPatternLength = options.MaxPatternLength;
            MaxNestingDepth = options.MaxNestingDepth;
            MaxCaptureGroups = options.MaxCaptureGroups;
            Core = core;
        }
    }

    private sealed class IlCacheEntry
    {
        public readonly ulong Hash;
        public readonly string Pattern;
        public readonly OnigPatternOptions PatternOptions;
        public readonly int MaxIlExpandedNodes;
        public readonly CompiledIlArtifact Artifact;
        public readonly CompiledOnigCore? Owner;

        public IlCacheEntry(
            ulong hash,
            string pattern,
            OnigPatternOptions patternOptions,
            int maxIlExpandedNodes,
            CompiledIlArtifact artifact,
            CompiledOnigCore? owner)
        {
            Hash = hash;
            Pattern = pattern;
            PatternOptions = patternOptions;
            MaxIlExpandedNodes = maxIlExpandedNodes;
            Artifact = artifact;
            Owner = owner;
        }
    }

    private const int IlAssociativity = 4;

    private static volatile BytecodeCacheEntry?[] s_bytecodeTable = new BytecodeCacheEntry?[DefaultMaxSize];
    private static volatile IlCacheEntry?[] s_ilTable = new IlCacheEntry?[DefaultIlMaxSize];
    private static int s_ilEvictClock;

    /// <summary>Number of direct-mapped slots in the Bytecode / Core cache (default 1024). 0 disables caching.</summary>
    public static int MaxSize
    {
        get => s_bytecodeTable.Length;
        set
        {
            int newSize = Math.Max(0, value);
            if (newSize == s_bytecodeTable.Length) return;
            s_bytecodeTable = newSize > 0 ? new BytecodeCacheEntry?[newSize] : [];
        }
    }

    /// <summary>Number of 4-way set-associative slots in the Tier-1 IL cache (default 256). 0 disables IL caching.</summary>
    public static int IlMaxSize
    {
        get => s_ilTable.Length;
        set
        {
            int newSize = Math.Max(0, value);
            var old = Interlocked.Exchange(ref s_ilTable, newSize > 0 ? new IlCacheEntry?[newSize] : []);
            EvictAllIlEntries(old);
        }
    }

    public static int Count
    {
        get
        {
            var table = s_bytecodeTable;
            int count = 0;
            for (int i = 0; i < table.Length; i++)
                if (Volatile.Read(ref table[i]) is not null) count++;
            return count;
        }
    }

    public static int IlCount
    {
        get
        {
            var table = s_ilTable;
            int count = 0;
            for (int i = 0; i < table.Length; i++)
                if (Volatile.Read(ref table[i]) is not null) count++;
            return count;
        }
    }

    public static void Clear()
    {
        ClearBytecodeCache();
        ClearIlCache();
    }

    public static void ClearBytecodeCache()
    {
        var table = s_bytecodeTable;
        for (int i = 0; i < table.Length; i++)
            Volatile.Write(ref table[i], null);
    }

    public static void ClearIlCache()
    {
        EvictAllIlEntries(s_ilTable);
    }

    private static void EvictAllIlEntries(IlCacheEntry?[] table)
    {
        for (int i = 0; i < table.Length; i++)
        {
            var prev = Interlocked.Exchange(ref table[i], null);
            if (prev is not null)
                prev.Owner?.EvictIl(prev.Artifact);
        }
    }

    internal static bool TryGetOrCompile(
        string pattern,
        OnigPatternOptions patternOptions,
        OnigOptions options,
        out CompiledOnigCore? core,
        out OnigDiagnostic diagnostic)
    {
        var table = s_bytecodeTable;
        int len = table.Length;
        if (len == 0)
            return CompiledOnigCore.TryCreate(pattern, patternOptions, options, isCached: false, out core, out diagnostic);

        ulong hash = HashBytecodeKey(pattern, patternOptions, options);
        int slot = GetSlot(hash, len);

        var entry = Volatile.Read(ref table[slot]);
        if (entry is not null
            && entry.Hash == hash
            && entry.PatternOptions == patternOptions
            && entry.Mode == options.ExecutionMode
            && entry.DisableIl == options.DisableIlCompilation
            && entry.MaxIlExpandedNodes == options.MaxIlExpandedNodes
            && entry.BacktrackBudget == options.BacktrackBudget
            && entry.TierUpThreshold == options.TierUpThreshold
            && entry.MaxWork == options.MaxWork
            && entry.MaxPatternLength == options.MaxPatternLength
            && entry.MaxNestingDepth == options.MaxNestingDepth
            && entry.MaxCaptureGroups == options.MaxCaptureGroups
            && string.Equals(entry.Pattern, pattern, StringComparison.Ordinal))
        {
            core = entry.Core;
            diagnostic = default;
            return true;
        }

        if (!CompiledOnigCore.TryCreate(pattern, patternOptions, options, isCached: true, out core, out diagnostic))
            return false;

        Volatile.Write(ref table[slot], new BytecodeCacheEntry(hash, pattern, patternOptions, options, core!));
        return true;
    }

    internal static CompiledIlArtifact? TryGetCachedIl(
        string pattern,
        OnigPatternOptions patternOptions,
        int maxIlExpandedNodes,
        CompiledOnigCore requester)
    {
        var table = s_ilTable;
        int len = table.Length;
        if (len == 0) return null;

        ulong hash = HashIlKey(pattern, patternOptions, maxIlExpandedNodes);
        GetIlSetRange(hash, len, out int setBase, out int ways);

        for (int w = 0; w < ways; w++)
        {
            int slot = setBase + w;
            var entry = Volatile.Read(ref table[slot]);
            if (entry is not null
                && entry.Hash == hash
                && entry.PatternOptions == patternOptions
                && entry.MaxIlExpandedNodes == maxIlExpandedNodes
                && string.Equals(entry.Pattern, pattern, StringComparison.Ordinal))
            {
                if (!ReferenceEquals(entry.Owner, requester))
                {
                    Volatile.Write(ref table[slot], new IlCacheEntry(hash, pattern, patternOptions, maxIlExpandedNodes, entry.Artifact, requester));
                }
                return entry.Artifact;
            }
        }
        return null;
    }

    internal static void StoreCachedIl(
        string pattern,
        OnigPatternOptions patternOptions,
        int maxIlExpandedNodes,
        CompiledIlArtifact artifact,
        CompiledOnigCore owner)
    {
        var table = s_ilTable;
        int len = table.Length;
        if (len == 0) return;

        ulong hash = HashIlKey(pattern, patternOptions, maxIlExpandedNodes);
        GetIlSetRange(hash, len, out int setBase, out int ways);
        var newEntry = new IlCacheEntry(hash, pattern, patternOptions, maxIlExpandedNodes, artifact, owner);

        for (int w = 0; w < ways; w++)
        {
            int slot = setBase + w;
            var existing = Volatile.Read(ref table[slot]);
            if (existing is null)
            {
                if (Interlocked.CompareExchange(ref table[slot], newEntry, null) is null)
                    return;
            }
            else if (existing.Hash == hash
                && existing.PatternOptions == patternOptions
                && existing.MaxIlExpandedNodes == maxIlExpandedNodes
                && string.Equals(existing.Pattern, pattern, StringComparison.Ordinal))
            {
                var prevSame = Interlocked.Exchange(ref table[slot], newEntry);
                if (prevSame is not null
                    && !ReferenceEquals(prevSame.Artifact, artifact)
                    && !ReferenceEquals(prevSame.Owner, owner))
                {
                    prevSame.Owner?.EvictIl(prevSame.Artifact);
                }
                return;
            }
        }

        int victimSlot = setBase + (int)((uint)Interlocked.Increment(ref s_ilEvictClock) % (uint)ways);
        var prev = Interlocked.Exchange(ref table[victimSlot], newEntry);
        if (prev is not null
            && !ReferenceEquals(prev.Artifact, artifact)
            && !ReferenceEquals(prev.Owner, owner))
        {
            prev.Owner?.EvictIl(prev.Artifact);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetIlSetRange(ulong hash, int tableLength, out int setBase, out int ways)
    {
        if (tableLength <= IlAssociativity)
        {
            setBase = 0;
            ways = tableLength;
            return;
        }
        int setCount = tableLength / IlAssociativity;
        setBase = GetSlot(hash, setCount) * IlAssociativity;
        ways = IlAssociativity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetSlot(ulong hash, int tableLength) =>
        (tableLength & (tableLength - 1)) == 0
            ? (int)(hash & (ulong)(tableLength - 1))
            : (int)(hash % (uint)tableLength);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashBytecodeKey(string pattern, OnigPatternOptions patternOptions, OnigOptions options)
    {
        ulong seed = (ulong)(uint)patternOptions
            | ((ulong)(byte)options.ExecutionMode << 8)
            | ((options.DisableIlCompilation ? 1UL : 0UL) << 16)
            | ((ulong)(uint)options.MaxIlExpandedNodes << 24)
            ^ ((ulong)(uint)options.BacktrackBudget * 0x9E3779B185EBCA87UL)
            ^ ((ulong)(uint)options.TierUpThreshold * 0xC2B2AE3D27D4EB4FUL)
            ^ ((ulong)options.MaxWork * 0x165667B19E3779F9UL)
            ^ ((ulong)(uint)options.MaxPatternLength * 0x27D4EB2F165667C5UL);
        return XxHash64(MemoryMarshal.AsBytes(pattern.AsSpan()), seed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashIlKey(string pattern, OnigPatternOptions patternOptions, int maxIlExpandedNodes)
    {
        ulong seed = 0x517CC1B727220A95UL
            ^ (ulong)(uint)patternOptions
            ^ ((ulong)(uint)maxIlExpandedNodes * 0x9E3779B185EBCA87UL);
        return XxHash64(MemoryMarshal.AsBytes(pattern.AsSpan()), seed);
    }

    private const ulong Prime64_1 = 0x9E3779B185EBCA87UL;
    private const ulong Prime64_2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong Prime64_3 = 0x165667B19E3779F9UL;
    private const ulong Prime64_4 = 0x85EBCA77C2B2AE63UL;
    private const ulong Prime64_5 = 0x27D4EB2F165667C5UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong XxHash64(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        int len = data.Length;
        ref byte p = ref MemoryMarshal.GetReference(data);
        int i = 0;
        ulong hash;

        if (len >= 32)
        {
            ulong v1 = seed + Prime64_1 + Prime64_2;
            ulong v2 = seed + Prime64_2;
            ulong v3 = seed;
            ulong v4 = seed - Prime64_1;
            int limit = len - 32;
            do
            {
                v1 = Round64(v1, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i)));
                v2 = Round64(v2, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i + 8)));
                v3 = Round64(v3, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i + 16)));
                v4 = Round64(v4, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i + 24)));
                i += 32;
            } while (i <= limit);

            hash = Polyfill.RotateLeft(v1, 1)
                 + Polyfill.RotateLeft(v2, 7)
                 + Polyfill.RotateLeft(v3, 12)
                 + Polyfill.RotateLeft(v4, 18);
            hash = MergeRound64(hash, v1);
            hash = MergeRound64(hash, v2);
            hash = MergeRound64(hash, v3);
            hash = MergeRound64(hash, v4);
        }
        else
        {
            hash = seed + Prime64_5;
        }

        hash += (ulong)len;

        while (i + 8 <= len)
        {
            ulong k1 = Round64(0, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i)));
            hash ^= k1;
            hash = Polyfill.RotateLeft(hash, 27) * Prime64_1 + Prime64_4;
            i += 8;
        }

        if (i + 4 <= len)
        {
            hash ^= Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, i)) * Prime64_1;
            hash = Polyfill.RotateLeft(hash, 23) * Prime64_2 + Prime64_3;
            i += 4;
        }

        while (i < len)
        {
            hash ^= Unsafe.Add(ref p, i) * Prime64_5;
            hash = Polyfill.RotateLeft(hash, 11) * Prime64_1;
            i++;
        }

        hash ^= hash >> 33;
        hash *= Prime64_2;
        hash ^= hash >> 29;
        hash *= Prime64_3;
        hash ^= hash >> 32;
        return hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Round64(ulong acc, ulong lane)
    {
        acc += lane * Prime64_2;
        acc = Polyfill.RotateLeft(acc, 31);
        return acc * Prime64_1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MergeRound64(ulong acc, ulong val)
    {
        acc ^= Round64(0, val);
        return acc * Prime64_1 + Prime64_4;
    }
}
