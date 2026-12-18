using System.Windows;

namespace DiskSweep.App.Views;

public partial class QuarantineWindow : Window
{
    public QuarantineWindow() => InitializeComponent();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (DataContext is ViewModels.QuarantineViewModel { IsBusy: true }) e.Cancel = true;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
