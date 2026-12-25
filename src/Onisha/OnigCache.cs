using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if !NETSTANDARD2_0
using MicroJit.Ir;
using MicroJit.Runtime;
#endif
using Onisha.Compiler;

namespace Onisha;

/// <summary>
/// Lock-free, fixed-size compilation caches copied from Regine using inline XxHash64:
/// <list type="bullet">
///   <item><b>Bytecode / Core cache</b> (<see cref="MaxSize"/>, default 1024): direct-mapped cache for parsed AST, prefilters, specialized SIMD matchers, and Tier-0 bytecode.</item>
///   <item><b>Tier-2 IL cache</b> (<see cref="IlMaxSize"/>, default 512): 4-way set-associative cache bounding live <c>DynamicMethod</c> artifacts so native JIT code-heap memory stays strictly capped.</item>
///   <item><b>Tier-1 MicroJit cache</b> (<see cref="MicroJitMaxSize"/>, default 256): 4-way set-associative cache bounding live native MicroJit modules with atomic ref-counted deterministic disposal, automatic Gen2 GC idle reclamation, and rotatable executable slab unmapping.</item>
/// </list>
/// </summary>
public static class OnigCache
{
    public const int DefaultMaxSize = 1024;
    public const int DefaultIlMaxSize = 512;
    public const int DefaultMicroJitMaxSize = 256;

    private sealed class BytecodeCacheEntry
    {
        public readonly ulong Hash;
        public readonly string Pattern;
        public readonly OnigPatternOptions PatternOptions;
        public readonly OnigExecutionMode Mode;
        public readonly bool DisableIl;
        public readonly bool DisableMicroJit;
        public readonly int MaxIlExpandedNodes;
        public readonly int BacktrackBudget;
        public readonly int TierUpThreshold;
        public readonly int IlTierUpThreshold;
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
            DisableMicroJit = options.DisableMicroJitCompilation;
            MaxIlExpandedNodes = options.MaxIlExpandedNodes;
            BacktrackBudget = options.BacktrackBudget;
            TierUpThreshold = options.TierUpThreshold;
            IlTierUpThreshold = options.IlTierUpThreshold;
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

    private sealed class MicroJitCacheEntry
    {
        public readonly ulong Hash;
        public readonly string Pattern;
        public readonly OnigPatternOptions PatternOptions;
        public readonly CompiledMicroJitArtifact Artifact;
        private CompiledOnigCore? _primaryOwner;
        private List<CompiledOnigCore>? _extraOwners;
        private bool _evicted;

        public MicroJitCacheEntry(
            ulong hash,
            string pattern,
            OnigPatternOptions patternOptions,
            CompiledMicroJitArtifact artifact,
            CompiledOnigCore? owner)
        {
            Hash = hash;
            Pattern = pattern;
            PatternOptions = patternOptions;
            Artifact = artifact;
            _primaryOwner = owner;
        }

        public bool TryAttachOwner(CompiledOnigCore requester)
        {
            lock (this)
            {
                if (_evicted || !Artifact.TryAddOwner())
                    return false;

                if (ReferenceEquals(_primaryOwner, requester))
                    return true;
                if (_primaryOwner is null)
                {
                    _primaryOwner = requester;
                    return true;
                }

                _extraOwners ??= new List<CompiledOnigCore>(2);
                if (!_extraOwners.Contains(requester))
                    _extraOwners.Add(requester);
                return true;
            }
        }

        public bool DetachOwnerAndCheckEmpty(CompiledOnigCore owner)
        {
            lock (this)
            {
                if (_evicted)
                    return false;

                if (ReferenceEquals(_primaryOwner, owner))
                {
                    if (_extraOwners is { Count: > 0 })
                    {
                        int last = _extraOwners.Count - 1;
                        _primaryOwner = _extraOwners[last];
                        _extraOwners.RemoveAt(last);
                    }
                    else
                    {
                        _primaryOwner = null;
                    }
                }
                else
                {
                    _extraOwners?.Remove(owner);
                }

                bool empty = _primaryOwner is null && (_extraOwners is null || _extraOwners.Count == 0);
                if (empty) _evicted = true;
                return empty;
            }
        }

        public void EvictAllOwners(CompiledOnigCore? exclude = null)
        {
            CompiledOnigCore? primary;
            CompiledOnigCore[]? extras = null;
            lock (this)
            {
                _evicted = true;
                primary = _primaryOwner;
                _primaryOwner = null;
                if (_extraOwners is { Count: > 0 })
                {
                    extras = _extraOwners.ToArray();
                    _extraOwners.Clear();
                }
            }

            if (primary is not null && !ReferenceEquals(primary, exclude))
                primary.EvictMicroJit(Artifact);
            if (extras is not null)
            {
                for (int i = 0; i < extras.Length; i++)
                {
                    if (!ReferenceEquals(extras[i], exclude))
                        extras[i].EvictMicroJit(Artifact);
                }
            }
        }

        public void DemoteAllOwners()
        {
            CompiledOnigCore? primary;
            CompiledOnigCore[]? extras = null;
            lock (this)
            {
                _evicted = true;
                primary = _primaryOwner;
                _primaryOwner = null;
                if (_extraOwners is { Count: > 0 })
                {
                    extras = _extraOwners.ToArray();
                    _extraOwners.Clear();
                }
            }

            primary?.DemoteIdleMicroJit(Artifact);
            if (extras is not null)
            {
                for (int i = 0; i < extras.Length; i++)
                    extras[i].DemoteIdleMicroJit(Artifact);
            }
        }
    }

    private const int IlAssociativity = 4;

    private static volatile BytecodeCacheEntry?[] s_bytecodeTable = new BytecodeCacheEntry?[DefaultMaxSize];
    private static volatile IlCacheEntry?[] s_ilTable = new IlCacheEntry?[DefaultIlMaxSize];
    private static int s_ilEvictClock;
    private static volatile MicroJitCacheEntry?[] s_microJitTable = new MicroJitCacheEntry?[DefaultMicroJitMaxSize];
    private static int s_microJitEvictClock;

    // Monotonic epoch incremented on each Gen2 GC to detect and reclaim idle cached MicroJit native modules.
    internal static int s_gcEpoch = 1;

#if !NETSTANDARD2_0
    private static readonly object s_arenaLock = new();
    private static CodeArena? s_microJitArena;
    private static int s_activeCompiles;
    private static int s_gcSentinelInstalled;

    private sealed class Gen2GcSentinel
    {
        private int _lastGen2Count = GC.CollectionCount(2);

        ~Gen2GcSentinel()
        {
            if (Environment.HasShutdownStarted)
                return;

            int gen2 = GC.CollectionCount(2);
            if (gen2 != _lastGen2Count)
            {
                _lastGen2Count = gen2;
                OnGen2Collection();
            }

            GC.ReRegisterForFinalize(this);
        }
    }

    private static void EnsureGcSentinel()
    {
        if (Volatile.Read(ref s_gcSentinelInstalled) == 0
            && Interlocked.CompareExchange(ref s_gcSentinelInstalled, 1, 0) == 0)
        {
            _ = new Gen2GcSentinel();
        }
    }

    internal static CompiledModule CompileNativeModule(IrModule irModule)
    {
        EnsureGcSentinel();
        Interlocked.Increment(ref s_activeCompiles);
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                CodeArena arena;
                lock (s_arenaLock)
                {
                    arena = s_microJitArena ??= new CodeArena();
                }

                try
                {
                    return JitCompiler.Compile(
                        irModule,
                        helpers: null,
                        new CompilationOptions
                        {
                            Backend = JitBackendKind.NativeJit,
                            RetainIr = false,
                            CodeArena = arena,
                        });
                }
                catch (ObjectDisposedException) when (attempt == 0)
                {
                    // Arena rotated concurrently; retry with a fresh arena.
                }
            }

            return JitCompiler.Compile(
                irModule,
                helpers: null,
                new CompilationOptions
                {
                    Backend = JitBackendKind.NativeJit,
                    RetainIr = false,
                });
        }
        finally
        {
            Interlocked.Decrement(ref s_activeCompiles);
        }
    }

    internal static CodeArenaStats GetMicroJitArenaStats()
    {
        lock (s_arenaLock)
        {
            return s_microJitArena is { } arena ? arena.GetStats() : default;
        }
    }

    internal static void TryReclaimIdleArenaIfEmpty()
    {
        if (Volatile.Read(ref s_activeCompiles) > 0)
            return;

        CodeArena? toDispose = null;
        lock (s_arenaLock)
        {
            if (Volatile.Read(ref s_activeCompiles) == 0 && s_microJitArena is { } arena)
            {
                var stats = arena.GetStats();
                if (stats.LiveBlockCount == 0 && stats.ActiveSlabCount > 0)
                {
                    s_microJitArena = null;
                    toDispose = arena;
                }
            }
        }
        toDispose?.Dispose();
    }

    private static void OnGen2Collection()
    {
        int prevEpoch = Interlocked.Increment(ref s_gcEpoch) - 1;
        var memInfo = GC.GetGCMemoryInfo();
        bool highMemoryPressure = memInfo.HighMemoryLoadThresholdBytes > 0
            && memInfo.MemoryLoadBytes >= (memInfo.HighMemoryLoadThresholdBytes * 85L) / 100L;

        // Evict cached MicroJit native modules that were unused across an entire Gen2 GC cycle
        // (or immediately under high memory pressure). Their owning cores demote cleanly to Tier-0
        // and can re-tier-up seamlessly if ever used again.
        var table = s_microJitTable;
        for (int i = 0; i < table.Length; i++)
        {
            var entry = Volatile.Read(ref table[i]);
            if (entry is null) continue;

            int lastUsed = entry.Artifact.LastUsedEpoch;
            if (lastUsed < prevEpoch || (highMemoryPressure && lastUsed <= prevEpoch))
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref table[i], null, entry), entry))
                {
                    entry.DemoteAllOwners();
                    entry.Artifact.ReleaseOwner();
                }
            }
        }

        TryReclaimIdleArenaIfEmpty();
    }
#else
    internal static void TryReclaimIdleArenaIfEmpty() { }
#endif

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

    /// <summary>Number of 4-way set-associative slots in the Tier-2 IL cache (default 512). 0 disables IL caching.</summary>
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

    /// <summary>
    /// Number of 4-way set-associative slots in the MicroJit native code cache (default 256).
    /// Bounds the number of live cached native modules; evicted or idle modules are deterministically
    /// disposed via atomic reference counting once in-flight calls complete. Setting to 0 disables MicroJit caching.
    /// </summary>
    public static int MicroJitMaxSize
    {
        get => s_microJitTable.Length;
        set
        {
            int newSize = Math.Max(0, value);
            var old = Interlocked.Exchange(ref s_microJitTable, newSize > 0 ? new MicroJitCacheEntry?[newSize] : []);
            EvictAllMicroJitEntries(old);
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

    /// <summary>Approximate number of currently occupied slots in the MicroJit native code cache.</summary>
    public static int MicroJitCount
    {
        get
        {
            var table = s_microJitTable;
            int count = 0;
            for (int i = 0; i < table.Length; i++)
                if (Volatile.Read(ref table[i]) is not null) count++;
            return count;
        }
    }

    /// <summary>Clears the Bytecode, IL, and MicroJit native caches (releasing native memory deterministically).</summary>
    public static void Clear()
    {
        ClearBytecodeCache();
        ClearIlCache();
        ClearMicroJitCache();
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

    /// <summary>Clears only the MicroJit cache, evicting and deterministically disposing cached native modules and idle executable slabs.</summary>
    public static void ClearMicroJitCache()
    {
        EvictAllMicroJitEntries(s_microJitTable);
        TryReclaimIdleArenaIfEmpty();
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

    private static void EvictAllMicroJitEntries(MicroJitCacheEntry?[] table)
    {
        for (int i = 0; i < table.Length; i++)
        {
            var prev = Interlocked.Exchange(ref table[i], null);
            if (prev is not null)
            {
                prev.EvictAllOwners();
                prev.Artifact.ReleaseOwner();
            }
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
            && entry.DisableMicroJit == options.DisableMicroJitCompilation
            && entry.MaxIlExpandedNodes == options.MaxIlExpandedNodes
            && entry.BacktrackBudget == options.BacktrackBudget
            && entry.TierUpThreshold == options.TierUpThreshold
            && entry.IlTierUpThreshold == options.IlTierUpThreshold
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

    internal static CompiledMicroJitArtifact? TryGetCachedMicroJit(
        string pattern,
        OnigPatternOptions patternOptions,
        CompiledOnigCore requester)
    {
        var table = s_microJitTable;
        int len = table.Length;
        if (len == 0) return null;

        ulong hash = HashMicroJitKey(pattern, patternOptions);
        GetIlSetRange(hash, len, out int setBase, out int ways);

        for (int w = 0; w < ways; w++)
        {
            int slot = setBase + w;
            var entry = Volatile.Read(ref table[slot]);
            if (entry is not null
                && entry.Hash == hash
                && entry.PatternOptions == patternOptions
                && string.Equals(entry.Pattern, pattern, StringComparison.Ordinal))
            {
                if (entry.TryAttachOwner(requester))
                {
                    entry.Artifact.Touch();
                    return entry.Artifact;
                }
            }
        }
        return null;
    }

    internal static void StoreCachedMicroJit(
        string pattern,
        OnigPatternOptions patternOptions,
        CompiledMicroJitArtifact artifact,
        CompiledOnigCore owner)
    {
        var table = s_microJitTable;
        int len = table.Length;
        if (len == 0) return;

        if (!artifact.TryAddOwner())
            return;

        artifact.Touch();
        ulong hash = HashMicroJitKey(pattern, patternOptions);
        GetIlSetRange(hash, len, out int setBase, out int ways);
        var newEntry = new MicroJitCacheEntry(hash, pattern, patternOptions, artifact, owner);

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
                && string.Equals(existing.Pattern, pattern, StringComparison.Ordinal))
            {
                var prevSame = Interlocked.Exchange(ref table[slot], newEntry);
                if (prevSame is not null)
                {
                    if (!ReferenceEquals(prevSame.Artifact, artifact))
                        prevSame.EvictAllOwners(exclude: owner);
                    prevSame.Artifact.ReleaseOwner();
                }
                return;
            }
        }

        int victimSlot = setBase + (int)((uint)Interlocked.Increment(ref s_microJitEvictClock) % (uint)ways);
        var prev = Interlocked.Exchange(ref table[victimSlot], newEntry);
        if (prev is not null)
        {
            if (!ReferenceEquals(prev.Artifact, artifact))
                prev.EvictAllOwners(exclude: owner);
            prev.Artifact.ReleaseOwner();
        }
    }

    internal static void RemoveCachedMicroJit(
        string pattern,
        OnigPatternOptions patternOptions,
        CompiledMicroJitArtifact expected,
        CompiledOnigCore owner)
    {
        var table = s_microJitTable;
        int len = table.Length;
        if (len == 0) return;

        ulong hash = HashMicroJitKey(pattern, patternOptions);
        GetIlSetRange(hash, len, out int setBase, out int ways);

        for (int w = 0; w < ways; w++)
        {
            int slot = setBase + w;
            var entry = Volatile.Read(ref table[slot]);
            if (entry is not null && ReferenceEquals(entry.Artifact, expected))
            {
                if (entry.DetachOwnerAndCheckEmpty(owner)
                    && ReferenceEquals(Interlocked.CompareExchange(ref table[slot], null, entry), entry))
                {
                    entry.Artifact.ReleaseOwner();
                }
                return;
            }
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
            | ((options.DisableMicroJitCompilation ? 1UL : 0UL) << 17)
            | ((ulong)(uint)options.MaxIlExpandedNodes << 24)
            ^ ((ulong)(uint)options.BacktrackBudget * 0x9E3779B185EBCA87UL)
            ^ ((ulong)(uint)options.TierUpThreshold * 0xC2B2AE3D27D4EB4FUL)
            ^ Polyfill.RotateLeft((ulong)(uint)options.IlTierUpThreshold, 37)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashMicroJitKey(string pattern, OnigPatternOptions patternOptions)
    {
        ulong seed = 0x9E3779B97F4A7C15UL ^ (ulong)(uint)patternOptions;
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
