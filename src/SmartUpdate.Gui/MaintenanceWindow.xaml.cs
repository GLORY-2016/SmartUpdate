using System.Windows;

namespace SmartUpdate.Gui;

public partial class MaintenanceWindow : Window
{
    public MainViewModel ViewModel { get; }

    public MaintenanceWindow() : this(new SmartUpdateUiService(), null) { }

    internal MaintenanceWindow(SmartUpdateUiService service, UiScanResult? scan)
    {
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, work.Width);
        MinHeight = Math.Min(MinHeight, work.Height);
        Width = Math.Min(Width, work.Width);
        Height = Math.Min(Height, work.Height);
        ViewModel = new MainViewModel(service);
        DataContext = ViewModel;
        if (scan != null) ViewModel.LoadScan(scan, null);
        Closing += (_, e) =>
        {
            if (!ViewModel.IsBusy) return;
            e.Cancel = true;
            ViewModel.CancelCommand.Execute(null);
        };
    }
}
