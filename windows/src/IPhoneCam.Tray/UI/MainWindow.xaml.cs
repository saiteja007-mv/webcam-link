using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace IPhoneCam.Tray.UI;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        AddHandler(PreviewMouseWheelEvent, new MouseWheelEventHandler(ScrollPastClosedCombos));
    }

    /// <summary>Tiles are at least ~140 DIP wide; the rows are balanced (19 tiles: 10+9, not 18+1).</summary>
    void FilterGrid_SizeChanged(object sender, SizeChangedEventArgs e) => Relayout((ItemsControl)sender, e.NewSize.Width);

    /// <summary>A tab switch swaps the whole list, so count the columns again then too.</summary>
    void FilterGrid_Loaded(object sender, RoutedEventArgs e)
    {
        var list = (ItemsControl)sender;
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(ItemsControl))
            .AddValueChanged(list, (_, _) => Dispatcher.BeginInvoke(() => Relayout(list, list.ActualWidth), System.Windows.Threading.DispatcherPriority.Loaded));
        Relayout(list, list.ActualWidth);
    }

    static void Relayout(ItemsControl list, double width)
    {
        var grid = Descendant<System.Windows.Controls.Primitives.UniformGrid>(list);
        if (grid is null || width <= 0) return;
        int n = list.Items.Count;
        int most = Math.Max(2, (int)((width + 8) / 148));
        int rows = Math.Max(1, (n + most - 1) / most);
        grid.Columns = Math.Max(Math.Min(most, 5), (n + rows - 1) / rows); // same number of rows, rows as even as possible; a short list keeps normal-sized tiles
    }

    /// <summary>Asks for a .cube file; the view model copies and checks it and shows the reason when it cannot be used.</summary>
    void AddLut_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Add a LUT", Filter = "Colour LUT (*.cube)|*.cube", CheckFileExists = true };
        if (dlg.ShowDialog(this) == true && DataContext is MainViewModel { SelectedPhone: { } phone }) phone.AddLut(dlg.FileName);
    }

    static T? Descendant<T>(DependencyObject d) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(d, i);
            if (c is T t) return t;
            var inner = Descendant<T>(c);
            if (inner is not null) return inner;
        }
        return null;
    }

    /// <summary>Below this width the cards stack in one column.</summary>
    internal const double TwoColumnMinWidth = 2 * 360 + 14;

    void Cards_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool two = e.NewSize.Width >= TwoColumnMinWidth;
        Grid.SetColumnSpan(CardsLeft, two ? 1 : 3);
        Grid.SetRow(CardsRight, two ? 0 : 1);
        Grid.SetColumn(CardsRight, two ? 2 : 0);
        Grid.SetColumnSpan(CardsRight, two ? 1 : 3);
    }

    /// <summary>A closed combo box steps its selection on the mouse wheel, so scrolling the page with the pointer over
    /// the Format box once picked 3840×2160 @ 60. Over a closed combo the wheel scrolls the page instead.</summary>
    internal static void ScrollPastClosedCombos(object sender, MouseWheelEventArgs e)
    {
        var combo = Ancestor<ComboBox>(e.OriginalSource as DependencyObject);
        if (combo is null || combo.IsDropDownOpen) return;
        e.Handled = true;
        if (Ancestor<ScrollViewer>(combo) is not { } sv) return;
        for (int i = 0; i < SystemParameters.WheelScrollLines; i++)
            if (e.Delta > 0) sv.LineUp(); else sv.LineDown();
    }

    static T? Ancestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T) d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : null;
        return d as T;
    }

    MainViewModel Vm => (MainViewModel)DataContext;

    /// <summary>Closing only hides: the app lives in the tray. Quit is in the tray menu.</summary>
    public bool AllowClose { get; set; }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            foreach (var p in Vm.Phones) p.PreviewOn = false; // nobody looks: let the phone idle
            Hide();
        }
        base.OnClosing(e);
    }

    void AddByIp_Click(object sender, RoutedEventArgs e) => new AddByIpDialog(Vm) { Owner = this }.ShowDialog();

    void Forget_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PhoneViewModel p) return;
        var ok = MessageBox.Show(this, $"Forget {p.Name}? Its pairing and settings are deleted; pair again to use it.",
            "Forget phone", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok == MessageBoxResult.OK) p.ForgetCommand.Execute(null);
    }

    void Preview_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Image { ActualWidth: > 0, ActualHeight: > 0 } img || img.DataContext is not PhoneViewModel p) return;
        var pt = e.GetPosition(img);
        p.TapToFocus(pt.X / img.ActualWidth, pt.Y / img.ActualHeight);
    }
}
