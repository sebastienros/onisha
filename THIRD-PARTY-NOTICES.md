# Third-Party Notices

Onisha is a clean-room .NET implementation licensed under the MIT License (see [LICENSE](LICENSE)).

## Oniguruma Unicode Property & Case-Folding Tables (`src/Onisha/Unicode/OnigurumaUnicodeData.g.cs`)

`src/Onisha/Unicode/OnigurumaUnicodeData.g.cs` encodes Unicode property ranges and case-folding equivalence tables matching Oniguruma 6.9.10 semantics. Oniguruma is licensed under the 2-Clause BSD License:

```text
Oniguruma LICENSE
-----------------

Copyright (c) 2002-2021  K.Kosako  <kkosako0@gmail.com>
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:
1. Redistributions of source code must retain the above copyright
   notice, this list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright
   notice, this list of conditions and the following disclaimer in the
   documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE AUTHOR AND CONTRIBUTORS ``AS IS'' AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
ARE DISCLAIMED.  IN NO EVENT SHALL THE AUTHOR OR CONTRIBUTORS BE LIABLE
FOR ANY CLAIM, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS
OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION)
HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT
LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY
OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF
SUCH DAMAGE.
```

## TextMate Grammar Test Corpora (`tests/corpora/oniguruma/`)

The test fixtures under `tests/corpora/oniguruma/` are derived from `tm-grammars` and VS Code TextMate grammars (MIT License). See [tests/corpora/oniguruma/LICENSE-tm-grammars.txt](tests/corpora/oniguruma/LICENSE-tm-grammars.txt) for full attributions.

## Public Algorithms & References

Onisha implements several well-known public algorithms in C#:

- **Oniguruma 6.9.10 Regular Expressions Syntax & Semantics** — K. Kosako.
- **Tiered RegExp execution & linear-time ReDoS fallback** — inspired by [Regine](https://github.com/sebastienros/regine), V8's Irregexp architecture, and Russ Cox's RE2 / Thompson NFA PikeVM & Lazy DFA literature.
- **Slim Teddy SIMD multi-literal scanning** — public PSHUFB nibble-hashing technique originally popularized in Hyperscan and Rust's `aho-corasick`.
- **xxHash64** — public non-cryptographic 64-bit hash specification by Yann Collet.
