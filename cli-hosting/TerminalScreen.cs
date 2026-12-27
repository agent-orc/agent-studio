using System.Globalization;
using System.Text;

namespace AgentStudio.CliHosting;

/// <summary>
/// Applies terminal output to a fixed grid, so callers read what is on the screen now.
/// Claude Code repaints only the cells that changed. Removing the control sequences from
/// its output loses the kept cells: "Current session" painted over "Loading usage data…"
/// arrives as "Current ses", a cursor move, "ion". Not thread-safe; the owner locks.
/// </summary>
internal sealed class TerminalScreen
{
    private enum Mode { Text, Escape, Sequence, StringText, StringEscape, Charset }

    private readonly int _columns;
    private readonly int _rows;
    private readonly string[][] _cells;
    private readonly StringBuilder _sequence = new();
    private Mode _mode;
    private int _row, _column, _savedRow, _savedColumn;
    private char _highSurrogate;

    internal TerminalScreen(int columns, int rows)
    {
        (_columns, _rows) = (columns, rows);
        _cells = Enumerable.Range(0, rows).Select(_ => BlankRow()).ToArray();
    }

    internal void Write(ReadOnlySpan<char> text)
    {
        foreach (var c in text) Write(c);
    }

    /// <summary>The visible rows without trailing spaces, separated by line feeds.</summary>
    internal string Render()
        => string.Join('\n', _cells.Select(row => string.Concat(row).TrimEnd()));

    private void Write(char c)
    {
        switch (_mode)
        {
            case Mode.Escape:
                Escape(c);
                return;
            case Mode.Charset:
                _mode = Mode.Text;
                return;
            case Mode.StringText:
                if (c == '\a') _mode = Mode.Text;
                else if (c == '\x1b') _mode = Mode.StringEscape;
                return;
            case Mode.StringEscape:
                _mode = c == '\\' ? Mode.Text : Mode.StringText;
                return;
            case Mode.Sequence when c is >= '@' and <= '~':
                _mode = Mode.Text;
                Apply(c, _sequence.ToString());
                return;
            case Mode.Sequence when c >= ' ':
                if (_sequence.Length < 64) _sequence.Append(c);
                return;
        }

        switch (c)
        {
            case '\x1b': _mode = Mode.Escape; break;
            case '\r': _column = 0; break;
            case '\n': LineFeed(); break;
            case '\b': _column = Math.Max(0, Math.Min(_column, _columns - 1) - 1); break;
            case '\t': _column = Math.Min(_columns - 1, (_column / 8 + 1) * 8); break;
            default:
                if (!char.IsControl(c)) Print(c);
                break;
        }
    }

    private void Print(char c)
    {
        if (char.IsHighSurrogate(c)) { _highSurrogate = c; return; }
        var text = char.IsLowSurrogate(c) && _highSurrogate != default ? $"{_highSurrogate}{c}" : c.ToString();
        _highSurrogate = default;
        if (CharUnicodeInfo.GetUnicodeCategory(text, 0) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.EnclosingMark or UnicodeCategory.Format) return;
        // A full row wraps only when the next character arrives.
        if (_column >= _columns) { _column = 0; LineFeed(); }
        _cells[_row][_column++] = text;
    }

    private void Escape(char c)
    {
        _mode = Mode.Text;
        switch (c)
        {
            case '[': _sequence.Clear(); _mode = Mode.Sequence; break;
            case ']' or 'P' or '_' or '^' or 'X': _mode = Mode.StringText; break;
            case '(' or ')' or '*' or '+' or '#' or '%': _mode = Mode.Charset; break;
            case '7': (_savedRow, _savedColumn) = (_row, _column); break;
            case '8': (_row, _column) = (_savedRow, _savedColumn); break;
            case 'D': LineFeed(); break;
            case 'E': _column = 0; LineFeed(); break;
            case 'M': _row = Math.Max(0, _row - 1); break;
            case 'c': EraseCells(0, _rows * _columns); (_row, _column) = (0, 0); break;
        }
    }

    private void Apply(char command, string parameters)
    {
        // Private modes do not move text, except the switch to or from the alternate screen.
        if (parameters.Length > 0 && parameters[0] is '?' or '>' or '<' or '=')
        {
            if (command is 'h' or 'l' && parameters is "?1049" or "?1047" or "?47")
                EraseCells(0, _rows * _columns);
            return;
        }

        var values = parameters.Split(';');
        int Raw(int index) => index < values.Length
            && int.TryParse(values[index], CultureInfo.InvariantCulture, out var value)
                ? Math.Clamp(value, 0, 9999) : 0;
        var count = Math.Max(1, Raw(0));
        var column = Math.Min(_column, _columns - 1);
        var here = _row * _columns + column;
        switch (command)
        {
            case 'A': MoveTo(_row - count, column); break;
            case 'B' or 'e': MoveTo(_row + count, column); break;
            case 'C' or 'a': MoveTo(_row, column + count); break;
            case 'D': MoveTo(_row, column - count); break;
            case 'E': MoveTo(_row + count, 0); break;
            case 'F': MoveTo(_row - count, 0); break;
            case 'G' or '`': MoveTo(_row, count - 1); break;
            case 'd': MoveTo(count - 1, column); break;
            case 'H' or 'f': MoveTo(count - 1, Math.Max(1, Raw(1)) - 1); break;
            case 's': (_savedRow, _savedColumn) = (_row, _column); break;
            case 'u': (_row, _column) = (_savedRow, _savedColumn); break;
            case 'J':
                EraseCells(Raw(0) == 0 ? here : 0, Raw(0) switch
                {
                    0 or 2 => _rows * _columns,
                    1 => here + 1,
                    _ => 0
                });
                break;
            case 'K':
                EraseCells(Raw(0) == 0 ? here : _row * _columns,
                    Raw(0) == 1 ? here + 1 : (_row + 1) * _columns);
                break;
            case 'X': EraseCells(here, Math.Min(here + count, (_row + 1) * _columns)); break;
            case 'P':
                ShiftCells(column, count);
                break;
            case '@':
                ShiftCells(column, -count);
                break;
            case 'S':
                for (var i = 0; i < Math.Min(count, _rows); i++) ScrollUp();
                break;
        }
    }

    private void MoveTo(int row, int column)
        => (_row, _column) = (Math.Clamp(row, 0, _rows - 1), Math.Clamp(column, 0, _columns - 1));

    private void ShiftCells(int from, int by)
    {
        var old = (string[])_cells[_row].Clone();
        for (var i = from; i < _columns; i++)
            _cells[_row][i] = i + by >= from && i + by < _columns ? old[i + by] : " ";
    }

    private void EraseCells(int start, int end)
    {
        for (var i = start; i < end; i++) _cells[i / _columns][i % _columns] = " ";
    }

    private void LineFeed()
    {
        if (_row < _rows - 1) _row++;
        else ScrollUp();
    }

    private void ScrollUp()
    {
        Array.Copy(_cells, 1, _cells, 0, _rows - 1);
        _cells[_rows - 1] = BlankRow();
    }

    private string[] BlankRow()
    {
        var row = new string[_columns];
        Array.Fill(row, " ");
        return row;
    }
}
