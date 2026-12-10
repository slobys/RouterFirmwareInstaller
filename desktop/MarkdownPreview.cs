using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using DocBlock = System.Windows.Documents.Block;
using DocInline = System.Windows.Documents.Inline;
using DocTable = System.Windows.Documents.Table;
using DocTableCell = System.Windows.Documents.TableCell;
using DocTableRow = System.Windows.Documents.TableRow;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using MdTableRow = Markdig.Extensions.Tables.TableRow;

namespace RouterFirmwareInstaller
{
    internal static class MarkdownPreview
    {
        private const int TextLimit = 256 * 1024;
        private const int ElementLimit = 10000;
        private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder { MaximumNestingDepth = 24 }
            .DisableHtml().UseYamlFrontMatter().UsePipeTables().UseTaskLists().UseAutoLinks().UseEmphasisExtras().Build();

        public static FlowDocument Render(Window owner, string source)
        {
            var document = new FlowDocument { ColumnWidth = Double.PositiveInfinity, TextAlignment = TextAlignment.Left,
                PagePadding = new Thickness(23, 17, 23, 20) };
            document.SetResourceReference(FlowDocument.FontFamilyProperty, "UiTypeface");
            document.SetResourceReference(FlowDocument.FontSizeProperty, "UiLeadTextSize");
            document.SetResourceReference(FlowDocument.ForegroundProperty, "Ink");
            if (source.Length <= TextLimit)
            {
                var parsed = Markdown.Parse(source, Pipeline);
                if (parsed.Descendants().Take(ElementLimit + 1).Count() <= ElementLimit)
                {
                    AddBlocks(owner, document.Blocks, parsed);
                    return document;
                }
            }
            document.Blocks.Add(new Paragraph(new Run("文档较长，请切换到「源码」查看和编辑。")));
            return document;
        }

        private static void AddBlocks(Window owner, BlockCollection destination, ContainerBlock container)
        {
            foreach (MdBlock block in container)
            {
                DocBlock formatted = RenderBlock(owner, block);
                if (formatted != null) destination.Add(formatted);
            }
        }

        private static DocBlock RenderBlock(Window owner, MdBlock block)
        {
            if (block is YamlFrontMatterBlock || block is LinkReferenceDefinitionGroup) return null;
            var leaf = block as LeafBlock;
            var heading = block as HeadingBlock;
            if (heading != null)
            {
                var text = new Paragraph { FontWeight = FontWeights.SemiBold, KeepWithNext = true, Margin = new Thickness(0, 13, 0, 7) };
                text.SetResourceReference(Paragraph.FontSizeProperty, heading.Level == 1 ? "UiLargeTitleSize" :
                    heading.Level == 2 ? "UiTitleSize" : "UiMinorHeadingSize");
                AddInlines(owner, text.Inlines, heading.Inline);
                return text;
            }
            var code = block as CodeBlock;
            if (code != null)
            {
                var text = new Paragraph(new Run(code.Lines.ToString())) { Margin = new Thickness(0, 4, 0, 10),
                    Padding = new Thickness(11, 8, 11, 8) };
                text.SetResourceReference(Paragraph.FontFamilyProperty, "CodeTypeface");
                text.SetResourceReference(Paragraph.BackgroundProperty, "Inset");
                return text;
            }
            var list = block as ListBlock;
            if (list != null)
            {
                var result = new List { MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Padding = new Thickness(23, 0, 0, 0), Margin = new Thickness(0, 0, 0, 5) };
                int start;
                if (list.IsOrdered && Int32.TryParse(list.OrderedStart, out start) && start > 0) result.StartIndex = start;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var entry = new ListItem();
                    AddBlocks(owner, entry.Blocks, item);
                    result.ListItems.Add(entry);
                }
                return result;
            }
            var table = block as MdTable;
            if (table != null)
            {
                var result = new DocTable { CellSpacing = 0, Margin = new Thickness(0, 3, 0, 12) };
                foreach (var column in table.ColumnDefinitions)
                    result.Columns.Add(new TableColumn { Width = new GridLength(1, GridUnitType.Star) });
                var group = new TableRowGroup();
                result.RowGroups.Add(group);
                foreach (var row in table.OfType<MdTableRow>())
                {
                    var rendered = new DocTableRow();
                    foreach (var cell in row.OfType<MdTableCell>())
                    {
                        var entry = new DocTableCell { Padding = new Thickness(7, 5, 7, 0),
                            BorderThickness = new Thickness(0, 0, 1, 1) };
                        entry.SetResourceReference(DocTableCell.BorderBrushProperty, "Stroke");
                        if (row.IsHeader)
                        {
                            entry.FontWeight = FontWeights.SemiBold;
                            entry.SetResourceReference(DocTableCell.BackgroundProperty, "Inset");
                        }
                        AddBlocks(owner, entry.Blocks, cell);
                        rendered.Cells.Add(entry);
                    }
                    group.Rows.Add(rendered);
                }
                return result;
            }
            if (block is ThematicBreakBlock)
            {
                var rule = new Paragraph { FontSize = 1, Margin = new Thickness(0, 8, 0, 12),
                    BorderThickness = new Thickness(0, 1, 0, 0) };
                rule.SetResourceReference(Paragraph.BorderBrushProperty, "Stroke");
                return rule;
            }
            var container = block as ContainerBlock;
            if (container != null)
            {
                var section = new Section();
                if (container is QuoteBlock)
                {
                    section.Margin = new Thickness(0, 3, 0, 12);
                    section.Padding = new Thickness(12, 4, 3, 0);
                    section.BorderThickness = new Thickness(3, 0, 0, 0);
                    section.SetResourceReference(Section.BorderBrushProperty, "ControlStroke");
                    section.SetResourceReference(Section.ForegroundProperty, "Muted");
                }
                AddBlocks(owner, section.Blocks, container);
                return section;
            }
            if (leaf == null) return null;
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 9) };
            AddInlines(owner, paragraph.Inlines, leaf.Inline);
            return paragraph;
        }

        private static void AddInlines(Window owner, InlineCollection destination, ContainerInline container)
        {
            if (container == null) return;
            foreach (var inline in container)
            {
                var content = RenderInline(owner, inline);
                if (content != null) destination.Add(content);
            }
        }

        private static DocInline RenderInline(Window owner, MdInline inline)
        {
            var literal = inline as LiteralInline;
            if (literal != null) return new Run(literal.Content.ToString());
            var code = inline as CodeInline;
            if (code != null)
            {
                var token = new Run(code.Content);
                token.SetResourceReference(Run.FontFamilyProperty, "CodeTypeface");
                token.SetResourceReference(Run.BackgroundProperty, "Inset");
                return token;
            }
            var entity = inline as HtmlEntityInline;
            if (entity != null) return new Run(entity.Transcoded.ToString());
            var line = inline as LineBreakInline;
            if (line != null) return line.IsHard ? (DocInline)new LineBreak() : new Run(" ");
            var task = inline as TaskList;
            if (task != null) return new Run(task.Checked ? "☑ " : "☐ ");

            var link = inline as LinkInline;
            if (link != null)
            {
                Span label = link.IsImage ? new Span(new Run("图片 ")) : LinkFor(owner, link.Url);
                AddInlines(owner, label.Inlines, link);
                return label;
            }
            var autolink = inline as AutolinkInline;
            if (autolink != null)
            {
                var label = LinkFor(owner, autolink.Url);
                label.Inlines.Add(new Run(autolink.Url));
                return label;
            }

            var group = inline as ContainerInline;
            if (group == null) return null;
            var emphasis = inline as EmphasisInline;
            var span = new Span();
            if (emphasis != null)
            {
                if (emphasis.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
                else if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeights.Bold;
                else span.FontStyle = FontStyles.Italic;
            }
            AddInlines(owner, span.Inlines, group);
            return span;
        }

        private static Span LinkFor(Window owner, string address)
        {
            Uri uri;
            if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                var label = new Span { TextDecorations = TextDecorations.Underline };
                label.SetResourceReference(Span.ForegroundProperty, "Accent");
                return label;
            }
            var link = new Hyperlink { NavigateUri = uri };
            link.SetResourceReference(Hyperlink.ForegroundProperty, "Accent");
            link.RequestNavigate += (sender, args) =>
            {
                args.Handled = true;
                try { using (Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })) { } }
                catch (Win32Exception error) { InstallerDialog.Inform(owner, "无法打开链接", error.Message); }
            };
            return link;
        }
    }
}
