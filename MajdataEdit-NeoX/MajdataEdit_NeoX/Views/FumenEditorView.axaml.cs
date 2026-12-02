using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.TextMate;
using MajdataEdit_NeoX.Base;
using MajdataEdit_NeoX.Managers.Syntax;
using MajdataEdit_NeoX.Managers.TextMarkers;
using MajdataEdit_NeoX.Models.Fumen;
using MajdataEdit_NeoX.Services;
using MajSimai.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using TextMateSharp.Grammars;

namespace MajdataEdit_NeoX.Views;

public partial class FumenEditorView : UserControl, IEditorService
{
    public FumenEditorView()
    {
        InitializeComponent();

        Editor.Options.HighlightCurrentLine = true;
        Editor.Options.EnableTextDragDrop = true;
        InputMethod.SetIsInputMethodEnabled(Editor.TextArea, false);

        var install = TextMate.InstallTextMate(Editor, new RegistryOptions(ThemeName.DarkPlus));
        install.SetGrammarFile(MajEnv.GrammarFile);
        install.SetTheme(SimaiHighlightTheme.Create());

        Editor.TextArea.TextEntered += TextArea_TextEntered;
        Editor.TextArea.AddHandler(KeyDownEvent, TextArea_PreviewKeyDown, RoutingStrategies.Tunnel);

        Editor.TextArea.Caret.PositionChanged += (_, _) => CaretOffset = Editor.TextArea.Caret.Offset;

        Editor.TextArea.AddHandler(PointerWheelChangedEvent, TextArea_PointerWheelChanged, RoutingStrategies.Tunnel);

        // 诊断下划线：marker 服务跟文档绑定，外部换 Fumen 时随新文档重建
        AttachMarkerManager(Editor.Document);
        SetupLineNumberToolTip();
        Editor.TextArea.TextView.ScrollOffsetChanged += (_, _) =>
        {
            CloseMarkerToolTip();
            CloseLineNumberToolTip();
        };
        Editor.TextArea.PointerMoved += TextArea_PointerMoved;
        Editor.TextArea.PointerExited += (_, _) => CloseMarkerToolTip();
    }

    // 移出可视树先收 tooltip；_lineNumberHover 不 Dispose——Dock 里视图可能摘下再挂回，Dispose 后就不响应了
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        CloseLineNumberToolTip();
    }


    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == DiagnosticsProperty)
            RebuildMarkers();
        else if (change.Property == EditorFontSizeProperty)
            Editor.FontSize = EditorFontSize;
        else if (change.Property == CaretOffsetProperty)
        {
            if (Editor.TextArea.Caret.Offset != CaretOffset)
            {
                Editor.TextArea.Caret.Offset = Math.Clamp(CaretOffset,
                    0, Editor.Document.TextLength);
                Editor.TextArea.Caret.BringCaretToView();
                Editor.TextArea.Caret.Show();
            }
        }
        else if (change.Property == FumenProperty)
        {
            if (_pushing) return;
            CloseLineNumberToolTip();
            // 外部换了谱面：整个文档重建，别让编辑器原地改文本
            _doc?.TextChanged -= OnDocChanged;
            _doc = new TextDocument(Fumen ?? string.Empty);
            Editor.Document = _doc;
            _doc.TextChanged += OnDocChanged;
            // 文档换了，marker 服务也得跟着换（旧服务绑定在旧文档上）
            AttachMarkerManager(_doc);
        }
    }

    // 编辑器内改了：写回 Fumen
    private void OnDocChanged(object? s, EventArgs e)
    {
        // 文本变了行首的小节号就变了，旧 tooltip 不能留着
        CloseLineNumberToolTip();
        _pushing = true;
        try
        {
            Fumen = _doc!.Text;
        }
        finally
        {
            _pushing = false;
        }
    }


    [GeneratedStyledProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial string? Fumen { get; set; }


    [GeneratedStyledProperty(DefaultBindingMode = BindingMode.OneWay)]
    public partial IReadOnlyList<SimaiDiagnostic>? Diagnostics { get; set; }

    [GeneratedStyledProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial double EditorFontSize { get; set; }

    [GeneratedStyledProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial bool WordWrap { get; set; }

    [GeneratedStyledProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial int CaretOffset { get; set; }


    private TextDocument? _doc;
    private bool _pushing;


    private TextMarkerManager _markerManager = null!;
    private ITextMarker? _tooltipMarker;

    private LineNumberMargin? _lineNumberMargin;
    private PointerHoverLogic? _lineNumberHover;



    private void AttachMarkerManager(TextDocument doc)
    {
        _markerManager?.RemoveFromTextView(Editor.TextArea.TextView);
        _markerManager = new TextMarkerManager(doc);
        _markerManager.AddToTextView(Editor.TextArea.TextView);
        RebuildMarkers();
    }

    // 按最新一份诊断重建全部下划线；同一位置的多条诊断合并到一个 marker 的 tooltip 里。
    // SimaiDiagnostic 只带 1-based 的 Line/Column 和出错内容 Content，没有偏移量，
    // 这里换算成文档 offset，Content 能对上就按它的长度画，对不上至少画一个字符。
    private void RebuildMarkers()
    {
        if (_markerManager is null) return;
        CloseMarkerToolTip();
        _markerManager.RemoveAll();

        var doc = Editor.Document;
        var diagnostics = Diagnostics;
        if (diagnostics is null) return;

        foreach (var group in diagnostics
            .Select(d => (Diag: d, Offset: LineColumnToOffset(doc, d.Line, d.Column)))
            .Where(t => t.Offset >= 0)
            .GroupBy(t => t.Offset))
        {
            var offset = group.Key;
            var first = group.First().Diag;
            var len = 1;
            if (!string.IsNullOrEmpty(first.Content) &&
                offset + first.Content.Length <= doc.TextLength &&
                doc.GetText(offset, first.Content.Length) == first.Content)
            {
                len = first.Content.Length;
            }

            var marker = _markerManager.Create(offset, len);
            marker.MarkerType = TextMarkerType.SquigglyUnderline;
            marker.MarkerColor = DiagnosticPalette.Of(first.Severity);
            marker.ToolTip = string.Join("\n", group.Select(t => t.Diag.Message));
        }
    }

    // 行列（1-based，列允许指向行尾）转 offset；行越界返回 -1
    private static int LineColumnToOffset(TextDocument doc, int line, int column)
    {
        if (line < 1 || line > doc.LineCount)
            return -1;
        var docLine = doc.GetLineByNumber(line);
        return docLine.Offset + Math.Clamp(column, 1, docLine.Length + 1) - 1;
    }

    // 悬停到带下划线的文本上时弹出 tooltip
    private void TextArea_PointerMoved(object? sender, PointerEventArgs e)
    {
        var textView = Editor.TextArea.TextView;
        var pos = e.GetPosition(textView);
        // x < 0 是行号槽，那里归小节号 tooltip 管；先关掉诊断 tooltip，别让两个 tooltip 叠在一起
        if (pos.X < 0)
        {
            CloseMarkerToolTip();
            return;
        }

        var marker = HitTestMarker(pos);
        if (ReferenceEquals(marker, _tooltipMarker))
            return;

        _tooltipMarker = marker;
        if (marker is null)
        {
            ToolTip.SetIsOpen(textView, false);
            return;
        }
        ToolTip.SetTip(textView, marker.ToolTip);
        ToolTip.SetShowDelay(textView, 0);
        ToolTip.SetIsOpen(textView, true);
    }

    private ITextMarker? HitTestMarker(Point pos)
    {
        if (Editor.TextArea.TextView.GetPosition(pos) is not { } position)
            return null;
        var offset = LineColumnToOffset(Editor.Document, position.Line, position.Column);
        if (offset < 0)
            return null;
        return _markerManager.GetMarkersAtOffset(offset).FirstOrDefault();
    }

    private void CloseMarkerToolTip()
    {
        ToolTip.SetIsOpen(Editor.TextArea.TextView, false);
        _tooltipMarker = null;
    }


    // 行号槽 tooltip：显示悬停那行行首在第几小节（如 12、12 + 1/2，neo 那边叫“拍号”），随行变化；
    // 自动 tooltip 服务会拿旧内容提前弹，所以用 PointerHoverLogic 手动开
    private void SetupLineNumberToolTip()
    {
        _lineNumberMargin = Editor.TextArea.LeftMargins.OfType<LineNumberMargin>().FirstOrDefault();
        if (_lineNumberMargin is null)
            return;

        ToolTip.SetServiceEnabled(_lineNumberMargin, false);
        _lineNumberHover = new PointerHoverLogic(_lineNumberMargin);
        _lineNumberHover.PointerHover += LineNumber_PointerHover;
        _lineNumberHover.PointerHoverStopped += (_, _) => CloseLineNumberToolTip();
    }

    // 行号槽里的指针按 TextView 坐标算（库内行号点击也是这么换算），加上滚动偏移才是文档坐标；
    // 折行的续行取的是该段首个文档行，续行没有行号但小节号仍指到同一行行首
    private void LineNumber_PointerHover(object? sender, PointerEventArgs e)
    {
        if (_lineNumberMargin is null)
            return;

        var textView = Editor.TextArea.TextView;
        var visualTop = e.GetPosition(textView).Y + textView.VerticalOffset;
        if (textView.GetVisualLineFromVisualTop(visualTop) is not { } visualLine)
        {
            CloseLineNumberToolTip();
            return;
        }

        var measure = MeasureLocator.ComputeMeasureAtOffset(
            Editor.Document.Text, visualLine.FirstDocumentLine.Offset);
        // 每次换新控件：复用同一个 TextBlock 时 Popup 会沿用上次的测量宽度，长内容尾部被裁
        ToolTip.SetTip(_lineNumberMargin, new TextBlock
        {
            Text = measure.ToMeasureString(),
            TextWrapping = TextWrapping.NoWrap,
        });
        ToolTip.SetPlacement(_lineNumberMargin, PlacementMode.Pointer);
        ToolTip.SetHorizontalOffset(_lineNumberMargin, 0);
        ToolTip.SetVerticalOffset(_lineNumberMargin, 16);
        ToolTip.SetIsOpen(_lineNumberMargin, true);
    }

    private void CloseLineNumberToolTip()
    {
        if (_lineNumberMargin is not null)
            ToolTip.SetIsOpen(_lineNumberMargin, false);
    }


    // Completion
    void TextArea_TextEntered(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;
        var items = Completions.Get(e.Text);
        if (items.Length == 0) return;

        var window = new CompletionWindow(Editor.TextArea);
        foreach (var item in items)
            window.CompletionList.CompletionData.Add(item);
        window.Show();
    }

    // 接管狗屎 AvaloniaEdit 的部分按键行为
    private void TextArea_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        var area = Editor.TextArea;
        var hasCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var hasShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        // AvaloniaEdit 只把 Ctrl+Y 绑给重做，这里补上同样常用的 Ctrl+Shift+Z，
        if (hasCtrl && hasShift && e.Key == Key.Z)
        {
            if (area.Document?.UndoStack is { CanRedo: true } undoStack)
            {
                undoStack.Redo();
                area.Caret.BringCaretToView();
            }
            e.Handled = true;
            return;
        }

        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down))
            return;

        if (!hasShift && !area.Selection.IsEmpty)
        {
            // 无 Shift 的方向键先把选区塌缩到对应的边界：左/上取起点，右/下取终点
            var segment = area.Selection.SurroundingSegment;
            area.Caret.Offset = e.Key is Key.Left or Key.Up ? segment.Offset : segment.EndOffset;
            area.ClearSelection();
            e.Handled = true;
        }
        else if (hasCtrl)
        {
            ExecuteKey((hasShift, e.Key) switch
            {
                (false, Key.Left) => EditingCommands.MoveLeftByCharacter,
                (false, Key.Right) => EditingCommands.MoveRightByCharacter,
                (false, Key.Up) => EditingCommands.MoveUpByLine,
                (false, _) => EditingCommands.MoveDownByLine,
                (true, Key.Left) => EditingCommands.SelectLeftByCharacter,
                (true, Key.Right) => EditingCommands.SelectRightByCharacter,
                (true, Key.Up) => EditingCommands.SelectUpByLine,
                _ => EditingCommands.SelectDownByLine,
            }, area, e);
            e.Handled = true;
        }

        area.Caret.BringCaretToView();
    }
    private static void ExecuteKey(AvaloniaEdit.RoutedCommand command, TextArea area, KeyEventArgs e)
    {
        if (!command.CanExecute(null, area))
            return;

        command.Execute(null, area);
        e.Handled = true;
    }


    private void TextArea_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control))
            return;

        EditorFontSize = Math.Clamp(EditorFontSize + Math.Sign(e.Delta.Y), 1, 100);
        e.Handled = true;
    }


    public string GetSelectedText() => Editor.SelectedText;
    public void SetSelectedText(string value) => Editor.SelectedText = value;
}
