using System.Windows;

namespace DiskSweep.App;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (DataContext is not ViewModels.MainViewModel { IsBusy: true } vm) return;
        e.Cancel = true;
        if (vm.CancelCommand.CanExecute(null)) vm.CancelCommand.Execute(null);
    }
}
