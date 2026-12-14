using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if !NETSTANDARD2_0
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif
using Onisha.Unicode;

namespace Onisha.Simd;

/// <summary>
/// Hardware-accelerated SIMD (AVX2 / Vector256 / Vector128 / SearchValues on .NET 10 &amp; .NET 11,
/// with fast unaligned word/bitmap fallbacks on netstandard2.0 / .NET Framework 4.8.1).
/// </summary>
public static class SimdScanners
{
#if !NETSTANDARD2_0
    public static readonly SearchValues<char> AsciiWordSearchValues =
        SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz");

    public static readonly SearchValues<char> AsciiSpaceSearchValues =
        SearchValues.Create("\t\n\v\f\r ");
#endif

    public sealed class AsciiIgnoreCaseLiteral
    {
        public readonly string Original;
        public readonly char[] Lowered;
        public readonly char[] Mask;
        public readonly ushort FirstMask;
        public readonly ushort FirstLower;
        public readonly ushort LastMask;
        public readonly ushort LastLower;
        public readonly int Length;

        public AsciiIgnoreCaseLiteral(string text)
        {
            Original = text;
            Length = text.Length;
            Lowered = new char[text.Length];
            Mask = new char[text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((uint)((c | 0x20) - 'a') <= 25)
                {
                    Mask[i] = (char)0x0020;
                    Lowered[i] = (char)(c | 0x20);
                }
                else
                {
                    Mask[i] = (char)0x0000;
                    Lowered[i] = c;
                }
            }
            if (text.Length > 0)
            {
                FirstMask = Mask[0];
                FirstLower = Lowered[0];
                LastMask = Mask[text.Length - 1];
                LastLower = Lowered[text.Length - 1];
            }
        }
    }

    /// <summary>
    /// General BMP Oniguruma simple case-insensitive literal supporting 's'/'k' (ſ/K) and non-ASCII scripts
    /// via 2-anchor AVX2 SIMD (or 2-anchor scalar on netstandard2.0).
    /// </summary>
    public sealed class UnicodeIgnoreCaseLiteral
    {
        public readonly string Original;
        public readonly int Length;
        public readonly AsciiIgnoreCaseLiteral? PureAscii;
        public readonly int[] FoldedCodePoints;

        public readonly int AnchorAOff;
        public readonly byte AnchorAKind; // 1 = exact, 2 = bit-fold (v|c0)==c1, 3 = 2-char, 4 = 3-char
        public readonly ushort AnchorAC0, AnchorAC1, AnchorAC2;

        public readonly int AnchorBOff;
        public readonly byte AnchorBKind;
        public readonly ushort AnchorBC0, AnchorBC1, AnchorBC2;

        public UnicodeIgnoreCaseLiteral(string text)
        {
            Original = text;
            Length = text.Length;
            FoldedCodePoints = new int[text.Length];
            for (int i = 0; i < text.Length; i++)
                FoldedCodePoints[i] = OnigUnicode.Fold(text[i]);

            if (CanUseAsciiIgnoreCase(text))
                PureAscii = new AsciiIgnoreCaseLiteral(text);

            if (text.Length == 0) return;

            int bestA = 0, bestAScore = int.MaxValue;
            int bestB = -1, bestBScore = int.MaxValue;
            for (int i = 0; i < text.Length; i++)
            {
                int score = ScoreAnchorChar(text[i]);
                if (score < bestAScore)
                {
                    bestB = bestA;
                    bestBScore = bestAScore;
                    bestA = i;
                    bestAScore = score;
                }
                else if (i != bestA && score < bestBScore)
                {
                    bestB = i;
                    bestBScore = score;
                }
            }

            if (text.Length == 1) bestB = -1;
            else if (bestB < 0) bestB = bestA == 0 ? text.Length - 1 : 0;

            AnchorAOff = bestA;
            ClassifyAnchor(text[bestA], out AnchorAKind, out AnchorAC0, out AnchorAC1, out AnchorAC2);

            if (bestB >= 0)
            {
                AnchorBOff = bestB;
                ClassifyAnchor(text[bestB], out AnchorBKind, out AnchorBC0, out AnchorBC1, out AnchorBC2);
            }
        }

        private static int ScoreAnchorChar(char c)
        {
            var eq = OnigUnicode.CaseClass(c);
            int count = eq.Length;
            if (count > 3) return 10000 + count;
            if (count == 3) return 5000;
            if (count == 1) return c == ' ' ? 400 : 50;

            char low = (char)(c | 0x20);
            int freq = low switch
            {
                'e' => 350, 't' => 320, 'a' => 310, 'o' => 300, 'i' => 290, 'n' => 280, 'r' => 270,
                'h' => 240, 'l' => 220, 'd' => 210, 'c' => 190, 'u' => 185, 'm' => 180, 'w' => 160,
                'f' => 155, 'g' => 150, 'y' => 145, 'p' => 140, 'b' => 130, 'v' => 110, 'x' => 90,
                'j' => 85, 'q' => 80, 'z' => 75,
                _ => 120
            };
            ushort c0 = (ushort)eq[0];
            ushort c1 = (ushort)eq[1];
            ushort diff = (ushort)(c0 ^ c1);
            bool bitFold = diff != 0 && (diff & (diff - 1)) == 0 && (c0 & diff) == 0;
            return freq + (bitFold ? 0 : 15);
        }

        private static void ClassifyAnchor(char c, out byte kind, out ushort c0, out ushort c1, out ushort c2)
        {
            var eq = OnigUnicode.CaseClass(c);
            if (eq.Length <= 1)
            {
                kind = 1; c0 = c; c1 = c; c2 = c;
                return;
            }
            if (eq.Length == 2)
            {
                ushort a = (ushort)Math.Min(eq[0], eq[1]);
                ushort b = (ushort)Math.Max(eq[0], eq[1]);
                ushort diff = (ushort)(a ^ b);
                if (diff != 0 && (diff & (diff - 1)) == 0 && (a & diff) == 0)
                {
                    kind = 2; c0 = diff; c1 = b; c2 = 0;
                    return;
                }
                kind = 3; c0 = a; c1 = b; c2 = 0;
                return;
            }
            if (eq.Length == 3)
            {
                kind = 4; c0 = (ushort)eq[0]; c1 = (ushort)eq[1]; c2 = (ushort)eq[2];
                return;
            }
            kind = 0; c0 = c1 = c2 = 0;
        }
    }

    public static bool CanUseAsciiIgnoreCase(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c > 0x7F) return false;
            char low = (char)(c | 0x20);
            if (low == 's' || low == 'k') return false;
        }
        return true;
    }

    public static bool CanUseUnicodeIgnoreCaseFast(string text)
    {
        if (text.Length == 0) return false;
        int fastAnchors = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsSurrogate(c)) return false;
            var eq = OnigUnicode.CaseClass(c);
            for (int k = 0; k < eq.Length; k++)
                if (eq[k] > 0xFFFF) return false;
            if (eq.Length <= 3) fastAnchors++;
        }
        return text.Length == 1 ? fastAnchors == 1 : fastAnchors >= 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsLiteralAt(ref char textStart, int pos, string literal)
    {
        int len = literal.Length;
        ref char src = ref Unsafe.Add(ref textStart, pos);
        ref char pat = ref MemoryMarshal.GetReference(literal.AsSpan());

        if (len == 1) return src == pat;
        if (len == 2) return Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref src)) == Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref pat));
        if (len == 4) return Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref src)) == Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref pat));
        if (len == 3)
        {
            return Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref src)) == Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref pat))
                && Unsafe.Add(ref src, 2) == Unsafe.Add(ref pat, 2);
        }
#if !NETSTANDARD2_0
        return MemoryMarshal.CreateReadOnlySpan(ref src, len).SequenceEqual(literal.AsSpan());
#else
        int i = 0;
        while (i + 4 <= len)
        {
            if (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref src, i))) !=
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref pat, i))))
                return false;
            i += 4;
        }
        while (i < len)
        {
            if (Unsafe.Add(ref src, i) != Unsafe.Add(ref pat, i)) return false;
            i++;
        }
        return true;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsAsciiIgnoreCaseAt(ref char textStart, int pos, AsciiIgnoreCaseLiteral lit)
    {
        int len = lit.Length;
        ref char src = ref Unsafe.Add(ref textStart, pos);
        ref char low = ref Polyfill.GetArrayDataReference(lit.Lowered);
        ref char mask = ref Polyfill.GetArrayDataReference(lit.Mask);

        int i = 0;
#if !NETSTANDARD2_0
        if (Vector256.IsHardwareAccelerated && len >= 16)
        {
            while (i + 16 <= len)
            {
                var vSrc = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                var vMask = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref mask, i)));
                var vLow = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref low, i)));
                if ((vSrc | vMask) != vLow) return false;
                i += 16;
            }
        }
        if (Vector128.IsHardwareAccelerated && i + 8 <= len)
        {
            var vSrc = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
            var vMask = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref mask, i)));
            var vLow = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref low, i)));
            if ((vSrc | vMask) != vLow) return false;
            i += 8;
        }
#endif
        while (i + 4 <= len)
        {
            ulong s = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref src, i)));
            ulong m = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref mask, i)));
            ulong l = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref low, i)));
            if ((s | m) != l) return false;
            i += 4;
        }
        if (i + 2 <= len)
        {
            uint s = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref src, i)));
            uint m = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref mask, i)));
            uint l = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref low, i)));
            if ((s | m) != l) return false;
            i += 2;
        }
        if (i < len)
        {
            if ((Unsafe.Add(ref src, i) | Unsafe.Add(ref mask, i)) != Unsafe.Add(ref low, i)) return false;
        }
        return true;
    }

    public static bool EqualsUnicodeIgnoreCaseAt(ref char textStart, int textLen, int pos, string literal)
    {
        int nLen = literal.Length;
        if (pos + nLen > textLen) return false;
        int ti = pos;
        int pi = 0;
        while (pi < nLen)
        {
            if (ti >= textLen) return false;
            int pcp = literal[pi++];
            if (char.IsHighSurrogate((char)pcp) && pi < nLen)
            {
                pcp = 0x10000 + ((pcp & 0x3FF) << 10) + (literal[pi++] & 0x3FF);
            }
            int tcp = OnigUnicode.CodePointAt(ref textStart, textLen, ti, out int tw);
            if (ti + tw > textLen) return false;
            ti += tw;
            if (pcp != tcp && OnigUnicode.Fold(pcp) != OnigUnicode.Fold(tcp))
                return false;
        }
        return true;
    }

    public static bool EqualsUnicodeIgnoreCaseBmpAt(ref char textStart, int pos, UnicodeIgnoreCaseLiteral lit)
    {
        int len = lit.Length;
        int[] folded = lit.FoldedCodePoints;
        for (int i = 0; i < len; i++)
        {
            char c = Unsafe.Add(ref textStart, pos + i);
            if (char.IsHighSurrogate(c)) return false;
            if (OnigUnicode.Fold(c) != folded[i]) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfLiteralFast(ReadOnlySpan<char> haystack, string needle)
    {
        int nLen = needle.Length;
        if (nLen == 0) return 0;
        if (nLen > haystack.Length) return -1;
        if (nLen == 1) return haystack.IndexOf(needle[0]);
        return haystack.IndexOf(needle.AsSpan());
    }

    public static int IndexOfIgnoreCaseAscii(ReadOnlySpan<char> haystack, AsciiIgnoreCaseLiteral needle)
    {
        int nLen = needle.Length;
        int hLen = haystack.Length;
        if (nLen == 0) return 0;
        if (nLen > hLen) return -1;

        if (nLen == 1)
        {
            if (needle.FirstMask == 0)
                return haystack.IndexOf((char)needle.FirstLower);
            return haystack.IndexOfAny((char)(needle.FirstLower - 32), (char)needle.FirstLower);
        }

        ref char hRef = ref MemoryMarshal.GetReference(haystack);
        int lastStart = hLen - nLen;
        int lastOffset = nLen - 1;
        ushort fMask = needle.FirstMask;
        ushort fLow = needle.FirstLower;
        ushort lMask = needle.LastMask;
        ushort lLow = needle.LastLower;

        int i = 0;
#if !NETSTANDARD2_0
        if (Avx2.IsSupported && lastStart >= 32)
        {
            var vfMask = Vector256.Create(fMask);
            var vfLow = Vector256.Create(fLow);
            var vlMask = Vector256.Create(lMask);
            var vlLow = Vector256.Create(lLow);
            int vecLimit32 = lastStart - 31;

            while (i <= vecLimit32)
            {
                var eq0 = Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i))) | vfMask, vfLow)
                        & Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + lastOffset))) | vlMask, vlLow);
                var eq1 = Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16))) | vfMask, vfLow)
                        & Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + 16 + lastOffset))) | vlMask, vlLow);

                if ((uint)Avx2.MoveMask((eq0 | eq1).AsByte()) != 0)
                {
                    uint m0 = (uint)Avx2.MoveMask(eq0.AsByte());
                    while (m0 != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount(m0) >> 1;
                        int candidate = i + lane;
                        if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, candidate, needle))
                            return candidate;
                        m0 &= ~(3u << (lane << 1));
                    }
                    uint m1 = (uint)Avx2.MoveMask(eq1.AsByte());
                    while (m1 != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount(m1) >> 1;
                        int candidate = i + 16 + lane;
                        if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, candidate, needle))
                            return candidate;
                        m1 &= ~(3u << (lane << 1));
                    }
                }
                i += 32;
            }
        }
        if (Avx2.IsSupported && i <= lastStart - 15)
        {
            var vfMask = Vector256.Create(fMask);
            var vfLow = Vector256.Create(fLow);
            var vlMask = Vector256.Create(lMask);
            var vlLow = Vector256.Create(lLow);
            int vecLimit = lastStart - 15;
            while (i <= vecLimit)
            {
                var vFirst = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i)));
                var vLast = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + lastOffset)));
                var eq = Vector256.Equals(vFirst | vfMask, vfLow) & Vector256.Equals(vLast | vlMask, vlLow);
                uint bits = (uint)Avx2.MoveMask(eq.AsByte());
                if (bits != 0)
                {
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(bits) >> 1;
                        int candidate = i + lane;
                        if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, candidate, needle))
                            return candidate;
                        bits &= ~(3u << (lane << 1));
                    } while (bits != 0);
                }
                i += 16;
            }
        }
#endif
        for (; i <= lastStart; i++)
        {
            if ((Unsafe.Add(ref hRef, i) | fMask) == fLow &&
                (Unsafe.Add(ref hRef, i + lastOffset) | lMask) == lLow)
            {
                if (nLen == 2 || EqualsAsciiIgnoreCaseAt(ref hRef, i, needle))
                    return i;
            }
        }
        return -1;
    }

    public static int IndexOfIgnoreCaseUnicode(ReadOnlySpan<char> haystack, UnicodeIgnoreCaseLiteral needle)
    {
        if (needle.PureAscii is not null)
            return IndexOfIgnoreCaseAscii(haystack, needle.PureAscii);

        int nLen = needle.Length;
        int hLen = haystack.Length;
        if (nLen == 0) return 0;
        if (nLen > hLen) return -1;

        if (nLen == 1)
        {
            return needle.AnchorAKind switch
            {
                1 => haystack.IndexOf((char)needle.AnchorAC0),
                2 => haystack.IndexOfAny((char)(needle.AnchorAC1 ^ needle.AnchorAC0), (char)needle.AnchorAC1),
                3 => haystack.IndexOfAny((char)needle.AnchorAC0, (char)needle.AnchorAC1),
                4 => haystack.IndexOfAny((char)needle.AnchorAC0, (char)needle.AnchorAC1, (char)needle.AnchorAC2),
                _ => IndexOfIgnoreCaseScalar(haystack, needle),
            };
        }

        ref char hRef = ref MemoryMarshal.GetReference(haystack);
        int lastStart = hLen - nLen;
        int i = 0;

#if !NETSTANDARD2_0
        int offA = needle.AnchorAOff;
        int offB = needle.AnchorBOff;
        byte kindA = needle.AnchorAKind;
        byte kindB = needle.AnchorBKind;
        if (Avx2.IsSupported && kindA != 0 && kindB != 0 && lastStart >= 16)
        {
            var va0 = Vector256.Create(needle.AnchorAC0);
            var va1 = Vector256.Create(needle.AnchorAC1);
            var va2 = Vector256.Create(needle.AnchorAC2);
            var vb0 = Vector256.Create(needle.AnchorBC0);
            var vb1 = Vector256.Create(needle.AnchorBC1);
            var vb2 = Vector256.Create(needle.AnchorBC2);

            int vecLimit = lastStart - 15;
            while (i <= vecLimit)
            {
                var vA = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + offA)));
                var eqA = kindA switch
                {
                    1 => Vector256.Equals(vA, va0),
                    2 => Vector256.Equals(vA | va0, va1),
                    3 => Vector256.Equals(vA, va0) | Vector256.Equals(vA, va1),
                    _ => Vector256.Equals(vA, va0) | Vector256.Equals(vA, va1) | Vector256.Equals(vA, va2),
                };

                var vB = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref hRef, i + offB)));
                var eqB = kindB switch
                {
                    1 => Vector256.Equals(vB, vb0),
                    2 => Vector256.Equals(vB | vb0, vb1),
                    3 => Vector256.Equals(vB, vb0) | Vector256.Equals(vB, vb1),
                    _ => Vector256.Equals(vB, vb0) | Vector256.Equals(vB, vb1) | Vector256.Equals(vB, vb2),
                };

                uint bits = (uint)Avx2.MoveMask((eqA & eqB).AsByte());
                if (bits != 0)
                {
                    do
                    {
                        int lane = BitOperations.TrailingZeroCount(bits) >> 1;
                        int cand = i + lane;
                        if (EqualsUnicodeIgnoreCaseBmpAt(ref hRef, cand, needle))
                            return cand;
                        bits &= ~(3u << (lane << 1));
                    } while (bits != 0);
                }
                i += 16;
            }
        }
#endif
        for (; i <= lastStart; i++)
        {
            if (EqualsUnicodeIgnoreCaseBmpAt(ref hRef, i, needle))
                return i;
        }
        return -1;
    }

    private static int IndexOfIgnoreCaseScalar(ReadOnlySpan<char> haystack, UnicodeIgnoreCaseLiteral needle)
    {
        ref char hRef = ref MemoryMarshal.GetReference(haystack);
        int lastStart = haystack.Length - needle.Length;
        for (int i = 0; i <= lastStart; i++)
        {
            if (EqualsUnicodeIgnoreCaseBmpAt(ref hRef, i, needle))
                return i;
        }
        return -1;
    }

    public enum CharClassFastKind : byte
    {
        General = 0,
        SingleChar,
        TwoChars,
        ThreeChars,
        SingleRange,
        AsciiLetters,
        AsciiWord,
        AsciiBitmap,
        Any,
        NegatedSingleChar,
        NegatedTwoChars,
        NegatedThreeChars,
        NegatedSingleRange,
        NegatedAsciiBitmap,
        PositiveSearchValues,
        NegatedSearchValues,
    }

    /// <summary>
    /// Interned, SIMD-accelerated Oniguruma character class.
    /// Interned by (Ranges, Negated) so SearchValues and ASCII lookup tables are built once per process!
    /// </summary>
    public sealed class CompiledCharClass
    {
        private static readonly ConcurrentDictionary<InternKey, CompiledCharClass> s_interned = new();

        public readonly CodePointRange[] Ranges;
        public readonly bool Negated;
        public readonly ulong AsciiLo;
        public readonly ulong AsciiHi;
        public readonly bool IsAsciiOnly;
        public readonly bool HasNonAscii;
        public readonly bool AllNonAscii;
        public readonly bool HasAstral;
        public readonly bool MatchesSurrogates;
        /// <summary>True when every matching code point is a 1-unit BMP non-surrogate (no high surrogates ever match).</summary>
        public readonly bool CanStepBmpFast;
        /// <summary>True when this class is negated with a small BMP-non-surrogate complement, enabling AVX2 surrogate-aware fast runs.</summary>
        public readonly bool HasFastNegatedScan;
        public readonly CharClassFastKind FastKind;
        public readonly char C0, C1, C2;
        public readonly ushort MinNonAsciiChar;
        private readonly byte[]? _asciiTable;
#if !NETSTANDARD2_0
        private SearchValues<char>? _searchValues;
        private volatile bool _svInit;
#endif
        private readonly char[]? _svChars;
        private readonly bool _svIsNegated;

        public static CompiledCharClass GetOrCreate(CodePointRange[] ranges, bool negated = false, CodePointRange[]? complementRanges = null)
        {
            var key = new InternKey(ranges, negated);
            return s_interned.GetOrAdd(key, k => new CompiledCharClass(k.Ranges, k.Negated, complementRanges));
        }

        public CompiledCharClass(CodePointRange[] ranges, bool negated = false, CodePointRange[]? complementRanges = null)
        {
            Ranges = ranges;
            Negated = negated;
            IsAsciiOnly = CodePointRangeOps.IsAsciiOnly(ranges);
            HasNonAscii = !IsAsciiOnly;
            AllNonAscii = CodePointRangeOps.AllNonAscii(ranges);
            HasAstral = CodePointRangeOps.HasAstral(ranges);
            MatchesSurrogates = CodePointRangeOps.Overlaps(ranges, 0xD800, 0xDFFF);
            CanStepBmpFast = !HasAstral && !MatchesSurrogates;

            CodePointRangeOps.BuildAsciiBitmap(ranges, out AsciiLo, out AsciiHi);
            _asciiTable = BuildAsciiTable(AsciiLo, AsciiHi);

            if (ranges.Length > 0 && ranges[0].Start >= 128 && ranges[0].Start <= 0xFFFF)
                MinNonAsciiChar = (ushort)ranges[0].Start;

            if (ranges.Length == 1 && ranges[0].Start == 0 && ranges[0].End == CodePointRangeOps.MaxUnicode)
            {
                FastKind = CharClassFastKind.Any;
                HasFastNegatedScan = true;
                return;
            }

            if (CanStepBmpFast)
            {
                int total = CodePointRangeOps.TotalCount(ranges);
                if (total == 1)
                {
                    FastKind = CharClassFastKind.SingleChar;
                    C0 = (char)ranges[0].Start;
                    return;
                }
                if (total == 2)
                {
                    FastKind = CharClassFastKind.TwoChars;
                    C0 = (char)ranges[0].Start;
                    C1 = (char)(ranges.Length == 1 ? ranges[0].End : ranges[1].Start);
                    return;
                }
                if (total == 3)
                {
                    FastKind = CharClassFastKind.ThreeChars;
                    var chars = ExpandRanges(ranges, 3);
                    C0 = chars[0]; C1 = chars[1]; C2 = chars[2];
                    return;
                }
                if (ranges.Length == 1)
                {
                    FastKind = CharClassFastKind.SingleRange;
                    C0 = (char)ranges[0].Start;
                    C1 = (char)ranges[0].End;
                    return;
                }
                if (IsAsciiOnly)
                {
                    if (AsciiLo == 0 && AsciiHi == 0x07FFFFFE07FFFFFEUL)
                    {
                        FastKind = CharClassFastKind.AsciiLetters;
                        return;
                    }
                    if (AsciiLo == OnigUnicode.AsciiWordLo && AsciiHi == OnigUnicode.AsciiWordHi)
                    {
                        FastKind = CharClassFastKind.AsciiWord;
                        return;
                    }
                    FastKind = CharClassFastKind.AsciiBitmap;
                    _asciiTable = BuildAsciiTable(AsciiLo, AsciiHi);
                    if (total <= 128)
                    {
                        _svChars = ExpandRanges(ranges, total);
                        _svIsNegated = false;
                    }
                    return;
                }
                if (total <= 512)
                {
                    FastKind = CharClassFastKind.PositiveSearchValues;
                    _svChars = ExpandRanges(ranges, total);
                    _svIsNegated = false;
                    return;
                }
            }

            // Check complement for fast negated scans (e.g. [^\n], [^"\\], [^()], \S, \D, \W)
            var comp = complementRanges;
            if (comp is null && ranges.Length > 0 && ranges[ranges.Length - 1].End == CodePointRangeOps.MaxUnicode)
            {
                var c = CodePointRangeOps.Complement(ranges, CodePointRangeOps.MaxUnicode);
                if (c.Length <= 16 && CodePointRangeOps.TotalCount(c) <= 128)
                    comp = c;
            }

            if (comp is not null && comp.Length > 0 && !CodePointRangeOps.HasAstral(comp) && !CodePointRangeOps.Overlaps(comp, 0xD800, 0xDFFF))
            {
                HasFastNegatedScan = true;
                int cTotal = CodePointRangeOps.TotalCount(comp);
                if (cTotal == 1)
                {
                    FastKind = CharClassFastKind.NegatedSingleChar;
                    C0 = (char)comp[0].Start;
                    return;
                }
                if (cTotal == 2)
                {
                    FastKind = CharClassFastKind.NegatedTwoChars;
                    C0 = (char)comp[0].Start;
                    C1 = (char)(comp.Length == 1 ? comp[0].End : comp[1].Start);
                    return;
                }
                if (cTotal == 3)
                {
                    FastKind = CharClassFastKind.NegatedThreeChars;
                    var chars = ExpandRanges(comp, 3);
                    C0 = chars[0]; C1 = chars[1]; C2 = chars[2];
                    return;
                }
                if (comp.Length == 1)
                {
                    FastKind = CharClassFastKind.NegatedSingleRange;
                    C0 = (char)comp[0].Start;
                    C1 = (char)comp[0].End;
                    return;
                }
                if (CodePointRangeOps.IsAsciiOnly(comp))
                {
                    FastKind = CharClassFastKind.NegatedAsciiBitmap;
                    _asciiTable = BuildAsciiTable(AsciiLo, AsciiHi);
                    _svChars = ExpandRanges(comp, cTotal);
                    _svIsNegated = true;
                    return;
                }
                if (cTotal <= 128)
                {
                    FastKind = CharClassFastKind.NegatedSearchValues;
                    _svChars = ExpandRanges(comp, cTotal);
                    _svIsNegated = true;
                    return;
                }
            }

            FastKind = CharClassFastKind.General;
        }

        public byte[] GetAsciiTable() => _asciiTable ?? BuildAsciiTable(AsciiLo, AsciiHi);

        private static byte[] BuildAsciiTable(ulong lo, ulong hi)
        {
            var table = new byte[128];
            for (int c = 0; c < 64; c++)
                table[c] = (byte)((lo >> c) & 1UL);
            for (int c = 0; c < 64; c++)
                table[64 + c] = (byte)((hi >> c) & 1UL);
            return table;
        }

        private static char[] ExpandRanges(CodePointRange[] ranges, int total)
        {
            var chars = new char[total];
            int k = 0;
            for (int i = 0; i < ranges.Length; i++)
                for (int cp = ranges[i].Start; cp <= ranges[i].End; cp++)
                    chars[k++] = (char)cp;
            return chars;
        }

#if !NETSTANDARD2_0
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private SearchValues<char>? GetSearchValues()
        {
            if (_svInit) return _searchValues;
            if (_svChars is not null)
                _searchValues = SearchValues.Create(_svChars);
            _svInit = true;
            return _searchValues;
        }
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MatchesBmp(char c)
        {
            if (c < 128)
                return (((c < 64 ? AsciiLo : AsciiHi) & (1UL << (c & 63))) != 0);
            if (!HasNonAscii) return false;
            if (AllNonAscii) return true;
            return CodePointRangeOps.Contains(Ranges, c);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MatchesCodePoint(int cp)
        {
            if ((uint)cp < 128)
                return (((cp < 64 ? AsciiLo : AsciiHi) & (1UL << (cp & 63))) != 0);
            if (!HasNonAscii) return false;
            if (AllNonAscii) return true;
            return CodePointRangeOps.Contains(Ranges, cp);
        }

        /// <summary>
        /// Matches one Oniguruma UTF-16LE character at pos: returns unit width (1 or 2) or 0 on mismatch.
        /// Handles trailing lone high surrogate for negated classes per Oniguruma spec.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int MatchWidthAt(ref char textRef, int textLen, int pos)
        {
            if (pos >= textLen) return 0;
            if (CanStepBmpFast)
                return MatchesBmp(Unsafe.Add(ref textRef, pos)) ? 1 : 0;

            int cp = OnigUnicode.CodePointAt(ref textRef, textLen, pos, out int w);
            if (pos + w <= textLen)
                return MatchesCodePoint(cp) ? w : 0;
            return Negated && MatchesCodePoint(cp) ? 1 : 0;
        }

        /// <summary>
        /// 128-byte ASCII membership lookup table (1 = matches, 0 = does not match).
        /// </summary>
        public byte[] AsciiTable => _asciiTable!;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MatchesAscii(char c) =>
            (((c < 64 ? AsciiLo : AsciiHi) & (1UL << (c & 63))) != 0);

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public int LastIndexOfMatch(ReadOnlySpan<char> span)
        {
            int len = span.Length;
            if (len == 0) return -1;

            switch (FastKind)
            {
                case CharClassFastKind.SingleChar:
                    return span.LastIndexOf(C0);
                case CharClassFastKind.TwoChars:
                    return span.LastIndexOfAny(C0, C1);
                case CharClassFastKind.ThreeChars:
                    return span.LastIndexOfAny(C0, C1, C2);
#if !NETSTANDARD2_0
                case CharClassFastKind.SingleRange:
                    return span.LastIndexOfAnyInRange(C0, C1);
                case CharClassFastKind.AsciiWord:
                    return span.LastIndexOfAny(AsciiWordSearchValues);
                case CharClassFastKind.AsciiBitmap:
                case CharClassFastKind.PositiveSearchValues:
                    if (GetSearchValues() is { } sv) return span.LastIndexOfAny(sv);
                    break;
#endif
            }

            ref char r = ref MemoryMarshal.GetReference(span);
            ref byte tbl = ref Polyfill.GetArrayDataReference(_asciiTable!);
            for (int i = len - 1; i >= 0; i--)
            {
                char c = Unsafe.Add(ref r, i);
                if (c < 128 ? Unsafe.Add(ref tbl, c) != 0 : MatchesBmp(c))
                    return i;
            }
            return -1;
        }

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public int IndexOfMatch(ReadOnlySpan<char> span)
        {
            int len = span.Length;
            if (len == 0) return -1;

            switch (FastKind)
            {
                case CharClassFastKind.SingleChar:
                    return span.IndexOf(C0);
                case CharClassFastKind.TwoChars:
                    return span.IndexOfAny(C0, C1);
                case CharClassFastKind.ThreeChars:
                    return span.IndexOfAny(C0, C1, C2);
                case CharClassFastKind.SingleRange:
#if !NETSTANDARD2_0
                    return span.IndexOfAnyInRange(C0, C1);
#else
                    return IndexOfRangeScalar(span, C0, C1);
#endif
                case CharClassFastKind.AsciiLetters:
                    return IndexOfAsciiLetter(span);
                case CharClassFastKind.AsciiWord:
#if !NETSTANDARD2_0
                    return span.IndexOfAny(AsciiWordSearchValues);
#else
                    return IndexOfAsciiBitmapScalar(span, AsciiLo, AsciiHi);
#endif
                case CharClassFastKind.AsciiBitmap:
#if !NETSTANDARD2_0
                    if (GetSearchValues() is { } svPos) return span.IndexOfAny(svPos);
#endif
                    return IndexOfAsciiBitmapScalar(span, AsciiLo, AsciiHi);
                case CharClassFastKind.PositiveSearchValues:
#if !NETSTANDARD2_0
                    if (GetSearchValues() is { } svP) return span.IndexOfAny(svP);
#endif
                    return IndexOfGeneralScalar(span);
                case CharClassFastKind.Any:
                    return 0;
                case CharClassFastKind.NegatedSingleChar:
                    return IndexOfExceptChar(span, C0);
                case CharClassFastKind.NegatedTwoChars:
                    return IndexOfExceptTwoChars(span, C0, C1);
                case CharClassFastKind.NegatedThreeChars:
                    return IndexOfExceptThreeChars(span, C0, C1, C2);
                case CharClassFastKind.NegatedSingleRange:
#if !NETSTANDARD2_0
                    return span.IndexOfAnyExceptInRange(C0, C1);
#else
                    return IndexOfExceptRangeScalar(span, C0, C1);
#endif
                case CharClassFastKind.NegatedAsciiBitmap:
                case CharClassFastKind.NegatedSearchValues:
#if !NETSTANDARD2_0
                    if (GetSearchValues() is { } svNeg) return span.IndexOfAnyExcept(svNeg);
#endif
                    return IndexOfGeneralScalar(span);
                default:
                    return IndexOfGeneralScalar(span);
            }
        }

        /// <summary>
        /// Counts the prefix length (in UTF-16 units) of consecutive single-unit BMP matches.
        /// Precondition: <see cref="CanStepBmpFast"/> is true.
        /// </summary>
        [MethodImpl(Polyfill.AggressiveOptimization)]
        public int CountMatchingPrefixBmp(ReadOnlySpan<char> span)
        {
            int len = span.Length;
            if (len == 0) return 0;

            switch (FastKind)
            {
                case CharClassFastKind.SingleChar:
                    {
                        int i = IndexOfExceptChar(span, C0);
                        return i < 0 ? len : i;
                    }
                case CharClassFastKind.TwoChars:
                    {
                        int i = IndexOfExceptTwoChars(span, C0, C1);
                        return i < 0 ? len : i;
                    }
                case CharClassFastKind.ThreeChars:
                    {
                        int i = IndexOfExceptThreeChars(span, C0, C1, C2);
                        return i < 0 ? len : i;
                    }
                case CharClassFastKind.SingleRange:
                    {
#if !NETSTANDARD2_0
                        int i = span.IndexOfAnyExceptInRange(C0, C1);
                        return i < 0 ? len : i;
#else
                        int i = IndexOfExceptRangeScalar(span, C0, C1);
                        return i < 0 ? len : i;
#endif
                    }
                case CharClassFastKind.AsciiLetters:
                    {
                        int i = IndexOfExceptAsciiLetter(span);
                        return i < 0 ? len : i;
                    }
                case CharClassFastKind.AsciiWord:
                    {
#if !NETSTANDARD2_0
                        int i = span.IndexOfAnyExcept(AsciiWordSearchValues);
                        return i < 0 ? len : i;
#else
                        return CountAsciiBitmapPrefixScalar(span, AsciiLo, AsciiHi);
#endif
                    }
                case CharClassFastKind.AsciiBitmap:
                    {
#if !NETSTANDARD2_0
                        if (len >= 12 && GetSearchValues() is { } sv)
                        {
                            int i = span.IndexOfAnyExcept(sv);
                            return i < 0 ? len : i;
                        }
#endif
                        return CountAsciiBitmapPrefixScalar(span, AsciiLo, AsciiHi);
                    }
                case CharClassFastKind.PositiveSearchValues:
                    {
#if !NETSTANDARD2_0
                        if (GetSearchValues() is { } sv)
                        {
                            int i = span.IndexOfAnyExcept(sv);
                            return i < 0 ? len : i;
                        }
#endif
                        ref char r = ref MemoryMarshal.GetReference(span);
                        int k = 0;
                        while (k < len && MatchesBmp(Unsafe.Add(ref r, k))) k++;
                        return k;
                    }
                default:
                    {
                        ref char r = ref MemoryMarshal.GetReference(span);
                        int k = 0;
                        while (k < len && MatchesBmp(Unsafe.Add(ref r, k))) k++;
                        return k;
                    }
            }
        }

        /// <summary>
        /// Counts a maximal run of BMP-only (no high-surrogate) units matching a negated fast class.
        /// Stops at the first excluded char OR the first high surrogate (0xD800..0xDBFF).
        /// Caller can then handle any high surrogate with exact Oniguruma UTF-16LE rules!
        /// </summary>
        [MethodImpl(Polyfill.AggressiveOptimization)]
        public int CountNegatedBmpSafePrefix(ReadOnlySpan<char> span, out bool stoppedAtHighSurrogate)
        {
            stoppedAtHighSurrogate = false;
            int len = span.Length;
            if (len == 0) return 0;

            // Fast scan for first excluded char first, then check if any high surrogate precedes it!
            int stopIdx;
            switch (FastKind)
            {
                case CharClassFastKind.Any:
                    stopIdx = len;
                    break;
                case CharClassFastKind.NegatedSingleChar:
                    stopIdx = span.IndexOf(C0);
                    if (stopIdx < 0) stopIdx = len;
                    break;
                case CharClassFastKind.NegatedTwoChars:
                    stopIdx = span.IndexOfAny(C0, C1);
                    if (stopIdx < 0) stopIdx = len;
                    break;
                case CharClassFastKind.NegatedThreeChars:
                    stopIdx = span.IndexOfAny(C0, C1, C2);
                    if (stopIdx < 0) stopIdx = len;
                    break;
                case CharClassFastKind.NegatedSingleRange:
#if !NETSTANDARD2_0
                    stopIdx = span.IndexOfAnyInRange(C0, C1);
#else
                    stopIdx = IndexOfRangeScalar(span, C0, C1);
#endif
                    if (stopIdx < 0) stopIdx = len;
                    break;
                case CharClassFastKind.NegatedAsciiBitmap:
                case CharClassFastKind.NegatedSearchValues:
#if !NETSTANDARD2_0
                    if (GetSearchValues() is { } sv)
                    {
                        stopIdx = span.IndexOfAny(sv);
                        if (stopIdx < 0) stopIdx = len;
                        break;
                    }
#endif
                    stopIdx = CountNegatedBmpSafeScalar(span, out stoppedAtHighSurrogate);
                    return stopIdx;
                default:
                    return CountNegatedBmpSafeScalar(span, out stoppedAtHighSurrogate);
            }

            if (stopIdx == 0) return 0;

            // Verify no high surrogate in [0..stopIdx) using SIMD range search [0xD800..0xDBFF]!
#if !NETSTANDARD2_0
            int hiIdx = span.Slice(0, stopIdx).IndexOfAnyInRange('\uD800', '\uDBFF');
#else
            int hiIdx = IndexOfRangeScalar(span.Slice(0, stopIdx), '\uD800', '\uDBFF');
#endif
            if (hiIdx >= 0)
            {
                stoppedAtHighSurrogate = true;
                return hiIdx;
            }
            return stopIdx;
        }

        private int CountNegatedBmpSafeScalar(ReadOnlySpan<char> span, out bool stoppedAtHighSurrogate)
        {
            stoppedAtHighSurrogate = false;
            ref char r = ref MemoryMarshal.GetReference(span);
            int len = span.Length;
            for (int i = 0; i < len; i++)
            {
                char c = Unsafe.Add(ref r, i);
                if (char.IsHighSurrogate(c))
                {
                    stoppedAtHighSurrogate = true;
                    return i;
                }
                if (!MatchesBmp(c)) return i;
            }
            return len;
        }

        private int IndexOfGeneralScalar(ReadOnlySpan<char> span)
        {
            ref char r = ref MemoryMarshal.GetReference(span);
            int len = span.Length;
            int i = 0;
            if (MinNonAsciiChar > 0)
            {
                int rel = IndexOfCharGreaterOrEqual(span, MinNonAsciiChar);
                if (rel < 0) return -1;
                i = rel;
            }
            while (i < len)
            {
                if (MatchWidthAt(ref r, len, i) > 0) return i;
                i += char.IsHighSurrogate(Unsafe.Add(ref r, i)) ? 2 : 1;
            }
            return -1;
        }

        private readonly struct InternKey(CodePointRange[] ranges, bool negated) : IEquatable<InternKey>
        {
            public readonly CodePointRange[] Ranges = ranges;
            public readonly bool Negated = negated;

            public bool Equals(InternKey other) =>
                Negated == other.Negated && CodePointRangeOps.SequenceEqual(Ranges, other.Ranges);

            public override bool Equals(object? obj) => obj is InternKey k && Equals(k);

            public override int GetHashCode()
            {
                int h = Polyfill.HashBytes(MemoryMarshal.AsBytes(Ranges.AsSpan()));
                return Negated ? ~h : h;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptChar(ReadOnlySpan<char> span, char c)
    {
#if !NETSTANDARD2_0
        return span.IndexOfAnyExcept(c);
#else
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        for (int i = 0; i < len; i++)
            if (Unsafe.Add(ref r, i) != c) return i;
        return -1;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptTwoChars(ReadOnlySpan<char> span, char c0, char c1)
    {
#if !NETSTANDARD2_0
        return span.IndexOfAnyExcept(c0, c1);
#else
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        for (int i = 0; i < len; i++)
        {
            char ch = Unsafe.Add(ref r, i);
            if (ch != c0 && ch != c1) return i;
        }
        return -1;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptThreeChars(ReadOnlySpan<char> span, char c0, char c1, char c2)
    {
#if !NETSTANDARD2_0
        return span.IndexOfAnyExcept(c0, c1, c2);
#else
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        for (int i = 0; i < len; i++)
        {
            char ch = Unsafe.Add(ref r, i);
            if (ch != c0 && ch != c1 && ch != c2) return i;
        }
        return -1;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfRangeScalar(ReadOnlySpan<char> span, char lo, char hi)
    {
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        uint range = (uint)(hi - lo);
        for (int i = 0; i < len; i++)
            if ((uint)(Unsafe.Add(ref r, i) - lo) <= range) return i;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptRangeScalar(ReadOnlySpan<char> span, char lo, char hi)
    {
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        uint range = (uint)(hi - lo);
        for (int i = 0; i < len; i++)
            if ((uint)(Unsafe.Add(ref r, i) - lo) > range) return i;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfAsciiBitmapScalar(ReadOnlySpan<char> span, ulong lo, ulong hi)
    {
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        for (int i = 0; i < len; i++)
        {
            char c = Unsafe.Add(ref r, i);
            if (c < 128 && (((c < 64 ? lo : hi) & (1UL << (c & 63))) != 0)) return i;
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountAsciiBitmapPrefixScalar(ReadOnlySpan<char> span, ulong lo, ulong hi)
    {
        ref char r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        int i = 0;
        while (i < len)
        {
            char c = Unsafe.Add(ref r, i);
            if (c >= 128 || (((c < 64 ? lo : hi) & (1UL << (c & 63))) == 0)) return i;
            i++;
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfAsciiLetter(ReadOnlySpan<char> span)
    {
        int len = span.Length;
        ref char src = ref MemoryMarshal.GetReference(span);
        int i = 0;
#if !NETSTANDARD2_0
        if (Avx2.IsSupported && len >= 16)
        {
            var vOr = Vector256.Create((ushort)0x0020);
            var vSub = Vector256.Create((ushort)'a');
            var vMax = Vector256.Create((ushort)25);
            int vecLimit = len - 16;
            while (i <= vecLimit)
            {
                var v = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                var match = Vector256.LessThanOrEqual((v | vOr) - vSub, vMax);
                uint bits = (uint)Avx2.MoveMask(match.AsByte());
                if (bits != 0) return i + (BitOperations.TrailingZeroCount(bits) >> 1);
                i += 16;
            }
        }
#endif
        for (; i < len; i++)
            if ((uint)((Unsafe.Add(ref src, i) | 0x20) - 'a') <= 25) return i;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfExceptAsciiLetter(ReadOnlySpan<char> span)
    {
        int len = span.Length;
        ref char src = ref MemoryMarshal.GetReference(span);
        int i = 0;
        int shortEnd = Math.Min(len, 8);
        for (; i < shortEnd; i++)
            if ((uint)((Unsafe.Add(ref src, i) | 0x20) - 'a') > 25) return i;
#if !NETSTANDARD2_0
        if (Avx2.IsSupported && len - i >= 16)
        {
            var vOr = Vector256.Create((ushort)0x0020);
            var vSub = Vector256.Create((ushort)'a');
            var vMax = Vector256.Create((ushort)25);
            int vecLimit = len - 16;
            while (i <= vecLimit)
            {
                var v = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                var nonMatch = Vector256.GreaterThan((v | vOr) - vSub, vMax);
                uint bits = (uint)Avx2.MoveMask(nonMatch.AsByte());
                if (bits != 0) return i + (BitOperations.TrailingZeroCount(bits) >> 1);
                i += 16;
            }
        }
#endif
        for (; i < len; i++)
            if ((uint)((Unsafe.Add(ref src, i) | 0x20) - 'a') > 25) return i;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfCharGreaterOrEqual(ReadOnlySpan<char> span, ushort minChar)
    {
        int len = span.Length;
        ref char src = ref MemoryMarshal.GetReference(span);
        int i = 0;
#if !NETSTANDARD2_0
        if (Avx2.IsSupported && len >= 16)
        {
            var vMin = Vector256.Create(minChar);
            int vecLimit = len - 16;
            while (i <= vecLimit)
            {
                var v = Vector256.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref src, i)));
                uint bits = (uint)Avx2.MoveMask(Vector256.GreaterThanOrEqual(v, vMin).AsByte());
                if (bits != 0) return i + (BitOperations.TrailingZeroCount(bits) >> 1);
                i += 16;
            }
        }
#endif
        for (; i < len; i++)
            if (Unsafe.Add(ref src, i) >= minChar) return i;
        return -1;
    }
}
