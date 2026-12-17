using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace IPhoneCam.Tray.UI;

/// <summary>Notification-area icon with a status dot and the menu from TRAY.md (Open, phones, Start at login, Quit).</summary>
public sealed class TrayIcon : IDisposable
{
    readonly Forms.NotifyIcon _icon;
    readonly Dictionary<TrayDot, Drawing.Icon> _icons;
    readonly MainViewModel _vm;
    TrayDot _dot = (TrayDot)(-1);

    public TrayIcon(MainViewModel vm, Action open, Action quit)
    {
        _vm = vm;
        using var baseIcon = LoadAppIcon();
        _icons = Enum.GetValues<TrayDot>().ToDictionary(d => d, d => WithDot(baseIcon, d));
        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, _) => BuildMenu(menu, open, quit);
        BuildMenu(menu, open, quit);
        _icon = new Forms.NotifyIcon { ContextMenuStrip = menu, Text = Product.Name, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
        Update(TrayDot.Grey);
    }

    public void Update(TrayDot dot)
    {
        if (dot == _dot) return;
        _dot = dot;
        _icon.Icon = _icons[dot];
        _icon.Text = dot switch
        {
            TrayDot.Green => $"{Product.Name}: camera live",
            TrayDot.Yellow => $"{Product.Name}: connected",
            TrayDot.Red => $"{Product.Name}: needs attention",
            _ => $"{Product.Name}: searching",
        };
    }

    void BuildMenu(Forms.ContextMenuStrip menu, Action open, Action quit)
    {
        menu.Items.Clear();
        menu.Items.Add(new Forms.ToolStripMenuItem("Open", null, (_, _) => open()) { Font = new Drawing.Font(menu.Font, Drawing.FontStyle.Bold) });
        if (_vm.Phones.Count > 0) menu.Items.Add(new Forms.ToolStripSeparator());
        foreach (var p in _vm.Phones)
        {
            var c = p.Connection;
            var text = c.IsRunning ? $"{p.Name}: disconnect" : $"{p.Name}: connect";
            menu.Items.Add(new Forms.ToolStripMenuItem(text, null, (_, _) =>
            {
                if (c.IsRunning) p.DisconnectCommand.Execute(null);
                else p.ConnectCommand.Execute(null);
            }) { ToolTipText = p.StatusText });
        }
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Start at login", null, (_, _) => _vm.StartAtLogin = !_vm.StartAtLogin) { Checked = _vm.StartAtLogin });
        menu.Items.Add(new Forms.ToolStripMenuItem("Quit", null, (_, _) => quit()));
    }

    static Drawing.Icon LoadAppIcon()
    {
        var info = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/IPhoneCam.Tray;component/Assets/app.ico"));
        using var s = info!.Stream;
        return new Drawing.Icon(s, 32, 32);
    }

    static Drawing.Icon WithDot(Drawing.Icon baseIcon, TrayDot dot)
    {
        var color = dot switch
        {
            TrayDot.Green => Drawing.Color.FromArgb(0x3F, 0xB9, 0x50),
            TrayDot.Yellow => Drawing.Color.FromArgb(0xD2, 0x99, 0x22),
            TrayDot.Red => Drawing.Color.FromArgb(0xF8, 0x51, 0x49),
            _ => Drawing.Color.FromArgb(0x8B, 0x94, 0x9E),
        };
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.DrawIcon(baseIcon, new Drawing.Rectangle(0, 0, 32, 32));
            using var ring = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x10, 0x12, 0x16));
            using var fill = new Drawing.SolidBrush(color);
            g.FillEllipse(ring, 17, 17, 15, 15);
            g.FillEllipse(fill, 19, 19, 11, 11);
        }
        var h = bmp.GetHicon();
        try { return (Drawing.Icon)Drawing.Icon.FromHandle(h).Clone(); }
        finally { DestroyIcon(h); }
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        foreach (var i in _icons.Values) i.Dispose();
    }
}
