// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FlintBox;

internal sealed partial class VtView : FrameworkElement
{
    private const double Padding = 8;
    private const double FontSize = 14;
    private static readonly Color DefaultForeground = Color.FromRgb(219, 224, 232);
    private static readonly Color DefaultBackground = Color.FromRgb(22, 26, 34);
    private static readonly Brush SelectionBackground = BrushFor(Color.FromRgb(40, 83, 112));
    private static readonly Brush CursorBrush = BrushFor(Color.FromRgb(217, 226, 242));
    private static readonly Pen CursorOutline = new(CursorBrush, 1);
    private static readonly Typeface[] Fonts = [
        new("Consolas"),
        new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
        new(new FontFamily("Consolas"), FontStyles.Italic, FontWeights.Normal, FontStretches.Normal),
        new(new FontFamily("Consolas"), FontStyles.Italic, FontWeights.Bold, FontStretches.Normal)
    ];
    private static readonly int[] Palette = [
        0x20242C, 0xCF6069, 0x8AB879, 0xD4AB62, 0x6EABDF, 0xB890D2, 0x67B8BA, 0xCFD5DE,
        0x677382, 0xF47D85, 0xADE093, 0xF0CE80, 0x91C7FA, 0xD5ADF1, 0x89DCDB, 0xF4F7FB
    ];

    private readonly record struct Position(int Line, int Column);
    private readonly record struct Glyph(string Text, Color Color, int Font);
    private readonly VtTerminal terminal = new(80, 24);
    private readonly Dictionary<Color, Brush> brushes = [];
    private readonly Dictionary<Glyph, FormattedText> glyphs = [];
    private Position? selectionStart, selectionEnd;
    private int scrollOffset, wheelRemainder;
    private double cellWidth = 9, cellHeight = 18, dpi = 1;
    private bool dragging;

    static VtView() => CursorOutline.Freeze();

    internal VtView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        AutomationProperties.SetName(this, "SSH-терминал");
        terminal.Reply += data => Input?.Invoke(data);
        var copy = new MenuItem { Header = "Копировать", InputGestureText = "Ctrl+Shift+C" };
        copy.Click += (_, _) => Copy();
        var paste = new MenuItem { Header = "Вставить", InputGestureText = "Ctrl+Shift+V" };
        paste.Click += (_, _) => Paste();
        copy.Style = paste.Style = (Style)Application.Current.FindResource("Flint.TerminalCommand");
        ContextMenu = new ContextMenu { Items = { copy, paste } };
        ContextMenu.Opened += (_, _) =>
        {
            copy.IsEnabled = HasSelection;
            paste.IsEnabled = ClipboardHasText();
        };
        UpdateMetrics();
    }

    internal event Action<string>? Input;
    internal event Action<int, int>? Resized;
    internal int Columns => terminal.Columns;
    internal int Rows => terminal.Rows;
    internal string ScreenText => terminal.ScreenText;

    internal void Feed(string data)
    {
        long added = terminal.HistoryAdded;
        long discarded = terminal.HistoryDiscarded;
        int generation = terminal.ScreenGeneration;
        terminal.Feed(data);
        UpdateViewport(added, discarded, generation);
    }

    internal void Reset()
    {
        terminal.Reset();
        scrollOffset = wheelRemainder = 0;
        ClearSelection();
        InvalidateVisual();
    }

    private void UpdateViewport(long added, long discarded, int generation)
    {
        if (terminal.ScreenGeneration != generation)
        {
            scrollOffset = 0;
            ClearSelection();
        }
        else
        {
            long removed = terminal.HistoryDiscarded - discarded;
            if (scrollOffset > 0) scrollOffset = (int)Math.Min(terminal.HistoryCount,
                scrollOffset + terminal.HistoryAdded - added);
            if (removed > 0 && selectionStart is Position first && selectionEnd is Position last)
            {
                if (Math.Min(first.Line, last.Line) < removed) ClearSelection();
                else
                {
                    selectionStart = first with { Line = first.Line - (int)removed };
                    selectionEnd = last with { Line = last.Line - (int)removed };
                }
            }
        }
        InvalidateVisual();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        UpdateMetrics();
        int columns = Math.Clamp((int)Math.Floor((finalSize.Width - Padding * 2) / cellWidth), 2, 500);
        int rows = Math.Clamp((int)Math.Floor((finalSize.Height - Padding * 2) / cellHeight), 1, 200);
        if (columns != Columns || rows != Rows)
        {
            terminal.Resize(columns, rows);
            scrollOffset = Math.Min(scrollOffset, terminal.HistoryCount);
            ClearSelection();
            Resized?.Invoke(columns, rows);
            InvalidateVisual();
        }
        return finalSize;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateMetrics();
        InvalidateArrange();
        InvalidateVisual();
    }

    private void UpdateMetrics()
    {
        dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var sample = Format("M", Brushes.White, 0);
        glyphs.Clear();
        cellWidth = sample.WidthIncludingTrailingWhitespace;
        cellHeight = Math.Ceiling(sample.Height) + 2;
    }

    private FormattedText Format(string text, Brush brush, int font) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Fonts[font], FontSize, brush, dpi);

    protected override void OnRender(DrawingContext drawing)
    {
        var background = terminal.ReverseScreen ? DefaultForeground : DefaultBackground;
        drawing.DrawRectangle(GetBrush(background), null, new Rect(RenderSize));
        int top = terminal.HistoryCount - scrollOffset;
        bool showCursor = terminal.CursorVisible && scrollOffset == 0;
        int cursorColumn = terminal.Column;
        if (showCursor && cursorColumn > 0 &&
            terminal.GetLine(top + terminal.Row).Cells[cursorColumn - 1].Width == 2) cursorColumn--;
        var selection = OrderedSelection;
        for (int row = 0; row < Rows; row++)
        {
            var line = terminal.GetLine(top + row);
            for (int column = 0; column < Columns; column++)
            {
                var cell = column < line.Cells.Length ? line.Cells[column] : default;
                bool selected = selection is { } range &&
                    Compare(new Position(top + row, column), range.Start) >= 0 &&
                    Compare(new Position(top + row, column), range.End) <= 0;
                if (cell.Width == 2 && column + 1 < Columns && selection is { } nextRange)
                    selected |= Compare(new Position(top + row, column + 1), nextRange.Start) >= 0 &&
                        Compare(new Position(top + row, column + 1), nextRange.End) <= 0;
                if (cell.Width == 0 && column > 0 && line.Cells.Length >= column &&
                    line.Cells[column - 1].Width == 2) continue;
                bool atCursor = showCursor && row == terminal.Row && column == cursorColumn;
                DrawCell(drawing, cell, row, column, selected, atCursor, background);
            }
        }
        if (scrollOffset > 0)
        {
            double height = Rows * cellHeight;
            double thumb = Math.Max(12, height * Rows / (terminal.HistoryCount + Rows));
            double offset = (height - thumb) * top / terminal.HistoryCount;
            drawing.DrawRectangle(CursorBrush, null, new Rect(RenderSize.Width - 4, Padding + offset, 2, thumb));
        }
    }

    private void DrawCell(DrawingContext drawing, VtTerminal.Cell cell, int row, int column,
        bool selected, bool atCursor, Color screenBackground)
    {
        var style = cell.Style;
        Color foreground = ResolveColor(style.Foreground, DefaultForeground);
        Color background = ResolveColor(style.Background, DefaultBackground);
        if (style.Inverse ^ terminal.ReverseScreen) (foreground, background) = (background, foreground);
        if (style.Faint) foreground = Color.FromRgb((byte)((foreground.R + background.R) / 2),
            (byte)((foreground.G + background.G) / 2), (byte)((foreground.B + background.B) / 2));
        var bounds = new Rect(Padding + column * cellWidth, Padding + row * cellHeight,
            cellWidth * (cell.Width == 2 && column + 1 < Columns ? 2 : 1), cellHeight);
        bool block = atCursor && IsKeyboardFocused && terminal.CursorShape < 3;
        if (block) drawing.DrawRectangle(CursorBrush, null, bounds);
        else if (selected) drawing.DrawRectangle(SelectionBackground, null, bounds);
        else if (background != screenBackground) drawing.DrawRectangle(GetBrush(background), null, bounds);

        if (!style.Hidden && cell.Text is { Length: > 0 } content && content != " ")
        {
            if (block) foreground = DefaultBackground;
            else if (selected) foreground = Colors.White;
            int font = (style.Bold ? 1 : 0) + (style.Italic ? 2 : 0);
            var key = new Glyph(content, foreground, font);
            if (!glyphs.TryGetValue(key, out var glyph))
            {
                if (glyphs.Count >= 2048) glyphs.Clear();
                glyphs[key] = glyph = Format(content, GetBrush(foreground), font);
            }
            drawing.PushClip(new RectangleGeometry(bounds));
            drawing.DrawText(glyph, new Point(bounds.X, bounds.Y + (cellHeight - glyph.Height) / 2));
            drawing.Pop();
        }
        if (!style.Hidden && style.Underline)
            drawing.DrawRectangle(GetBrush(foreground), null, new Rect(bounds.X, bounds.Bottom - 2, bounds.Width, 1));
        if (!style.Hidden && style.Strike)
            drawing.DrawRectangle(GetBrush(foreground), null, new Rect(bounds.X, bounds.Y + cellHeight / 2, bounds.Width, 1));

        if (atCursor && !block)
        {
            if (!IsKeyboardFocused) drawing.DrawRectangle(null, CursorOutline,
                new Rect(bounds.X + 0.5, bounds.Y + 0.5, bounds.Width - 1, bounds.Height - 1));
            else if (terminal.CursorShape < 5) drawing.DrawRectangle(CursorBrush, null,
                new Rect(bounds.X, bounds.Bottom - 2, bounds.Width, 2));
            else drawing.DrawRectangle(CursorBrush, null, new Rect(bounds.X, bounds.Y, 2, bounds.Height));
        }
    }

    private Brush GetBrush(Color color)
    {
        if (brushes.TryGetValue(color, out var brush)) return brush;
        if (brushes.Count >= 512) brushes.Clear();
        return brushes[color] = BrushFor(color);
    }

    private static Brush BrushFor(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color ResolveColor(int code, Color fallback)
    {
        if (code == 0) return fallback;
        if (code >= 0x1000000) return Color.FromRgb((byte)(code >> 16), (byte)(code >> 8), (byte)code);
        int index = code - 1;
        if (index < 16)
        {
            int color = Palette[index];
            return Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color);
        }
        if (index >= 232)
        {
            byte gray = (byte)(8 + (index - 232) * 10);
            return Color.FromRgb(gray, gray, gray);
        }
        index -= 16;
        return Color.FromRgb(Level(index / 36), Level(index / 6 % 6), Level(index % 6));

        static byte Level(int value) => (byte)(value == 0 ? 0 : 55 + value * 40);
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (terminal.HistoryCount == 0) return;
        wheelRemainder += e.Delta;
        int lines = SystemParameters.WheelScrollLines;
        ScrollBy(wheelRemainder / Mouse.MouseWheelDeltaForOneLine * (lines < 0 ? Rows : lines));
        wheelRemainder %= Mouse.MouseWheelDeltaForOneLine;
        e.Handled = true;
    }

    private void ScrollBy(int rows)
    {
        scrollOffset = Math.Clamp(scrollOffset + rows, 0, terminal.HistoryCount);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || selectionStart == null)
            selectionStart = At(e.GetPosition(this));
        selectionEnd = At(e.GetPosition(this));
        dragging = CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(this);
        if (position.Y < Padding) ScrollBy(1);
        if (position.Y >= Padding + Rows * cellHeight) ScrollBy(-1);
        selectionEnd = At(position);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!dragging) return;
        selectionEnd = At(e.GetPosition(this));
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        dragging = false;
    }

    private Position At(Point point) => new(terminal.HistoryCount - scrollOffset +
        Math.Clamp((int)Math.Floor((point.Y - Padding) / cellHeight), 0, Rows - 1),
        Math.Clamp((int)Math.Floor((point.X - Padding) / cellWidth), 0, Columns - 1));

    private static int Compare(Position a, Position b) => a.Line == b.Line
        ? a.Column.CompareTo(b.Column) : a.Line.CompareTo(b.Line);

    private bool HasSelection => selectionStart != null && selectionEnd != null &&
        (dragging || selectionStart != selectionEnd);

    private (Position Start, Position End)? OrderedSelection
    {
        get
        {
            if (!HasSelection || selectionStart is not Position start || selectionEnd is not Position end) return null;
            return Compare(start, end) <= 0 ? (start, end) : (end, start);
        }
    }

    private void ClearSelection()
    {
        selectionStart = selectionEnd = null;
        if (dragging) ReleaseMouseCapture();
    }

    private void Copy()
    {
        if (OrderedSelection is not { } selection) return;
        var result = new StringBuilder();
        for (int row = selection.Start.Line; row <= selection.End.Line; row++)
        {
            int start = result.Length;
            var line = terminal.GetLine(row);
            VtTerminal.AppendText(result, line, row == selection.Start.Line ? selection.Start.Column : 0,
                row == selection.End.Line ? selection.End.Column : Columns - 1);
            if (row == selection.End.Line || line.Wrapped) continue;
            VtTerminal.TrimSpaces(result, start);
            result.AppendLine();
        }
        try { Clipboard.SetText(result.ToString()); }
        catch (ExternalException) { ShowClipboardError(); }
    }

    private static bool ClipboardHasText()
    {
        try { return Clipboard.ContainsText(); }
        catch (ExternalException) { return false; }
    }

    private void Paste()
    {
        string text;
        try { text = PreparePaste(Clipboard.GetText()); }
        catch (ExternalException) { ShowClipboardError(); return; }
        if (text.Length == 0 || Input == null) return;
        if (text.Contains('\n') && ConfirmPaste() != MessageBoxResult.Yes) return;
        text = text.Replace('\n', '\r');
        Send(terminal.BracketedPaste ? "\x1b[200~" + text + "\x1b[201~" : text);
    }

    private static string PreparePaste(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return new string(text.Where(c => c is '\t' or '\n' || !char.IsControl(c)).ToArray());
    }

    private MessageBoxResult ConfirmPaste()
    {
        const string message = "В буфере обмена есть переносы строк. Оболочка может сразу выполнить вставленные команды. Вставить текст?";
        const string title = "Вставка в SSH-терминал";
        return Window.GetWindow(this) is { } owner
            ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
    }

    private void ShowClipboardError()
    {
        const string message = "Не удалось получить доступ к буферу обмена.";
        if (Window.GetWindow(this) is { } owner)
            MessageBox.Show(owner, message, "SSH-терминал", MessageBoxButton.OK, MessageBoxImage.Warning);
        else MessageBox.Show(message, "SSH-терминал", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Send(string data)
    {
        scrollOffset = 0;
        ClearSelection();
        InvalidateVisual();
        Input?.Invoke(data);
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled) return;
        string text = e.Text.Length > 0 ? e.Text : e.SystemText;
        if (text.Length == 0 || text.Any(char.IsControl)) return;
        Send(Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            ? "\x1b" + text : text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !IsKeyboardFocused) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        bool control = modifiers.HasFlag(ModifierKeys.Control);
        bool shift = modifiers.HasFlag(ModifierKeys.Shift);
        bool alt = modifiers.HasFlag(ModifierKeys.Alt);
        if (control && !alt && ((shift && key == Key.C) || (!shift && key == Key.Insert)))
        {
            Copy();
            e.Handled = true;
        }
        else if ((control && !alt && key == Key.V) || (shift && !control && !alt && key == Key.Insert))
        {
            Paste();
            e.Handled = true;
        }
        else if (shift && !control && !alt && (key is Key.PageUp or Key.PageDown) && !terminal.IsAlternate)
        {
            ScrollBy(key == Key.PageUp ? Math.Max(1, Rows - 1) : -Math.Max(1, Rows - 1));
            e.Handled = true;
        }
        else if (KeySequence(key, modifiers, terminal.ApplicationCursor, terminal.ApplicationKeypad,
            terminal.NewLineMode) is string sequence)
        {
            Send(sequence);
            e.Handled = true;
        }
    }

    private static string? KeySequence(Key key, ModifierKeys modifiers, bool cursor, bool keypad, bool newLine)
    {
        bool shift = modifiers.HasFlag(ModifierKeys.Shift);
        bool alt = modifiers.HasFlag(ModifierKeys.Alt);
        bool control = modifiers.HasFlag(ModifierKeys.Control);
        if (modifiers.HasFlag(ModifierKeys.Windows) || (alt && !control && key is Key.F4 or Key.Space) ||
            (alt && control && (key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or
                Key.OemOpenBrackets or Key.OemCloseBrackets or Key.OemBackslash or Key.OemPipe or Key.OemMinus)))
            return null;
        int modifier = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (control ? 4 : 0);
        if (keypad && modifier == 1)
        {
            char applicationKey = key switch
            {
                >= Key.NumPad0 and <= Key.NumPad9 => (char)('p' + (key - Key.NumPad0)),
                Key.Decimal => 'n', Key.Add => 'k', Key.Subtract => 'm',
                Key.Multiply => 'j', Key.Divide => 'o', _ => '\0'
            };
            if (applicationKey != '\0') return "\x1bO" + applicationKey;
        }
        char final = key switch
        {
            Key.Up => 'A', Key.Down => 'B', Key.Right => 'C', Key.Left => 'D',
            Key.Home => 'H', Key.End => 'F', Key.F1 => 'P', Key.F2 => 'Q', Key.F3 => 'R', Key.F4 => 'S',
            _ => '\0'
        };
        if (final != '\0')
        {
            if (modifier != 1) return FormattableString.Invariant($"\x1b[1;{modifier}{final}");
            return (cursor || key is >= Key.F1 and <= Key.F4 ? "\x1bO" : "\x1b[") + final;
        }
        int tilde = key switch
        {
            Key.Insert => 2, Key.Delete => 3, Key.PageUp => 5, Key.PageDown => 6,
            Key.F5 => 15, Key.F6 => 17, Key.F7 => 18, Key.F8 => 19,
            Key.F9 => 20, Key.F10 => 21, Key.F11 => 23, Key.F12 => 24, _ => 0
        };
        if (tilde != 0) return modifier == 1 ? FormattableString.Invariant($"\x1b[{tilde}~")
            : FormattableString.Invariant($"\x1b[{tilde};{modifier}~");

        string? simple = key switch
        {
            Key.Enter => newLine ? "\r\n" : "\r",
            Key.Escape => "\x1b",
            Key.Tab when shift => "\x1b[Z",
            Key.Tab => "\t",
            Key.Back => control ? "\x08" : "\x7F",
            >= Key.A and <= Key.Z when control => ((char)(key - Key.A + 1)).ToString(),
            Key.Space or Key.D2 when control => "\0",
            Key.OemOpenBrackets or Key.D3 when control => "\x1b",
            Key.OemBackslash or Key.OemPipe or Key.D4 when control => "\x1c",
            Key.OemCloseBrackets or Key.D5 when control => "\x1d",
            Key.D6 when control => "\x1e",
            Key.OemMinus or Key.D7 when control => "\x1f",
            Key.D8 when control => "\x7f",
            _ => null
        };
        return alt && simple != null ? "\x1b" + simple : simple;
    }
}
