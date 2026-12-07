using TuZhuan.Core;

namespace TuZhuan.UI;

/// <summary>
/// 输出格式下拉框（自绘）：
/// - 按“基础常用 / 现代格式 / 专业 / 文档”分组显示，分组标题不可选中；
/// - 当前 gm.exe 实际不支持写入的格式置灰并标注“（当前 gm 不支持）”，选择被拦截；
/// - 最后一项“其他（从 gm 列表选择）”打开动态格式列表对话框。
/// </summary>
internal sealed class FormatCombo : ComboBox
{
    // ---------- 条目模型 ----------
    private abstract class Entry
    {
        public string Text = "";
        public virtual bool Selectable => true;
        public virtual string? Ext => null;
    }

    private sealed class GroupEntry : Entry
    {
        public GroupEntry(string text) => Text = text;
        public override bool Selectable => false;
    }

    private sealed class FormatEntry : Entry
    {
        public readonly string ExtValue;
        public readonly bool? Supported; // null = 未知（探测失败），不置灰
        public readonly bool IsOtherPicker;

        public FormatEntry(string text, string ext, bool? supported, bool isOtherPicker = false)
        {
            Text = text;
            ExtValue = ext;
            Supported = supported;
            IsOtherPicker = isOtherPicker;
        }

        public override string? Ext => IsOtherPicker ? null : ExtValue;
    }

    private sealed class CustomEntry : Entry
    {
        public string ExtValue = "";
        public bool Active;

        public override bool Selectable => Active;
        public override string? Ext => Active ? ExtValue : null;
    }

    /// <summary>用户选中“其他…”时触发，由主窗体打开选择对话框。</summary>
    public event EventHandler? OtherFormatRequested;

    /// <summary>有效选择发生变化（SelectedExt 已更新后触发），供界面联动压缩选项可用性。</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>当前选中的输出格式扩展名（小写，不含点）；无有效选择为 null。</summary>
    public string? SelectedExt { get; private set; }

    private CustomEntry? _customEntry;
    private int _lastValidIndex = -1;
    private bool _suppress;
    private Font? _groupFont;

    public FormatCombo()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        ItemHeight = 22;
        IntegralHeight = false;
        MaxDropDownItems = 30;
    }

    /// <summary>用探测结果重建下拉内容，并选中默认项。</summary>
    public void SetCatalog(FormatCatalog catalog)
    {
        _suppress = true;
        try
        {
            Items.Clear();
            string? lastGroup = null;

            foreach (var opt in FormatCatalog.PresetOutputs)
            {
                if (opt.Group != lastGroup)
                {
                    Items.Add(new GroupEntry("── " + opt.Group + " ──"));
                    lastGroup = opt.Group;
                }

                var supported = catalog.CanWrite(opt.Ext);
                var text = opt.DisplayName;
                if (supported == false) text += "（当前版本不支持）";
                Items.Add(new FormatEntry(text, opt.Ext, supported));
            }

            // “其他”选定的自定义格式占位（选定前不可选）
            _customEntry = new CustomEntry { Text = "其他: （未选择）" };
            Items.Add(_customEntry);

            Items.Add(new FormatEntry(FormatCatalog.OtherPickerText, "", null, isOtherPicker: true));

            // 默认选中第一个当前 gm 可写的基础格式
            _lastValidIndex = FirstSupportedIndex();
            if (_lastValidIndex >= 0) SelectedIndex = _lastValidIndex;
            SelectedExt = _lastValidIndex >= 0
                ? (Items[_lastValidIndex] as Entry)?.Ext?.ToLowerInvariant()
                : null;
        }
        finally
        {
            _suppress = false;
        }
    }

    private int FirstSupportedIndex()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i] is FormatEntry { IsOtherPicker: false, Supported: not false } e && e.Ext != null)
                return i;
        }
        return -1;
    }

    /// <summary>恢复上次保存的输出格式；不存在时保持当前选择。</summary>
    public void SelectExt(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return;
        var target = ext!.TrimStart('.').ToLowerInvariant();

        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i] is Entry { Selectable: true } e &&
                string.Equals(e.Ext, target, StringComparison.OrdinalIgnoreCase))
            {
                _suppress = true;
                try
                {
                    SelectedIndex = i;
                    _lastValidIndex = i;
                    SelectedExt = target;
                }
                finally
                {
                    _suppress = false;
                }
                return;
            }
        }
        // 找不到（如该格式当前 gm 不支持）：保持现有选择
    }

    /// <summary>把“其他…”对话框选到的格式设为当前输出格式。</summary>
    public void SetCustomFormat(string ext, string displayName)
    {
        if (_customEntry == null) return;
        ext = ext.TrimStart('.').ToLowerInvariant();

        _customEntry.ExtValue = ext;
        _customEntry.Active = true;
        _customEntry.Text = "其他: " + displayName + "（." + ext + "）";

        _suppress = true;
        try
        {
            var idx = Items.IndexOf(_customEntry);
            if (idx >= 0)
            {
                SelectedIndex = idx;
                _lastValidIndex = idx;
            }
            SelectedExt = ext;
        }
        finally
        {
            _suppress = false;
        }

        Invalidate();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>拦截非法选择：分组标题 / 当前 gm 不支持的项 → 回退到上一个有效项。</summary>
    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        if (_suppress || SelectedIndex < 0 || SelectedIndex >= Items.Count) return;

        if (Items[SelectedIndex] is not Entry entry) return;

        // “其他（从 gm 列表选择）”：回退后通知外部打开对话框
        if (entry is FormatEntry { IsOtherPicker: true })
        {
            RevertSelection();
            OtherFormatRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!entry.Selectable || entry is FormatEntry { Supported: false })
        {
            RevertSelection();
            return;
        }

        _lastValidIndex = SelectedIndex;
        SelectedExt = entry.Ext?.ToLowerInvariant();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RevertSelection()
    {
        _suppress = true;
        try
        {
            var target = _lastValidIndex >= 0 && _lastValidIndex < Items.Count
                ? _lastValidIndex
                : FirstSupportedIndex();
            SelectedIndex = target;
            if (target >= 0) _lastValidIndex = target;
            SelectedExt = target >= 0 ? (Items[target] as Entry)?.Ext?.ToLowerInvariant() : null;
        }
        finally
        {
            _suppress = false;
        }
    }

    /// <summary>自绘：分组标题灰底灰字加粗；不支持项灰字；其余常规。</summary>
    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;

        var entry = Items[e.Index] as Entry;
        var selected = (e.State & DrawItemState.Selected) != 0 && entry?.Selectable == true;

        var back = selected ? SystemColors.Highlight : (entry is GroupEntry ? Color.FromArgb(238, 238, 238) : BackColor);
        using (var brush = new SolidBrush(back))
        {
            e.Graphics.FillRectangle(brush, e.Bounds);
        }

        var color = entry switch
        {
            GroupEntry => Color.FromArgb(110, 110, 110),
            FormatEntry { Supported: false } => Color.Gray,
            _ => selected ? SystemColors.HighlightText : ForeColor,
        };

        var font = entry is GroupEntry
            ? (_groupFont ??= new Font(Font, FontStyle.Bold))
            : Font;

        var text = entry?.Text ?? "";
        var rect = new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height);
        TextRenderer.DrawText(
            e.Graphics, text, font, rect, color,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _groupFont?.Dispose();
            _groupFont = null;
        }
        base.Dispose(disposing);
    }
}
