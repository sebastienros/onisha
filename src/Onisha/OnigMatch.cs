namespace Onisha;

public readonly record struct OnigMatchSpan(int Index, int Length)
{
    public int End => Index + Length;
    public ReadOnlySpan<char> GetSpan(ReadOnlySpan<char> input) => input.Slice(Index, Length);
}

public readonly record struct OnigCapture(bool Participated, int Index, int Length)
{
    public int End => Participated ? Index + Length : -1;
}

public readonly struct OnigGroup
{
    private readonly string _input;
    public int Index { get; }
    public int End { get; }
    public int Length => Index >= 0 ? End - Index : 0;
    public bool Success => Index >= 0;
    public string? Name { get; }
    public string? Value => Index >= 0 ? _input.Substring(Index, End - Index) : null;
    public ReadOnlySpan<char> ValueSpan => Index >= 0 ? _input.AsSpan(Index, End - Index) : default;

    internal OnigGroup(string input, int start, int end, string? name)
    {
        _input = input;
        Index = start;
        End = end;
        Name = name;
    }
}

public sealed class OnigMatch
{
    private readonly string _input;
    private readonly int _start;
    private readonly int _end;
    private readonly int[]? _registers;
    private readonly string?[]? _namesByIndex;

    internal OnigMatch(string input, int start, int end)
    {
        _input = input;
        _start = start;
        _end = end;
    }

    internal OnigMatch(string input, int[] registers, string?[]? namesByIndex)
    {
        _input = input;
        _start = registers[0];
        _end = registers[1];
        _registers = registers;
        _namesByIndex = namesByIndex;
    }

    public string Input => _input;
    public int Index => _start;
    public int End => _end;
    public int Length => _end - _start;
    public string Value => _input.Substring(_start, _end - _start);
    public ReadOnlySpan<char> ValueSpan => _input.AsSpan(_start, _end - _start);
    public int GroupCount => _registers is null ? 1 : _registers.Length / 2;

    public OnigGroup this[int groupIndex]
    {
        get
        {
            if (groupIndex == 0) return new OnigGroup(_input, _start, _end, null);
            int s = _registers![groupIndex * 2];
            int e = _registers[groupIndex * 2 + 1];
            string? name = _namesByIndex is not null && groupIndex < _namesByIndex.Length ? _namesByIndex[groupIndex] : null;
            return new OnigGroup(_input, s, e, name);
        }
    }
}
