using System.Diagnostics;
using TuZhuan.Core;

namespace TuZhuan.UI;

/// <summary>关于对话框（名称统一为“图转”，含作者与项目主页）。</summary>
internal sealed class AboutDialog : Form
{
    private const string ProjectUrl = "https://github.com/lovefc/TuZhuan";

    public AboutDialog()
    {
        Text = "关于 图转";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ClientSize = new Size(470, 356);
        ShowInTaskbar = false;

        // 程序图标（48×48 帧），取不到就跳过
        using (var icon = AppIcon.Load(new Size(48, 48)))
        {
            if (icon != null)
            {
                Controls.Add(new PictureBox
                {
                    Location = new Point(22, 22),
                    Size = new Size(48, 48),
                    SizeMode = PictureBoxSizeMode.StretchImage,
                    Image = icon.ToBitmap(),
                });
            }
        }

        var title = new Label
        {
            Text = "图转（TuZhuan）",
            Font = new Font("Microsoft YaHei", 14f, FontStyle.Bold),
            Location = new Point(84, 22),
            AutoSize = true,
        };

        var version = new Label
        {
            Text = "版本 1.1.0 · 绿色免费版",
            Location = new Point(86, 54),
            AutoSize = true,
            ForeColor = Color.Gray,
        };

        var intro = new Label
        {
            Text = "Windows 图片格式批量转换 + 压缩工具",
            Location = new Point(24, 92),
            AutoSize = true,
            ForeColor = Color.FromArgb(50, 50, 50),
        };

        // 逐条一个 Label：比塞进一个多行 Label 更好控制行距
        var bullets = new[]
        {
            "解压即用，不写 Program Files、不要求管理员权限",
            "不联网、不自动更新、不收集数据、无广告无水印",
            "压缩与格式转换同时完成：按质量 / 按目标大小 / 只去元数据",
            "配置在 config.json、日志在 logs，均位于程序同目录",
            "右键菜单仅写 HKCU（当前用户），取消勾选即清理干净",
        };
        var y = 120;
        foreach (var text in bullets)
        {
            Controls.Add(new Label
            {
                Text = "· " + text,
                Location = new Point(28, y),
                AutoSize = true,
                ForeColor = Color.FromArgb(70, 70, 70),
            });
            y += 22;
        }

        var author = new Label
        {
            Text = "作者：lovefc",
            Location = new Point(24, 244),
            AutoSize = true,
            Font = new Font("Microsoft YaHei", 9f, FontStyle.Bold),
        };

        var linkLabel = new Label { Text = "项目主页：", Location = new Point(24, 270), AutoSize = true };
        var link = new LinkLabel
        {
            Text = ProjectUrl,
            Location = new Point(92, 270),
            AutoSize = true,
            LinkBehavior = LinkBehavior.HoverUnderline,
        };
        link.LinkClicked += (_, _) => OpenProjectPage();

        var ok = new Button
        {
            Text = "确定",
            DialogResult = DialogResult.OK,
            Size = new Size(90, 30),
            Location = new Point(356, 308),
        };

        Controls.AddRange(new Control[] { title, version, intro, author, linkLabel, link, ok });
        AcceptButton = ok;
    }

    private void OpenProjectPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = ProjectUrl, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn("打开项目主页失败：" + ex.Message);
            MessageBox.Show(this, "无法打开浏览器，请手动访问：\n" + ProjectUrl,
                "图转", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
