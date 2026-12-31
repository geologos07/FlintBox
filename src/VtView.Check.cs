// SPDX-License-Identifier: MPL-2.0
using System.Windows.Input;

namespace FlintBox;

internal sealed partial class VtView
{
    internal static bool Check()
    {
        var vt = new VtTerminal(12, 4);
        vt.Feed("prompt> vi\r\n\x1b[?10");
        vt.Feed("49h\x1b[H\x1b[2J\x1b[?25l\x1b(0lq\x1b[8bk\x1b(B\r\n");
        vt.Feed("\x1b[1;31;48;5;17mfile\x1b[0m\x1b[4;1H\x1b[7m -- INSERT \x1b[K");
        if (!vt.IsAlternate || vt.CursorVisible || vt.HistoryCount != 0 ||
            vt.ScreenText != "┌─────────┐\nfile\n\n -- INSERT" ||
            vt.GetLine(1).Cells[0].Style is not { Bold: true, Foreground: 2, Background: 18 }) return false;
        vt.Feed("\x1b[?25h\x1b[?1049l$ ");
        if (vt.IsAlternate || !vt.CursorVisible || vt.ScreenText != "prompt> vi\n$") return false;

        vt.Reset();
        vt.Feed("head\r\n1\r\n2\r\nfoot\x1b[2;3r\x1b[3;1H\n3");
        if (vt.ScreenText != "head\n2\n3\nfoot" || vt.HistoryCount != 0) return false;
        vt.Feed("\x1b[2;1H\x1bMtop");
        if (vt.ScreenText != "head\ntop\n2\nfoot") return false;
        vt.Feed("\x1b[r\x1b[4;1H\r\nnew");
        if (vt.ScreenText != "top\n2\nfoot\nnew" ||
            vt.HistoryCount != 1 || vt.GetLine(0).Cells[0].Text != "h") return false;
        vt.Resize(8, 3);
        if (vt.ScreenText != "2\nfoot\nnew" || vt.HistoryCount != 2 || vt.Row != 2) return false;
        vt.Feed("\x1b[3J");
        if (vt.HistoryCount != 0 || vt.ScreenText != "2\nfoot\nnew") return false;

        vt.Reset();
        vt.Feed("abcdefghZ\r\n\x1b]52;c;this should be ignored\x1b");
        vt.Feed("\\界\uD83D");
        vt.Feed("\uDE00e\u0301\x1b[38:2::1:2:3mX");
        if (vt.ScreenText != "abcdefgh\nZ\n界😀éX" ||
            vt.GetLine(2).Cells[0].Width != 2 || vt.GetLine(2).Cells[2].Width != 2 ||
            vt.GetLine(2).Cells[5].Style.Foreground != 0x1010203) return false;
        vt.Feed("\x1b[3;2H!\x1b[3;5H\x1b[@\x1b[P\x1b[X");
        if (vt.ScreenText != "abcdefgh\nZ\n !😀 X") return false;

        string reply = "";
        vt.Reply += output => reply += output;
        vt.Feed("\x1b[2;3H\x1b[6n\x1b[18t\x1b[?1h\x1b[?2004h");
        return reply == "\x1b[2;3R\x1b[8;3;8t" && vt.ApplicationCursor && vt.BracketedPaste &&
            KeySequence(Key.Up, ModifierKeys.None, true, false, false) == "\x1bOA" &&
            KeySequence(Key.Left, ModifierKeys.Control, false, false, false) == "\x1b[1;5D" &&
            KeySequence(Key.C, ModifierKeys.Control, false, false, false) == "\x03" &&
            KeySequence(Key.D, ModifierKeys.Control, false, false, false) == "\x04" &&
            KeySequence(Key.Tab, ModifierKeys.None, false, false, false) == "\t" &&
            KeySequence(Key.Tab, ModifierKeys.Shift, false, false, false) == "\x1b[Z" &&
            PreparePaste("one\r\ntwo\rthree\x1b\0\t") == "one\ntwo\nthree\t";
    }
}
