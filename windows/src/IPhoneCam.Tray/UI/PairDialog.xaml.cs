using System.Windows;

namespace IPhoneCam.Tray.UI;

/// <summary>Shows the phone name and the 6-digit code (PROTOCOL.md pairing); OK = the codes match.</summary>
public partial class PairDialog : Window
{
    public PairDialog(string phoneName, string code)
    {
        InitializeComponent();
        PhoneNameText.Text = phoneName;
        CodeText.Text = code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;
    }

    void Pair_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>Asks on the UI thread; closes itself (= no) when the phone gives up first.</summary>
    public static Task<bool> AskAsync(string phoneName, string code, CancellationToken ct)
    {
        var app = Application.Current;
        if (app is null) return Task.FromResult(false);
        return app.Dispatcher.InvokeAsync(() =>
        {
            var dlg = new PairDialog(phoneName, code);
            using var reg = ct.Register(() => app.Dispatcher.BeginInvoke(() => { if (dlg.IsVisible) dlg.DialogResult = false; }));
            return dlg.ShowDialog() == true && !ct.IsCancellationRequested;
        }).Task;
    }
}
