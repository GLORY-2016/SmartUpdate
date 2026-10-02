using System.Windows;

namespace SmartUpdate.Gui;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel(new SmartUpdateUiService());
    }
}
