using System.ComponentModel;
using System.Windows;
using APZZ.Desktop.ViewModels;

namespace APZZ.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        StateChanged += OnWindowStateChanged;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool isMax = WindowState == WindowState.Maximized;
        // Account for WPF WindowChrome invisible resize border overflow when maximized.
        WindowRootGrid.Margin = isMax ? new Thickness(7) : new Thickness(0);
        MaximizeButton.Content = isMax ? "❐" : "□";
        MaximizeButton.ToolTip = isMax ? "Restore Down" : "Maximize";
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, isMax ? "Restore" : "Maximize");
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.RestoreTemporarySettingsOnShutdown();
        }
        base.OnClosing(e);
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
