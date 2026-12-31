// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Text;

namespace FlintBox;

internal sealed class VtTerminal
{
    internal readonly record struct Style(int Foreground, int Background, bool Bold, bool Faint,
        bool Italic, bool Underline, bool Inverse, bool Hidden, bool Strike);

    internal readonly record struct Cell(string? Text, Style Style, byte Width = 1);

    internal sealed class Line(int columns)
    {
        internal Cell[] Cells = new Cell[columns];
        internal bool Wrapped;
    }

    private readonly record struct Cursor(int Column, int Row, Style Style, bool Origin,
        bool Wrap, bool PendingWrap, bool Graphics0, bool Graphics1, bool UseGraphics1);

    private sealed class Screen(int columns, int rows)
    {
        internal List<Line> Lines = NewLines(columns, rows);
        internal int Column, Row, Top, Bottom = rows - 1;
        internal bool PendingWrap;
        internal Cursor? Saved;
    }

    private enum ParseState { Ground, Escape, EscapeIntermediate, Csi, String, StringEscape }

    private const int HistoryLimit = 5000;
    private readonly List<Line> history = [];
    private readonly HashSet<int> tabStops = [];
    private readonly StringBuilder sequence = new(32);
    private Screen primary, alternate, screen;
    private Cursor? alternateReturn;
    private Style style;
    private Rune? lastPrinted;
    private ParseState parser;
    private char escapeIntermediate, highSurrogate;
    private bool origin, insert, graphics0, graphics1, useGraphics1, osc;
    private bool wrap = true;
    private int tabColumns;

    internal VtTerminal(int columns, int rows)
    {
        Columns = columns;
        Rows = rows;
        primary = screen = new Screen(columns, rows);
        alternate = new Screen(columns, rows);
        GrowTabs(columns);
    }

    internal int Columns { get; private set; }
    internal int Rows { get; private set; }
    internal int Column => screen.Column;
    internal int Row => screen.Row;
    internal int HistoryCount => IsAlternate ? 0 : history.Count;
    internal long HistoryAdded { get; private set; }
    internal long HistoryDiscarded { get; private set; }
    internal int ScreenGeneration { get; private set; }
    internal bool IsAlternate => ReferenceEquals(screen, alternate);
    internal bool CursorVisible { get; private set; } = true;
    internal int CursorShape { get; private set; }
    internal bool ReverseScreen { get; private set; }
    internal bool ApplicationCursor { get; private set; }
    internal bool ApplicationKeypad { get; private set; }
    internal bool BracketedPaste { get; private set; }
    internal bool NewLineMode { get; private set; }
    internal event Action<string>? Reply;

    internal Line GetLine(int index) => index < HistoryCount
        ? history[index] : screen.Lines[index - HistoryCount];

    internal string ScreenText
    {
        get
        {
            var result = new StringBuilder();
            for (int row = 0; row < Rows; row++)
            {
                if (row > 0) result.Append('\n');
                int start = result.Length;
                AppendText(result, screen.Lines[row], 0, Columns - 1);
                TrimSpaces(result, start);
            }
            return result.ToString().TrimEnd('\n');
        }
    }

    internal static void AppendText(StringBuilder result, Line line, int first, int last)
    {
        if (first < line.Cells.Length && line.Cells[first].Width == 0 &&
            first > 0 && line.Cells[first - 1].Width == 2) first--;
        for (int column = first; column <= last; column++)
        {
            if (column >= line.Cells.Length)
            {
                result.Append(' ');
                continue;
            }
            var cell = line.Cells[column];
            if (cell.Width != 0 || column == 0 || line.Cells[column - 1].Width != 2)
                result.Append(cell.Text ?? " ");
        }
    }

    internal static void TrimSpaces(StringBuilder result, int start)
    {
        while (result.Length > start && result[^1] == ' ') result.Length--;
    }

    internal void Reset()
    {
        primary = screen = new Screen(Columns, Rows);
        alternate = new Screen(Columns, Rows);
        ClearHistory();
        ScreenGeneration++;
        tabStops.Clear();
        tabColumns = 0;
        GrowTabs(Columns);
        alternateReturn = null;
        style = default;
        lastPrinted = null;
        sequence.Clear();
        parser = ParseState.Ground;
        highSurrogate = '\0';
        origin = insert = graphics0 = graphics1 = useGraphics1 = false;
        CursorVisible = wrap = true;
        CursorShape = 0;
        ReverseScreen = ApplicationCursor = ApplicationKeypad = BracketedPaste = NewLineMode = false;
    }

    internal void Resize(int columns, int rows)
    {
        if (Columns == columns && Rows == rows) return;
        ResizeScreen(primary, columns, rows, true);
        ResizeScreen(alternate, columns, rows, false);
        GrowTabs(columns);
        Columns = columns;
        Rows = rows;
        ScreenGeneration++;
    }

    private void ResizeScreen(Screen target, int columns, int rows, bool saveHistory)
    {
        if (rows < Rows)
        {
            int removeTop = Math.Max(0, target.Row - rows + 1);
            for (int i = 0; i < removeTop; i++)
                if (saveHistory) SaveHistory(target.Lines[i]);
            target.Lines.RemoveRange(0, removeTop);
            target.Lines.RemoveRange(rows, target.Lines.Count - rows);
            target.Row -= removeTop;
        }
        while (target.Lines.Count < rows) target.Lines.Add(new Line(columns));
        if (columns != Columns)
        {
            foreach (var line in target.Lines)
            {
                if (columns < line.Cells.Length && line.Cells[columns - 1].Width == 2)
                    line.Cells[columns - 1] = default;
                Array.Resize(ref line.Cells, columns);
                line.Wrapped = false;
            }
        }
        target.Column = Math.Min(target.Column, columns - 1);
        target.Top = 0;
        target.Bottom = rows - 1;
        target.PendingWrap = false;
    }

    private void GrowTabs(int columns)
    {
        for (int i = Math.Max(8, (tabColumns + 7) / 8 * 8); i < columns; i += 8)
            tabStops.Add(i);
        tabColumns = Math.Max(tabColumns, columns);
    }

    internal void Feed(string data)
    {
        foreach (char character in data)
        {
            if (highSurrogate != '\0')
            {
                char first = highSurrogate;
                highSurrogate = '\0';
                if (Rune.TryCreate(first, character, out var pair))
                {
                    if (parser == ParseState.Ground) Write(pair);
                    continue;
                }
                if (parser == ParseState.Ground) Write(Rune.ReplacementChar);
            }
            if (char.IsHighSurrogate(character)) highSurrogate = character;
            else if (char.IsLowSurrogate(character))
            {
                if (parser == ParseState.Ground) Write(Rune.ReplacementChar);
            }
            else Parse(character);
        }
    }

    private void Parse(char value)
    {
        if (value is '\x18' or '\x1A')
        {
            parser = ParseState.Ground;
            return;
        }
        if (parser is ParseState.String or ParseState.StringEscape)
        {
            if (value == '\x9C' || (osc && value == '\a') ||
                (parser == ParseState.StringEscape && value == '\\'))
                parser = ParseState.Ground;
            else parser = value == '\x1B' ? ParseState.StringEscape : ParseState.String;
            return;
        }
        switch (value)
        {
            case '\x1B': parser = ParseState.Escape; return;
            case '\x9B': BeginCsi(); return;
            case '\x90': case '\x98': case '\x9D': case '\x9E': case '\x9F':
                BeginString(value == '\x9D'); return;
            case '\b': MoveColumn(screen.Column - 1); return;
            case '\t': Tab(1, true); return;
            case '\n': case '\v': case '\f':
                if (NewLineMode) MoveColumn(0);
                Index();
                return;
            case '\r': MoveColumn(0); return;
            case '\x0E': useGraphics1 = true; return;
            case '\x0F': useGraphics1 = false; return;
            case '\x84': Index(); return;
            case '\x85': MoveColumn(0); Index(); return;
            case '\x88': tabStops.Add(screen.Column); return;
            case '\x8D': ReverseIndex(); return;
        }
        if (value < ' ' || value is >= '\x7F' and <= '\x9F') return;

        switch (parser)
        {
            case ParseState.Ground: Write(new Rune(value)); break;
            case ParseState.Escape: Escape(value); break;
            case ParseState.EscapeIntermediate:
                if (value is >= ' ' and <= '/') break;
                parser = ParseState.Ground;
                if (escapeIntermediate == '(') graphics0 = value == '0';
                if (escapeIntermediate == ')') graphics1 = value == '0';
                if (escapeIntermediate == '#' && value == '8') FillAlignmentPattern();
                break;
            case ParseState.Csi:
                if (value is >= '@' and <= '~')
                {
                    parser = ParseState.Ground;
                    if (sequence.Length <= 128) ExecuteCsi(sequence.ToString(), value);
                }
                else if (value is >= ' ' and <= '?' && sequence.Length <= 128) sequence.Append(value);
                break;
        }
    }

    private void BeginCsi()
    {
        sequence.Clear();
        parser = ParseState.Csi;
    }

    private void BeginString(bool isOsc)
    {
        osc = isOsc;
        parser = ParseState.String;
    }

    private void Escape(char value)
    {
        parser = ParseState.Ground;
        switch (value)
        {
            case '[': BeginCsi(); break;
            case ']': case 'P': case 'X': case '^': case '_': BeginString(value == ']'); break;
            case '7': screen.Saved = CaptureCursor(); break;
            case '8': RestoreCursor(screen.Saved); break;
            case 'D': Index(); break;
            case 'E': MoveColumn(0); Index(); break;
            case 'H': tabStops.Add(screen.Column); break;
            case 'M': ReverseIndex(); break;
            case 'Z': Reply?.Invoke("\x1b[?1;2c"); break;
            case '=': ApplicationKeypad = true; break;
            case '>': ApplicationKeypad = false; break;
            case 'c': Reset(); break;
            case >= ' ' and <= '/':
                escapeIntermediate = value;
                parser = ParseState.EscapeIntermediate;
                break;
        }
    }

    private static int Parameter(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : 0;

    private void ExecuteCsi(string parameters, char command)
    {
        char prefix = parameters.Length > 0 && parameters[0] is >= '<' and <= '?'
            ? parameters[0] : '\0';
        if (prefix != '\0') parameters = parameters[1..];
        char intermediate = parameters.Length > 0 && parameters[^1] is >= ' ' and <= '/'
            ? parameters[^1] : '\0';
        if (intermediate != '\0') parameters = parameters[..^1];
        if (parameters.Any(value => value is not (>= '0' and <= '9' or ';' or ':'))) return;
        string[] fields = parameters.Split(';');
        int p = Parameter(fields[0]);
        int count = Math.Clamp(p, 1, Math.Max(Columns, Rows));
        int position = Math.Max(1, p) - 1;
        if (intermediate != '\0')
        {
            if (prefix == '\0' && intermediate == ' ' && command == 'q' && p <= 6) CursorShape = p;
            if (prefix == '\0' && intermediate == '!' && command == 'p') SoftReset();
            return;
        }
        if (command is 'h' or 'l')
        {
            if (prefix is '\0' or '?')
                foreach (string field in fields) SetMode(Parameter(field), command == 'h', prefix == '?');
            return;
        }
        if (command == 'c' && p == 0)
        {
            if (prefix == '\0') Reply?.Invoke("\x1b[?1;2c");
            else if (prefix == '>') Reply?.Invoke("\x1b[>0;276;0c");
            return;
        }
        if (command == 'n' && prefix is '\0' or '?')
        {
            if (p == 5 && prefix == '\0') Reply?.Invoke("\x1b[0n");
            if (p == 6)
            {
                int row = screen.Row - (origin ? screen.Top : 0) + 1;
                Reply?.Invoke(FormattableString.Invariant($"\x1b[{(prefix == '?' ? "?" : "")}{row};{screen.Column + 1}R"));
            }
            return;
        }
        if (prefix != '\0')
        {
            if (prefix == '?' && command == 'J') EraseDisplay(p);
            if (prefix == '?' && command == 'K') EraseLine(p);
            return;
        }
        switch (command)
        {
            case 'A': MoveRow(screen.Row - count, relative: true); break;
            case 'B': case 'e': MoveRow(screen.Row + count, relative: true); break;
            case 'C': case 'a': MoveColumn(screen.Column + count); break;
            case 'D': MoveColumn(screen.Column - count); break;
            case 'E': MoveRow(screen.Row + count, relative: true); MoveColumn(0); break;
            case 'F': MoveRow(screen.Row - count, relative: true); MoveColumn(0); break;
            case 'G': case '`': MoveColumn(position); break;
            case 'H': case 'f':
                MoveRow(position, relative: false);
                MoveColumn(fields.Length >= 2 ? Math.Max(1, Parameter(fields[1])) - 1 : 0);
                break;
            case 'd': MoveRow(position, relative: false); break;
            case 'I': Tab(count, true); break;
            case 'Z': Tab(count, false); break;
            case 'J': EraseDisplay(p); break;
            case 'K': EraseLine(p); break;
            case 'b':
                if (lastPrinted is Rune repeat)
                    for (int i = 0; i < count; i++) Write(repeat);
                break;
            case 'X': Erase(screen.Row, screen.Column, Math.Min(Columns - 1, screen.Column + count - 1)); break;
            case '@': ShiftCells(count, true); break;
            case 'P': ShiftCells(count, false); break;
            case 'L': case 'M':
                if (screen.Row >= screen.Top && screen.Row <= screen.Bottom)
                {
                    Scroll(screen.Row, screen.Bottom, count, command == 'M', false);
                    screen.PendingWrap = false;
                }
                break;
            case 'S': Scroll(screen.Top, screen.Bottom, count, true, true); break;
            case 'T': Scroll(screen.Top, screen.Bottom, count, false, false); break;
            case 'g':
                if (p == 0) tabStops.Remove(screen.Column);
                else if (p == 3) tabStops.Clear();
                break;
            case 'm': SetStyle(fields); break;
            case 'r':
                int top = Math.Clamp(p, 1, Rows) - 1;
                int bottom = fields.Length >= 2 ? Parameter(fields[1]) : 0;
                bottom = bottom == 0 ? Rows - 1 : Math.Clamp(bottom, 1, Rows) - 1;
                if (top < bottom || Rows == 1)
                {
                    screen.Top = top;
                    screen.Bottom = bottom;
                    MoveRow(0, relative: false);
                    MoveColumn(0);
                }
                break;
            case 's': screen.Saved = CaptureCursor(); break;
            case 'u': RestoreCursor(screen.Saved); break;
            case 't':
                if (p == 18) Reply?.Invoke(FormattableString.Invariant($"\x1b[8;{Rows};{Columns}t"));
                break;
        }
    }

    private void SetMode(int mode, bool enabled, bool dec)
    {
        if (!dec)
        {
            if (mode == 4) insert = enabled;
            if (mode == 20) NewLineMode = enabled;
            return;
        }
        switch (mode)
        {
            case 1: ApplicationCursor = enabled; break;
            case 5: ReverseScreen = enabled; break;
            case 6: origin = enabled; MoveRow(0, relative: false); MoveColumn(0); break;
            case 7: wrap = enabled; screen.PendingWrap = false; break;
            case 25: CursorVisible = enabled; break;
            case 47: case 1047: case 1049: SwitchScreen(mode, enabled); break;
            case 66: ApplicationKeypad = enabled; break;
            case 1048:
                if (enabled) screen.Saved = CaptureCursor();
                else RestoreCursor(screen.Saved);
                break;
            case 2004: BracketedPaste = enabled; break;
        }
    }

    private void SwitchScreen(int mode, bool enabled)
    {
        if (enabled == IsAlternate) return;
        if (enabled)
        {
            if (mode == 1049)
            {
                alternateReturn = CaptureCursor();
                alternate = new Screen(Columns, Rows);
            }
            screen = alternate;
        }
        else
        {
            screen = primary;
            if (mode is 1047 or 1049) alternate = new Screen(Columns, Rows);
            if (mode == 1049) RestoreCursor(alternateReturn);
            alternateReturn = null;
        }
        ScreenGeneration++;
    }

    private void SoftReset()
    {
        CursorVisible = wrap = true;
        CursorShape = 0;
        origin = insert = ApplicationCursor = ApplicationKeypad = false;
        graphics0 = graphics1 = useGraphics1 = false;
        screen.Top = 0;
        screen.Bottom = Rows - 1;
        screen.PendingWrap = false;
        screen.Saved = null;
        style = default;
    }

    private Cursor CaptureCursor() => new(screen.Column, screen.Row, style, origin, wrap,
        screen.PendingWrap, graphics0, graphics1, useGraphics1);

    private void RestoreCursor(Cursor? saved)
    {
        if (saved is not Cursor cursor) return;
        screen.Column = Math.Clamp(cursor.Column, 0, Columns - 1);
        screen.Row = Math.Clamp(cursor.Row, 0, Rows - 1);
        screen.PendingWrap = cursor.PendingWrap && screen.Column == Columns - 1;
        style = cursor.Style;
        origin = cursor.Origin;
        wrap = cursor.Wrap;
        graphics0 = cursor.Graphics0;
        graphics1 = cursor.Graphics1;
        useGraphics1 = cursor.UseGraphics1;
    }

    private void SetStyle(string[] fields)
    {
        for (int i = 0; i < fields.Length; i++)
        {
            string[]? sub = fields[i].Contains(':') ? fields[i].Split(':') : null;
            int code = Parameter(sub?[0] ?? fields[i]);
            if (code is 38 or 48)
            {
                int color = ExtendedColor(fields, sub, ref i);
                if (color != 0)
                    style = code == 38 ? style with { Foreground = color } : style with { Background = color };
                continue;
            }
            style = code switch
            {
                0 => default,
                1 => style with { Bold = true },
                2 => style with { Faint = true },
                3 => style with { Italic = true },
                4 or 21 => style with { Underline = sub is not { Length: > 1 } || sub[1] != "0" },
                7 => style with { Inverse = true },
                8 => style with { Hidden = true },
                9 => style with { Strike = true },
                22 => style with { Bold = false, Faint = false },
                23 => style with { Italic = false },
                24 => style with { Underline = false },
                27 => style with { Inverse = false },
                28 => style with { Hidden = false },
                29 => style with { Strike = false },
                >= 30 and <= 37 => style with { Foreground = code - 29 },
                39 => style with { Foreground = 0 },
                >= 40 and <= 47 => style with { Background = code - 39 },
                49 => style with { Background = 0 },
                >= 90 and <= 97 => style with { Foreground = code - 81 },
                >= 100 and <= 107 => style with { Background = code - 91 },
                _ => style
            };
        }
    }

    private static int ExtendedColor(string[] fields, string[]? sub, ref int index)
    {
        if (sub != null)
        {
            if (sub.Length == 3 && sub[1] == "5") return Math.Clamp(Parameter(sub[2]), 0, 255) + 1;
            if (sub.Length is 5 or 6 && sub[1] == "2")
                return Rgb(sub[^3], sub[^2], sub[^1]);
            return 0;
        }
        if (index + 1 == fields.Length) return 0;
        string mode = fields[++index];
        if (mode == "5" && index + 1 < fields.Length)
            return Math.Clamp(Parameter(fields[++index]), 0, 255) + 1;
        if (mode == "2" && index + 3 < fields.Length)
        {
            int color = Rgb(fields[index + 1], fields[index + 2], fields[index + 3]);
            index += 3;
            return color;
        }
        if (mode == "2") index = fields.Length;
        return 0;
    }

    private static int Rgb(string red, string green, string blue) =>
        0x1000000 | Math.Clamp(Parameter(red), 0, 255) << 16 |
        Math.Clamp(Parameter(green), 0, 255) << 8 | Math.Clamp(Parameter(blue), 0, 255);

    private static List<Line> NewLines(int columns, int rows)
    {
        var lines = new List<Line>(rows);
        for (int i = 0; i < rows; i++) lines.Add(new Line(columns));
        return lines;
    }

    private Line BlankLine()
    {
        var line = new Line(Columns);
        if (style.Background != 0 || style.Inverse) Array.Fill(line.Cells, BlankCell);
        return line;
    }

    private Cell BlankCell => new(null, style);

    private void SaveHistory(Line line)
    {
        history.Add(line);
        HistoryAdded++;
        if (history.Count <= HistoryLimit) return;
        // Drop in batches to keep sustained output from shifting the entire list per row.
        const int batch = 128;
        history.RemoveRange(0, batch);
        HistoryDiscarded += batch;
    }

    private void ClearHistory()
    {
        HistoryDiscarded += history.Count;
        history.Clear();
    }

    private void Scroll(int top, int bottom, int count, bool up, bool saveHistory)
    {
        count = Math.Min(count, bottom - top + 1);
        if (up && saveHistory && !IsAlternate && top == 0 && bottom == Rows - 1)
            for (int i = 0; i < count; i++) SaveHistory(screen.Lines[top + i]);
        screen.Lines.RemoveRange(up ? top : bottom - count + 1, count);
        for (int i = 0; i < count; i++) screen.Lines.Insert(up ? bottom - count + 1 + i : top + i, BlankLine());
    }

    private void MoveColumn(int column)
    {
        screen.Column = Math.Clamp(column, 0, Columns - 1);
        screen.PendingWrap = false;
    }

    private void MoveRow(int row, bool relative)
    {
        bool withinMargins = origin || (relative && screen.Row >= screen.Top && screen.Row <= screen.Bottom);
        if (!relative && origin) row = Math.Min(row, screen.Bottom - screen.Top) + screen.Top;
        screen.Row = withinMargins ? Math.Clamp(row, screen.Top, screen.Bottom) : Math.Clamp(row, 0, Rows - 1);
        screen.PendingWrap = false;
    }

    private void Index()
    {
        if (screen.Row == screen.Bottom) Scroll(screen.Top, screen.Bottom, 1, true, true);
        else if (screen.Row < Rows - 1) screen.Row++;
        screen.PendingWrap = false;
    }

    private void ReverseIndex()
    {
        if (screen.Row == screen.Top) Scroll(screen.Top, screen.Bottom, 1, false, false);
        else if (screen.Row > 0) screen.Row--;
        screen.PendingWrap = false;
    }

    private void Tab(int count, bool forward)
    {
        int column = screen.Column;
        int step = forward ? 1 : -1;
        int edge = forward ? Columns - 1 : 0;
        while (column != edge && count > 0)
        {
            column += step;
            if (tabStops.Contains(column)) count--;
        }
        MoveColumn(column);
    }

    private void EraseDisplay(int mode)
    {
        if (mode == 3)
        {
            if (!IsAlternate) ClearHistory();
            return;
        }
        if (mode is < 0 or > 2) return;
        int first = mode == 0 ? screen.Row : 0;
        int last = mode == 1 ? screen.Row : Rows - 1;
        for (int row = first; row <= last; row++)
            Erase(row, mode == 0 && row == first ? screen.Column : 0,
                mode == 1 && row == last ? screen.Column : Columns - 1);
    }

    private void EraseLine(int mode)
    {
        if (mode is < 0 or > 2) return;
        Erase(screen.Row, mode == 0 ? screen.Column : 0, mode == 1 ? screen.Column : Columns - 1);
    }

    private void Erase(int row, int first, int last)
    {
        var line = screen.Lines[row];
        if (first > 0 && line.Cells[first - 1].Width == 2) first--;
        if (line.Cells[last].Width == 2 && last + 1 < Columns) last++;
        Array.Fill(line.Cells, BlankCell, first, last - first + 1);
        if (last == Columns - 1) line.Wrapped = false;
    }

    private void ShiftCells(int count, bool right)
    {
        var line = screen.Lines[screen.Row];
        var cells = line.Cells;
        int column = screen.Column;
        count = Math.Min(count, Columns - column);
        if (column > 0 && cells[column - 1].Width == 2) cells[column - 1] = BlankCell;
        if (right)
        {
            Array.Copy(cells, column, cells, column + count, Columns - column - count);
            Array.Fill(cells, BlankCell, column, count);
        }
        else
        {
            Array.Copy(cells, column + count, cells, column, Columns - column - count);
            Array.Fill(cells, BlankCell, Columns - count, count);
        }
        for (int i = column; i < Columns; i++)
        {
            if (cells[i].Width == 2 && (i == Columns - 1 || cells[i + 1].Width != 0))
                cells[i] = BlankCell;
            if (cells[i].Width == 0 && cells[i].Text != null &&
                (i == 0 || cells[i - 1].Width != 2)) cells[i] = BlankCell;
        }
        line.Wrapped = false;
        screen.PendingWrap = false;
    }

    private void FillAlignmentPattern()
    {
        foreach (var line in screen.Lines)
        {
            Array.Fill(line.Cells, new Cell("E", default));
            line.Wrapped = false;
        }
        MoveRow(0, relative: false);
        MoveColumn(0);
    }

    private void Write(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format ||
            rune.Value is >= 0x1F3FB and <= 0x1F3FF)
        {
            AppendCombining(rune);
            return;
        }
        int width = UnicodeWidth(rune.Value);
        if (screen.PendingWrap || (width == 2 && screen.Column == Columns - 1 && wrap && Columns > 1))
        {
            screen.Lines[screen.Row].Wrapped = true;
            Index();
            MoveColumn(0);
        }
        if (width > Columns - screen.Column)
        {
            rune = Rune.ReplacementChar;
            width = 1;
        }
        if (insert) ShiftCells(width, true);
        var line = screen.Lines[screen.Row];
        int column = screen.Column;
        ClearOverlap(line.Cells, column, width);
        string text = (useGraphics1 ? graphics1 : graphics0) && rune.Value is >= 0x60 and <= 0x7E
            ? "◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·"[rune.Value - 0x60].ToString()
            : rune.ToString();
        line.Cells[column] = new Cell(text, style, (byte)width);
        lastPrinted = rune;
        if (width == 2) line.Cells[column + 1] = new Cell("", style, 0);
        if (column + width < Columns) screen.Column = column + width;
        else
        {
            screen.Column = Columns - 1;
            screen.PendingWrap = wrap;
        }
    }

    private void ClearOverlap(Cell[] cells, int column, int width)
    {
        if (column > 0 && cells[column - 1].Width == 2) cells[column - 1] = BlankCell;
        int last = column + width - 1;
        if (last + 1 < Columns && cells[last].Width == 2) cells[last + 1] = BlankCell;
    }

    private void AppendCombining(Rune rune)
    {
        int row = screen.Row;
        int column = screen.PendingWrap ? screen.Column : screen.Column - 1;
        if (column < 0 && row > 0 && screen.Lines[row - 1].Wrapped)
        {
            row--;
            column = Columns - 1;
        }
        if (column < 0) return;
        var cells = screen.Lines[row].Cells;
        if (column > 0 && cells[column - 1].Width == 2) column--;
        var previous = cells[column];
        if (previous.Text is { Length: < 32 }) cells[column] = previous with { Text = previous.Text + rune.ToString() };
    }

    private static int UnicodeWidth(int value) => value is
        >= 0x1100 and <= 0x115F or 0x2329 or 0x232A or
        >= 0x2E80 and <= 0xA4CF and not 0x303F or >= 0xAC00 and <= 0xD7A3 or
        >= 0xF900 and <= 0xFAFF or >= 0xFE10 and <= 0xFE19 or >= 0xFE30 and <= 0xFE6F or
        >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1FAFF or
        >= 0x20000 and <= 0x3FFFD ? 2 : 1;
}
