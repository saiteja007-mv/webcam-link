using System.Windows;

namespace IPhoneCam.Tray.UI;

public partial class AddByIpDialog : Window
{
    readonly MainViewModel _vm;

    public AddByIpDialog(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Loaded += (_, _) => AddressBox.Focus();
    }

    void Connect_Click(object sender, RoutedEventArgs e)
    {
        var error = _vm.AddByIp(AddressBox.Text);
        if (error is null) { DialogResult = true; return; }
        ErrorText.Text = error;
        ErrorText.Visibility = Visibility.Visible;
    }
}
