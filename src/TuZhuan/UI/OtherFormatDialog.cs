using TuZhuan.Core;

namespace TuZhuan.UI;

/// <summary>
/// “其他（从 gm 列表选择）”对话框：
/// 列出当前 gm.exe 实际支持写入（mode 含 w）的全部格式，可搜索，双击/确定选择。
/// 可用输出格式不硬编码，完全以 gm convert -list format 运行时结果为准。
/// </summary>
internal sealed class OtherFormatDialog : Form
{
    private readonly TextBox _search = new();
    private readonly ListView _list = new();
    private readonly Button _btnOk = new();
    private readonly Button _btnCancel = new();

    private readonly List<GmFormatCapability> _all;

    /// <summary>用户选中的格式扩展名（小写）；取消为 null。</summary>
    public string? SelectedExt { get; private set; }

    public OtherFormatDialog(FormatCatalog catalog)
    {
        Text = "其他输出格式（从当前可用的格式中选择）";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = false;
        ClientSize = new Size(560, 420);
        MinimumSize = new Size(420, 300);
        ShowInTaskbar = false;

        var hint = new Label
        {
            Text = "搜索（格式名或说明，输入即过滤）：",
            AutoSize = true,
            Location = new Point(12, 14),
        };

        _search.Location = new Point(12, 34);
        _search.Width = 400;
        _search.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _search.TextChanged += (_, _) => Refill();

        _list.Location = new Point(12, 64);
        _list.Size = new Size(536, 300);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.GridLines = true;
        _list.HideSelection = false;
        _list.Columns.Add("格式", 90);
        _list.Columns.Add("说明", 410);
        _list.MultiSelect = false;
        _list.DoubleClick += (_, _) => AcceptSelection();
        _list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { AcceptSelection(); e.Handled = true; e.SuppressKeyPress = true; }
        };

        _btnOk.Text = "确定";
        _btnOk.Size = new Size(90, 30);
        _btnOk.Location = new Point(358, 378);
        _btnOk.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        _btnOk.Click += (_, _) => AcceptSelection();

        _btnCancel.Text = "取消";
        _btnCancel.Size = new Size(90, 30);
        _btnCancel.Location = new Point(458, 378);
        _btnCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        _btnCancel.DialogResult = DialogResult.Cancel;

        Controls.AddRange(new Control[] { hint, _search, _list, _btnOk, _btnCancel });
        CancelButton = _btnCancel;
        AcceptButton = _btnOk;

        _all = catalog.ProbeSucceeded
            ? catalog.WritableFormats()
            : new List<GmFormatCapability>();

        if (_all.Count == 0)
        {
            _search.Enabled = false;
            var msg = catalog.ProbeSucceeded
                ? "当前没有可用的输出格式。"
                : "无法获取格式列表：" + (catalog.ProbeError ?? "转换组件未就绪") +
                  "\n请重新解压完整的程序包后重启本程序。";
            var label = new Label
            {
                Text = msg,
                Location = new Point(12, 70),
                Size = new Size(520, 80),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            };
            Controls.Add(label);
        }
        else
        {
            Refill();
        }
    }

    /// <summary>按搜索词填充列表。</summary>
    private void Refill()
    {
        var keyword = _search.Text.Trim();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var f in _all)
        {
            if (keyword.Length > 0 &&
                f.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                f.Description.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            var item = new ListViewItem(f.Name) { Tag = f.Name.ToLowerInvariant() };
            item.SubItems.Add(f.Description);
            _list.Items.Add(item);
        }
        _list.EndUpdate();

        if (_list.Items.Count > 0) _list.Items[0].Selected = true;
    }

    private void AcceptSelection()
    {
        if (_list.SelectedItems.Count == 0) return;
        SelectedExt = _list.SelectedItems[0].Tag as string;
        if (SelectedExt == null) return;
        DialogResult = DialogResult.OK;
        Close();
    }
}
