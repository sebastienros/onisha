#if NETSTANDARD2_0
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
    internal sealed class RequiredMemberAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
    internal sealed class CompilerFeatureRequiredAttribute : Attribute
    {
        public CompilerFeatureRequiredAttribute(string featureName) => FeatureName = featureName;
        public string FeatureName { get; }
        public bool IsOptional { get; init; }
        public const string RefStructs = nameof(RefStructs);
        public const string RequiredMembers = nameof(RequiredMembers);
    }

    [AttributeUsage(AttributeTargets.Module | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Constructor | AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Event, Inherited = false)]
    internal sealed class SkipLocalsInitAttribute : Attribute { }
}

namespace System.Diagnostics.CodeAnalysis
{
    [AttributeUsage(AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
    internal sealed class SetsRequiredMembersAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
    internal sealed class NotNullWhenAttribute : Attribute
    {
        public NotNullWhenAttribute(bool returnValue) => ReturnValue = returnValue;
        public bool ReturnValue { get; }
    }
}

namespace System
{
    internal readonly struct Index : IEquatable<Index>
    {
        private readonly int _value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Index(int value, bool fromEnd = false) => _value = fromEnd ? ~value : value;
        private Index(int value) => _value = value;
        public int Value => _value < 0 ? ~_value : _value;
        public bool IsFromEnd => _value < 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetOffset(int length) => _value < 0 ? _value + length + 1 : _value;
        public static Index FromStart(int value) => new(value);
        public static Index FromEnd(int value) => new(~value);
        public static implicit operator Index(int value) => FromStart(value);
        public bool Equals(Index other) => _value == other._value;
        public override bool Equals(object? obj) => obj is Index other && _value == other._value;
        public override int GetHashCode() => _value;
    }

    internal readonly struct Range : IEquatable<Range>
    {
        public Index Start { get; }
        public Index End { get; }
        public Range(Index start, Index end) { Start = start; End = end; }
        public static Range StartAt(Index start) => new(start, Index.FromEnd(0));
        public static Range EndAt(Index end) => new(Index.FromStart(0), end);
        public static Range All => new(Index.FromStart(0), Index.FromEnd(0));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public (int Offset, int Length) GetOffsetAndLength(int length)
        {
            int start = Start.GetOffset(length);
            int end = End.GetOffset(length);
            if ((uint)end > (uint)length || (uint)start > (uint)end)
                throw new ArgumentOutOfRangeException(nameof(length));
            return (start, end - start);
        }
        public bool Equals(Range other) => other.Start.Equals(Start) && other.End.Equals(End);
        public override bool Equals(object? obj) => obj is Range other && Equals(other);
        public override int GetHashCode() => Start.GetHashCode() * 31 + End.GetHashCode();
    }
}
#endif

namespace Onisha
{
internal static class Polyfill
{
#if NETSTANDARD2_0
    internal const System.Runtime.CompilerServices.MethodImplOptions AggressiveOptimization = (System.Runtime.CompilerServices.MethodImplOptions)0;
#else
    internal const System.Runtime.CompilerServices.MethodImplOptions AggressiveOptimization = System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization;
#endif

    internal static bool IsDynamicCodeSupported
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
#if NETSTANDARD2_0
            // DynamicMethod is supported on .NET Framework 4.x and JIT runtimes running the netstandard2.0 asset.
            return true;
#else
            return System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;
#endif
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfNull(object? argument, string? paramName = null)
    {
#if NETSTANDARD2_0
        if (argument is null) throw new ArgumentNullException(paramName);
#else
        ArgumentNullException.ThrowIfNull(argument, paramName);
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool TryEnsureSufficientExecutionStack()
    {
#if NETSTANDARD2_0
        try
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            return true;
        }
        catch (InsufficientExecutionStackException)
        {
            return false;
        }
#else
        return System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack();
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static ulong RotateLeft(ulong value, int offset)
    {
#if NETSTANDARD2_0
        return (value << offset) | (value >> (64 - offset));
#else
        return System.Numerics.BitOperations.RotateLeft(value, offset);
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static int PopCount(ulong value)
    {
#if NETSTANDARD2_0
        value -= (value >> 1) & 0x5555555555555555UL;
        value = (value & 0x3333333333333333UL) + ((value >> 2) & 0x3333333333333333UL);
        return (int)((((value + (value >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >> 56);
#else
        return System.Numerics.BitOperations.PopCount(value);
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static int TrailingZeroCount(ulong value)
    {
#if NETSTANDARD2_0
        if (value == 0) return 64;
        ulong isolated = value & (0UL - value);
        // De Bruijn 64-bit sequence
        return DeBruijn64[((isolated * 0x03F79D71B4CB0A89UL) >> 58)];
#else
        return System.Numerics.BitOperations.TrailingZeroCount(value);
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static int TrailingZeroCount(uint value)
    {
#if NETSTANDARD2_0
        if (value == 0) return 32;
        uint isolated = value & (0U - value);
        return DeBruijn32[(isolated * 0x077CB531U) >> 27];
#else
        return System.Numerics.BitOperations.TrailingZeroCount(value);
#endif
    }

#if NETSTANDARD2_0
    private static readonly byte[] DeBruijn64 =
    [
        0, 1, 48, 2, 57, 49, 28, 3, 61, 58, 50, 42, 38, 29, 17, 4,
        62, 55, 59, 36, 53, 51, 43, 22, 45, 39, 33, 30, 24, 18, 12, 5,
        63, 47, 56, 27, 60, 41, 37, 16, 54, 35, 52, 21, 44, 32, 23, 11,
        46, 26, 40, 15, 34, 20, 31, 10, 25, 14, 19, 9, 13, 8, 7, 6
    ];

    private static readonly byte[] DeBruijn32 =
    [
        0, 1, 28, 2, 29, 14, 24, 3, 30, 22, 20, 15, 25, 17, 4, 8,
        31, 27, 13, 23, 21, 19, 16, 7, 26, 12, 18, 6, 11, 5, 10, 9
    ];
#endif

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool IsAsciiDigit(char c) => (uint)(c - '0') <= 9;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool IsAsciiLetter(char c) => (uint)((c | 0x20) - 'a') <= 25;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool IsAsciiHexDigit(char c) => (uint)(c - '0') <= 9 || (uint)((c | 0x20) - 'a') <= 5;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static ref T GetArrayDataReference<T>(T[] array)
    {
#if NETSTANDARD2_0
        return ref System.Runtime.InteropServices.MemoryMarshal.GetReference(array.AsSpan());
#else
        return ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(array);
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool TryParseInt(ReadOnlySpan<char> span, System.Globalization.NumberStyles styles, out int value)
    {
#if NETSTANDARD2_0
        return int.TryParse(span.ToString(), styles, System.Globalization.CultureInfo.InvariantCulture, out value);
#else
        return int.TryParse(span, styles, System.Globalization.CultureInfo.InvariantCulture, out value);
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static int HashBytes(ReadOnlySpan<byte> bytes)
    {
        ulong h = OnigCache.XxHash64(bytes);
        return (int)(h ^ (h >> 32));
    }
}
}
