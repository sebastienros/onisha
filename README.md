# Onisha

[![Build](https://github.com/sebastienros/onisha/actions/workflows/build.yml/badge.svg)](https://github.com/sebastienros/onisha/actions/workflows/build.yml)
[![NuGet](https://img.shields.io/nuget/v/Onisha.svg)](https://www.nuget.org/packages/Onisha)
[![Feedz.io Preview](https://img.shields.io/badge/feedz.io-preview-blue.svg)](https://f.feedz.io/sebastienros/onisha/nuget/index.json)

**Onisha** is a high-performance, 100% managed **Oniguruma 6.9.10** regular expression engine for .NET (`netstandard2.0`, `net10.0`, `net11.0`) built on the multi-tier compilation, SIMD prefiltering, ReDoS-safe linear fallback, and lock-free caching architecture of [`sebastienros/regine`](https://github.com/sebastienros/regine).

Onisha requires **zero native dependencies** (runs anywhere .NET runs, including NativeAOT and Blazor/WASM) while outperforming both the native C Oniguruma wrapper (**`Onigwrap`** — the package used by TextMateSharp 1.x/2.x) by **3.8x–13.2x** (up to **208x** on keyword alternations and **>500,000x** on ReDoS inputs, with **0 B** search allocations) and managed **`GregsEx`** across both `.NET 11.0` and `.NET Framework 4.8.1`.

## Installation

```bash
dotnet add package Onisha
```

Preview builds from `main` are published to Feedz.io:

```bash
dotnet add package Onisha --prerelease --source https://f.feedz.io/sebastienros/onisha/nuget/index.json
```

## Quick Start

```csharp
using Onisha;

// Single pattern with zero-allocation workspace reuse
var regex = new OnigRegex(@"(?<ident>@?[_[:alpha:]][_[:alnum:]]*)(?<type_args>\s*<(?:[^<>]|\g<type_args>)+>)?");
var workspace = regex.CreateWorkspace();
var captures = new OnigCapture[regex.GroupCount];

if (workspace.FindCaptures("Dictionary<string, List<int>>".AsSpan(), 0, captures, out _) == OnigSearchStatus.Match)
{
    var full = captures[0];
    Console.WriteLine($"Matched at {full.Index}, length {full.Length}");
}

// Multi-pattern TextMate grammar scanner (ONIG_REGSET_POSITION_LEAD semantics)
var scanner = new OnigScanner(
[
    new OnigRegex(@"//.*$", OnigPatternOptions.CaptureGroup, OnigOptions.TextMate),
    new OnigRegex(@"\b(class|struct|record|interface|enum)\b", OnigPatternOptions.CaptureGroup, OnigOptions.TextMate),
]);

if (scanner.FindNextMatch("public record Foo(int X); // note", 0, out int ruleIndex))
{
    var match = scanner.Captures[0];
    Console.WriteLine($"Rule #{ruleIndex} matched at {match.Index}..{match.Index + match.Length}");
}
```

## Target Frameworks

| Project | Target Frameworks |
| :--- | :--- |
| `src/Onisha` | `netstandard2.0`, `net10.0`, `net11.0` |
| `tests/Onisha.Tests` | `net10.0`, `net11.0`, `net481` (Windows) |
| `benchmarks/Onisha.Benchmarks` | `net11.0`, `net481` (Windows) |

## Multi-Tier Architecture

Onisha implements the same four execution engines, caches, and execution modes as **Regine**, extended for complete Oniguruma 6.9.10 UTF-16LE semantics (including `\g<name>` and `\g<0>` recursive subexpression calls, `\K`, `\G`, `\y`/`\Y`, variable-length lookbehind, absent operators `(?~...)`, Unicode multi-character case folds like `ß`/`ﬀ`/`ﬁ`/`ﬅ`/`ﬆ`, and `ONIG_REGSET_POSITION_LEAD` multi-pattern `OnigScanner`):

1. **Engine 1 — Zero-Compile SIMD Fast Paths (`FastPaths/SpecializedMatchers.cs`)**:
   Handles common shapes (exact/ignore-case literals, anchors, character-class runs, `@?[_[:alpha:]][_[:alnum:]]*` identifiers, `(?=\[)` lookahead literals) directly with AVX2 / `SearchValues` / 128-byte ASCII tables and zero compilation overhead.
2. **Engine 2 — Tier-0 Bytecode VM (`Bytecode/BytecodeCompiler.cs`, `Bytecode/BytecodeInterpreter.cs`)**:
   Full Oniguruma 6.9.10 bytecode interpreter with `[SkipLocalsInit]`, straight-line deterministic fast path, `AltSwitch` jump tables, SIMD run superinstructions, automatic failure memoization for backtracking storms, and 100% NativeAOT compatibility.
3. **Engine 3 — Tier-1 `DynamicMethod` IL JIT (`Compiler/IlCompiler.cs`)**:
   Emits native x64 machine code using raw pinned `char*`/`int*` pointers so Tier-1 IL JIT runs identically on `.NET 10`, `.NET 11`, **and `.NET Framework 4.8.1` (`netstandard2.0`)**. Supports:
   - **Recursive subexpression calls (`\g<name>` & `\g<0>`)** compiled directly to native IL with zero-allocation re-entrant call frames, exact capture/open-start undo across returns, and `callDepth`-banked loop counters (all **34/34** VS Code C# TextMate call rules compile to Tier-1 IL).
   - Automatic tick-based tier-up (`AutoTierUp`), O(1) bucketed `CompiledLiteralAlt` keyword tables (both CS and ASCII/Unicode IC with exact multi-fold ligature fallback), inline ASCII character-class loops, inline `\b`/`\B` word-boundary checks, inline `StartBits` + `restBits` + follow-bit branch pruning, non-nullable capture loops, and `anchoredAtScanFrom` (`MatchAt`) acceleration for `OnigScanner`.
4. **Engine 4 — Linear Lazy DFA + PikeVM Fallback (`Linear/LinearEngine.cs`)**:
   Minterm-compressed Lazy DFA + Thompson NFA PikeVM providing guaranteed $O(n)$ ReDoS immunity in `OnigExecutionMode.Linear` or automatically promoted on catastrophic backtracking (`BacktrackBudget` exceeded).
5. **13-Strategy SIMD Prefilter (`Analysis/PrefilterAnalyzer.cs`) & Upfront Fast-Fail (`OnigRegex.cs`)**:
   Combines Regine's leading literal, AVX2 UTF-16 Slim Teddy multi-literal, fixed-distance literal, bounded inner literal, and 1- & 2-stage reverse-reachable inner-literal/class prefilters with Oniguruma's `RequiredLiteral`/`RequiredUnits` upfront fast-fail and `PrecededBy` lookbehind filters.
6. **Lock-Free Fixed-Size Caches (`OnigCache.cs`)**:
   `XxHash64` direct-mapped Bytecode/Core cache (default 1,024 slots) + 4-way set-associative IL cache (default 512 slots) with clock eviction and clean Tier-0 demotion (`OnigCache.Clear()`, `MaxSize`, `IlMaxSize`).
7. **Execution Modes (`OnigExecutionMode`)**:
   `AutoTierUp` (default), `Interpreted` (Tier-0 VM only), `Compiled` (eager Tier-1 IL), and `Linear` (Lazy DFA + PikeVM), plus configurable `MatchTimeout` (`OnigMatchTimeoutException`), `BacktrackBudget`, `MaxWork`, and `CancellationToken`.

## Test Coverage (100% Passing)

Onisha verifies full Oniguruma 6.9.10 compliance against the native Oniguruma oracle corpora (`tests/Onisha.Tests`):

- **Native Oniguruma 6.9.10 Edge-Cases Corpus** (`edge-cases.json` — 1,200+ cases replayed across `Interpreted`, `Compiled` Tier-1 IL, `AutoTierUp`, `NoIl`, and `MemoAlwaysOn`)
- **TextMate Grammar Corpus** (`grammar-cases.json.gz` — 28,000+ cases across real VS Code grammars, SHA-256 verified)
- **C# Subexpression Calls Corpus** (`csharp-subexp-calls.json` — all 34 recursive `\g<name>` C# grammar rules + 30 focused call shapes + Tier-1 IL compilation assertions for all 34 rules and regression shapes)
- **Multi-Pattern Scanner, API & Semantics**: `ScannerTests` (3..130 grammar patterns, warm 0-byte alloc), `ApiTests`, `MultiFoldTests`, `AltSwitchTests`, `LeadingRunTests`, `MemoTests`, `PrecededTests`, `TierAndCacheTests`

| Target Framework | Result |
| :--- | :--- |
| `net11.0` | **163 / 163 passed** (0 failed) |
| `net10.0` | **163 / 163 passed** (0 failed) |
| `net481` | **161 / 161 passed** (0 failed; 2 allocation-counter tests are `#if !NETFRAMEWORK`) |

## Benchmarks: Onisha vs Native Oniguruma (`Onigwrap`) vs `GregsEx`

Measured on Windows 11 x64 (AMD EPYC 7763, AVX2) against:
- **[`Onigwrap 1.0.11`](https://www.nuget.org/packages/Onigwrap)** — the native C Oniguruma P/Invoke wrapper used by TextMateSharp 1.x/2.x (`libonigwrap.dll`, UTF-16LE).
- **[`GregsEx 0.7.0`](https://www.nuget.org/packages/GregsEx)** — the managed Oniguruma engine used by TextMateSharp 3.x (including `[GeneratedPattern]` AOT codegen).

### Why Managed Onisha Outperforms Native C Oniguruma (`Onigwrap`)

1. **Zero P/Invoke & zero heap allocations**: `Onigwrap` acquires a monitor lock, marshals across P/Invoke, and allocates a new `Region`, `int[]` arrays, `OnigResult`, and `IOnigCaptureIndex[]` on every match (up to **9.7 MB** per scan pass). Onisha runs completely in-process with **0 B allocated** on warm searches.
2. **SIMD prefilters & zero-compile fast paths**: AVX2 / `SearchValues` / Slim Teddy / 2-stage reverse-reachable anchors reject non-matching lines in nanoseconds.
3. **Tier-1 native IL JIT vs C bytecode interpreter**: Oniguruma interprets bytecode in C; Onisha JIT-compiles hot patterns — including recursive `\g<name>` / `\g<0>` calls — directly to native x64 machine code.
4. **Linear-time ReDoS protection**: Onisha's Lazy DFA / PikeVM finishes catastrophic patterns in **0.06–0.50 us**, whereas native Oniguruma backtracks for **18–115 ms** before hitting its 10M retry cap.

### 1. Summary Overview (`.NET 11.0` & `.NET Framework 4.8.1`)

| Benchmark Suite | `.NET 11.0` vs Onigwrap (Native) | `.NET 11.0` vs GregsEx 0.7.0 | `.NET 4.8.1` vs Onigwrap (Native) | `.NET 4.8.1` vs GregsEx 0.7.0 |
| :--- | :---: | :---: | :---: | :---: |
| **TextMate C# Shapes** (10 shapes, geomean) | **9.66x** (up to 18.7x) | **2.62x** Auto · **1.43x** Codegen | **3.79x** (up to 8.7x) | **3.32x** Auto & Codegen |
| **Multi-Pattern Scanners** (12 workloads, geomean) | **13.18x** (up to 48.0x) | **1.21x** | **7.93x** (up to 24.0x) | **1.47x** (12/12 wins) |
| **C# `\g<name>` Calls** (34 rules geomean / `scanner-all`) | **6.05x** / **12.48x** | **2.26x** / **3.64x** | **3.95x** / **11.59x** | **3.79x** / **6.18x** |
| **Keyword Alternations** (50 & 400 words, CS & IC) | **11.8x – 208.6x** | **4.13x – 6.79x** | **5.75x – 131.8x** | **5.61x – 9.80x** |
| **Ignore-Case Parse** (200 & 800 words, uncached / cached) | **1.91x–1.94x / 2,620x–2,661x** | **1.71x–8.12x** (uncached) | **0.66x–0.82x / 2,743x–2,937x** | **2.06x–2.17x** (uncached) |
| **Pathological Backtracking & ReDoS** | **247,197x – 1,901,556x** | **128x – 249x** | **78,499x – 572,903x** | **108x – 221x** |
| **Regression Suite** (8 targeted cases, geomean) | **7.93x** (up to 35.0x) | **2.68x** (**2.64x** T1/T0) | **4.30x** (up to 25.1x) | **3.82x** (**2.52x** T1/T0) |

### 2. BenchmarkDotNet `[MemoryDiagnoser]` — Native Oniguruma (`Onigwrap`) vs Onisha (`.NET 11.0`)

| Method | Mean | Speedup | Gen0 | Allocated |
| :--- | ---: | ---: | ---: | ---: |
| `Onigwrap_Identifier` (full C# codebase) | 48,696.7 us | 1.00x | 181.82 | 9,736,376 B |
| **`Onisha_Identifier`** | **3,153.7 us** | **15.44x** | **-** | **0 B** |
| `Onigwrap_MemberIdent` (full C# codebase) | 53,582.4 us | 1.00x | - | 1,406,880 B |
| **`Onisha_MemberIdent`** | **2,634.7 us** | **20.34x** | **-** | **0 B** |
| `Onigwrap_Keywords400` | 178.1 us | 1.00x | - | 5,441 B |
| **`Onisha_Keywords400`** | **8.7 us** | **20.51x** | **-** | **0 B** |
| `Onigwrap_RecursiveCallRule` (`method-declaration.begin`) | 4,477.6 us | 1.00x | - | 2,418 B |
| **`Onisha_RecursiveCallRule`** | **1,112.6 us** | **4.02x** | **-** | **0 B** |
| `Onigwrap_CSharpScanner` (319 rules) | 304.5 us | 1.00x | 1.46 | 62,626 B |
| **`Onisha_CSharpScanner`** | **22.4 us** | **13.61x** | **-** | **0 B** |

### 3. TextMate C# Shapes (Full C# Codebase Line Search)

#### `.NET 11.0`

| Shape | Onisha Engine | Onigwrap Native (us) | GregsEx Auto (us) | GregsEx Codegen (us) | Onisha Auto/T1 (us) | vs Onigwrap | vs GregsEx Auto | vs Codegen |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `tm-element-access` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 18,883.3 | 9,884.9 | 2,032.6 | **1,193.6** | **15.82x** | **8.28x** | **1.70x** |
| `tm-lookahead-bracket` | SIMD FastPath | 5,349.1 | 767.6 | 794.8 | **565.2** | **9.46x** | **1.36x** | **1.41x** |
| `tm-member-ident` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 53,980.9 | 17,984.0 | 6,208.2 | **2,882.3** | **18.73x** | **6.24x** | **2.15x** |
| `tm-comment` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 4,607.3 | 1,208.9 | 797.3 | **617.8** | **7.46x** | **1.96x** | **1.29x** |
| `tm-keywords` | Tier-1 IL (`LeadingCharClass`) | 28,836.2 | 10,157.5 | 4,078.7 | **3,538.4** | **8.15x** | **2.87x** | **1.15x** |
| `tm-identifier` | SIMD FastPath | 48,503.7 | 8,283.6 | 5,243.4 | **3,282.1** | **14.78x** | **2.52x** | **1.60x** |
| `keyword-lookbehind` | Tier-1 IL (`LeadingCharClass`) | 10,820.4 | 3,384.4 | 2,517.0 | **2,640.8** | **4.10x** | **1.28x** | 0.95x |
| `ident-not-prefixed` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 23,022.9 | 6,885.1 | 2,712.9 | **1,593.0** | **14.45x** | **4.32x** | **1.70x** |
| `sticky-token` | Tier-1 IL (`SearchStart`) | 76,596.1 | 20,187.7 | 11,355.2 | **9,142.7** | **8.38x** | **2.21x** | **1.24x** |
| `shell-alias` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 3,015.9 | 668.0 | 775.8 | **534.0** | **5.65x** | **1.25x** | **1.45x** |
| **Geomean (10 shapes)** | | | | | | **9.66x** | **2.62x** | **1.43x** |

#### `.NET Framework 4.8.1`

| Shape | Onisha Engine | Onigwrap Native (us) | GregsEx Auto (us) | Onisha Auto/T1 (us) | vs Onigwrap | vs GregsEx |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| `tm-element-access` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 20,478.1 | 27,366.1 | **3,388.0** | **6.04x** | **8.08x** |
| `tm-lookahead-bracket` | SIMD FastPath | 6,254.6 | 4,066.8 | **2,153.5** | **2.90x** | **1.89x** |
| `tm-member-ident` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 61,780.8 | 56,657.9 | **7,091.1** | **8.71x** | **7.99x** |
| `tm-comment` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 5,486.5 | 4,166.6 | **2,131.7** | **2.57x** | **1.95x** |
| `tm-keywords` | Tier-1 IL (`LeadingCharClass`) | 27,892.8 | 32,657.3 | **6,241.6** | **4.47x** | **5.23x** |
| `tm-identifier` | SIMD FastPath | 57,527.4 | 28,172.0 | **9,237.0** | **6.23x** | **3.05x** |
| `keyword-lookbehind` | Tier-1 IL (`LeadingCharClass`) | 12,131.0 | 18,188.5 | **6,721.0** | **1.80x** | **2.71x** |
| `ident-not-prefixed` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 21,441.7 | 19,618.5 | **4,685.3** | **4.58x** | **4.19x** |
| `sticky-token` | Tier-1 IL (`SearchStart`) | 90,998.3 | 63,939.9 | **23,223.7** | **3.92x** | **2.75x** |
| `shell-alias` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 3,855.2 | 3,099.3 | **2,238.4** | **1.72x** | **1.38x** |
| **Geomean (10 shapes)** | | | | | **3.79x** | **3.32x** |

### 4. Multi-Pattern TextMate Scanners (All Grammar Patterns)

| Grammar | Workload | Patterns | `.NET 11.0` Onigwrap / GregsEx / Onisha (us) | `.NET 11.0` vs Onigwrap / GregsEx | `.NET 4.8.1` Onigwrap / GregsEx / Onisha (us) | `.NET 4.8.1` vs Onigwrap / GregsEx |
| :--- | :--- | ---: | ---: | :---: | ---: | :---: |
| `shellscript` | Strings | 142 | 41.0 / 4.4 / **4.4** | **9.40x** / 1.00x | 54.4 / 10.7 / **9.1** | **5.96x** / **1.18x** |
| `shellscript` | Arrays | 142 | 56.6 / 4.6 / **4.6** | **12.21x** / 0.99x | 75.3 / 11.5 / **10.0** | **7.55x** / **1.15x** |
| `shellscript` | LongLine | 142 | 728.1 / 51.3 / **51.4** | **14.15x** / 1.00x | 874.5 / 128.4 / **112.9** | **7.75x** / **1.14x** |
| `typescript` | Strings | 361 | 283.3 / 61.8 / **43.4** | **6.53x** / **1.42x** | 394.8 / 158.3 / **84.0** | **4.70x** / **1.88x** |
| `typescript` | Arrays | 361 | 2,629.0 / 78.9 / **54.8** | **47.97x** / **1.44x** | 2,931.5 / 215.4 / **122.2** | **23.99x** / **1.76x** |
| `typescript` | LongLine | 361 | 7,998.1 / 1,240.8 / **1,100.0** | **7.27x** / **1.13x** | 9,598.5 / 3,171.7 / **1,898.2** | **5.06x** / **1.67x** |
| `csharp` | Strings | 319 | 309.4 / 27.9 / **22.3** | **13.87x** / **1.25x** | 411.1 / 70.4 / **48.1** | **8.54x** / **1.46x** |
| `csharp` | Arrays | 319 | 909.0 / 35.4 / **27.8** | **32.67x** / **1.27x** | 1,107.6 / 88.7 / **63.2** | **17.54x** / **1.40x** |
| `csharp` | LongLine | 319 | 9,395.4 / 409.1 / **317.8** | **29.56x** / **1.29x** | 10,644.8 / 1,109.8 / **751.4** | **14.17x** / **1.48x** |
| `html` | Strings | 618 | 129.6 / 31.6 / **25.3** | **5.12x** / **1.25x** | 179.1 / 76.8 / **49.4** | **3.62x** / **1.55x** |
| `html` | Arrays | 618 | 411.3 / 33.5 / **25.3** | **16.27x** / **1.32x** | 541.8 / 85.5 / **54.7** | **9.91x** / **1.56x** |
| `html` | LongLine | 618 | 2,356.3 / 443.7 / **353.6** | **6.66x** / **1.25x** | 3,003.0 / 1,137.2 / **733.1** | **4.10x** / **1.55x** |
| **Geomean (12 cases)** | | | | **13.18x** / **1.21x** | | **7.93x** / **1.47x** |

### 5. C# Grammar Subexpression Calls (`\g<name>`, All 34 Rules — 34/34 Tier-1 IL)

| Rule (Highlights + Aggregates) | `.NET 11.0` Onigwrap / GregsEx / Onisha T1 (us) | `.NET 11.0` vs Onigwrap / GregsEx | `.NET 4.8.1` Onigwrap / GregsEx / Onisha T1 (us) | `.NET 4.8.1` vs Onigwrap / GregsEx |
| :--- | ---: | :---: | ---: | :---: |
| `scanner-all` (all 34 rules) | 61,474.8 / 17,913.1 / **4,925.0** | **12.48x** / **3.64x** | 61,494.9 / 32,776.7 / **5,303.9** | **11.59x** / **6.18x** |
| `conversion-operator-declaration.begin` | 42.7 / 3.0 / **1.7** | **25.42x** / **1.81x** | 41.8 / 12.8 / **6.6** | **6.36x** / **1.95x** |
| `indexer-declaration.begin` | 105.0 / 9.7 / **6.1** | **17.12x** / **1.58x** | 111.5 / 34.8 / **11.3** | **9.85x** / **3.07x** |
| `array-creation-expression.begin` | 49.7 / 10.1 / **3.8** | **13.22x** / **2.69x** | 52.7 / 34.3 / **8.9** | **5.92x** / **3.85x** |
| `declaration-expression-tuple.match` | 8,576.2 / 2,895.8 / **1,119.9** | **7.66x** / **2.59x** | 8,639.1 / 5,884.7 / **1,111.4** | **7.77x** / **5.29x** |
| `declaration-expression-local.match` | 8,503.3 / 3,026.3 / **1,203.2** | **7.07x** / **2.52x** | 8,440.1 / 6,250.7 / **1,179.9** | **7.15x** / **5.30x** |
| `tuple-element.match` | 1,818.2 / 1,553.6 / **358.6** | **5.07x** / **4.33x** | 1,832.8 / 2,986.0 / **399.0** | **4.59x** / **7.48x** |
| `catch-clause[0][0].match` | 1,792.5 / 1,515.1 / **357.2** | **5.02x** / **4.24x** | 1,845.4 / 2,984.3 / **389.1** | **4.74x** / **7.67x** |
| `explicit-anonymous-function-parameter.match` | 2,952.0 / 2,827.5 / **680.8** | **4.34x** / **4.15x** | 2,988.4 / 5,587.0 / **673.4** | **4.44x** / **8.30x** |
| `method-declaration.begin` | 4,467.0 / 2,718.1 / **1,116.2** | **4.00x** / **2.44x** | 4,592.6 / 5,481.7 / **1,159.7** | **3.96x** / **4.73x** |
| `field-declaration.begin` | 4,041.6 / 2,768.8 / **1,023.2** | **3.95x** / **2.71x** | 4,049.6 / 5,808.3 / **1,191.3** | **3.40x** / **4.88x** |
| **Geomean (all 34 rules — 34/34 wins vs Onigwrap)** | | **6.05x** / **2.26x** | | **3.95x** / **3.79x** |

### 6. Keyword Alternations, Ignore-Case Parsing & ReDoS Protection

| Benchmark | `.NET 11.0` Onigwrap / GregsEx / Onisha (us) | `.NET 11.0` vs Onigwrap / GregsEx | `.NET 4.8.1` Onigwrap / GregsEx / Onisha (us) | `.NET 4.8.1` vs Onigwrap / GregsEx |
| :--- | ---: | :---: | ---: | :---: |
| `Keywords(50, IC=False)` | 47.81 / 16.76 / **4.05** | **11.80x** / **4.13x** | 48.62 / 54.59 / **8.45** | **5.75x** / **6.46x** |
| `Keywords(50, IC=True)` | 248.53 / 19.27 / **3.96** | **62.69x** / **4.86x** | 232.87 / 47.89 / **8.53** | **27.29x** / **5.61x** |
| `Keywords(400, IC=False)` | 177.58 / 43.29 / **8.77** | **20.24x** / **4.94x** | 176.13 / 129.94 / **13.26** | **13.28x** / **9.80x** |
| `Keywords(400, IC=True)` | 1,676.09 / 54.52 / **8.03** | **208.64x** / **6.79x** | 1,710.36 / 98.63 / **12.98** | **131.78x** / **7.60x** |
| `IgnoreCaseParse(200 words)` (uncached) | 1,537.6 / 6,525.5 / **803.7** | **1.91x** / **8.12x** | 1,247.4 / 3,111.7 / **1,512.9** | 0.82x / **2.06x** |
| `IgnoreCaseParse(200 words)` (cached) | 1,537.6 / 6,525.5 / **0.587** | **2,620x** / **11,117x** | 1,247.4 / 3,111.7 / **0.455** | **2,743x** / **6,839x** |
| `IgnoreCaseParse(800 words)` (uncached) | 5,624.0 / 4,970.1 / **2,899.0** | **1.94x** / **1.71x** | 4,320.3 / 14,129.3 / **6,507.7** | 0.66x / **2.17x** |
| `IgnoreCaseParse(800 words)` (cached) | 5,624.0 / 4,970.1 / **2.114** | **2,661x** / **2,351x** | 4,320.3 / 14,129.3 / **1.471** | **2,937x** / **9,605x** |
| `Perl6QuoteRule` | 68,450.73 / 31.51 / **0.13** | **535,486x** / **246.5x** | 68,176.70 / 99.01 / **0.49** | **138,146x** / **200.6x** |
| `ReducedAmbiguousStars` | 17,909.25 / 9.29 / **0.07** | **247,197x** / **128.2x** | 18,174.46 / 24.96 / **0.23** | **78,499x** / **107.8x** |
| `ReDoS (a+)+b on a^30!` | 114,374.20 / 14.97 / **0.06** | **1,901,556x** / **248.9x** | 115,715.50 / 44.71 / **0.20** | **572,903x** / **221.4x** |

### 7. Regression Benchmarks (Tier-1 IL Calls, Fast-Fail Prefilters & Multi-Fold Tables)

| Case | Onisha Engine | `.NET 11.0` Onigwrap / GregsEx / T1 (us) | `.NET 11.0` vs Onigwrap / GregsEx | `.NET 4.8.1` Onigwrap / GregsEx / T1 (us) | `.NET 4.8.1` vs Onigwrap / GregsEx |
| :--- | :--- | ---: | :---: | ---: | :---: |
| `recursive-balanced-parens` | Tier-1 IL (`LeadingLiteral`) | 69.9 / 56.4 / **22.9** | **3.05x** / **2.46x** | 73.3 / 166.7 / **28.5** | **2.57x** / **5.85x** |
| `recursive-generic-type-args` | Tier-1 IL (`LeadingCharClass`) | 185.4 / 96.8 / **34.0** | **5.45x** / **2.85x** | 195.6 / 207.1 / **38.1** | **5.13x** / **5.43x** |
| `recursive-whole-pattern-g0` | Tier-1 IL (`LeadingLiteral`) | 4.3 / 3.1 / **0.8** | **5.55x** / **4.02x** | 5.0 / 7.9 / **2.0** | **2.45x** / **3.89x** |
| `call-backtrack-across-return` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 17.7 / 6.2 / **3.9** | **4.50x** / **1.58x** | 21.1 / 18.3 / **6.2** | **3.43x** / **2.96x** |
| `capture-in-nonnullable-loop` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 310.4 / 53.7 / **40.6** | **7.64x** / **1.32x** | 382.5 / 301.9 / **206.6** | **1.85x** / **1.46x** |
| `short-line-required-literal-miss` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 4,539.4 / 1,191.6 / **620.1** | **7.32x** / **1.92x** | 5,490.7 / 4,170.3 / **2,134.7** | **2.57x** / **1.95x** |
| `two-stage-lookahead-anchor` | Tier-1 IL (`InnerLiteralWithPrefixClass`) | 54,078.3 / 21,425.9 / **2,823.1** | **19.16x** / **7.59x** | 60,960.4 / 55,833.9 / **6,958.5** | **8.76x** / **8.02x** |
| `ic-multifold-keywords` | Tier-1 IL (`LeadingCharClass`) | 9,054.1 / 793.9 / **258.6** | **35.01x** / **3.07x** | 10,940.7 / 2,351.5 / **435.1** | **25.14x** / **5.40x** |
| **Geomean (8 cases)** | | | **7.93x** / **2.68x** | | **4.30x** / **3.82x** |

## Building, Testing & Benchmarking

```powershell
# Build all TFMs (netstandard2.0, net10.0, net11.0, plus net481 on Windows)
dotnet build Onisha.slnx -c Release

# Run full test suite across all test TFMs
dotnet test -c Release

# Run full head-to-head comparison vs Native Oniguruma (Onigwrap) & GregsEx
dotnet run --project benchmarks/Onisha.Benchmarks/Onisha.Benchmarks.csproj -c Release -f net11.0 -- --compare
.\benchmarks\Onisha.Benchmarks\bin\Release\net481\Onisha.Benchmarks.exe --compare

# Filter to specific sections (shapes | scanner | calls | keywords | parse | backtrack | regression)
dotnet run --project benchmarks/Onisha.Benchmarks/Onisha.Benchmarks.csproj -c Release -f net11.0 -- --compare regression

# Run BenchmarkDotNet suites with [MemoryDiagnoser]
dotnet run --project benchmarks/Onisha.Benchmarks/Onisha.Benchmarks.csproj -c Release -f net11.0 -- --filter "*OnigurumaNativeBenchmarks*" --job short
dotnet run --project benchmarks/Onisha.Benchmarks/Onisha.Benchmarks.csproj -c Release -f net11.0 -- --filter "*RegressionBenchmarks*" --job short
```

## License

Onisha is licensed under the [MIT License](LICENSE). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for Oniguruma 2-Clause BSD and TextMate grammar corpus license notices.
