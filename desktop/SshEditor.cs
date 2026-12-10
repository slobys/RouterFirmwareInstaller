using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace RouterFirmwareInstaller
{
    public sealed class SshTerminalEditor : TextEditor
    {
        private const double OutputColumnScale = 1.125;
        private TerminalNativeTextLayer nativeText;

        public SshTerminalEditor() : base(new TerminalTextArea()) { }

        internal void EnableNativeOutput(Border surface, Border picture)
        {
            var view = (TerminalTextView)TextArea.TextView;
            // Expand the character cells in the layout used by wrapping, the caret, and selection.
            var columns = new ScaleTransform(OutputColumnScale, 1);
            columns.Freeze();
            view.LayoutTransform = columns;
            nativeText = new TerminalNativeTextLayer(TextArea, view.GlyphLayer, surface, picture, OutputColumnScale);
            view.InsertLayer(nativeText, KnownLayer.Text, LayerInsertionPosition.Above);
            nativeText.RequestFrame();
        }

        internal void RefreshNativeOutput()
        {
            if (nativeText != null) nativeText.RequestFrame();
        }

        private sealed class TerminalTextArea : TextArea
        {
            public TerminalTextArea() : base(new TerminalTextView { ClipToBounds = true })
            {
                SetResourceReference(SelectionBrushProperty, "Pressed");
                SetResourceReference(SelectionForegroundProperty, "Ink");
                SelectionBorder = null;
                SelectionCornerRadius = 0;
            }
        }

        private sealed class TerminalTextView : TextView
        {
            public readonly UIElement GlyphLayer;

            public TerminalTextView()
            {
                // AvalonEdit adds the text layer before TextArea adds selection and caret layers.
                GlyphLayer = Layers[0];
            }

            // A selected newline should occupy one character cell, including on an empty line.
            public override double EmptyLineSelectionWidth { get { return WideSpaceWidth; } }
        }
    }

    internal static class EmbeddedSshEditor
    {
        private static Assembly editor;

        public static void EnsureLoaded()
        {
            if (editor != null) return;
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("AvalonEditAssembly"))
            using (var bytes = new MemoryStream())
            {
                resource.CopyTo(bytes);
                editor = Assembly.Load(bytes.ToArray());
            }
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                string name = new AssemblyName(args.Name).Name;
                if (name == "ICSharpCode.AvalonEdit") return editor;
                using (var dependency = Assembly.GetExecutingAssembly().GetManifestResourceStream("Markdown." + name + ".dll"))
                {
                    if (dependency == null) return null;
                    using (var bytes = new MemoryStream())
                    {
                        dependency.CopyTo(bytes);
                        return Assembly.Load(bytes.ToArray());
                    }
                }
            };
        }
    }

    internal sealed class SshEditorColors : DocumentColorizingTransformer
    {
        private Brush Green, Blue, Purple, Red, Amber, Muted, Address, Path, Success;
        private bool dark, monochrome;
        private readonly Window owner;
        private static readonly Regex Prompt = new Regex(@"^\s*(?:(?:\[[^\]]{1,80}\]\s*)|[\w][\w@./~:\-]*)[#$>%](?: |$)", RegexOptions.CultureInvariant);
        private const string ShellVariable = @"\$(?:\{[^}]*\}|[A-Za-z_]\w*|[0-9?#!$@*-])";
        private static readonly Regex QuotedVariables = new Regex(@"\\.|(?<variable>" + ShellVariable + ")", RegexOptions.CultureInvariant);
        private static readonly Regex Shell = new Regex(
            @"(?<comment>(?<!\S)#.*)|(?<value>'[^']*(?:'|$)|""(?:\\.|[^""\\])*(""|$))|" +
            @"(?<variable>" + ShellVariable + @"|\b[A-Za-z_]\w*(?==))|" +
            @"(?<keyword>\b(?:if|then|elif|else|fi|for|in|do|done|case|esac|while|until|function|local|export|return|exit|set|unset|echo|printf|cd)\b)|" +
            @"(?<option>(?<!\S)--?[A-Za-z][\w-]*)|(?<operator>&&|\|\||[|;<>])|(?<number>\b\d+(?:\.\d+)?\b)",
            RegexOptions.CultureInvariant);
        private static readonly Regex DiagnosticResult = new Regex(
            @"^[ \t]*(?:(?<warning>warnings?|(?:[\p{L}][\w.-]*[ \t]+){0,3}(?:version drift|version mismatch|configuration mismatch))|" +
            @"(?:errors?|fatal|panic|critical)):[ \t]*(?<result>\S.*)$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex Output = new Regex(
            @"(?<error>\b(?:error|err|fail(?:ed|ure)?|fatal|panic|crit(?:ical)?|permission denied|connection refused|timed out|unreachable|disconnected|" +
            @"did not pass|not (?:ok|running|active|ready|healthy|connected|reachable|passed|passing))\b)|" +
            @"(?<warning>\b(?:warn(?:ing)?|deprecated|notice|version drift|version mismatch|degraded|out of date)\b)|" +
            @"(?:""port""|\bport)(?:[ \t]*[=:][ \t]*|[ \t]+)(?<portNumber>\d{1,5})(?![\w.])|" +
            @"(?<key>^[ \t]*[\p{L}][\p{L}\d _./()\-]{0,45}(?=:(?:\s|$))|""(?:\\.|[^""\\])*""(?=\s*:)|\b[\p{L}_][\w.-]*(?=\s*=(?!=)))|" +
            @"(?<address>\b(?:https?|wss?|ssh|sftp|ftp)://[^\s<>""'(),;]*[^\s<>""'(),;.!?]|" +
            @"\b(?:\d{1,3}\.){3}\d{1,3}(?:/\d{1,2}|:\d{1,5})?\b|\[[0-9a-f:.]*:[0-9a-f:.]+\](?::\d{1,5})?|" +
            @"(?:\blocalhost|\b(?:[a-z0-9-]+\.)+[a-z][a-z0-9-]*|(?<!\w)\*):\d{1,5}\b)|" +
            @"(?<path>(?<![\w/])(?:~?/|\.{1,2}/|[a-z]:[\\/]|\\\\)[^\s<>""'(),;]+)|" +
            @"(?<value>""(?:\\.|[^""\\])*""|'[^']*')|(?<success>\b(?:ok|success(?:ful)?|passed|complete(?:d)?)\b|" +
            @"\b(?:pass|running|active|ready|healthy|connected)\b(?=\s*(?:[,;()\]]|$)))|" +
            @"(?<number>\b(?:true|false|null|read-only|read-write|\d+(?:[.,:]\d+)*)\b%?)|" +
            @"(?<setting>(?<=\w=)[a-z][\w-]*(?![\w./:\\-]))",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private readonly SshOutput terminal;

        public SshEditorColors(Window owner, SshOutput terminal = null)
        {
            this.owner = owner;
            this.terminal = terminal;
            RefreshPalette();
        }

        public void RefreshPalette()
        {
            string prefix = terminal == null ? "Syntax" : "TerminalSyntax";
            Green = (Brush)owner.FindResource(prefix + "Green");
            Blue = (Brush)owner.FindResource(prefix + "Blue");
            Purple = (Brush)owner.FindResource(prefix + "Purple");
            Red = (Brush)owner.FindResource(prefix + "Red");
            Amber = (Brush)owner.FindResource(prefix + "Amber");
            Muted = (Brush)owner.FindResource(prefix + "Muted");
            Address = terminal == null ? Blue : (Brush)owner.FindResource("TerminalSyntaxAddress");
            Path = terminal == null ? Green : (Brush)owner.FindResource("TerminalSyntaxPath");
            Success = terminal == null ? Green : (Brush)owner.FindResource("TerminalSyntaxSuccess");
            dark = terminal != null && (bool)owner.FindResource("TerminalDark");
            monochrome = terminal != null && (bool)owner.FindResource("TerminalMonochrome");
        }

        protected override void ColorizeLine(DocumentLine line)
        {
            if (line.Length == 0) return;
            if (!monochrome && line.Length <= 8192)
            {
                string text = CurrentContext.Document.GetText(line);
                if (terminal == null) ColorTokens(Shell, text, line.Offset);
                else
                {
                    var prompt = Prompt.Match(text);
                    if (!prompt.Success) ColorOutput(text, line.Offset);
                    else
                    {
                        Mark(line.Offset, line.Offset + prompt.Length, Green);
                        ColorTokens(Shell, text.Substring(prompt.Length), line.Offset + prompt.Length);
                    }
                }
            }
            if (terminal != null) terminal.ColorLine(line, dark, monochrome, Mark);
        }

        private void ColorOutput(string text, int offset)
        {
            Match diagnostic = DiagnosticResult.Match(text);
            if (!diagnostic.Success)
            {
                ColorTokens(Output, text, offset);
                return;
            }

            Group result = diagnostic.Groups["result"];
            string value = result.Value.TrimEnd();
            bool hasIssue = value != "0" && !String.Equals(value, "none", StringComparison.OrdinalIgnoreCase);
            Brush color = hasIssue ? (diagnostic.Groups["warning"].Success ? Amber : Red) : Blue;
            Mark(offset + result.Index, offset + result.Index + value.Length, color);
        }

        private void ColorTokens(Regex rules, string text, int offset)
        {
            foreach (Match token in rules.Matches(text))
            {
                if (rules == Output && token.Groups["key"].Success) continue;
                Group port = token.Groups["portNumber"];
                if (port.Success)
                {
                    Mark(offset + port.Index, offset + port.Index + port.Length, Address);
                    continue;
                }
                Brush color = token.Groups["comment"].Success ? Muted :
                    token.Groups["error"].Success ? Red : token.Groups["warning"].Success ? Amber :
                    token.Groups["address"].Success ? Address : token.Groups["path"].Success ? Path :
                    token.Groups["success"].Success ? Success : token.Groups["value"].Success ? Green :
                    token.Groups["key"].Success || token.Groups["keyword"].Success || token.Groups["operator"].Success ? Purple : Blue;
                Mark(offset + token.Index, offset + token.Index + token.Length, color);
                if (rules == Shell && token.Groups["value"].Success && token.Value[0] == '"')
                    foreach (Match variable in QuotedVariables.Matches(token.Value))
                        if (variable.Groups["variable"].Success)
                            Mark(offset + token.Index + variable.Index, offset + token.Index + variable.Index + variable.Length, Blue);
            }
        }

        private void Mark(int start, int end, Brush color) { Mark(start, end, color, false, false); }

        private void Mark(int start, int end, Brush color, bool bold, bool underline)
        {
            ChangeLinePart(start, end, element =>
            {
                var properties = element.TextRunProperties;
                if (color != null) properties.SetForegroundBrush(color);
                if (bold)
                {
                    var type = properties.Typeface;
                    properties.SetTypeface(new Typeface(type.FontFamily, type.Style, FontWeights.Bold, type.Stretch));
                }
                if (underline) properties.SetTextDecorations(TextDecorations.Underline);
            });
        }
    }

    internal sealed class SshOutput
    {
        private sealed class StyleSpan
        {
            public long Start, End;
            public Brush Foreground, DarkForeground;
            public bool Bold, Underline;
        }

        private const int Limit = 120000;
        private static readonly uint[] Palette = {
            0x172A43, 0xA32130, 0x126549, 0x84500B, 0x164D99, 0x833887, 0x146B75, 0x53647A,
            0x48596D, 0xB82C36, 0x08754D, 0x915605, 0x245CAD, 0x903E92, 0x0A6D78, 0x53647A
        };
        private readonly TextEditor editor;
        private readonly List<StyleSpan> spans = new List<StyleSpan>();
        private long origin;
        private int foreground = -1;
        private Brush foregroundBrush, darkForegroundBrush;
        private bool bold, underline;
        private bool followingOutput = true;
        private bool scrollQueued;
        private string remainder = "";
        private InlinePrompt prompt;
        private int promptLength;
        private bool separatePrompt;

        public SshOutput(TextEditor editor)
        {
            this.editor = editor;
            editor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OutputScrolled));
            editor.IsVisibleChanged += (sender, args) => QueueScrollToLatest();
        }

        public void FollowLatest()
        {
            followingOutput = true;
            editor.TextArea.ClearSelection();
            QueueScrollToLatest();
        }

        private void OutputScrolled(object sender, ScrollChangedEventArgs args)
        {
            if (!editor.IsVisible) return;
            if (args.ExtentHeightChange != 0 || args.ViewportHeightChange != 0)
            {
                QueueScrollToLatest();
            }
            else if (args.VerticalChange != 0)
            {
                if (args.VerticalOffset >= args.ExtentHeight - args.ViewportHeight - 2)
                    followingOutput = true;
                else if (args.VerticalChange < 0)
                    followingOutput = false;
                // A downward scroll can still be catching up to new output.
            }
        }

        private void QueueScrollToLatest()
        {
            if (scrollQueued || !followingOutput || !editor.IsVisible || editor.SelectionLength != 0) return;
            scrollQueued = true;
            // Measure the text viewport after layout, including any space taken by a horizontal scrollbar.
            editor.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                scrollQueued = false;
                if (followingOutput && editor.IsVisible && editor.SelectionLength == 0)
                {
                    var view = (IScrollInfo)editor.TextArea.TextView;
                    double bottom = Math.Max(0, view.ExtentHeight - view.ViewportHeight);
                    if (Math.Abs(view.VerticalOffset - bottom) < 0.1) return;
                    view.SetVerticalOffset(bottom);
                    if (view.ScrollOwner != null) view.ScrollOwner.InvalidateScrollInfo();
                }
            }));
        }

        public void Clear(bool resetStyle = false)
        {
            spans.Clear();
            origin = 0;
            promptLength = 0;
            separatePrompt = false;
            if (resetStyle)
            {
                prompt = null;
                foreground = -1;
                foregroundBrush = darkForegroundBrush = null;
                bold = underline = false;
                remainder = "";
            }
            editor.Clear();
            editor.Document.UndoStack.ClearAll();
            FollowLatest();
        }

        public void Append(string text, bool styled)
        {
            if (text.Length == 0) return;
            var document = editor.Document;
            using (document.RunUpdate())
            {
                if (promptLength > 0) RemoveTail(document.TextLength - promptLength);
                promptLength = 0;
                if (styled) ReadTerminalText(text);
                else
                {
                    separatePrompt |= prompt != null;
                    WriteOutput(text, false);
                }
                if (document.TextLength > Limit + 8192)
                {
                    int offset = document.TextLength - Limit;
                    var line = document.GetLineByOffset(offset);
                    if (line.NextLine != null) offset = line.NextLine.Offset;
                    else if (Char.IsLowSurrogate(document.GetCharAt(offset))) offset++;
                    origin += offset;
                    spans.RemoveRange(0, FirstSpan(origin));
                    document.Remove(0, offset);
                }
                if (prompt != null) DrawPrompt();
            }
            document.UndoStack.ClearAll();
            QueueScrollToLatest();
        }

        public bool HasInteractivePrompt { get { return prompt != null; } }

        public void FinishPrompt()
        {
            prompt = null;
            promptLength = 0;
            separatePrompt = false;
        }

        private void ReadTerminalText(string text)
        {
            text = remainder + text;
            remainder = "";
            int index = 0;
            while (index < text.Length)
            {
                int escape = text.IndexOf('\u001b', index);
                int stop = escape < 0 ? text.Length : escape;
                if (stop > index)
                {
                    string part = text.Substring(index, stop - index);
                    if (prompt == null) WriteOutput(part.Replace("\r", ""), true);
                    else
                    {
                        int consumed = prompt.Write(part, CurrentStyle(), WritePromptLog);
                        if (consumed < part.Length)
                        {
                            DrawPrompt();
                            FinishPrompt();
                            WriteOutput(part.Substring(consumed).Replace("\r", ""), true);
                        }
                    }
                }
                if (escape < 0) break;
                int end = escape + 2;
                while (end < text.Length && (text[end] < '@' || text[end] > '~')) end++;
                if (end >= text.Length) { remainder = text.Substring(escape); break; }
                string parameters = text.Substring(escape + 2, end - escape - 2);
                char command = text[end];
                if (command == 'm') SelectStyle(parameters);
                else if (parameters == "?25")
                {
                    if (command == 'l' && prompt == null) prompt = new InlinePrompt();
                    else if (command == 'h' && prompt != null)
                    {
                        DrawPrompt();
                        FinishPrompt();
                    }
                }
                else if (prompt != null) prompt.Move(command, parameters);
                index = end + 1;
            }
        }

        private void WriteOutput(string text, bool styled)
        {
            var document = editor.Document;
            int start = 0;
            while (start < text.Length)
            {
                int erase = text.IndexOf('\b', start);
                int end = erase < 0 ? text.Length : erase;
                if (end > start)
                {
                    if (styled) AddSpan(origin + document.TextLength, end - start);
                    document.Insert(document.TextLength, text.Substring(start, end - start));
                }
                if (erase < 0) break;
                EraseLastCharacter();
                start = erase + 1;
            }
        }

        private string CurrentStyle()
        {
            return "0" + (bold ? ";1" : "") + (underline ? ";4" : "") + (foreground < 0 ? "" :
                String.Format(CultureInfo.InvariantCulture, ";38;2;{0};{1};{2}", foreground >> 16, (foreground >> 8) & 255, foreground & 255));
        }

        private void WritePromptLog(string text)
        {
            if (text.Length == 0) return;
            separatePrompt = true;
            WriteOutput(text, true);
        }

        private void DrawPrompt()
        {
            var document = editor.Document;
            int start = document.TextLength;
            string savedStyle = CurrentStyle();
            if (separatePrompt && document.Lines[document.LineCount - 1].Length > 0) WriteOutput("\n", false);
            prompt.Draw((text, style) =>
            {
                SelectStyle(style);
                WriteOutput(text, true);
            });
            SelectStyle(savedStyle);
            promptLength = document.TextLength - start;
        }

        private void EraseLastCharacter()
        {
            var document = editor.Document;
            var last = document.Lines[document.LineCount - 1];
            if (last.Length == 0) return;
            int offset = last.EndOffset - 1;
            if (last.Length > 1 && Char.IsSurrogatePair(document.GetCharAt(offset - 1), document.GetCharAt(offset)))
                offset--;
            RemoveTail(offset);
        }

        private void RemoveTail(int offset)
        {
            var document = editor.Document;
            long end = origin + offset;
            while (spans.Count != 0 && spans[spans.Count - 1].Start >= end)
                spans.RemoveAt(spans.Count - 1);
            if (spans.Count != 0 && spans[spans.Count - 1].End > end)
                spans[spans.Count - 1].End = end;
            document.Remove(offset, document.TextLength - offset);
        }

        private void AddSpan(long start, int length)
        {
            if (foreground < 0 && !bold && !underline) return;
            var last = spans.Count == 0 ? null : spans[spans.Count - 1];
            if (last != null && last.End == start && last.Bold == bold && last.Underline == underline && last.Foreground == foregroundBrush)
                last.End += length;
            else spans.Add(new StyleSpan { Start = start, End = start + length, Foreground = foregroundBrush,
                DarkForeground = darkForegroundBrush, Bold = bold, Underline = underline });
        }

        private int FirstSpan(long position)
        {
            int low = 0, high = spans.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (spans[middle].End <= position) low = middle + 1;
                else high = middle;
            }
            return low;
        }

        public void ColorLine(DocumentLine line, bool dark, bool monochrome, Action<int, int, Brush, bool, bool> apply)
        {
            long start = origin + line.Offset, end = start + line.Length;
            for (int index = FirstSpan(start); index < spans.Count && spans[index].Start < end; index++)
            {
                var span = spans[index];
                var color = monochrome ? null : (dark ? span.DarkForeground : span.Foreground);
                if (color != null || span.Bold || span.Underline)
                    apply((int)(Math.Max(start, span.Start) - origin), (int)(Math.Min(end, span.End) - origin),
                        color, span.Bold, span.Underline);
            }
        }

        private void SelectStyle(string code)
        {
            int previous = foreground;
            string[] parts = code.Split(';');
            for (int index = 0; index < parts.Length; index++)
            {
                int number = Number(parts[index], parts[index].Length == 0 ? 0 : -1);
                if (number >= 30 && number <= 37) foreground = (int)Palette[number - 30];
                else if (number >= 90 && number <= 97) foreground = (int)Palette[number - 82];
                else if (number == 38 || number == 48 || number == 58)
                {
                    if (index + 1 >= parts.Length) break;
                    int mode = Number(parts[++index], -1);
                    int count = mode == 5 ? 1 : mode == 2 ? 3 : 0;
                    if (index + count >= parts.Length) break;
                    if (number == 38 && mode == 5) foreground = IndexedColor(Number(parts[index + 1], -1));
                    if (number == 38 && mode == 2)
                        foreground = (Number(parts[index + 1], 0) << 16) | (Number(parts[index + 2], 0) << 8) | Number(parts[index + 3], 0);
                    index += count;
                }
                else if (number == 0) { foreground = -1; bold = underline = false; }
                else if (number == 1) bold = true;
                else if (number == 22) bold = false;
                else if (number == 4) underline = true;
                else if (number == 24) underline = false;
                else if (number == 39) foreground = -1;
            }
            if (foreground != previous)
            {
                foregroundBrush = foreground < 0 ? null : Paint((uint)foreground, false);
                darkForegroundBrush = foreground < 0 ? null : Paint((uint)foreground, true);
            }
        }

        private static int Number(string text, int fallback)
        {
            int value;
            return Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= 255 ? value : fallback;
        }

        private static int IndexedColor(int index)
        {
            if (index < 0) return -1;
            if (index < 16) return (int)Palette[index];
            if (index >= 232) return (8 + (index - 232) * 10) * 0x10101;
            int cube = index - 16;
            return (CubeChannel(cube / 36) << 16) | (CubeChannel(cube / 6 % 6) << 8) | CubeChannel(cube % 6);
        }

        private static int CubeChannel(int value) { return value == 0 ? 0 : 55 + value * 40; }

        private static Brush Paint(uint color, bool dark)
        {
            byte red = (byte)(color >> 16), green = (byte)(color >> 8), blue = (byte)color;
            while (dark ? Brightness(red, green, blue) < 0.33 : Brightness(red, green, blue) > 0.157)
            {
                int target = dark ? 255 : 0;
                red = (byte)(red * 0.9 + target * 0.1);
                green = (byte)(green * 0.9 + target * 0.1);
                blue = (byte)(blue * 0.9 + target * 0.1);
            }
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }

        private static double Brightness(byte red, byte green, byte blue)
        {
            return 0.2126 * Lum(red) + 0.7152 * Lum(green) + 0.0722 * Lum(blue);
        }

        private static double Lum(byte channel)
        {
            double value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        // A bounded, scrollback-independent buffer for cursor-hidden inline prompts.
        private sealed class InlinePrompt
        {
            private const int MaxRows = 256;
            private const int MaxColumns = 512;

            private struct Cell
            {
                public char Character;
                public string Style;
            }

            private readonly List<List<Cell>> lines = new List<List<Cell>> { new List<Cell>() };
            private int row;
            private int column;

            private bool AfterPromptBorder
            {
                get
                {
                    if (row == 0 || row != lines.Count - 1 || lines[row].Count != 0) return false;
                    var previous = lines[row - 1];
                    return previous.Count == 1 && previous[0].Character == '└';
                }
            }

            public int Write(string text, string style, Action<string> log)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    if (AfterPromptBorder)
                    {
                        // A log can arrive between prompt redraws on the same PTY. Leave the
                        // prompt cursor parked at the end of its own frame.
                        log(text.Substring(i).Replace("\r", ""));
                        return text.Length;
                    }
                    char ch = text[i];
                    if (ch == '\n')
                    {
                        if (row == MaxRows - 1) return i;
                        SetRow(row + 1);
                        column = 0;
                    }
                    else if (ch == '\r') column = 0;
                    else if (ch == '\b')
                    {
                        if (column > 0)
                        {
                            column--;
                            EraseLine(0);
                        }
                    }
                    else
                    {
                        if (column == MaxColumns) return i;
                        var line = lines[row];
                        while (line.Count <= column) line.Add(new Cell { Character = ' ', Style = "0" });
                        line[column++] = new Cell { Character = ch, Style = style };
                    }
                }
                return text.Length;
            }

            public void Move(char command, string parameter)
            {
                int value;
                if (parameter.Length == 0) value = 0;
                else if (!Int32.TryParse(parameter, NumberStyles.None, CultureInfo.InvariantCulture, out value)) return;
                int distance = Math.Min(Math.Max(value, 1), MaxColumns);
                switch (command)
                {
                    case 'A': SetRow(row - distance); break;
                    case 'B': SetRow(row + distance); break;
                    case 'C': column = Math.Min(column + distance, MaxColumns); break;
                    case 'D': column = Math.Max(column - distance, 0); break;
                    case 'G': column = distance - 1; break;
                    case 'K': EraseLine(value); break;
                    case 'J':
                        if (value == 0)
                        {
                            EraseLine(0);
                            lines.RemoveRange(row + 1, lines.Count - row - 1);
                        }
                        break;
                }
            }

            private void SetRow(int target)
            {
                row = Math.Min(Math.Max(0, target), MaxRows - 1);
                while (lines.Count <= row) lines.Add(new List<Cell>());
            }

            private void EraseLine(int mode)
            {
                var line = lines[row];
                if (mode == 0 && column < line.Count) line.RemoveRange(column, line.Count - column);
                else if (mode == 2) line.Clear();
                else if (mode == 1)
                    for (int i = 0; i <= column && i < line.Count; i++)
                        line[i] = new Cell { Character = ' ', Style = "0" };
            }

            public void Draw(Action<string, string> write)
            {
                var text = new StringBuilder();
                string style = "0";
                for (int i = 0; i < lines.Count; i++)
                {
                    if (i > 0) text.Append('\n');
                    foreach (Cell cell in lines[i])
                    {
                        if (style != cell.Style)
                        {
                            if (text.Length > 0) write(text.ToString(), style);
                            text.Clear();
                            style = cell.Style;
                        }
                        text.Append(cell.Character);
                    }
                }
                if (text.Length > 0) write(text.ToString(), style);
            }
        }
    }
}
